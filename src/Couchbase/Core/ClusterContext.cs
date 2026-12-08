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
        private readonly TimeProvider _timeProvider;
        private readonly CancellationTokenSource _tokenSource;
        protected readonly ConcurrentDictionary<string, BucketBase> Buckets = new();
        private int _disposed;
        private readonly object _rebootstrapLock = new();
        private long? _lastRebootstrap;
        private readonly ClusterBootstrap _clusterBootstrap;
        private readonly BucketOpener _bucketOpener;
        private readonly ClusterTopology _topology;
        private readonly Func<bool> _hasOpenBuckets;
        private readonly Func<ICollection<BucketBase>> _getOpenBuckets;
        private readonly Func<bool> _isDisposed;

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
            _timeProvider = ServiceProvider.GetRequiredService<TimeProvider>();
            var httpClusterMap = ServiceProvider.GetRequiredService<IHttpClusterMapFactory>().Create(this);
            _bucketOpener = new BucketOpener(options, () => CancellationToken, () => _disposed != 0, Buckets.TryGetValue,
                RegisterBucket, UpdateAppTelemetryConfig, Topology, _clusterNodeFactory,
                () => ServiceProvider.GetRequiredService<IBucketFactory>(), httpClusterMap, _timeProvider,
                ServiceProvider.GetRequiredService<ILogger<BucketOpener>>(), _redactor);
            Rebootstrapper = new Rebootstrapper(options, () => CancellationToken, () => IsDisposed,
                UpdateAppTelemetryConfig, _clusterNodeFactory, ServiceProvider.GetRequiredService<ILogger<Rebootstrapper>>(),
                _redactor);
            _topology = Topology;
            _hasOpenBuckets = () => !Buckets.IsEmpty;
            _getOpenBuckets = () => Buckets.Values;
            _isDisposed = () => IsDisposed;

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

        /// <summary>
        /// Bootstraps again when no node returns a config, and reloads the open buckets.
        /// </summary>
        internal Rebootstrapper Rebootstrapper { get; }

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

        public Task<IBucket> GetOrCreateBucketLockedAsync(string name) => _bucketOpener.OpenAsync(name);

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
            var dnsSrv = _clusterOptions.ConnectionStringValue is { IsDnsSrv: true };
            if (!dnsSrv && (_hasOpenBuckets() || !_topology.IsAwaitingEveryClusterConnection()))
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
                    await Rebootstrapper.ReloadAsync(_getOpenBuckets(), fetched.Config, fetched.Host)
                        .ConfigureAwait(false);
                    return;
                }

                // A server before 6.5 has no cluster config. The hosts are the DNS SRV records of the last lookup that
                // returned records, read once as the list can be shuffled on each read.
                _logger.LogInformation("Bootstrapping: the rebootstrap stored no cluster config. It reloads the buckets " +
                                       "from the hosts of the connection string.");
                var hosts = _clusterOptions.ConnectionStringValue.GetBootstrapEndpoints(_clusterOptions.EnableTls).ToList();
                await Rebootstrapper.ReloadAsync(_getOpenBuckets(), hosts).ConfigureAwait(false);
            }
            catch (Exception) when (_isDisposed())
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

            // Cancel first so anything awaiting or holding the open lock of _bucketOpener (e.g. an
            // in-flight GetOrCreateBucketLockedAsync call) unwinds promptly instead of racing the
            // lock's disposal below.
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
            _bucketOpener.Dispose();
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
