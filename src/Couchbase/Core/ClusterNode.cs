using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.Collections;
using Couchbase.Core.IO.Operations.Errors;
using Couchbase.Core.Logging;
using Couchbase.Core.Utils;
using Couchbase.Management.Buckets;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;

namespace Couchbase.Core
{
    [DebuggerDisplay("{_cachedToString}-Rev#{NodesAdapter?.ConfigVersion}")]
    internal sealed partial class ClusterNode : IClusterNode, IKvHandshakeNode, IOrphanLatencyRecorder, IEquatable<ClusterNode>
    {
        private readonly Guid _id = Guid.NewGuid();
        private readonly ClusterContext _context;
        private readonly TimeProvider _timeProvider;
        private readonly PeriodicStatsCollector _periodicStats;
        private readonly ILogger<ClusterNode> _logger;
        private readonly Redactor _redactor;
        private readonly IRequestTracer _tracer;
        private readonly ICircuitBreaker _circuitBreaker;
        private readonly ObjectPool<OperationBuilder> _operationBuilderPool;
        private Uri _queryUri;
        private Uri _analyticsUri;
        private Uri _searchUri;
        private Uri _viewsUri;
        private Uri _eventingUri;
        private NodeAdapter _nodesAdapter;
        private readonly object _nodesAdapterLock = new();
        // The adapter that the service URIs and the KV end points were last built from.
        private NodeAdapter _builtAdapter;
        private bool _nodesAdapterVersionForgotten;
        private readonly string _cachedToString;
        private readonly ObservableCollection<HostEndpointWithPort> _keyEndPoints = new();
        private volatile bool _disposed;
        private string _bucketName;
        private IBucket _owner;
        private readonly IOperationConfigurator _operationConfigurator;
        private readonly KvConnectionInitializer _connectionInitializer;

        public ClusterNode(ClusterContext context, IConnectionPoolFactory connectionPoolFactory, ILogger<ClusterNode> logger,
            ObjectPool<OperationBuilder> operationBuilderPool, ICircuitBreaker circuitBreaker, ISaslMechanismFactory saslMechanismFactory,
            Redactor redactor, HostEndpointWithPort endPoint, NodeAdapter nodeAdapter, IRequestTracer tracer, IOperationConfigurator operationConfigurator,
            ILogger<KvConnectionInitializer> connectionInitializerLogger, string bucketName = null)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _timeProvider = TimeProviderOf(context);
            _periodicStats = context?.PeriodicStats;
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _circuitBreaker = circuitBreaker ?? throw new ArgumentException(nameof(circuitBreaker));
            _operationBuilderPool =
                operationBuilderPool ?? throw new ArgumentNullException(nameof(operationBuilderPool));
            if (saslMechanismFactory == null)
            {
                throw new ArgumentException(nameof(saslMechanismFactory));
            }

            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
            _tracer = tracer;
            _operationConfigurator = operationConfigurator;
            EndPoint = endPoint;

            if (bucketName != null)
            {
                FixedBucketName = bucketName;
                _bucketName = bucketName;
            }

            _cachedToString = _bucketName is null ? EndPoint.ToString() : $"{EndPoint}-{_bucketName}";

            KeyEndPoints = new ReadOnlyObservableCollection<HostEndpointWithPort>(_keyEndPoints);
            UpdateKeyEndPoints();
            ((INotifyCollectionChanged)_keyEndPoints).CollectionChanged += (_, e) => OnKeyEndPointsChanged(e);

            if (connectionPoolFactory == null)
            {
                throw new ArgumentNullException(nameof(connectionPoolFactory));
            }

            _connectionInitializer = new KvConnectionInitializer(this, context.ClusterOptions, context.GlobalTranscoder,
                () => context.ServiceProvider.GetRequiredService<ICompressionAlgorithm>(), _operationBuilderPool,
                saslMechanismFactory, _tracer, connectionInitializerLogger, _redactor,
                () => context.ServiceProvider.GetRequiredService<TimeProvider>());
            ConnectionPool = connectionPoolFactory.Create(_connectionInitializer, FixedBucketName);

            if (nodeAdapter != null)
            {
                NodesAdapter = nodeAdapter;
            }
        }

        public ClusterNode(ClusterContext context, ObjectPool<OperationBuilder> operationBuilderPool, ICircuitBreaker circuitBreaker, IOperationConfigurator operationConfigurator, ILogger<ClusterNode> logger = null)
        {
            _context = context;
            _timeProvider = TimeProviderOf(context);
            _periodicStats = context?.PeriodicStats;
            _operationBuilderPool = operationBuilderPool;
            _circuitBreaker = circuitBreaker;
            _operationConfigurator = operationConfigurator;
            _logger = logger;
        }

        /// <summary>
        /// The current cluster map config revision.
        /// </summary>
        public ConfigVersion? ConfigVersion => NodesAdapter?.ConfigVersion;

        /// <summary>
        /// Returns the operation's <see cref="IOperation.ConfigVersion"/> when set, otherwise
        /// falls back to this node's current <see cref="ConfigVersion"/>. Used for logging so
        /// non-vBucket-mapped operations (e.g. GetClusterConfig, Hello) don't log "null".
        /// </summary>
        private ConfigVersion? EffectiveConfigVersion(IOperation op) => op.ConfigVersion ?? ConfigVersion;

        public IBucket Owner
        {
            get => _owner;
            set
            {
                if (FixedBucketName != null && value.Name != FixedBucketName)
                {
                    throw new ArgumentException(
                        $"The node serves bucket {FixedBucketName} and cannot be owned by bucket {value.Name}.", nameof(value));
                }

                _owner = value;
                _bucketName = _owner.Name;
            }
        }

        public string BucketName => _bucketName;

        /// <summary>
        /// The bucket this node serves for life, or null for a cluster node. Each connection of a bucket node selects it.
        /// </summary>
        internal string FixedBucketName { get; }

