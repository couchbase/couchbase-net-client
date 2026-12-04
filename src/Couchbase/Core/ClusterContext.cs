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
        private readonly TimeProvider _timeProvider;
        private readonly CancellationTokenSource _tokenSource;
        protected readonly ConcurrentDictionary<string, BucketBase> Buckets = new();
        private int _disposed;
        private readonly object _rebootstrapLock = new();
        private long? _lastRebootstrap;
        private BucketConfig _clusterCapsConfig;
        private BucketConfig _clusterNodesConfig;
        private BucketConfig _reconciledClusterNodesConfig;
        private readonly SemaphoreSlim _semaphore = new(1);
        private readonly HttpClusterMapBase _httpClusterMap;
        private readonly IHttpClusterMapFactory _httpClusterMapFactory;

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

            ServiceProvider = options.BuildServiceProvider();

            _logger = ServiceProvider.GetRequiredService<ILogger<ClusterContext>>();
            _redactor = ServiceProvider.GetRequiredService<Redactor>();
            _configHandler = ServiceProvider.GetRequiredService<IConfigHandler>();
            GlobalConfigRefresher = ServiceProvider.GetRequiredService<IConfigRefresherFactory>().CreateGlobalRefresher(this);
            _clusterNodeFactory = ServiceProvider.GetRequiredService<IClusterNodeFactory>();
            _timeProvider = ServiceProvider.GetRequiredService<TimeProvider>();
            _httpClusterMapFactory = ServiceProvider.GetRequiredService<IHttpClusterMapFactory>();
            _httpClusterMap = _httpClusterMapFactory.Create(this);

            // Dispose per-cluster meters (like LoggingMeter) when the cluster is disposed.
            var meter = ServiceProvider.GetRequiredService<IMeter>();
            if (meter is IDisposable disposableMeter && meter is not NoopMeter)
            {
                _ownedObjects.Add(disposableMeter);
            }
        }

        /// <summary>
        /// The cluster nodes. Each has no bucket and follows <see cref="ClusterNodesConfig"/>. The nodes of a bucket
        /// live in <see cref="BucketBase.Nodes"/> only.
        /// </summary>
        public ClusterNodeList Nodes { get; } = new();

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

        public BucketConfig GlobalConfig { get; set; }

        /// <summary>
        /// The newest config from any source that carries cluster capabilities. A bucket config is often newer than
        /// <see cref="GlobalConfig"/>, so it can bring new capabilities first after an upgrade.
        /// </summary>
        internal BucketConfig ClusterCapsConfig => Volatile.Read(ref _clusterCapsConfig);

        /// <summary>
        /// Raised when <see cref="ClusterCapsConfig"/> changes the set of cluster capabilities.
        /// </summary>
        internal event Action ClusterCapsChanged;

        /// <summary>
        /// Keeps <see cref="GlobalConfig"/> up to date over KV.
        /// </summary>
        internal GlobalConfigRefresher GlobalConfigRefresher { get; }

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

        /// <summary>
        /// Whether the cluster has the capability, or null while no capabilities are known.
        /// </summary>
        internal bool? HasClusterCap(string clusterCap) => ClusterCapsConfig?.HasClusterCap(clusterCap);

        /// <summary>
        /// Throws if the cluster does not have the capability. Does nothing while no capabilities are known.
        /// </summary>
        internal void AssertClusterCap(string clusterCap, string message = null) =>
            ClusterCapsConfig?.AssertClusterCap(clusterCap, message);

        /// <summary>
        /// Stores the config as <see cref="ClusterCapsConfig"/> if it carries cluster capabilities and is newer,
        /// or always when <paramref name="replace"/> is set.
        /// </summary>
        internal void UpdateClusterCapsConfig(BucketConfig config, bool replace = false)
        {
            // A config with no capabilities must not erase the known ones.
            if (config.ClusterCapabilities is not { Count: > 0 }) return;

            BucketConfig current;
            do
            {
                current = Volatile.Read(ref _clusterCapsConfig);

                // Bucket and cluster configs share one revision space, and lagging nodes send older configs late.
                if (!replace && current is not null && config.ConfigVersion <= current.ConfigVersion) return;
            }
            while (!ReferenceEquals(Interlocked.CompareExchange(ref _clusterCapsConfig, config, current), current));

            if (current is null || !config.HasSameClusterCaps(current))
            {
                ClusterCapsChanged?.Invoke();
            }
        }

        /// <summary>
        /// The newest config of any kind. The cluster nodes follow its node list, because a bucket config is often
        /// newer than the cluster config.
        /// </summary>
        internal BucketConfig ClusterNodesConfig => Volatile.Read(ref _clusterNodesConfig);

        /// <summary>
        /// Stores the config as <see cref="ClusterNodesConfig"/> if it is newer or forced, or always when
        /// <paramref name="replace"/> is set.
        /// </summary>
        internal void UpdateClusterNodesConfig(BucketConfig config, bool replace = false)
        {
            BucketConfig current;
            do
            {
                current = Volatile.Read(ref _clusterNodesConfig);
                if (!replace && !config.IgnoreRev && current is not null && config.ConfigVersion <= current.ConfigVersion)
                {
                    return;
                }
            }
            while (!ReferenceEquals(Interlocked.CompareExchange(ref _clusterNodesConfig, config, current), current));
        }

        /// <summary>
        /// Whether a config is older than <see cref="ClusterNodesConfig"/>. A forced config is never older.
        /// </summary>
        private bool IsOlderThanClusterNodesConfig(BucketConfig config) =>
            !config.IgnoreRev && ClusterNodesConfig is { } view && config.ConfigVersion < view.ConfigVersion;

        /// <summary>
        /// Whether the cluster nodes already follow this config, so a config at its revision needs no node work.
        /// </summary>
        private bool IsReconciled(BucketConfig view) =>
            ReferenceEquals(Volatile.Read(ref _reconciledClusterNodesConfig), view);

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

        public IClusterNode GetRandomNode()
        {
            var node = Nodes.RandomOrDefault();
            if(node == null)
            {
                ThrowHelper.ThrowServiceNotAvailableException(ServiceType.Management);
            }
            return node;
        }

        public void AddNode(IClusterNode node)
        {
            _logger.LogDebug("Adding node {endPoint} to {nodes}.", _redactor.SystemData(node.EndPoint), Nodes.Count);

            if (Nodes.Add(node))
            {
                _logger.LogDebug("Added node {endPoint} to {nodes}", _redactor.SystemData(node.EndPoint), Nodes.Count);

                RecomputeClusterFeatureSupport();
            }
        }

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

        /// <summary>
        /// Adds a node unless the context is disposed. Returns false when it is, and the node is then disposed.
        /// </summary>
        /// <remarks>
        /// Dispose does not take the config lock, so it can clear the list between the check and the add. Dispose sets
        /// the flag before it clears, so the second check finds a node that the clear missed.
        /// </remarks>
        private bool TryAddNodeUnlessDisposed(IClusterNode node)
        {
            if (IsDisposed)
            {
                node.Dispose();
                return false;
            }

            AddNode(node);
            if (!IsDisposed)
            {
                return true;
            }

            // RemoveAllNodes disposes the node when it got there first.
            RemoveNode(node);
            return false;
        }

        public bool RemoveNode(IClusterNode removedNode)
        {
            _logger.LogDebug(
                "Removing node {endPoint} from {nodes}.", _redactor.SystemData(removedNode.EndPoint), Nodes);
            if (Nodes.Remove(removedNode))
            {
                _logger.LogDebug(
                    "Removed node {endPoint} from {nodes}", _redactor.SystemData(removedNode.EndPoint), Nodes);
                removedNode.Dispose();

                //A node leaving can restore a feature the whole cluster now offers.
                RecomputeClusterFeatureSupport();
                return true;
            }
            return false;
        }

        /// <summary>
        /// Removes and disposes every node of the client, the cluster nodes and the nodes of each open bucket.
        /// </summary>
        public void RemoveAllNodes()
        {
            foreach (var removedNode in Nodes.Clear())
            {
                removedNode.Dispose();
            }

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
            BootstrapGlobalAsync(rebootstrap: false, cancellationToken);

        /// <summary>
        /// Bootstraps the cluster from the hosts of the connection string, or from the DNS SRV records.
        /// </summary>
        /// <param name="rebootstrap">True when a bootstrap ran before. The network that the first bootstrap picked
        /// then applies to the fetched config.</param>
        /// <param name="cancellationToken">Cancels the bootstrap.</param>
        /// <returns>The cluster config that the bootstrap stored and the host that returned it, or null when it stored
        /// none, as with a server before 6.5.</returns>
        private async Task<(BucketConfig Config, HostEndpointWithPort Host)?> BootstrapGlobalAsync(bool rebootstrap,
            CancellationToken cancellationToken)
        {
            if (ClusterOptions.ConnectionStringValue == null)
            {
                ThrowHelper.ThrowInvalidOperationException("ConnectionString has not been set.");
            }

            // Read once, because the property throws after Dispose and a seed would then miss its cleanup.
            var contextToken = CancellationToken;

            // Combine the input CancellationToken with the Dispose token, we'll cancel if either is triggered
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(contextToken, cancellationToken);

            try
            {
                bool bootstrappedFromDnsSrv = false;
                if (ClusterOptions.ConnectionStringValue.IsValidDnsSrv())
                {
                    try
                    {
                        // Always try to use DNS SRV to bootstrap if connection string is valid
                        // It can be disabled by returning an empty URI list from IDnsResolver
                        var dnsResolver = ServiceProvider.GetRequiredService<IDnsResolver>();

                        //if we have a cached original DNS SRV uri we can use that to bootstrap
                        var bootstrapUri = ClusterOptions.ConnectionStringValue.IsDnsSrv
                            ? ClusterOptions.ConnectionStringValue.DnsSrvUri
                            : ClusterOptions.ConnectionStringValue.GetDnsBootStrapUri();

                        var servers = (await dnsResolver.GetDnsSrvEntriesAsync(bootstrapUri, cts.Token)
                            .ConfigureAwait(false)).ToList();
                        if (servers.Any())
                        {
                            _logger.LogInformation(
                                $"Successfully retrieved DNS SRV entries: [{_redactor.SystemData(string.Join(",", servers))}]");
                            ClusterOptions.ConnectionStringValue =
                                new ConnectionString(ClusterOptions.ConnectionStringValue, servers, true, bootstrapUri);
                            bootstrappedFromDnsSrv = true;
                        }
                        else
                        {
                            _logger.LogInformation(
                                $"Bootstrapping: the DNS SRV succeeded, but no records were returned for {bootstrapUri}.");
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // Don't trap OperationCanceledException if the caller requested cancellation
                        throw;
                    }
                    catch (DnsResponseException) when (cancellationToken.IsCancellationRequested)
                    {
                        // DnsClient wraps OperationCanceledException in a DnsResponseException
                        throw new OperationCanceledException(cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogInformation(exception, "Error trying to retrieve DNS SRV entries.");
                    }
                }

                //defer throwing exceptions until all nodes have been tried.
                //if this is non null that means and we haven't bootstrapped
                //then bootstrapping has failed and we can throw the agg exception
                List<ExceptionDispatchInfo> exceptions = null;
                BucketConfig config = null;

                //Try to bootstrap each node in the servers list - either from DNS-SRV lookup or from client configuration
                foreach (var server in ClusterOptions.ConnectionStringValue.GetBootstrapEndpoints(ClusterOptions
                             .EnableTls))
                {
                    IClusterNode node = null;
                    try
                    {
                        cts.Token.ThrowIfCancellationRequested();

                        _logger.LogDebug("Bootstrapping: global bootstrapping with node {server}", server);
                        node = await _clusterNodeFactory
                            .CreateAndConnectAsync(server, cts.Token)
                            .ConfigureAwait(false);

                        config = await node.GetClusterMap(cancellationToken: cts.Token).ConfigureAwait(false);
                        // Pushes and node views seen before can come from an older cluster behind the same DNS name.
                        GlobalConfigRefresher.ForgetPushedVersions();
                        foreach (var existingNode in GetAllNodes())
                        {
                            existingNode.ForgetNodesAdapterVersion();
                        }
                        config.Name = BucketConfig.GlobalBucketName;
                        if (rebootstrap && ClusterOptions.HasNetworkResolution)
                        {
                            // The first bootstrap picked the network, and every config the SDK applies uses that pick.
                            config.NetworkResolution = ClusterOptions.EffectiveNetworkResolution;
                        }
                        else
                        {
                            config.SetEffectiveNetworkResolution(ClusterOptions);
                        }

                        // Bootstrap replaces both, so a DNS SRV move to a cluster with lower revisions takes effect.
                        // The wait ignores a dispose, as the seed handover below handles one and closes the seed.
                        await _configMutex.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            GlobalConfig = config;
                            UpdateClusterCapsConfig(config, replace: true);
                            UpdateClusterNodesConfig(config, replace: true);
                        }
                        finally
                        {
                            _configMutex.Release();
                        }

                        UpdateAppTelemetryConfig(config);

                        // A server with no cluster config never gets here, so nothing polls for one.
                        GlobalConfigRefresher.Start();

                        //If we are using alt addresses, we likely bootstrapped with a
                        //non-alt port, thus this node cannot be reused. We need to use
                        //the alt-address, so we will recreate this node.
                        if (bootstrappedFromDnsSrv && config.UseAlternateAddresses)
                        {
                            node.Dispose();
                            node = null;
                        }

                        //ignore the exceptions since at least one node bootstrapped
                        exceptions?.Clear();
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // Don't trap OperationCanceledException if the caller requested cancellation
                        node?.Dispose();
                        throw;
                    }
                    catch (Exception e)
                    {
                        if (e is CouchbaseException cbe && cbe.Context is KeyValueErrorContext ctx)
                        {
                            if (ctx.Status == ResponseStatus.BucketNotConnected)
                            {
                                AddNode(node); //GCCCP is not supported - pre-6.5 server fall back to CCCP like SDK 2
                                return null;
                            }
                        }

                        // The pool of a seed keeps reconnecting until it is disposed.
                        node?.Dispose();

                        // something else failed, try the next hostname
                        _logger.LogDebug(e,
                            "Bootstrapping: attempted global bootstrapping on endpoint {endpoint} has failed.",
                            server);

                        //hold on to the exception to create agg exception if none complete.
                        (exceptions ??= []).Add(ExceptionDispatchInfo.Capture(e));

                        //skip to next endpoint and try again
                        continue;
                    }

                    try
                    {
                        //Server is 6.5 and greater and supports GC3P. The other cluster nodes join at once and connect
                        //in the background. The seed is connected, so only a dispose stops this step, not the caller.
                        await AddBootstrapNodesAsync(node, contextToken).ConfigureAwait(false);
                        return (config, server);
                    }
                    catch (Exception e)
                    {
                        _logger.LogDebug(e,
                            "Bootstrapping: attempted global bootstrapping on endpoint {endpoint} has failed.",
                            _redactor.MetaData(server));
                    }
                }

                if (exceptions is { Count: > 0 })
                {
                    //for backwards compatibility return an auth exception if one exists (logs will show others).
                    var authException = exceptions.FirstOrDefault(
                        static e => e.SourceException.GetType() == typeof(AuthenticationFailureException));

                    authException?.Throw();

                    //Not an auth exception but still cannot bootstrap so return all the exceptions
                    throw new AggregateException("Bootstrapping has failed!",
                        exceptions.Select(static p => p.SourceException));
                }

                return null;
            }
            finally
            {
                //subscribe for config updates
                _configHandler.Subscribe(this);
            }
        }

        /// <summary>
        /// Makes the bootstrap seed the cluster node of its entry in <see cref="ClusterNodesConfig"/>, then runs the
        /// cluster reconcile that a config apply runs, under the config lock. The other nodes join at once and connect
        /// in the background.
        /// </summary>
        /// <remarks>
        /// The seed is disposed when no entry has its address, as with a Private Link endpoint or an IP seed. On a
        /// rebootstrap it is also disposed when the context already has a node for its entry that has connected, so that
        /// node keeps its connection. A KV node there that never connected is disposed, and the seed takes its place.
        /// </remarks>
        /// <param name="seed">The connected seed, or null when it was dropped.</param>
        /// <param name="cancellationToken">Cancels the wait for the config lock.</param>
        internal async Task AddBootstrapNodesAsync(IClusterNode seed, CancellationToken cancellationToken)
        {
            var seedTaken = false;
            try
            {
                await _configMutex.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var view = ClusterNodesConfig;
                    var entries = view.GetClusterNodes();
                    foreach (var nodeAdapter in entries)
                    {
                        //log any alternate address mapping
                        _logger.LogInformation(nodeAdapter.ToString());
                    }

                    seedTaken = seed is not null && TryAddSeed(seed, entries, GetEndPoints(entries));
                    ReconcileClusterNodes(view);
                }
                finally
                {
                    _configMutex.Release();
                }
            }
            finally
            {
                if (seed is not null && !seedTaken)
                {
                    seed.Dispose();
                }
            }
        }

        /// <summary>
        /// Gives the seed to the context when an entry has its address. Returns false when the caller keeps the seed and
        /// must dispose it.
        /// </summary>
        private bool TryAddSeed(IClusterNode seed, List<NodeAdapter> entries, List<HostEndpointWithPort> endPoints)
        {
            if (IsDisposed)
            {
                return false;
            }

            for (var i = 0; i < entries.Count; i++)
            {
                if (!ClusterNodeList.IsNodeOf(seed, endPoints[i], entries[i]))
                {
                    continue;
                }

                if (FindNode(new List<IClusterNode>(Nodes), endPoints[i], entries[i]) is { } existing)
                {
                    // A node that never connected has no connection to keep, and the seed has one.
                    if (!existing.HasKv || !existing.IsAwaitingFirstConnection)
                    {
                        _logger.LogDebug("Bootstrapping: keeping cluster node [{node}] and closing the seed.",
                            _redactor.SystemData(endPoints[i]));
                        return false;
                    }

                    _logger.LogDebug("Bootstrapping: replacing cluster node [{node}], which never connected, with the seed.",
                        _redactor.SystemData(endPoints[i]));
                    RemoveNode(existing);
                }

                _logger.LogInformation("Bootstrapping: initializing global bootstrap node [{node}].",
                    _redactor.SystemData(endPoints[i]));
                seed.NodesAdapter = entries[i];

                // On false the context disposed the seed already, so the caller must not dispose it again.
                TryAddNodeUnlessDisposed(seed);
                return true;
            }

            _logger.LogInformation("Bootstrapping: removing seed node [{node}], as no map node has its address.",
                _redactor.SystemData(seed.EndPoint));
            return false;
        }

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
            var token = CancellationToken;
            var started = _timeProvider.GetTimestamp();
            var limit = ClusterOptions.KvConnectTimeout == Timeout.InfiniteTimeSpan
                ? RefusedBucketRetryLimit
                : ClusterOptions.KvConnectTimeout;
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
                if (Buckets.TryGetValue(name, out var bucket))
                {
                    return new SeedWalk(bucket);
                }

                // One map wait for the whole walk, so the open lock is not held once per endpoint.
                var mapWait = new MapWaitBudget(_timeProvider, ClusterOptions.KvTimeout);
                foreach (var server in GetHostEndpointWithPorts(ClusterOptions.EnableTls))
                {
                    try
                    {
                        bucket = await CreateAndBootStrapBucketAsync(name, server, mapWait)
                            .ConfigureAwait(false);

                        if (_disposed != 0)
                        {
                            // Some awaits in CreateAndBootStrapBucketAsync do not observe cancellation, for
                            // example the node connect and BootstrapAsync. So a bucket can bootstrap after
                            // Dispose() emptied Buckets. DisposeAsync() removes it from Buckets and the config
                            // handler. The check also stops the next endpoint from running on a disposed context.
                            await bucket.DisposeAsync().ConfigureAwait(false);
                            throw new ObjectDisposedException(nameof(ClusterContext));
                        }

                        if (bucket is Bootstrapping.IBootstrappable {IsBootstrapped: true})
                        {
                            return new SeedWalk(bucket);
                        }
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
                        if (_disposed != 0)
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
            var config = ClusterNodesConfig ?? GlobalConfig;
            if (config != null)
            {
                return config.GetBootstrapEndpoints(enableTls);
            }
            return ClusterOptions.ConnectionStringValue.GetBootstrapEndpoints(enableTls);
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
            var token = CancellationToken;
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

                var nodeAdapter = config.GetNodes().Find(x=>HostEndpointWithPort.Create(x, ClusterOptions) == endpoint);
                node.NodesAdapter = nodeAdapter ??
                                    throw new NullReferenceException($"Could not find an adapter for {endpoint}.");

                var bucketFactory = ServiceProvider.GetRequiredService<IBucketFactory>();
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
                if (bucket is Bootstrapping.IBootstrappable { IsBootstrapped: true })
                {
                    RegisterBucket(bucket);
                    UpdateAppTelemetryConfig(bucket.CurrentConfig);
                    bootstrapped = true;
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Bootstrapping: could not bootstrap bucket {name}.",
                    _redactor.MetaData(name));
                throw;
            }
            finally
            {
                // Dispose removes the bucket and its nodes, and stops its bootstrapper and config refresher.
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

                var interval = ClusterOptions.ConfigPollFloorInterval > TimeSpan.Zero
                    ? ClusterOptions.ConfigPollFloorInterval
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
                    _redactor.MetaData(name), ClusterOptions.KvTimeout);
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

        /// <summary>
        /// True when the context has a live KV cluster node and none of them ever had a connection.
        /// </summary>
        internal bool IsAwaitingEveryClusterConnection()
        {
            var awaiting = false;
            foreach (var node in Nodes)
            {
                if (!node.HasKv || node.IsDead)
                {
                    continue;
                }

                if (!node.IsAwaitingFirstConnection)
                {
                    return false;
                }

                awaiting = true;
            }

            return awaiting;
        }

        private async Task RebootstrapFromConnectionStringAsync(bool rebuildBuckets)
        {
            try
            {
                _logger.LogInformation("Bootstrapping: no node returned a config, so the SDK bootstraps again from the connection string.");
                var cluster = await BootstrapGlobalAsync(rebootstrap: true, CancellationToken.None).ConfigureAwait(false);
                if (!rebuildBuckets)
                {
                    return;
                }

                if (cluster is not { } fetched)
                {
                    _logger.LogWarning("Bootstrapping: the rebootstrap stored no cluster config, so it reloads no bucket.");
                    return;
                }

                await RebootstrapBucketsAsync(GetRebootstrapHosts(fetched.Config, fetched.Host)).ConfigureAwait(false);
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

        /// <summary>
        /// The KV nodes of the cluster config that the rebootstrap fetched, with the host that returned it first. They
        /// come from the config with its network set, so on the external network they are the alternate addresses.
        /// </summary>
        /// <remarks>
        /// The config is the one that the rebootstrap fetched, not <see cref="GlobalConfig"/> or
        /// <see cref="ClusterNodesConfig"/>, because a late config of the old cluster can replace those meanwhile. A
        /// DNS SRV record that the config does not list is not tried, as it can be a host that left the cluster.
        /// </remarks>
        private List<HostEndpointWithPort> GetRebootstrapHosts(BucketConfig config, HostEndpointWithPort answered)
        {
            var hosts = config.GetBootstrapEndpoints(ClusterOptions.EnableTls).ToList();
            if (hosts.Remove(answered))
            {
                hosts.Insert(0, answered);
            }

            return hosts;
        }

        /// <summary>
        /// Reloads the config of each open Couchbase bucket from the hosts. A bucket that no host serves keeps its
        /// config, and the other buckets are still reloaded.
        /// </summary>
        private async Task RebootstrapBucketsAsync(List<HostEndpointWithPort> hosts)
        {
            foreach (var bucket in Buckets.Values)
            {
                await RebootstrapBucketAsync(bucket, hosts).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Reloads the config of an open bucket from the KV nodes of <see cref="ClusterNodesConfig"/>, or of
        /// <see cref="GlobalConfig"/>, or from the hosts of the connection string. The bootstrapper of a bucket calls
        /// it.
        /// </summary>
        /// <exception cref="BucketNotFoundException">No open bucket has the name.</exception>
        public async Task RebootStrapAsync(string name)
        {
            if (!Buckets.TryGetValue(name, out var bucket))
            {
                throw new BucketNotFoundException(name);
            }

            await RebootstrapBucketAsync(bucket, GetHostEndpointWithPorts(ClusterOptions.EnableTls).ToList())
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Tries the hosts in order until one gives the bucket its config, in one pass with no wait. A bucket that no
        /// host serves keeps its config, and the next failed refresh starts a new rebootstrap. Only a Couchbase bucket
        /// is reloaded, over KV only.
        /// </summary>
        /// <remarks>
        /// The rebootstrap starts because the connections of the bucket returned no config, so the fetch uses a new
        /// node, never a node of the bucket. Such a node opens a full pool, and it is disposed after the fetch. The
        /// rebootstrap never disposes the bucket.
        /// </remarks>
        private async Task RebootstrapBucketAsync(BucketBase bucket, List<HostEndpointWithPort> hosts)
        {
            if (bucket.BucketType != BucketType.Couchbase)
            {
                _logger.LogDebug("Bootstrapping: the rebootstrap does not reload {bucketType} bucket {name}.",
                    bucket.BucketType.GetDescription(), _redactor.MetaData(bucket.Name));
                return;
            }

            // Read once, because the property throws after the context is disposed.
            var token = CancellationToken;
            foreach (var host in hosts)
            {
                if (IsDisposed || bucket.Disposed)
                {
                    return;
                }

                if (await TryReloadBucketAsync(bucket, host, token).ConfigureAwait(false))
                {
                    return;
                }
            }

            if (!IsDisposed && !bucket.Disposed)
            {
                _logger.LogWarning("Bootstrapping: no host returned the config of bucket {name}, so it keeps its config " +
                                   "until the next rebootstrap.", _redactor.MetaData(bucket.Name));
            }
        }

        /// <summary>
        /// Fetches the config of the bucket on a new node at the host and forces it on the bucket. Returns true when the
        /// bucket then holds the fetched config, or already held an equal one.
        /// </summary>
        /// <remarks>
        /// The bucket drops a config equal to its own also when it is forced, which is the common case on a healthy
        /// cluster. It also drops a config with no vBucket map, and keeps its config when the apply fails. In both cases
        /// the next host is tried.
        /// </remarks>
        private async Task<bool> TryReloadBucketAsync(BucketBase bucket, HostEndpointWithPort host,
            CancellationToken token)
        {
            _logger.LogInformation("Bootstrapping: reloading the config of bucket {name} from host {host}.",
                _redactor.MetaData(bucket.Name), _redactor.SystemData(host));
            IClusterNode node = null;
            try
            {
                node = await _clusterNodeFactory.CreateAndConnectAsync(host, null, bucket.Name, token)
                    .ConfigureAwait(false);
                var config = await node.GetClusterMap(cancellationToken: token).ConfigureAwait(false);
                if (config is null)
                {
                    _logger.LogInformation("Bootstrapping: host {host} returned no config of bucket {name}.",
                        _redactor.SystemData(host), _redactor.MetaData(bucket.Name));
                    return false;
                }

                var current = bucket.CurrentConfig;
                config.IgnoreRev = true;

                // The forced config can come from a cluster with lower revisions behind the same DNS name, so a push
                // from that cluster must not be skipped as at or below a version the old cluster pushed.
                (bucket as CouchbaseBucket)?.ConfigRefresher.ForgetPushedVersions();
                await bucket.ConfigUpdatedAsync(config).ConfigureAwait(false);

                if (ReferenceEquals(bucket.CurrentConfig, config))
                {
                    UpdateAppTelemetryConfig(config);
                    return true;
                }

                if (config.Equals(current))
                {
                    return true;
                }

                _logger.LogInformation("Bootstrapping: bucket {name} did not apply config {version} from host {host}.",
                    _redactor.MetaData(bucket.Name), config.ConfigVersion, _redactor.SystemData(host));
                return false;
            }
            catch (Exception e)
            {
                _logger.LogInformation(e, "Bootstrapping: host {host} did not return the config of bucket {name}.",
                    _redactor.SystemData(host), _redactor.MetaData(bucket.Name));
                return false;
            }
            finally
            {
                node?.Dispose();
            }
        }

        private readonly SemaphoreSlim _configMutex = new(1, 1);
        private readonly object _featureSupportLock = new();

        /// <summary>
        /// Gives a bucket one node of its own per KV entry of its config, and removes the bucket nodes that left the
        /// map. A config that is the view also brings the cluster nodes in line with it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// When every KV entry has its bucket node, no bucket node left the map and the cluster nodes need no change,
        /// only the adapters change and the config lock is not taken. Otherwise the nodes change under the config lock.
        /// New nodes join at once and connect in the background, so no apply waits for a connect.
        /// </para>
        /// <para>
        /// The cluster nodes follow <see cref="ClusterNodesConfig"/>, see <see cref="ReconcileClusterNodes"/>. A
        /// config that becomes the view runs that reconcile. A Memcached bucket config neither follows nor sets the view.
        /// </para>
        /// <para>
        /// A newer config becomes <see cref="ClusterNodesConfig"/> before it reads the nodes. A reconcile that adds a
        /// node at the same time then either sees the newer view after its add, or the newer config sees the node.
        /// </para>
        /// </remarks>
        public Task ProcessClusterMapAsync(BucketBase bucket, BucketConfig config)
        {
            _logger.LogDebug("ProcessClusterMap: {0} - {1}", bucket.Name, config.ConfigVersion);
            List<NodeAdapter> mapNodes;
            List<HostEndpointWithPort> endPoints;
            try
            {
                mapNodes = config.GetNodes();
                endPoints = GetEndPoints(mapNodes);

                if (FollowsClusterNodes(bucket, config))
                {
                    UpdateClusterNodesConfig(config);
                    if (ClusterNodesConfig is { } view && ReferenceEquals(view, config) && !TryMatchClusterNodes(view))
                    {
                        return ProcessClusterMapUnderLockAsync(bucket, config, mapNodes, endPoints);
                    }
                }

                if (TryMatchBucketNodes(bucket, mapNodes, endPoints))
                {
                    return Task.CompletedTask;
                }
            }
            catch (Exception e)
            {
                _logger.LogError(LoggingEvents.ConfigEvent, "ERROR:{e}", e);
                return Task.FromException(e);
            }

            return ProcessClusterMapUnderLockAsync(bucket, config, mapNodes, endPoints);
        }

        private async Task ProcessClusterMapUnderLockAsync(BucketBase bucket, BucketConfig config,
            List<NodeAdapter> mapNodes, List<HostEndpointWithPort> endPoints)
        {
            await _configMutex.WaitAsync().ConfigureAwait(false);

            try
            {
                // A cluster config can apply while this call waits for the lock, so read the order again.
                if (FollowsClusterNodes(bucket, config))
                {
                    UpdateClusterNodesConfig(config);
                    if (ClusterNodesConfig is { } view && ReferenceEquals(view, config) && !IsReconciled(view))
                    {
                        ReconcileClusterNodes(view);
                    }
                }

                ReconcileBucketNodes(bucket, config, mapNodes, endPoints);
            }
            catch (Exception e)
            {
                _logger.LogError(LoggingEvents.ConfigEvent, "ERROR:{e}", e);
                throw;
            }
            finally
            {
                _configMutex.Release();
            }
        }

        /// <summary>
        /// Whether a bucket config moves <see cref="ClusterNodesConfig"/>. A Memcached bucket config never does, and an
        /// older config does not.
        /// </summary>
        private bool FollowsClusterNodes(BucketBase bucket, BucketConfig config) =>
            bucket.BucketType != BucketType.Memcached && !IsOlderThanClusterNodesConfig(config);

        /// <summary>
        /// The lock free form of <see cref="ReconcileBucketNodes"/>. When every KV entry has its bucket node and
        /// no bucket node left the map, it gives each node the adapter of its entry and returns true. Otherwise it
        /// changes nothing and returns false.
        /// </summary>
        private static bool TryMatchBucketNodes(BucketBase bucket, List<NodeAdapter> mapNodes,
            List<HostEndpointWithPort> endPoints)
        {
            var nodes = bucket.Nodes.Snapshot();
            foreach (var node in nodes)
            {
                if (FindKvEntry(node, mapNodes, endPoints) < 0)
                {
                    return false;
                }
            }

            for (var i = 0; i < mapNodes.Count; i++)
            {
                if (mapNodes[i].IsKvNode && FindNode(nodes, endPoints[i], mapNodes[i]) is null)
                {
                    return false;
                }
            }

            foreach (var node in nodes)
            {
                node.NodesAdapter = mapNodes[FindKvEntry(node, mapNodes, endPoints)];
            }

            return true;
        }

        /// <summary>
        /// Gives a bucket one node of its own per KV entry of its config, under the config lock.
        /// </summary>
        /// <remarks>
        /// A new node joins at once and connects in the background, so the reconcile waits for no connect. The kept
        /// nodes get their adapters, and the nodes that left the map are removed and disposed. A bucket or a context
        /// that is disposed keeps no node.
        /// </remarks>
        private void ReconcileBucketNodes(BucketBase bucket, BucketConfig config,
            List<NodeAdapter> mapNodes, List<HostEndpointWithPort> endPoints)
        {
            if (bucket.Disposed || IsDisposed)
            {
                return;
            }

            var nodes = bucket.Nodes.Snapshot();
            List<IClusterNode> kept = new(mapNodes.Count);
            List<IClusterNode> left = null;
            foreach (var node in nodes)
            {
                var entry = FindKvEntry(node, mapNodes, endPoints);
                if (entry < 0)
                {
                    (left ??= []).Add(node);
                    continue;
                }

                node.NodesAdapter = mapNodes[entry];
                kept.Add(node);
            }

            var created = CreateBucketNodes(bucket, config, nodes, mapNodes, endPoints);
            if (created is null && left is null)
            {
                return;
            }

            if (created is not null)
            {
                kept.AddRange(created);
            }

            // Adds the new nodes before it removes the others, so an endpoint can move from a node that left.
            bucket.Nodes.ReplaceAll(kept);

            if (left is not null)
            {
                foreach (var node in left)
                {
                    _logger.LogDebug("Removing node {endPoint} from bucket {bucketName}, as rev#{revision} does not list it.",
                        _redactor.SystemData(node.EndPoint), _redactor.MetaData(bucket.Name), config.Rev);
                    node.Dispose();
                }
            }

            // Dispose does not take the config lock. It sets its flag before it clears the nodes, so a clear that ran
            // before the replace is caught here.
            if (bucket.Disposed || IsDisposed)
            {
                foreach (var node in bucket.Nodes.Clear())
                {
                    node.Dispose();
                }
            }

            RecomputeClusterFeatureSupport();
        }

        /// <summary>
        /// Creates a bucket node for each KV entry that has none. Returns null when every entry has one.
        /// </summary>
        private List<IClusterNode> CreateBucketNodes(BucketBase bucket, BucketConfig config, List<IClusterNode> nodes,
            List<NodeAdapter> mapNodes, List<HostEndpointWithPort> endPoints)
        {
            List<IClusterNode> created = null;
            try
            {
                for (var i = 0; i < mapNodes.Count; i++)
                {
                    var nodeAdapter = mapNodes[i];

                    //log any alternate address mapping
                    _logger.LogInformation(nodeAdapter.ToString());

                    if (!nodeAdapter.IsKvNode || FindNode(nodes, endPoints[i], nodeAdapter) is not null)
                    {
                        continue;
                    }

                    _logger.LogDebug("Creating node {endPoint} for bucket {bucketName} using rev#{revision}",
                        _redactor.SystemData(endPoints[i]), _redactor.MetaData(bucket.Name), config.Rev);

                    // We want the BootstrapEndpoint to use the host name, not just the IP
                    (created ??= []).Add(_clusterNodeFactory.CreateBucketNode(
                        new HostEndpointWithPort(nodeAdapter.Hostname, endPoints[i].Port), nodeAdapter, bucket));
                }
            }
            catch
            {
                // The nodes already connect in the background and are in no list.
                if (created is not null)
                {
                    foreach (var node in created)
                    {
                        node.Dispose();
                    }
                }

                throw;
            }

            return created;
        }

        private static IClusterNode FindNode(List<IClusterNode> nodes, HostEndpointWithPort endPoint,
            NodeAdapter nodeAdapter)
        {
            foreach (var node in nodes)
            {
                if (ClusterNodeList.IsNodeOf(node, endPoint, nodeAdapter))
                {
                    return node;
                }
            }

            return null;
        }

        /// <summary>
        /// The index of the KV entry of the node, or -1 when no KV entry lists it.
        /// </summary>
        private static int FindKvEntry(IClusterNode node, List<NodeAdapter> mapNodes,
            List<HostEndpointWithPort> endPoints)
        {
            for (var i = 0; i < mapNodes.Count; i++)
            {
                if (mapNodes[i].IsKvNode && ClusterNodeList.IsNodeOf(node, endPoints[i], mapNodes[i]))
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>
        /// Brings the cluster nodes in line with a config, under the config lock. Each entry of
        /// <see cref="BucketConfigExtensions.GetClusterNodes"/> gets a cluster node, also a host where a bucket has a
        /// node. Each cluster node that the config does not list is removed and disposed.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A new node joins at once and connects in the background, so the reconcile waits for no connect. A call that
        /// waited for the config lock while the context was disposed adds no node.
        /// </para>
        /// <para>
        /// The lock free bucket path can move <see cref="ClusterNodesConfig"/> and mark it reconciled while this runs on
        /// another thread. That path publishes the view before it reads the nodes. So each pass reads the view again
        /// after its last change, and a newer view restarts the reconcile against it. The restart adds back a node that
        /// the newer view lists and the older config removed, and removes a node that the newer view drops. A view
        /// published after that read sees the final nodes.
        /// </para>
        /// <para>
        /// The mark is read before the view and set only if it did not change since, so this never replaces the mark of
        /// a newer view.
        /// </para>
        /// </remarks>
        private void ReconcileClusterNodes(BucketConfig config)
        {
            var changed = false;
            while (true)
            {
                if (IsDisposed)
                {
                    return;
                }

                var entries = config.GetClusterNodes();
                var endPoints = GetEndPoints(entries);

                foreach (var node in Nodes)
                {
                    // A node with no adapter is the seed of a server before 6.5, which has no cluster config.
                    if (node.NodesAdapter != null && !IsInMap(node, entries, endPoints))
                    {
                        _logger.LogDebug("Removing node {endPoint}, as config revision {rev} does not list it.",
                            _redactor.SystemData(node.EndPoint), config.ConfigVersion);
                        RemoveNode(node);
                        changed = true;
                    }
                }

                var nodes = new List<IClusterNode>(Nodes);
                for (var i = 0; i < entries.Count; i++)
                {
                    if (HasNodeAt(nodes, endPoints[i], entries[i]))
                    {
                        SetAdapter(nodes, endPoints[i], entries[i]);
                        continue;
                    }

                    _logger.LogDebug("Creating cluster node {endPoint} for config revision {rev}.",
                        _redactor.SystemData(endPoints[i]), config.ConfigVersion);
                    var newNode = _clusterNodeFactory.CreateClusterNode(endPoints[i], entries[i]);
                    if (!TryAddNodeUnlessDisposed(newNode))
                    {
                        return;
                    }

                    nodes.Add(newNode);
                    changed = true;

                    if (GetNewerClusterNodesConfig(config) is not null)
                    {
                        break;
                    }
                }

                var mark = Volatile.Read(ref _reconciledClusterNodesConfig);
                var newerView = GetNewerClusterNodesConfig(config);
                if (newerView is null)
                {
                    Interlocked.CompareExchange(ref _reconciledClusterNodesConfig, config, mark);

                    if (changed)
                    {
                        GlobalConfigRefresher.NodesChanged();
                    }

                    return;
                }

                _logger.LogDebug("Reconciling the nodes again for revision {rev}, as it replaced revision {old}.",
                    newerView.ConfigVersion, config.ConfigVersion);
                config = newerView;
            }
        }

        private BucketConfig GetNewerClusterNodesConfig(BucketConfig config) =>
            ClusterNodesConfig is { } view && view.ConfigVersion > config.ConfigVersion ? view : null;

        /// <summary>
        /// The lock free form of <see cref="ReconcileClusterNodes"/>. When the view needs no node created or
        /// removed, it gives the nodes their view adapter, marks the view as reconciled and returns true.
        /// Otherwise it changes nothing and returns false.
        /// </summary>
        private bool TryMatchClusterNodes(BucketConfig view)
        {
            if (IsReconciled(view))
            {
                return true;
            }

            var entries = view.GetClusterNodes();
            var endPoints = GetEndPoints(entries);
            // Another thread can change the list during the match, so match against one snapshot.
            var nodes = new List<IClusterNode>(Nodes);

            foreach (var node in nodes)
            {
                if (node.NodesAdapter != null && !IsInMap(node, entries, endPoints))
                {
                    return false;
                }
            }

            for (var i = 0; i < entries.Count; i++)
            {
                if (!HasNodeAt(nodes, endPoints[i], entries[i]))
                {
                    return false;
                }
            }

            for (var i = 0; i < entries.Count; i++)
            {
                SetAdapter(nodes, endPoints[i], entries[i]);
            }

            Volatile.Write(ref _reconciledClusterNodesConfig, view);
            return true;
        }

        private static bool HasNodeAt(List<IClusterNode> nodes, HostEndpointWithPort endPoint, NodeAdapter nodeAdapter) =>
            FindNode(nodes, endPoint, nodeAdapter) is not null;

        private static void SetAdapter(List<IClusterNode> nodes, HostEndpointWithPort endPoint, NodeAdapter nodeAdapter)
        {
            foreach (var node in nodes)
            {
                if (ClusterNodeList.IsNodeOf(node, endPoint, nodeAdapter))
                {
                    node.NodesAdapter = nodeAdapter;
                }
            }
        }

        private List<HostEndpointWithPort> GetEndPoints(List<NodeAdapter> mapNodes)
        {
            var endPoints = new List<HostEndpointWithPort>(mapNodes.Count);
            foreach (var nodeAdapter in mapNodes)
            {
                endPoints.Add(HostEndpointWithPort.Create(nodeAdapter, _clusterOptions));
            }

            return endPoints;
        }

        private static bool IsInMap(IClusterNode node, List<NodeAdapter> mapNodes, List<HostEndpointWithPort> endPoints)
        {
            for (var i = 0; i < mapNodes.Count; i++)
            {
                if (ClusterNodeList.IsNodeOf(node, endPoints[i], mapNodes[i]))
                {
                    return true;
                }
            }

            return false;
        }

        public async Task ConfigUpdatedAsync(BucketConfig globalConfig)
        {
#if DEBUG
            _logger.LogDebug("Global nodes: {nodes}", this.Nodes.Count);
            foreach (var bucket in Buckets)
            {
                _logger.LogDebug("Bucket {name} nodes: {nodes}", bucket.Key, bucket.Value.ClusterNodes.Count());
            }
#endif

            // Every config reaches here, bucket configs included.
            UpdateClusterCapsConfig(globalConfig);

            // Merge ClusterLabels: prefer incoming values (latest from server), carry forward current values as fallback.
            // Both configs are updated so labels survive even if GlobalConfig is replaced.
            if (GlobalConfig is not null)
            {
                globalConfig.MergeClusterLabels(GlobalConfig);
            }

            if (globalConfig.Name == Name)
            {
                using var cts = new CancellationTokenSource();
                await _configMutex.WaitAsync(cts.Token).ConfigureAwait(false);

                try
                {
                    _logger.LogDebug("Got global config revision: {rev}", globalConfig.Rev);

                    if (!globalConfig.HasConfigChanges(GlobalConfig, Name))
                    {
                        return;
                    }

                    // A newer bucket config can have removed nodes that this config still lists. So an older config
                    // changes no node, but it is still the newest cluster config and the poll sends its version.
                    // A config at the revision of a reconciled view has no node work left.
                    var view = ClusterNodesConfig;
                    var target = globalConfig;
                    if (!globalConfig.IgnoreRev && view is not null && globalConfig.ConfigVersion <= view.ConfigVersion)
                    {
                        if (globalConfig.ConfigVersion < view.ConfigVersion || IsReconciled(view))
                        {
                            if (_logger.IsEnabled(LogLevel.Debug))
                            {
                                _logger.LogDebug("Storing global config revision {rev} with no node change, as config revision {view} set the nodes.",
                                    globalConfig.ConfigVersion, view.ConfigVersion);
                            }

                            GlobalConfig = globalConfig;
                            return;
                        }

                        // The view at this revision has not finished a reconcile, as its apply waits for the lock.
                        target = view;
                    }

                    ReconcileClusterNodes(target);

                    GlobalConfig = globalConfig;
                    UpdateClusterNodesConfig(globalConfig);
                }
                finally
                {
                    _configMutex.Release();
                }
            }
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
