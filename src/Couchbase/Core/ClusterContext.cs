using Couchbase.Core.Bootstrapping;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Diagnostics.Tracing.OrphanResponseReporting;
using Couchbase.Core.Diagnostics.Tracing.ThresholdTracing;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.Core.RateLimiting;
using Couchbase.Management.Buckets;
using Couchbase.Utils;
using DnsClient;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Couchbase.Core
{
    internal class ClusterContext : IDisposable, IConfigUpdateEventSink
    {
        /// <summary>
        /// Transcoder for use on internal key/value operations.
        /// </summary>
        /// <remarks>
        /// This transcoder will only function for serializing and deserializing types registered on
        /// <see cref="InternalSerializationContext"/>. Trying to use any other type will throw an exception.
        /// </remarks>
        public readonly ITypeTranscoder GlobalTranscoder =
            new JsonTranscoder(SystemTextJsonSerializer.Create(InternalSerializationContext.Default));

        private readonly ClusterOptions _clusterOptions;
        private readonly ILogger<ClusterContext> _logger;
        private readonly Redactor _redactor;
        private readonly IConfigHandler _configHandler;
        private readonly IClusterNodeFactory _clusterNodeFactory;
        private readonly BucketRebootstrapper _bucketRebootstrapper;
        private readonly TimeProvider _timeProvider;
        private readonly CancellationTokenSource _tokenSource;
        protected readonly ConcurrentDictionary<string, BucketBase> Buckets = new();
        private int _disposed;
        private readonly object _rebootstrapLock = new();
        private long? _lastRebootstrap;
        private readonly SemaphoreSlim _semaphore = new(1);
        private readonly HttpClusterMapBase _httpClusterMap;
        private readonly IHttpClusterMapFactory _httpClusterMapFactory;
        private readonly ClusterBootstrap _clusterBootstrap;
        private readonly ClusterTopology _topology;
        private readonly Func<CancellationToken> _getContextToken;
        private readonly Func<bool> _isDisposed;
        private readonly TryGetBucket _tryGetBucket;
        private readonly Action<BucketBase> _registerBucket;
        private readonly Action<BucketConfig> _updateAppTelemetryConfig;
        private readonly Func<IBucketFactory> _getBucketFactory;

        // Maintains a list of objects to be disposed when the context is disposed.
        private readonly List<IDisposable> _ownedObjects = new();

        //For testing
        public ClusterContext() : this(null, new CancellationTokenSource(), new ClusterOptions())
        {
        }

        public ClusterContext(CancellationTokenSource tokenSource, ClusterOptions options)
            : this(null, tokenSource, options)
        {
        }

        public ClusterContext(ICluster cluster, CancellationTokenSource tokenSource, ClusterOptions options)
        {
            Cluster = cluster;
            ClusterOptions = options;
            _tokenSource = tokenSource;
            _clusterOptions = options;

            // Register this instance of ClusterContext
            options.AddClusterService(this);

            ConfigPushHandler = new ConfigPushHandler(GlobalTranscoder, options, PublishConfig);

            ServiceProvider = options.BuildServiceProvider();

            _logger = ServiceProvider.GetRequiredService<ILogger<ClusterContext>>();
            _redactor = ServiceProvider.GetRequiredService<Redactor>();
            _configHandler = ServiceProvider.GetRequiredService<IConfigHandler>();
            _clusterNodeFactory = ServiceProvider.GetRequiredService<IClusterNodeFactory>();

            // The refresher does not exist yet, so the topology reads it when the nodes change.
            Topology = new ClusterTopology(options, _clusterNodeFactory,
                ServiceProvider.GetRequiredService<ILogger<ClusterTopology>>(), _redactor, () => IsDisposed,
                RecomputeClusterFeatureSupport, () => GlobalConfigRefresher.NodesChanged());
            GlobalConfigRefresher = ServiceProvider.GetRequiredService<IConfigRefresherFactory>().CreateGlobalRefresher(this);
            _clusterBootstrap = new ClusterBootstrap(options, () => CancellationToken,
                () => ServiceProvider.GetRequiredService<IDnsResolver>(), _clusterNodeFactory, Topology,
                GlobalConfigRefresher, GetAllNodes, UpdateAppTelemetryConfig, () => _configHandler.Subscribe(this),
                ServiceProvider.GetRequiredService<ILogger<ClusterBootstrap>>(), _redactor);
            _bucketRebootstrapper = new BucketRebootstrapper(this, _clusterNodeFactory, _logger, _redactor);
            _timeProvider = ServiceProvider.GetRequiredService<TimeProvider>();
            _httpClusterMapFactory = ServiceProvider.GetRequiredService<IHttpClusterMapFactory>();
            _httpClusterMap = _httpClusterMapFactory.Create(this);
            _topology = Topology;
            _getContextToken = () => CancellationToken;
            _isDisposed = () => _disposed != 0;
            _tryGetBucket = Buckets.TryGetValue;
            _registerBucket = RegisterBucket;
            _updateAppTelemetryConfig = UpdateAppTelemetryConfig;
            _getBucketFactory = () => ServiceProvider.GetRequiredService<IBucketFactory>();

            // Dispose per-cluster meters (like LoggingMeter) when the cluster is disposed.
            var meter = ServiceProvider.GetRequiredService<IMeter>();
            if (meter is IDisposable disposableMeter && meter is not NoopMeter)
            {
                _ownedObjects.Add(disposableMeter);
            }
        }

        /// <summary>
        /// The cluster config and the cluster nodes.
        /// </summary>
        internal ClusterTopology Topology { get; }

        public ClusterNodeList Nodes => Topology.Nodes;

        /// <summary>
        /// Every node of the client, the cluster nodes in <see cref="Nodes"/> and the nodes of each open bucket.
        /// </summary>
        /// <remarks>
        /// A bucket appears here once it is registered.
        /// </remarks>
        internal List<IClusterNode> GetAllNodes()
        {
            var nodes = new List<IClusterNode>(Nodes);
            foreach (var bucket in Buckets)
            {
                nodes.AddRange(bucket.Value.Nodes);
            }

            return nodes;
        }

        public ClusterOptions ClusterOptions { get; }

        /// <summary>
        /// <seealso cref="ICouchbaseServiceProvider"/> for dependency injection within the context of this cluster.
        /// </summary>
        public ICouchbaseServiceProvider ServiceProvider { get; }

        public BucketConfig GlobalConfig { get => Topology.GlobalConfig; set => Topology.GlobalConfig = value; }

        internal BucketConfig ClusterCapsConfig => Topology.ClusterCapsConfig;

        internal event Action ClusterCapsChanged { add => Topology.ClusterCapsChanged += value; remove => Topology.ClusterCapsChanged -= value; }

        /// <summary>
        /// Keeps <see cref="GlobalConfig"/> up to date over KV.
        /// </summary>
        internal GlobalConfigRefresher GlobalConfigRefresher { get; }

        /// <summary>
        /// Handles the config pushes that the server sends on the KV connections of every node.
        /// </summary>
        internal ConfigPushHandler ConfigPushHandler { get; }

        public bool IsGlobal => GlobalConfig != null && GlobalConfig.IsGlobal;

        internal bool HasOpenBuckets => !Buckets.IsEmpty;

        public ICluster Cluster { get; }

        public bool SupportsGlobalConfig { get; private set; }

        public bool SupportsPreserveTtl { get; internal set; }

        public bool SupportsBinaryXattr { get; internal set; }

        public CancellationToken CancellationToken => _tokenSource.Token;

        /// <summary>
        /// True once <see cref="Dispose"/> started. <see cref="CancellationToken"/> throws from then on.
        /// </summary>
        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        internal bool? HasClusterCap(string clusterCap) => Topology.HasClusterCap(clusterCap);

        internal void AssertClusterCap(string clusterCap, string message = null) => Topology.AssertClusterCap(clusterCap, message);

        internal void UpdateClusterCapsConfig(BucketConfig config, bool replace = false) => Topology.UpdateClusterCapsConfig(config, replace);

        internal BucketConfig ClusterNodesConfig => Topology.ClusterNodesConfig;

        internal void UpdateClusterNodesConfig(BucketConfig config, bool replace = false) => Topology.UpdateClusterNodesConfig(config, replace);

        public void Start()
        {
            var requestTracer = ServiceProvider.GetRequiredService<IRequestTracer>();
            if (requestTracer is not NoopRequestTracer)
            {
                //if tracing is disabled the listener will be ignored
                if (_clusterOptions.ThresholdOptions.Enabled)
                {
                    var listener = _clusterOptions.ThresholdOptions.ThresholdListener;
                    if (listener is null)
                    {
                        listener = new ThresholdTraceListener(
                            ServiceProvider.GetRequiredService<ILoggerFactory>(),
                            _clusterOptions.ThresholdOptions);

                        // Since we own the listener, be sure we dispose it
                        _ownedObjects.Add(listener);
                    }

                    requestTracer.Start(listener);
                }

                //if tracing is disabled the listener will be ignored
                if (_clusterOptions.OrphanTracingOptions.Enabled)
                {
                    var listener = _clusterOptions.OrphanTracingOptions.OrphanListener;
                    if (listener is null)
                    {
                        listener = new OrphanTraceListener(
                            new OrphanReporter(ServiceProvider.GetRequiredService<ILogger<OrphanReporter>>(),
                                _clusterOptions.OrphanTracingOptions));

                        // Since we own the listener, be sure we dispose it
                        _ownedObjects.Add(listener);
                    }

                    requestTracer.Start(listener);
                }
            }

            _configHandler.Start();
        }

        public void RegisterBucket(BucketBase bucket)
        {
            if (Buckets.TryAdd(bucket.Name, bucket))
            {
                _configHandler.Subscribe(bucket);
                RecomputeClusterFeatureSupport();
            }
        }

        public void UnRegisterBucket(BucketBase bucket)
        {
            if (Buckets.TryRemove(bucket.Name, out var removedBucket))
            {
                _configHandler.Unsubscribe(bucket);
                ServiceProvider.GetService<IAppTelemetryCollector>()?.OnConfigRemoved(bucket.Name);
                removedBucket.Dispose();
                RecomputeClusterFeatureSupport();
            }
        }

        public void RemoveBucket(BucketBase bucket)
        {
            if (Buckets.TryRemove(bucket.Name, out _))
            {
                _configHandler.Unsubscribe(bucket);
                ServiceProvider.GetService<IAppTelemetryCollector>()?.OnConfigRemoved(bucket.Name);
                RecomputeClusterFeatureSupport();
            }
        }

        /// <summary>
        /// Feeds a config to App Telemetry. Skips configs of closed buckets, because they can still be queued.
        /// </summary>
        internal void UpdateAppTelemetryConfig(BucketConfig config)
        {
            var collector = ServiceProvider.GetService<IAppTelemetryCollector>();

            // A config with no name comes from a connection with no bucket, so it is the cluster config.
            if (config.Name is null || config.IsGlobal)
            {
                collector?.OnConfigUpdated(config);
                return;
            }

            if (!Buckets.ContainsKey(config.Name)) return;
            collector?.OnConfigUpdated(config);

            // The bucket can close during the update, after RemoveBucket dropped its endpoints. Drop them again.
            if (!Buckets.ContainsKey(config.Name))
            {
                collector?.OnConfigRemoved(config.Name);
            }
        }

        public void PublishConfig(BucketConfig bucketConfig)
        {
            //Ignore any null configs if config deduping is enabled
            if (bucketConfig == null) return;
            _configHandler.Publish(bucketConfig);
        }

        public IClusterNode GetRandomNodeForService(ServiceType service, string bucketName = null)
            => GetRandomNodeForService(service, bucketName, excludedNodes: null);

        public IClusterNode GetRandomNodeForService(ServiceType service, string bucketName, IList<Uri> excludedNodes)
        {
            IClusterNode node;
            switch (service)
            {
                case ServiceType.Views:
                    node = bucketName is not null && Buckets.TryGetValue(bucketName, out var bucket)
                        ? bucket.Nodes.RandomOrDefault(static x => x.HasViews)
                        : null;
                    break;
                case ServiceType.Query:
                    node = GetNodeWithExclusion(static x => x.HasQuery, static x => x.QueryUri, excludedNodes);
                    break;
                case ServiceType.Search:
                    node = GetNodeWithExclusion(static x => x.HasSearch, static x => x.SearchUri, excludedNodes);
                    break;
                case ServiceType.Analytics:
                    node = GetNodeWithExclusion(static x => x.HasAnalytics, static x => x.AnalyticsUri, excludedNodes);
                    break;
                case ServiceType.Eventing:
                    node = Nodes.RandomOrDefault(static x => x.HasEventing);
                    break;
                case ServiceType.Management:
                    node = Nodes.RandomOrDefault(static x => x.ManagementUri != null);
                    break;
                default:
                    _logger.LogDebug("No nodes available for service {service}", service);
                    throw new ServiceNotAvailableException(service);
            }

            if (node == null)
            {
                _logger.LogDebug("Could not lookup node for service {service}.", service);

                foreach (var node1 in Nodes)
                {
                    _logger.LogDebug("Cluster node {endpoint}", _redactor.SystemData(node1.EndPoint));
                }

                throw new ServiceNotAvailableException(service);
            }

            // If a node was found but the server is an Enterprise Analytics cluster, throw
            if (!_clusterOptions.Experiments.EnableEnterpriseAnalytics && service is ServiceType.Analytics)
            {
                ThrowHelper.ThrowIfIsEnterpriseAnalytics(GlobalConfig.Product);
            }

            return node;
        }

        /// <summary>
        /// Selects a random node for the given service, excluding any nodes whose service URI
        /// is in the exclusion list. Falls back to any matching node if all are excluded.
        /// </summary>
        private IClusterNode GetNodeWithExclusion(
            Func<IClusterNode, bool> hasService,
            Func<IClusterNode, Uri> getUri,
            IList<Uri> excludedNodes)
        {
            if (excludedNodes is not { Count: > 0 })
            {
                return Nodes.RandomOrDefault(hasService);
            }

            // Try to find a node that is not excluded
            var node = Nodes.RandomOrDefault(x => hasService(x) && !excludedNodes.Contains(getUri(x)));

            // If all nodes with this service are excluded, fall back to any node with the service.
            // Better to try a previously-failed node than to throw ServiceNotAvailableException.
            return node ?? Nodes.RandomOrDefault(hasService);
        }

        /// <summary>
        /// The nodes of an open bucket, or every node of the client for the cluster.
        /// </summary>
        public IEnumerable<IClusterNode> GetNodes(string bucketName)
        {
            if (bucketName is null or BucketConfig.GlobalBucketName)
            {
                return GetAllNodes();
            }

            return Buckets.TryGetValue(bucketName, out var bucket) ? bucket.Nodes : [];
        }

        public void AddNode(IClusterNode node) => Topology.AddNode(node);

        /// <summary>
        /// Recomputes the cluster-wide feature flags from every node of the client, see <see cref="GetAllNodes"/>.
        /// </summary>
        /// <remarks>
        /// SupportsPreserveTtl and SupportsBinaryXattr describe the cluster, but they used to be
        /// assigned from whichever single node was initialized last - eight separate sites, each
        /// overwriting the one before, so the answer depended on ordering. A feature is only safe to
        /// use if every node offers it, so this takes the conjunction. Nodes that have not negotiated
        /// yet are skipped rather than counted as unsupporting, so the flags do not flap to false
        /// while a node is still coming up.
        ///
        /// This stays a field rather than a computed property because it is read on every mutation.
        /// </remarks>
        internal void RecomputeClusterFeatureSupport()
        {
            // Cluster nodes finish HELLO in parallel. Without the lock, an older result can be written last.
            lock (_featureSupportLock)
            {
                RecomputeClusterFeatureSupportLocked();
            }
        }

        private void RecomputeClusterFeatureSupportLocked()
        {
            var seenAnyNode = false;
            var preserveTtl = true;
            var binaryXattr = true;

            foreach (var node in GetAllNodes())
            {
                var features = node.ServerFeatures;
                if (features is null)
                {
                    continue;
                }

                seenAnyNode = true;
                preserveTtl &= features.PreserveTtl;
                binaryXattr &= features.SubdocBinaryXattr;
            }

            SupportsPreserveTtl = seenAnyNode && preserveTtl;
            SupportsBinaryXattr = seenAnyNode && binaryXattr;
        }

        public bool RemoveNode(IClusterNode removedNode) => Topology.RemoveNode(removedNode);

        /// <summary>
        /// Removes and disposes every node of the client, the cluster nodes and the nodes of each open bucket.
        /// </summary>
        public void RemoveAllNodes()
        {
            Topology.ClearNodes();

            foreach (var bucket in Buckets)
            {
                foreach (var removedNode in bucket.Value.Nodes.Clear())
                {
                    removedNode.Dispose();
                }
            }

            //The bulk paths clear the list directly, so they must recompute too.
            RecomputeClusterFeatureSupport();
        }

        public Task BootstrapGlobalAsync(CancellationToken cancellationToken = default) =>
            _clusterBootstrap.RunAsync(rebootstrap: false, cancellationToken);

        internal Task AddBootstrapNodesAsync(IClusterNode seed, CancellationToken cancellationToken) => Topology.AddBootstrapNodesAsync(seed, cancellationToken);

        /// <summary>
        /// Looks up an open bucket by name.
        /// </summary>
        internal delegate bool TryGetBucket(string name, out BucketBase bucket);

        // When KV refuses the bucket, the open walks the seeds again after a wait that doubles from the first wait up
        // to the max wait, until KvConnectTimeout.
        private const int RefusedBucketFirstWaitMilliseconds = 32;
        private const int RefusedBucketMaxWaitMilliseconds = 4096;

        // The retry limit when KvConnectTimeout is infinite, which means a wrong bucket name does not wait forever.
        private static readonly TimeSpan RefusedBucketRetryLimit = TimeSpan.FromSeconds(10);

        public ValueTask<IBucket> GetOrCreateBucketAsync(string name)
        {
            if (Buckets.TryGetValue(name, out var bucket))
            {
                return new ValueTask<IBucket>(bucket);
            }

            // Splitting this method into two parts avoids the expense of building an async state machine
            // when the bucket is already created, which is the most common scenario.
            return new ValueTask<IBucket>(GetOrCreateBucketLockedAsync(name));
        }

        public async Task<IBucket> GetOrCreateBucketLockedAsync(string name)
        {
            // Read once, because the property throws after the context is disposed.
            var token = _getContextToken();
            var started = _timeProvider.GetTimestamp();
            var limit = _clusterOptions.KvConnectTimeout == Timeout.InfiniteTimeSpan
                ? RefusedBucketRetryLimit
                : _clusterOptions.KvConnectTimeout;
            var waitMilliseconds = RefusedBucketFirstWaitMilliseconds;

            while (true)
            {
                var walk = await OpenBucketOnSeedsAsync(name, token).ConfigureAwait(false);
                if (walk.Bucket != null)
                {
                    return walk.Bucket;
                }

                var left = limit - _timeProvider.GetElapsedTime(started);
                if (!walk.CanRetry || left <= TimeSpan.Zero)
                {
                    if (walk.Error != null)
                    {
                        throw walk.Error;
                    }
                    throw new BucketNotFoundException(name);
                }

                // The wait runs outside the open lock, so the opens of other buckets go on meanwhile.
                var wait = TimeSpan.FromMilliseconds(waitMilliseconds);
                if (wait > left)
                {
                    wait = left;
                }

                _logger.LogInformation(LoggingEvents.BootstrapEvent,
                    "Bootstrapping: KV refused bucket {name} and no seed opened it. Trying again in {wait}.",
                    _redactor.MetaData(name), wait);
                await _timeProvider.Delay(wait, token).ConfigureAwait(false);
                waitMilliseconds = Math.Min(waitMilliseconds * 2, RefusedBucketMaxWaitMilliseconds);
            }
        }

        /// <summary>
        /// Walks the seeds once under the open lock and tries to open the bucket on each of them.
        /// </summary>
        private async Task<SeedWalk> OpenBucketOnSeedsAsync(string name, CancellationToken token)
        {
            Exception lastException = null;
            var refused = false;
            var denied = false;

            await _semaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                //Bucket was already created by the previously waiting thread
                if (_tryGetBucket(name, out var bucket))
                {
                    return new SeedWalk(bucket);
                }

                // One map wait for the whole walk, so the open lock is not held once per endpoint.
                var mapWait = new MapWaitBudget(_timeProvider, _clusterOptions.KvTimeout);
                foreach (var server in GetHostEndpointWithPorts(_clusterOptions.EnableTls))
                {
                    try
                    {
                        bucket = await CreateAndBootStrapBucketAsync(name, server, mapWait)
                            .ConfigureAwait(false);

                        if (_isDisposed())
                        {
                            // Some awaits in CreateAndBootStrapBucketAsync do not observe cancellation, for
                            // example the node connect and BootstrapAsync. So a bucket can bootstrap after
                            // Dispose() emptied Buckets. DisposeAsync() removes it from Buckets and the config
                            // handler. The check also stops the next endpoint from running on a disposed context.
                            await bucket.DisposeAsync().ConfigureAwait(false);
                            throw new ObjectDisposedException(nameof(ClusterContext));
                        }

                        return new SeedWalk(bucket);
                    }
                    catch (RateLimitedException)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        _logger.LogInformation(LoggingEvents.BootstrapEvent, e,
                            "Bootstrapping: cannot bootstrap bucket {name}.", name);
                        lastException = e;
                        // KV answers the bucket select with KeyNotFound when it has no ready bucket of that name,
                        // as for a bucket that was just created.
                        refused |= e is BucketNotFoundException { InnerException: DocumentNotFoundException };
                        denied |= e is AuthenticationFailureException;
                        if (_isDisposed())
                        {
                            // The context is disposed - whatever just failed, retrying another
                            // endpoint against a disposed context wastes work and risks surfacing an
                            // unrelated ObjectDisposedException (e.g. from touching the already-disposed
                            // _tokenSource) in place of this exception, which is the meaningful one.
                            throw;
                        }
                        if (e is System.Security.Authentication.AuthenticationException authException
                            && authException.Message.Contains("certificate"))
                        {
                            if (_clusterOptions.EffectiveEnableTls
                                && !_clusterOptions.TlsSettings.KvIgnoreRemoteCertificateNameMismatch
                                && _clusterOptions.TlsSettings.KvCertificateValidationCallback == null
                                && !_clusterOptions.IsCapella)
                            {
                                throw new Exceptions.InvalidArgumentException("When TLS is enabled, the cluster environment's security config must specify" +
                                          $" the {nameof(ClusterOptions.TlsSettings.KvCertificateValidationCallback)}" +
                                          $" or use {nameof(ClusterOptions.TlsSettings.KvIgnoreRemoteCertificateNameMismatch)}" +
                                          " (Unless connecting to cloud.couchbase.com.)", authException);
                            }
                        }
                    }
                }
            }
            finally
            {
                try
                {
                    _semaphore.Release();
                }
                catch (ObjectDisposedException)
                {
                    // The context was disposed while this call was in flight. There's no one left
                    // to release the semaphore for, and rethrowing here would mask the bucket or
                    // exception the try block above already produced.
                }
            }

            return new SeedWalk(lastException, canRetry: refused && !denied);
        }

        /// <summary>
        /// The outcome of one walk over the seeds. It holds the opened bucket, or the last error and whether the open
        /// may walk the seeds again.
        /// </summary>
        private sealed class SeedWalk
        {
            public SeedWalk(IBucket bucket)
            {
                Bucket = bucket;
            }

            public SeedWalk(Exception error, bool canRetry)
            {
                Error = error;
                CanRetry = canRetry;
            }

            public IBucket Bucket { get; }

            public Exception Error { get; }

            public bool CanRetry { get; }
        }

        /// <summary>
        /// The KV nodes of <see cref="ClusterNodesConfig"/>, the newest config of any kind. Without it, the KV nodes
        /// of <see cref="GlobalConfig"/>, and without that, the hosts of the connection string.
        /// </summary>
        private IEnumerable<HostEndpointWithPort> GetHostEndpointWithPorts(bool? enableTls)
        {
            var config = _topology.ClusterNodesConfig ?? _topology.GlobalConfig;
            if (config != null)
            {
                return config.GetBootstrapEndpoints(enableTls);
            }
            return _clusterOptions.ConnectionStringValue.GetBootstrapEndpoints(enableTls);
        }

        /// <param name="name">The name of the bucket.</param>
        /// <param name="endpoint">The node to bootstrap from.</param>
        /// <param name="mapWait">The time the walk over the seeds may still wait for a vBucket map. All endpoints of
        /// one walk share it.</param>
        /// <remarks>
        /// The open creates a node of its own on the endpoint, which selects the bucket on each connection. A refused
        /// bucket or a failed connect fails this endpoint. The other nodes of the bucket join and connect in the
        /// background, so the open waits only for this one. A failed open disposes only what it created.
        /// </remarks>
        public async Task<BucketBase> CreateAndBootStrapBucketAsync(string name, HostEndpointWithPort endpoint,
            MapWaitBudget mapWait)
        {
            // Read once, because the property throws after the context is disposed.
            var token = _getContextToken();
            var node = await _clusterNodeFactory.CreateAndConnectAsync(endpoint, null, name, token)
                .ConfigureAwait(false);

            BucketConfig config;
            BucketType type;
            BucketBase bucket;
            try
            {
                _logger.LogDebug("Bootstrapping {bucket}", name);
                config = await FetchBucketConfigAsync(node, name, token).ConfigureAwait(false);

                //Determine the bucket type to create based off the bucket capabilities
                type = config.BucketCapabilities.Contains("cccp") ? BucketType.Couchbase : BucketType.Memcached;

                // A Memcached bucket has no vBucket map.
                if (type == BucketType.Couchbase && !config.HasVBucketMap())
                {
                    config = await WaitForVBucketMapAsync(node, name, config, mapWait, token)
                        .ConfigureAwait(false);
                }

                var nodeAdapter = config.GetNodes().Find(x=>HostEndpointWithPort.Create(x, _clusterOptions) == endpoint);
                node.NodesAdapter = nodeAdapter ??
                                    throw new NullReferenceException($"Could not find an adapter for {endpoint}.");

                var bucketFactory = _getBucketFactory();
                bucket = bucketFactory.Create(name, type, config);
            }
            catch
            {
                node.Dispose();
                throw;
            }

            var bootstrapped = false;
            try
            {
                node.Owner = bucket;
                bucket.Nodes.Add(node);

                _logger.LogInformation("Bootstrapping: created a {bucketType} bucket for {name}.",
                    type.GetDescription(), _redactor.MetaData(name));

                await bucket.BootstrapAsync(node).ConfigureAwait(false);
                _registerBucket(bucket);
                _updateAppTelemetryConfig(bucket.CurrentConfig);
                bootstrapped = true;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Bootstrapping: could not bootstrap bucket {name}.",
                    _redactor.MetaData(name));
                throw;
            }
            finally
            {
                // Dispose removes the bucket and its nodes, and stops its config refresher.
                if (!bootstrapped)
                {
                    await bucket.DisposeAsync().ConfigureAwait(false);
                }
            }
            return bucket;
        }

        /// <summary>
        /// Fetches the config of a bucket from a node of the bucket over KV, or over HTTP when KV does not serve it, as
        /// for a Memcached bucket.
        /// </summary>
        private async Task<BucketConfig> FetchBucketConfigAsync(IClusterNode node, string name, CancellationToken token)
        {
            try
            {
                _logger.LogDebug("Bootstrapping: fetching the config using CCCP for bucket {name}.",
                    _redactor.MetaData(name));
                return await node.GetClusterMap(cancellationToken: token).ConfigureAwait(false);
            }
            catch (DocumentNotFoundException)
            {
                // KV does not serve the config, so the fetch goes on over HTTP.
            }

            _logger.LogInformation("Bootstrapping: switching to HTTP Streaming for bucket {name}.",
                _redactor.MetaData(name));
            return await _httpClusterMap.GetClusterMapAsync(name, node.EndPoint, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Fetches the config of a new bucket again until it has a vBucket map, or until <paramref name="mapWait"/>
        /// has no time left. With no map by then it throws <see cref="BucketNotFoundException"/>, so the open creates no
        /// bucket on this node. A failed fetch is retried while time is left.
        /// </summary>
        /// <remarks>
        /// Before 7.6.2 the server can send the config of a new bucket before it has built the map (MB-60405).
        /// The caller holds the open lock, so other bucket opens wait too.
        /// The budget limits the delays between fetches. Each fetch keeps its own timeout, so the last fetch can
        /// end after the budget.
        /// </remarks>
        private async Task<BucketConfig> WaitForVBucketMapAsync(IClusterNode node, string name, BucketConfig config,
            MapWaitBudget mapWait, CancellationToken token)
        {
            var left = mapWait.Start();
            if (left > TimeSpan.Zero)
            {
                _logger.LogInformation(
                    "Bootstrapping: the config of bucket {name} has no vBucket map yet. Waiting for it.",
                    _redactor.MetaData(name));

                var interval = _clusterOptions.ConfigPollFloorInterval > TimeSpan.Zero
                    ? _clusterOptions.ConfigPollFloorInterval
                    : ClusterOptions.DefaultConfigPollFloorInterval;
                do
                {
                    await _timeProvider.Delay(interval < left ? interval : left, token).ConfigureAwait(false);
                    try
                    {
                        config = await FetchBucketConfigAsync(node, name, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested && mapWait.Left > TimeSpan.Zero)
                    {
                        _logger.LogDebug(ex, "Bootstrapping: a config fetch for bucket {name} failed while " +
                            "waiting for a vBucket map. Trying again.", _redactor.MetaData(name));
                    }

                    left = mapWait.Left;
                }
                while (!config.HasVBucketMap() && left > TimeSpan.Zero);
            }

            if (!config.HasVBucketMap())
            {
                _logger.LogWarning("Bootstrapping: the config of bucket {name} has no vBucket map after the " +
                    "KvTimeout of {kvTimeout}. The bootstrap from this node fails.",
                    _redactor.MetaData(name), _clusterOptions.KvTimeout);
                throw new BucketNotFoundException(name);
            }

            return config;
        }

        /// <summary>
        /// The time one walk over the seeds may wait for a vBucket map, shared by every endpoint of the walk. It counts
        /// from the first config of the walk that has no map, so a slow failing endpoint before it does not use it.
        /// </summary>
        internal sealed class MapWaitBudget(TimeProvider timeProvider, TimeSpan budget)
        {
            private long? _started;

            /// <summary>
            /// The time left. It is the full budget until <see cref="Start"/> runs.
            /// </summary>
            public TimeSpan Left
            {
                get
                {
                    if (_started is not { } started)
                    {
                        return budget;
                    }

                    var left = budget - timeProvider.GetElapsedTime(started);
                    return left > TimeSpan.Zero ? left : TimeSpan.Zero;
                }
            }

            /// <summary>
            /// Starts the budget on the first call, then returns the time left.
            /// </summary>
            public TimeSpan Start()
            {
                _started ??= timeProvider.GetTimestamp();
                return Left;
            }
        }

        /// <summary>
        /// The shortest time between the starts of two rebootstraps from the connection string.
        /// </summary>
        internal static readonly TimeSpan MinTimeBetweenRebootstraps = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The last rebootstrap from the connection string. It is complete when none runs.
        /// </summary>
        internal Task LastRebootstrap { get; private set; } = Task.CompletedTask;

        /// <summary>
        /// A config refresher calls this when every node failed to return a config. This then starts a rebootstrap in
        /// the background. It reads the DNS SRV records again when the connection string is a DNS SRV one, then
        /// bootstraps the cluster on the hosts it finds. One rebootstrap runs at a time, at most one starts every
        /// <see cref="MinTimeBetweenRebootstraps"/>, and a call in between does nothing.
        /// </summary>
        /// <remarks>
        /// With a DNS SRV connection string the cluster may have moved, so every signal counts, and the rebootstrap also
        /// rebuilds every open bucket. With any other connection string only a client whose cluster KV nodes never
        /// connected rebootstraps, and only while no bucket is open, because the bootstrap is then the only way to get a
        /// new config. That rebootstrap bootstraps the cluster only, so a bucket that the app opens while it runs is
        /// left as it is.
        /// </remarks>
        internal void SignalConfigRefreshFailed()
        {
            // Read before the bootstrap, which can replace the connection string with a DNS SRV one.
            var dnsSrv = ClusterOptions.ConnectionStringValue is { IsDnsSrv: true };
            if (!dnsSrv && (HasOpenBuckets || !IsAwaitingEveryClusterConnection()))
            {
                return;
            }

            lock (_rebootstrapLock)
            {
                if (!LastRebootstrap.IsCompleted
                    || (_lastRebootstrap is { } last
                        && _timeProvider.GetElapsedTime(last) < MinTimeBetweenRebootstraps))
                {
                    return;
                }

                _lastRebootstrap = _timeProvider.GetTimestamp();
                LastRebootstrap = StartRebootstrap(rebuildBuckets: dnsSrv);
            }
        }

        private Task StartRebootstrap(bool rebuildBuckets) =>
            Task.Run(() => RebootstrapFromConnectionStringAsync(rebuildBuckets));

        internal bool IsAwaitingEveryClusterConnection() => Topology.IsAwaitingEveryClusterConnection();

        private async Task RebootstrapFromConnectionStringAsync(bool rebuildBuckets)
        {
            try
            {
                _logger.LogInformation("Bootstrapping: no node returned a config, so the SDK bootstraps again from the connection string.");
                var cluster = await _clusterBootstrap.RunAsync(rebootstrap: true, CancellationToken.None).ConfigureAwait(false);
                if (!rebuildBuckets)
                {
                    return;
                }

                if (cluster is { } fetched)
                {
                    await _bucketRebootstrapper.ReloadAsync(Buckets.Values, fetched.Config, fetched.Host)
                        .ConfigureAwait(false);
                    return;
                }

                // A server before 6.5 has no cluster config. The hosts are the DNS SRV records of the last lookup that
                // returned records, read once as the list can be shuffled on each read.
                _logger.LogInformation("Bootstrapping: the rebootstrap stored no cluster config. It reloads the buckets " +
                                       "from the hosts of the connection string.");
                var hosts = ClusterOptions.ConnectionStringValue.GetBootstrapEndpoints(ClusterOptions.EnableTls).ToList();
                await _bucketRebootstrapper.ReloadAsync(Buckets.Values, hosts).ConfigureAwait(false);
            }
            catch (Exception) when (_disposed != 0)
            {
                // Dispose cancels the bootstrap, which is not a failure.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Bootstrapping: the rebootstrap from the connection string failed.");
            }
        }

        private readonly object _featureSupportLock = new();

        public Task ProcessClusterMapAsync(BucketBase bucket, BucketConfig config) => Topology.ProcessClusterMapAsync(bucket, config);

        public async Task ConfigUpdatedAsync(BucketConfig globalConfig)
        {
#if DEBUG
            _logger.LogDebug("Global nodes: {nodes}", this.Nodes.Count);
            foreach (var bucket in Buckets)
            {
                _logger.LogDebug("Bucket {name} nodes: {nodes}", bucket.Key, bucket.Value.ClusterNodes.Count());
            }
#endif

            await Topology.ApplyClusterConfigAsync(globalConfig).ConfigureAwait(false);
        }

        public string Name => BucketConfig.GlobalBucketName;
        public IEnumerable<IClusterNode> ClusterNodes => Nodes;

        public void Dispose()
        {
            // Interlocked, not a check-then-set on a bool: concurrent callers could otherwise all
            // observe "not disposed" before any of them records it, and each would run the full body.
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // Cancel first so anything awaiting or holding _semaphore (e.g. an in-flight
            // GetOrCreateBucketLockedAsync call) unwinds promptly instead of racing the
            // semaphore's disposal below.
            try
            {
                _tokenSource?.Cancel();
            }
            catch (Exception ex)
            {
                // A throwing cancellation callback must not abandon the rest of teardown: _disposed
                // is already latched above, so anything skipped here would be skipped for good on a
                // retried Dispose().
                _logger.LogWarning(ex, "Error cancelling the cluster token source during disposal.");
            }

            GlobalConfigRefresher.Dispose();
            _configHandler?.Dispose();
            _semaphore.Dispose();
            _tokenSource?.Dispose();

            foreach (var ownedObject in _ownedObjects)
            {
                ownedObject.Dispose();
            }
            _ownedObjects.Clear();

            foreach (var bucketName in Buckets.Keys)
            {
                if (Buckets.TryRemove(bucketName, out var bucket))
                {
                    bucket.Dispose();
                }
            }

            RemoveAllNodes();
        }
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