        /// <summary>
        /// The view of this node in a cluster or bucket config.
        /// </summary>
        /// <remarks>
        /// Cluster and bucket configs share one revision space, so the newest config has the newest view.
        /// The node keeps its adapter when the new adapter comes from an older config, unless that config has
        /// <see cref="ConfigBase.IgnoreRev"/> set, as on a rebootstrap. An adapter from an equal or newer config
        /// replaces it. After <see cref="ForgetNodesAdapterVersion"/>, the next adapter replaces it whatever its version.
        /// </remarks>
        public NodeAdapter NodesAdapter
        {
            get => _nodesAdapter;
            set
            {
                // A bucket open or a rebootstrap can set the adapter while a published config sets it, so the check is in the lock.
                lock (_nodesAdapterLock)
                {
                    if (!_nodesAdapterVersionForgotten && value is { IgnoreRev: false } && _nodesAdapter is { } current
                        && value.ConfigVersion < current.ConfigVersion)
                    {
                        if (_logger is not null)
                        {
                            LogNodesAdapterKept(_redactor.SystemData(EndPoint), current.ConfigVersion, value.ConfigVersion);
                        }

                        return;
                    }

                    _nodesAdapter = value;
                    _nodesAdapterVersionForgotten = false;

                    // Most configs give a node the same addresses, so the URIs and end points are rebuilt only on a change.
                    if (HasNewAddresses(_builtAdapter, value))
                    {
                        BuildServiceUris();
                        UpdateKeyEndPoints();
                        _builtAdapter = value;
                    }
                    else if (value is not null)
                    {
                        RefreshServicePointOptions();

                        // The same addresses, so the URIs stay valid. Keeping the new adapter lets the old one go.
                        _builtAdapter = value;
                    }
                }
            }
        }

        /// <inheritdoc />
        public void ForgetNodesAdapterVersion()
        {
            lock (_nodesAdapterLock)
            {
                _nodesAdapterVersionForgotten = true;
            }
        }

        /// <summary>
        /// The IP or Hostname of this cluster node.
        /// </summary>
        public HostEndpointWithPort EndPoint { get; internal set; }

        /// <inheritdoc/>
        public string NodeUuid => NodesAdapter?.NodeUuid ?? string.Empty;

        public BucketType BucketType { get; internal set; }

        /// <inheritdoc />
        public IReadOnlyCollection<HostEndpointWithPort> KeyEndPoints { get; }

        public Uri EventingUri
        {
            get
            {
                LastEventingActivity = DateTime.UtcNow;
                return _eventingUri;
            }
            set => _eventingUri = value;
        }

        public Uri QueryUri
        {
            get
            {
                LastQueryActivity = DateTime.UtcNow;
                return _queryUri;
            }
            set => _queryUri = value;
        }

        public Uri AnalyticsUri
        {
            get
            {
                LastAnalyticsActivity = DateTime.UtcNow;
                return _analyticsUri;
            }
            set => _analyticsUri = value;
        }

        public Uri SearchUri
        {
            get
            {
                LastSearchActivity = DateTime.UtcNow;
                return _searchUri;
            }
            set => _searchUri = value;
        }

        public Uri ViewsUri
        {
            get
            {
                LastViewActivity = DateTime.UtcNow;
                return _viewsUri;
            }
            set => _viewsUri = value;
        }

        public Uri ManagementUri { get; set; }
        public ErrorMap ErrorMap { get; set; }
        public ServerFeatureSet ServerFeatures { get; private set; }
        public IConnectionPool ConnectionPool { get; }

        /// <summary>
        /// Prepares each new KV connection of this node. Null on a node built without a connection pool.
        /// </summary>
        internal KvConnectionInitializer ConnectionInitializer => _connectionInitializer;

        public bool HasViews => NodesAdapter?.IsViewNode ?? false;
        public bool HasAnalytics => NodesAdapter?.IsAnalyticsNode ?? false;
        public bool HasQuery => NodesAdapter?.IsQueryNode ?? false;
        public bool HasSearch => NodesAdapter?.IsSearchNode ?? false;
        public bool HasKv => NodesAdapter?.IsKvNode ?? false;
        public bool HasEventing => NodesAdapter?.IsEventingNode ?? false;
        public bool HasManagement => NodesAdapter?.IsManagementNode ?? false;
        public DateTime? LastViewActivity { get; private set; }
        public DateTime? LastQueryActivity { get; private set; }
        public DateTime? LastSearchActivity { get; private set; }
        public DateTime? LastAnalyticsActivity { get; private set; }
        public DateTime? LastEventingActivity { get; private set; }

        /// <inheritdoc />
        public event NotifyCollectionChangedEventHandler KeyEndPointsChanged;

        public bool IsDead => _disposed;

        bool IKvHandshakeNode.IsDisposed => _disposed;

        /// <inheritdoc />
        public bool IsAwaitingFirstConnection => ConnectionPool.IsAwaitingFirstConnection;

        /// <inheritdoc />
        public bool HasFailedFirstConnect => ConnectionPool.HasFailedFirstConnect;

        private void OnKeyEndPointsChanged(NotifyCollectionChangedEventArgs e)
        {
            KeyEndPointsChanged?.Invoke(this, e);
        }

        public async Task InitializeAsync()
        {
            //If its the bootstrap node the node adapter cannot be applied until after fetching the config
            if (NodesAdapter == null || NodesAdapter.IsKvNode)
            {
                await ConnectionPool.InitializeAsync(_context.CancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Starts the first connect in the background and returns at once. A node with no KV service starts none.
        /// </summary>
        /// <remarks>
        /// A failed first connect is logged, and the pool keeps trying until the node is disposed. Dispose stops it.
        /// </remarks>
        internal void StartConnecting()
        {
            if (NodesAdapter is { IsKvNode: false })
            {
                return;
            }

            // The connect must not keep the trace of the caller alive. Suppressing twice on one thread throws.
            if (ExecutionContext.IsFlowSuppressed())
            {
                _ = ConnectInBackgroundAsync();
                return;
            }

            using (ExecutionContext.SuppressFlow())
            {
                _ = ConnectInBackgroundAsync();
            }
        }

        private async Task ConnectInBackgroundAsync()
        {
            try
            {
                await ConnectionPool.InitializeAsync(_context.CancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (_disposed || _context.IsDisposed || e is OperationCanceledException)
            {
                LogFirstConnectStopped(e, _redactor.SystemData(EndPoint));
            }
            // The pool logs each failed attempt at WARN (RFC 0087), so these lines are DEBUG, to log the failure once.
            catch (Exception e) when (FixedBucketName is { } bucketName)
            {
                LogFirstBucketConnectFailed(e, _redactor.SystemData(EndPoint), _redactor.MetaData(bucketName));
            }
            catch (Exception e)
            {
                LogFirstConnectFailed(e, _redactor.SystemData(EndPoint));
            }
        }

        public async Task<Manifest> GetManifest()
        {
            using var rootSpan = _tracer.KvRootSpan(OuterRequestSpans.ServiceSpan.Internal.GetManifest);
            using var manifestOp = new GetManifest
            {
                Transcoder = _context.GlobalTranscoder,
                OperationBuilderPool = _operationBuilderPool,
                Opaque = SequenceGenerator.GetNext(),
                Span = rootSpan,
            };

            await InternalOperationExecutor.ExecuteAsync(ConnectionPool, manifestOp,
                ExecuteOp,
                static (_, op, _) => op.GetValue(),
                _redactor,
                _context.ClusterOptions.KvTimeout,
                default(CancellationToken))
                .ConfigureAwait(false);

            return manifestOp.GetValue();
        }

        /// <inheritdoc />
        public Task<ClusterConfig> GetClusterConfig(ConfigVersion? latestVersionOnClient = default,
            TimeSpan? timeout = default, CancellationToken cancellationToken = default) =>
            FetchConfigAsync(
                new ClusterConfigOperation
                {
                    NetworkSelector = _context.NetworkSelector,
                    ReceiptLog = _context.ConfigReceiptLog
                },
                latestVersionOnClient, timeout, cancellationToken);

        /// <inheritdoc />
        public Task<ClusterConfig> GetClusterConfigAndPickNetwork(CancellationToken cancellationToken) =>
            FetchConfigAsync(
                new ClusterConfigOperation
                {
                    NetworkSelector = _context.NetworkSelector,
                    ReceiptLog = _context.ConfigReceiptLog,
                    PickNetworkAgain = true
                },
                latestVersionOnClient: null, timeout: null, cancellationToken);

        /// <inheritdoc />
        public Task<BucketConfig> GetBucketConfig(ConfigVersion? latestVersionOnClient = default,
            TimeSpan? timeout = default, CancellationToken cancellationToken = default) =>
            FetchConfigAsync(
                new BucketConfigOperation
                {
                    NetworkSelector = _context.NetworkSelector,
                    ReceiptLog = _context.ConfigReceiptLog,
                    ConfigBucketName = FixedBucketName
                },
                latestVersionOnClient, timeout, cancellationToken);

        private async Task<TConfig> FetchConfigAsync<TConfig>(ConfigOperation<TConfig> configOp,
            ConfigVersion? latestVersionOnClient, TimeSpan? timeout, CancellationToken cancellationToken)
            where TConfig : ConfigBase
        {
            // TODO: we should address implicit usage of default cancellation token.
            using var rootSpan = _tracer.KvRootSpan(OuterRequestSpans.ServiceSpan.Internal.GetClusterMap);
            using var ownedOp = configOp;
            configOp.OperationBuilderPool = _operationBuilderPool;
            configOp.Opaque = SequenceGenerator.GetNext();
            configOp.EndPoint = EndPoint;
            configOp.Span = rootSpan;
            configOp.Timeout = timeout ?? _context.ClusterOptions.KvTimeout;

            //This is necessary for compression
            _operationConfigurator.Configure(configOp);
            configOp.Transcoder = _context.GlobalTranscoder;

            //When bootstrapping this may be a node that had already bootstrapped against GCCCP
            //the server will try to dedup the config revision because the rev and epoch already
            //exists. Since this is a bucket bootstrap we must force the config because we want
            //a new config that shows bucket level details.
            if (latestVersionOnClient.HasValue && (ServerFeatures?.GetClusterConfigWithKnownVersion ?? false))
            {
                configOp.Epoch = latestVersionOnClient.Value.Epoch;
                configOp.Revision = latestVersionOnClient.Value.Revision;
            }

            var config = await InternalOperationExecutor.ExecuteAsync(ConnectionPool, configOp,
                ExecuteOpImmediatelyAsync,
                static (status, op, redactor) =>
                {
                    //A null config means the server has nothing newer, so a failure must not look like one.
                    //KeyNotFound becomes a DocumentNotFoundException, which switches config updates to HTTP
                    //streaming because CCCP is not supported.
                    if (status != ResponseStatus.Success)
                    {
                        throw status.CreateException(op, string.Empty, redactor);
                    }

                    var config = op.GetValue();

                    // Propagate any exception that occurred during parsing, this prevents NREs later if config is null
                    op.Exception?.Throw();

                    return config;
                },
                _redactor,
                configOp.Timeout,
                cancellationToken)
                .ConfigureAwait(false);

            return config;
        }

        /// <summary>
        /// Publishes the config in the body of a not-my-vbucket reply. A config that is not newer than the one the
        /// bucket applied is dropped before the full parse. With no config, or with a body it cannot read, the op
        /// retries as a plain not-my-vbucket and the config comes from a push or a poll.
        /// </summary>
        private void PublishNotMyVBucketConfig(IOperation op)
        {
            var appliedVersion = _context.GetAppliedConfigVersion(op.BucketName);
            BucketConfig config;
            ConfigVersion? droppedVersion;
            try
            {
                config = op.ReadConfig(_context.GlobalTranscoder, EndPoint.Host, _context.NetworkSelector,
                    _context.ConfigReceiptLog, new ConfigSource(EndPoint, ConfigSourceKind.NotMyVBucket),
                    appliedVersion, out droppedVersion);
            }
            catch (Exception e)
            {
                // The config log gave the WARN with the body, so this only adds the op at DEBUG.
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    LogNotMyVBucketConfigUnreadable(e, op.OpCode, _redactor.SystemData(EndPoint), op.Opaque);
                }

                return;
            }

            if (droppedVersion is { } dropped)
            {
                if (_logger.IsEnabled(LogLevel.Trace))
                {
                    LogNotMyVBucketConfigNotNewer(dropped, _redactor.SystemData(EndPoint), appliedVersion!.Value);
                }

                return;
            }

            if (config is not null)
            {
                _context.PublishConfig(config);
            }
        }

        private void BuildServiceUris()
        {
            QueryUri = NodesAdapter?.GetQueryUri(_context.ClusterOptions).SetServicePointOptions(_context.ClusterOptions, _logger);
            SearchUri = NodesAdapter?.GetSearchUri(_context.ClusterOptions).SetServicePointOptions(_context.ClusterOptions, _logger);
            AnalyticsUri = NodesAdapter?.GetAnalyticsUri(_context.ClusterOptions).SetServicePointOptions(_context.ClusterOptions, _logger);
            ViewsUri = NodesAdapter?.GetViewsUri(_context.ClusterOptions).SetServicePointOptions(_context.ClusterOptions, _logger); //TODO move to IBucket level?
            ManagementUri = NodesAdapter?.GetManagementUri(_context.ClusterOptions).SetServicePointOptions(_context.ClusterOptions, _logger);
            EventingUri = NodesAdapter?.GetEventingUri(_context.ClusterOptions).SetServicePointOptions(_context.ClusterOptions, _logger);
        }

        /// <summary>
        /// Whether the next adapter gives other service URIs or KV end points than the adapter they were built from.
        /// </summary>
        private static bool HasNewAddresses(NodeAdapter built, NodeAdapter next)
        {
            if (built is null || next is null)
            {
                return !ReferenceEquals(built, next);
            }

            return !string.Equals(built.Hostname, next.Hostname, StringComparison.Ordinal)
                   || built.KeyValue != next.KeyValue || built.KeyValueSsl != next.KeyValueSsl
                   || built.N1Ql != next.N1Ql || built.N1QlSsl != next.N1QlSsl
                   || built.Fts != next.Fts || built.FtsSsl != next.FtsSsl
                   || built.Analytics != next.Analytics || built.AnalyticsSsl != next.AnalyticsSsl
                   || built.Views != next.Views || built.ViewsSsl != next.ViewsSsl
                   || built.MgmtApi != next.MgmtApi || built.MgmtApiSsl != next.MgmtApiSsl
                   || built.Eventing != next.Eventing || built.EventingSsl != next.EventingSsl
                   || built.IsKvNode != next.IsKvNode;
        }

        // Kept URIs still get the options, as .NET Framework can drop an idle service point and create a new one
        // with default options.
        private void RefreshServicePointOptions()
        {
#if !NET5_0_OR_GREATER
            var options = _context.ClusterOptions;
            _queryUri.SetServicePointOptions(options, _logger);
            _searchUri.SetServicePointOptions(options, _logger);
            _analyticsUri.SetServicePointOptions(options, _logger);
            _viewsUri.SetServicePointOptions(options, _logger);
            ManagementUri.SetServicePointOptions(options, _logger);
            _eventingUri.SetServicePointOptions(options, _logger);
#endif
        }

        /// <summary>
        /// Ensures that <see cref="KeyEndPoints"/> is correct, given the values of
        /// <see cref="EndPoint"/> and <see cref="NodesAdapter"/>.
        /// </summary>
        private void UpdateKeyEndPoints()
        {
            if (_nodesAdapter == null)
            {
                // NodesAdapter has not been set, so KeyEndPoints should be the EndPoint property

                if (_keyEndPoints.Count > 0)
                {
                    foreach (var endPoint in _keyEndPoints.Where(p => !p.Equals(EndPoint)).ToList())
                    {
                        _keyEndPoints.Remove(endPoint);
                    }
                }

                if (_keyEndPoints.Count == 0)
                {
                    _keyEndPoints.Add(EndPoint);
                }
            }
            else
            {
                // KeyEndPoints should be the K/V and K/V SSL ports at EndPoint.Address. Remove others add if necessary.

                var kvEndpoint = new HostEndpointWithPort(EndPoint.Host, _nodesAdapter.KeyValue);
                var sslEndpoint = new HostEndpointWithPort(EndPoint.Host, _nodesAdapter.KeyValueSsl);

                if (_keyEndPoints.Count > 0)
                {
                    foreach (var endPoint in _keyEndPoints.Where(p => !p.Equals(kvEndpoint) && !p.Equals(sslEndpoint)).ToList())
                    {
                        _keyEndPoints.Remove(endPoint);
                    }
                }

                //On Capella the non-TLS port will be 0 and  can be ignored here
                if (kvEndpoint.Port > 0 && !_keyEndPoints.Contains(kvEndpoint))
                {
                    _keyEndPoints.Add(kvEndpoint);
                }

                if (sslEndpoint.Port > 0 && !_keyEndPoints.Contains(sslEndpoint))
                {
                    _keyEndPoints.Add(sslEndpoint);
                }
            }
        }

        #region Send and Return ResponseStatus

        private async Task<ResponseStatus> SendAsyncWithCircuitBreaker(IOperation op, CancellationTokenPair tokenPair = default)
        {
            if (_circuitBreaker.AllowsRequest())
            {
                _circuitBreaker.Track();

                try
                {
                    var status = await ExecuteOp(ConnectionPool, op, tokenPair).ConfigureAwait(false);

                    UpdateCircuitBreaker(op, null);

                    return status;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Timeouts will be Ambiguous or UnambiguousTimeoutException, but OperationCanceledException
                    // indicates an external cancellation which shouldn't be treated as a success or a failure.
                    UpdateCircuitBreaker(op, ex);
                    throw;
                }
            }
            else
            {
                if (_circuitBreaker.State == CircuitBreakerState.HalfOpen)
                {
                    QueueHalfOpenCircuitBreakerTest(op.Span);
                }

                return ResponseStatus.CircuitBreakerOpen;
            }
        }

        public Task<ResponseStatus> ExecuteOp(IConnection connection, IOperation op, CancellationTokenPair tokenPair = default)
        {
            // op and connection come back via lambda parameters to prevent an extra closure heap allocation
            return ExecuteOp(static (op2, state, effectiveToken) => op2.SendAsync((IConnection)state, effectiveToken),
                op, connection, tokenPair);
        }

        public Task<ResponseStatus> SendAsync(IOperation op, CancellationTokenPair tokenPair = default)
        {
            LogCircuitBreakerState(_circuitBreaker.State);

            // This avoids an extra async/await method if circuit breakers are disabled.
            return _circuitBreaker.Enabled
                ? SendAsyncWithCircuitBreaker(op, tokenPair)
                : ExecuteOp(ConnectionPool, op, tokenPair);
        }

        private Task<ResponseStatus> ExecuteOp(IConnectionPool connectionPool, IOperation op, CancellationTokenPair tokenPair = default)
        {
            // op and connectionPool come back via lambda parameters to prevent an extra closure heap allocation
            return ExecuteOp(static (op2, state, effectiveToken) => ((IConnectionPool)state).SendAsync(op2, effectiveToken),
                op, connectionPool, tokenPair);
        }

        private Task<ResponseStatus> ExecuteOpImmediatelyAsync(IConnectionPool connectionPool, IOperation op, CancellationTokenPair tokenPair = default)
        {
            // op and connectionPool come back via lambda parameters to prevent an extra closure heap allocation
            return ExecuteOp(static (op2, state, effectiveToken) => ((IConnectionPool)state).TrySendImmediatelyAsync(op2, effectiveToken),
                op, connectionPool, tokenPair);
        }

        private async Task<ResponseStatus> ExecuteOp(Func<IOperation, object, CancellationToken, Task> sender, IOperation op, object state, CancellationTokenPair tokenPair = default)
        {
            LogKvExecutingOperation(op.OpCode, _redactor.SystemData(EndPoint), _redactor.OperationKey(op), op.Opaque, EffectiveConfigVersion(op));
            TimeSpan? operationLatency;
            var appTelemetryRequestType = AppTelemetryUtils.GetAppTelemetryKvRequestType(op);

            // RFC 0087 periodic stats count every attempt except connection and config housekeeping, and time the
            // sampled ones. Ops that neither App Telemetry nor the stats time read no clock.
            var stats = _periodicStats;
            var counted = stats is not null && !PeriodicStatsCollector.IsHousekeeping(op.OpCode);
            // A request the retry orchestrator sampled is timed on every attempt; any other op is sampled here.
            var timed = counted && op.PhaseTiming switch
            {
                PhaseTiming.Timed => true,
                PhaseTiming.NotTimed => false,
                _ => stats!.ShouldTime(),
            };
            op.BeginAttempt(appTelemetryRequestType is null && !timed ? null : _timeProvider);
            op.OrphanLatencyRecorder = this;
            try
            {
                op.MarkQueued();
                // Await the send in case the send throws an exception (i.e. SendQueueFullException)
                await sender(op, state, tokenPair).ConfigureAwait(false);

                ResponseStatus status;
                using (new OperationCancellationRegistration(op, tokenPair))
                {
                    status = await op.Completed.ConfigureAwait(false);
                }

                // RFC 0084: the latency of the attempt, from the write to the response, as in the Java SDK. It is null
                // when no response came, for example on a transport failure.
                operationLatency = op.DispatchLatency;

                MetricTracker.KeyValue.TrackResponseStatus(op.OpCode, status);

                if (!status.Failure(op.OpCode))
                {
                    LogKvOperationCompleted(op.OpCode, _redactor.SystemData(EndPoint), _redactor.OperationKey(op), op.Opaque, EffectiveConfigVersion(op));

                    if (appTelemetryRequestType.HasValue)
                    {
                        MetricTracker.AppTelemetry.TrackOperation(
                            operationLatency,
                            _nodesAdapter?.CanonicalHostname ?? EndPoint.Host,
                            _nodesAdapter?.AlternateHostname,
                            NodeUuid,
                            AppTelemetryServiceType.KeyValue,
                            AppTelemetryCounterType.Total,
                            appTelemetryRequestType.Value,
                            op.BucketName);
                    }

                    return status;
                }

                LogKvStatusReturned(status, op.OpCode, _redactor.SystemData(EndPoint), _redactor.OperationKey(op), op.Opaque, EffectiveConfigVersion(op));

                if (status == ResponseStatus.TransportFailure && op is Hello && ErrorMap == null)
                {
                    throw new ConnectException(
                        "General network failure - Check server ports and cluster encryption setting.");
                }

                if (status == ResponseStatus.VBucketBelongsToAnotherServer)
                {
                    PublishNotMyVBucketConfig(op);
                }

                var code = (short)status;

                //The error map is fetched immediately after HELO, so it is still null for anything
                //that fails during connection initialization - HELO itself above all. Dereferencing
                //it turned every such failure into a NullReferenceException here, before the caller
                //could act on the status, which is why a rejected HELO could never be handled.
                ErrorCode errorCode = null;
                if (ErrorMap is null || !ErrorMap.TryGetGetErrorCode(code, out errorCode))
                {
                    //We can ignore transport exceptions here as they are generated internally in cases a KV cannot be completed.
                    //Only report a code as missing from the error map when there was a map to look
                    //in: before HELO completes there is none, so the code was never looked up and
                    //saying it was "not found in Error Map" points at the wrong thing entirely.
                    if (code != 0x0500 && ErrorMap is not null)
                    {
                        LogKvStatusNotFound(code);
                    }
                    op.LastErrorCode = errorCode;
                }

                //Likely an "orphaned operation"
                if (status == ResponseStatus.TransportFailure || status == ResponseStatus.OperationTimeout)
                {
                    //log as orphan if internal criteria met
                    op.LogOrphaned();
                }

                if (appTelemetryRequestType.HasValue)
                {
                    MetricTracker.AppTelemetry.TrackOperation(
                        operationLatency,
                        _nodesAdapter?.CanonicalHostname ?? EndPoint.Host,
                        _nodesAdapter?.AlternateHostname,
                        NodeUuid,
                        AppTelemetryServiceType.KeyValue,
                        AppTelemetryCounterType.Total,
                        appTelemetryRequestType.Value,
                        op.BucketName);
                }

                return status;
            }
            catch (OperationCanceledException ex)
            {
                operationLatency = op.DispatchLatency;

                // Timeout handling logic is also in RetryOrchestrator, however this method can also be reached without
                // passing through RetryOrchestrator for cases like diagnostics or bootstrapping. Therefore, we need the logic
                // in both places.

                //log as orphan if internal criteria met
                op.LogOrphaned();

                // The cause the cancel recorded, so the counter agrees with the late response's latency. An attempt
                // canceled before it was registered has none, and the token pair decides.
                var timedOut = op.CancelCause switch
                {
                    OperationCancelCause.Timeout => true,
                    OperationCancelCause.Caller => false,
                    _ => !tokenPair.IsExternalCancellation
                };

                if (timedOut)
                {
                    if (op.Elapsed < op.Timeout)
                    {
                        _logger.LogWarning("KV Operation timed out in ({elapsed}) less than timeout target ({timeout}) for {opaque}", op.Elapsed, op.Timeout, op.Opaque);
                    }

                    LogKvOperationTimeout(_redactor.SystemData(EndPoint), op.OpCode, _redactor.OperationKey(op), op.Opaque, EffectiveConfigVersion(op), op.IsSent);
                    MetricTracker.KeyValue.TrackTimeout(op.OpCode);

                    if (appTelemetryRequestType.HasValue)
                    {
                        MetricTracker.AppTelemetry.TrackOperation(
                            operationLatency,
                            _nodesAdapter?.CanonicalHostname ?? EndPoint.Host,
                            _nodesAdapter?.AlternateHostname,
                            NodeUuid,
                            AppTelemetryServiceType.KeyValue,
                            AppTelemetryCounterType.TimedOut,
                            appTelemetryRequestType.Value,
                            op.BucketName);
                    }

                    // If this wasn't an externally requested cancellation, it's a timeout, so convert to a TimeoutException
                    ThrowHelper.ThrowTimeoutException(op, ex, _redactor, new KeyValueErrorContext
                    {
                        BucketName = _redactor.MetaDataString(Owner?.Name),
                        ClientContextId = op.Opaque.ToStringInvariant(),
                        DocumentKey = _redactor.OperationKeyString(op),
                        Cas = op.Cas,
                        Status = ResponseStatus.OperationTimeout,
                        CollectionName = _redactor.MetaDataString(op.CName),
                        ScopeName = _redactor.MetaDataString(op.SName),
                        OpCode = op.OpCode,
                        DispatchedFrom = _redactor.SystemDataString(op.LastDispatchedFrom),
                        DispatchedTo = _redactor.SystemDataString(op.LastDispatchedTo),
                        RetryReasons = op.RetryReasons
                    });
                }

                if (appTelemetryRequestType.HasValue)
                {
                    MetricTracker.AppTelemetry.TrackOperation(
                        operationLatency,
                        _nodesAdapter?.CanonicalHostname ?? EndPoint.Host,
                        _nodesAdapter?.AlternateHostname,
                        NodeUuid,
                        AppTelemetryServiceType.KeyValue,
                        AppTelemetryCounterType.Canceled,
                        appTelemetryRequestType.Value,
                        op.BucketName);
                }

                throw;
            }
            catch (Exception e)
            {
                LogKvOperationFailed(e, op.OpCode,_redactor.SystemData(EndPoint),_redactor.OperationKey(op), op.Opaque, op.Header.Status, EffectiveConfigVersion(op));

                throw;
            }
            finally
            {
                op.EndAttemptPhases();
                if (counted)
                {
                    stats!.Kv.RecordAttempt(timed ? op.DispatchLatency : null, timed ? op.LastServerDuration : null,
                        stats);
                }
            }
        }

        #endregion

        /// <inheritdoc />
        void IOrphanLatencyRecorder.RecordOrphanLatency(IOperation operation, TimeSpan latency)
        {
            try
            {
                var requestType = AppTelemetryUtils.GetAppTelemetryKvRequestType(operation);
                if (requestType.HasValue)
                {
                    MetricTracker.AppTelemetry.TrackLatency(
                        latency,
                        _nodesAdapter?.CanonicalHostname ?? EndPoint.Host,
                        _nodesAdapter?.AlternateHostname,
                        NodeUuid,
                        requestType.Value,
                        operation.BucketName);
                }
            }
            catch (Exception ex)
            {
                // Runs on the connection's read loop. A telemetry fault must not close the connection.
                _logger.LogDebug(ex, "Failed to record the latency of a response after a timeout.");
            }
        }

        private static TimeProvider TimeProviderOf(ClusterContext context) =>
            context?.ServiceProvider?.GetService<TimeProvider>() ?? TimeProvider.System;

        #region IKvHandshakeNode

        /// <summary>
        /// Handles a request the server sent on a connection of this node. A bucket push reaches the refresher of
        /// the bucket that owns this node. The seed of a bucket open has no owner yet, so it drops a bucket push.
        /// </summary>
        public void HandleServerRequest(ReadOnlyMemory<byte> frame) =>
            _context.ConfigPushHandler.Handle(frame.Span, (Owner as BucketBase)?.Refresher);

        void IKvHandshakeNode.SetServerFeatures(ServerFeatureSet features)
        {
            ServerFeatures = features;

            //Cluster-wide feature support is the conjunction over every node, so it has to
            //be recomputed when a node finishes negotiating - a node may well have been
            //added before its features were known.
            _context.RecomputeClusterFeatureSupport();
        }

        #endregion

        #region Re-authentication

        /// <inheritdoc />
        public async Task ReauthenticateKvConnectionsAsync(CancellationToken cancellationToken = default)
        {
            if (_disposed)
            {
                return;
            }

            var authenticator = _context.ClusterOptions.GetEffectiveAuthenticator();

            // If the authenticator does not support re-authenticating existing KV connections, skip
            if (!authenticator.CanReauthenticateKv)
            {
                return;
            }

            // Re-auth existing connections (best-effort). The initializer closes a connection that fails,
            // which marks it dead (via _closing) and causes the pool to evict it on the next removal pass.
            var existing = ConnectionPool.GetConnections().ToList();
            if (existing.Count > 0)
            {
                LogReauthenticationStarting(_redactor.SystemData(EndPoint), existing.Count);

                var tasks = existing.Select(connection => _connectionInitializer.ReauthenticateConnectionAsync(connection, authenticator, cancellationToken));
                await Task.WhenAll(tasks).ConfigureAwait(false);

                LogReauthenticationCompleted(_redactor.SystemData(EndPoint));
            }

            // Ensure the pool is back at MinimumSize. Required when the pool has already
            // drained to zero (new bootstraps were failing with the old credentials) or
            // when every existing connection just failed re-auth. Without this, recovery
            // would wait on the 30s scale-controller tick and KV ops would time out.
            // New connections pick up the authenticator from ClusterOptions, which the
            // caller updated atomically before invoking this method.
            await using (await ConnectionPool.FreezePoolAsync(cancellationToken).ConfigureAwait(false))
            {
                var deficit = ConnectionPool.MinimumSize - ConnectionPool.Size;
                if (deficit > 0)
                {
                    try
                    {
                        await ConnectionPool.ScaleAsync(deficit).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // Leave recovery to the scale controller.
                        LogPoolRefillAfterReauthFailed(ex, _redactor.SystemData(EndPoint));
                    }
                }
            }
        }

        #endregion

        #region Circuit Breaker

        #nullable enable

        /// <summary>
        /// Updates the circuit breaker status. Null exception indicates success.
        /// </summary>
        private void UpdateCircuitBreaker(IOperation op, Exception? exception)
        {
            if (exception is null)
            {
                _circuitBreaker.MarkSuccess();
            }
            else
            {
                if (_circuitBreaker.CompletionCallback(exception))
                {
                    LogCircuitBreakerMarkFailure(op.OpCode,_redactor.SystemData(ConnectionPool.EndPoint), _redactor.OperationKey(op), op.Opaque, EffectiveConfigVersion(op));

                    _circuitBreaker.MarkFailure();
                }
            }
        }

        #nullable restore

        private void QueueHalfOpenCircuitBreakerTest(IRequestSpan parentSpan)
        {
            // Run half-open test in a separate thread so that the test doesn't delay
            // the circuit open exception from reaching the caller. UnsafeQueueUserWorkItem is
            // used to avoid capturing the ExecutionContext, which could cause side effects.
            // It also ensures that the initial work to send the half-open test, such as
            // serialization, etc, is pushed off to a different thread.

#if NETCOREAPP3_1_OR_GREATER
            ThreadPool.UnsafeQueueUserWorkItem(state =>
                {
                    var _ = HalfOpenCircuitBreakerTestAsync((IRequestSpan) state);
                },
                state: parentSpan,
                preferLocal: false);
#else
            ThreadPool.UnsafeQueueUserWorkItem(state =>
                {
                    var _ = HalfOpenCircuitBreakerTestAsync((IRequestSpan) state);
                },
                state: parentSpan);
#endif
        }

        private async Task HalfOpenCircuitBreakerTestAsync(IRequestSpan parentSpan)
        {
            using var op = new Noop
            {
                Transcoder = _context.GlobalTranscoder,
                OperationBuilderPool = _operationBuilderPool,
                Opaque = SequenceGenerator.GetNext(),
                Span = parentSpan
            };

            Type outcomeErrorType = null;
            try
            {
                LogCircuitBreakerSendingCanary(_redactor.SystemData(ConnectionPool.EndPoint));
                using (var ctp = CancellationTokenPairSource.FromTimeout(_circuitBreaker.CanaryTimeout))
                {
                    await ExecuteOp(ConnectionPool, op, ctp.TokenPair).ConfigureAwait(false);
                }

                _circuitBreaker.MarkSuccess();
            }
            catch (Exception e)
            {
                outcomeErrorType = e.GetType();

                if (_circuitBreaker.CompletionCallback(e))
                {
                    LogCircuitBreakerCanaryFailed(e, _redactor.SystemData(ConnectionPool.EndPoint));
                    _circuitBreaker.MarkFailure();
                }
            }
            finally
            {
                op.StopRecording(outcomeErrorType);
            }
        }

        #endregion

        public void Dispose() => Dispose(KvConnectionEnding.ClosedBySdk);

        /// <inheritdoc />
        public void Dispose(KvConnectionEnding ending)
        {
            if (_disposed) return;
            _disposed = true;

            LogDispose(_redactor.SystemData(EndPoint));
            ConnectionPool?.Dispose(ending);
        }

        #region Equality

        public bool Equals(ClusterNode other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Equals(Owner, other.Owner) && EndPoint.Equals(other.EndPoint);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != this.GetType()) return false;
            return Equals((ClusterNode)obj);
        }

        public override int GetHashCode()
        {
#if NETSTANDARD2_0
            // Use ValueTuple to build the hash code from the components
            return (EndPoint, _id).GetHashCode();
#else
            return System.HashCode.Combine(EndPoint, _id);
#endif
        }
        #endregion

        #region ToString

        /// <summary>
        /// Provides the string name of the node.
        /// </summary>
        /// <returns></returns>
        public override string ToString()
        {
            return _cachedToString;
        }

        #endregion

        #region Logging

        [LoggerMessage(2, LogLevel.Debug, "Disposing cluster node for {endpoint}")]
        private partial void LogDispose(Redacted<HostEndpointWithPort> endpoint);

        [LoggerMessage(4, LogLevel.Debug, "Node {endpoint} keeps its view from configVersion {keptVersion} and rejects the view from older configVersion {rejectedVersion}.")]
        private partial void LogNodesAdapterKept(Redacted<HostEndpointWithPort> endpoint, ConfigVersion keptVersion, ConfigVersion rejectedVersion);

        [LoggerMessage(100, LogLevel.Debug, "Executing op {opcode} on {endpoint} with key {key} and opaque {opaque} using configVersion: {configVersion}.")]
        private partial void LogKvExecutingOperation(OpCode opcode, Redacted<HostEndpointWithPort> endpoint, Redacted<string> key, uint opaque, ConfigVersion? configVersion);

        [LoggerMessage(101, LogLevel.Debug, "The KV status {status} for op {opCode} on {endpoint} with {key} and opaque {opaque} using configVersion: {configVersion}.")]
        private partial void LogKvStatusReturned(ResponseStatus status, OpCode opCode, Redacted<HostEndpointWithPort> endpoint, Redacted<string> key, uint opaque, ConfigVersion? configVersion);

        [LoggerMessage(102, LogLevel.Warning, "Unexpected Status for KeyValue operation not found in Error Map: 0x{code:X4}")]
        private partial void LogKvStatusNotFound(short code);

        [LoggerMessage(103, LogLevel.Debug, "Completed executing op {opCode} on {endpoint} with key {key} and opaque {opaque} using configVersion: {configVersion}.")]
        private partial void LogKvOperationCompleted(OpCode opCode, Redacted<HostEndpointWithPort> endpoint, Redacted<string> key, uint opaque, ConfigVersion? configVersion);

        [LoggerMessage(104, LogLevel.Debug, "KV Operation failed for {opCode} on {endpoint} with key {key} and opaque {opaque} with status {status} using configVersion: {configVersion}.")]
        private partial void LogKvOperationFailed(Exception ex, OpCode opCode, Redacted<HostEndpointWithPort> endpoint, Redacted<string> key, uint opaque, ResponseStatus status, ConfigVersion? configVersion);

        [LoggerMessage(105, LogLevel.Debug, "KV Operation timeout for op {opCode} on {endpoint} with key {key} and opaque {opaque} using configVersion: {configVersion}. Is orphaned: {isSent}")]
        private partial void LogKvOperationTimeout(Redacted<HostEndpointWithPort> endpoint, OpCode opCode, Redacted<string> key, uint opaque, ConfigVersion? configVersion, bool isSent);

        [LoggerMessage(200, LogLevel.Debug, "CB: Current state is {state}.")]
        private partial void LogCircuitBreakerState(CircuitBreakerState state);

        [LoggerMessage(201, LogLevel.Debug, "CB: Marking a failure for op {opCode} on {endpoint} with key {key} and opaque {opaque} using configVersion: {configVersion}.")]
        private partial void LogCircuitBreakerMarkFailure(OpCode opCode, Redacted<HostEndpointWithPort> endpoint, Redacted<string> key, uint opaque, ConfigVersion? configVersion);

        [LoggerMessage(202, LogLevel.Debug, "CB: Sending a canary to {endpoint}.")]
        private partial void LogCircuitBreakerSendingCanary(Redacted<HostEndpointWithPort> endpoint);

        [LoggerMessage(203, LogLevel.Debug, "CB: Marking a failure for canary sent to {endpoint}.")]
        private partial void LogCircuitBreakerCanaryFailed(Exception ex, Redacted<HostEndpointWithPort> endpoint);

        [LoggerMessage(300, LogLevel.Debug, "Starting JWT re-authentication for {connectionCount} connection(s) on {endpoint}.")]
        private partial void LogReauthenticationStarting(Redacted<HostEndpointWithPort> endpoint, int connectionCount);

        [LoggerMessage(304, LogLevel.Debug, "JWT re-authentication completed for {endpoint}.")]
        private partial void LogReauthenticationCompleted(Redacted<HostEndpointWithPort> endpoint);

        [LoggerMessage(305, LogLevel.Warning, "Failed to refill connection pool after JWT re-authentication on {endpoint}. The scale controller will retry.")]
        private partial void LogPoolRefillAfterReauthFailed(Exception ex, Redacted<HostEndpointWithPort> endpoint);

        [LoggerMessage(106, LogLevel.Debug, "The SDK cannot read the config in the not-my-vbucket reply to op {opCode} with opaque {opaque} from {endpoint}. The op goes on without it.")]
        private partial void LogNotMyVBucketConfigUnreadable(Exception ex, OpCode opCode, Redacted<HostEndpointWithPort> endpoint, uint opaque);

        [LoggerMessage(107, LogLevel.Trace, "The SDK drops the config {droppedVersion} in a not-my-vbucket reply from {endpoint}, as the bucket has configVersion {appliedVersion}.")]
        private partial void LogNotMyVBucketConfigNotNewer(ConfigVersion droppedVersion, Redacted<HostEndpointWithPort> endpoint, ConfigVersion appliedVersion);

        [LoggerMessage(500, LogLevel.Debug, "The first connect to {endpoint} failed. The node keeps trying in the background.")]
        private partial void LogFirstConnectFailed(Exception ex, Redacted<HostEndpointWithPort> endpoint);

        [LoggerMessage(501, LogLevel.Debug, "The first connect to {endpoint} stopped, as the node or the cluster is disposed.")]
        private partial void LogFirstConnectStopped(Exception ex, Redacted<HostEndpointWithPort> endpoint);

        [LoggerMessage(502, LogLevel.Debug, "The first connect to {endpoint} for bucket {bucketName} failed. The node keeps trying in the background.")]
        private partial void LogFirstBucketConnectFailed(Exception ex, Redacted<HostEndpointWithPort> endpoint, Redacted<string> bucketName);

        #endregion
    }
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2021 Couchbase, Inc.
 *
 *    Licensed under the Apache License, Version 2.0 (the "License");
 *    you may not use this file except in compliance with the License.
 *    You may obtain a copy of the License at
 *
 *        http://www.apache.org/licenses/LICENSE-2.0
 *
 *    Unless required by applicable law or agreed to in writing, software
 *    distributed under the License is distributed on an "AS IS" BASIS,
 *    WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 *    See the License for the specific language governing permissions and
 *    limitations under the License.
 *
 * ************************************************************/
