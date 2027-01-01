using Couchbase.Core.Bootstrapping;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Diagnostics.Tracing.OrphanResponseReporting;
using Couchbase.Core.Diagnostics.Tracing.ThresholdTracing;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Couchbase.Core
{
    internal class ClusterContext : IDisposable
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

        internal Redactor Redactor => _redactor;
        private readonly IConfigHandler _configHandler;
        private readonly CancellationTokenSource _tokenSource;
        protected readonly ConcurrentDictionary<string, BucketBase> Buckets = new();
        private readonly ClusterLifetime _lifetime;
        private readonly ClusterBootstrap _clusterBootstrap;
        private readonly BucketOpener _bucketOpener;
        private readonly object _featureSupportLock = new();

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

        /// <summary>
        /// The identifier of this SDK instance, the first half of each connection ID (RFC 0087).
        /// </summary>
        public SdkInstanceId InstanceId { get; } = new();

        /// <summary>
        /// The periodic stats of this cluster (RFC 0087), or null when they are disabled.
        /// </summary>
        public PeriodicStatsCollector PeriodicStats { get; }

        private readonly PeriodicStatsReporter _periodicStatsReporter;

        // The KV requests queued for a connection or sent and not yet answered, for the in-flight peak of the
        // periodic stats. The reporter reads it once a second, so the KV path keeps no shared count.
        private long KvInFlight()
        {
            long total = 0;
            foreach (var node in GetAllNodes())
            {
                if (node.ConnectionPool is not { } pool)
                {
                    continue;
                }

                total += pool.PendingSends;
                foreach (var connection in pool.GetConnections())
                {
                    if (connection is MultiplexingConnection multiplexing)
                    {
                        total += multiplexing.InFlightCount;
                    }
                }
            }

            return total;
        }

        public ClusterContext(ICluster cluster, CancellationTokenSource tokenSource, ClusterOptions options)
        {
            Cluster = cluster;
            ClusterOptions = options;
            _tokenSource = tokenSource;
            _lifetime = new ClusterLifetime(tokenSource);
            _clusterOptions = options;

            // Register this instance of ClusterContext
            options.AddClusterService(this);
            options.AddClusterService(InstanceId);
            var periodicStats = new PeriodicStatsSource();
            options.AddClusterService(periodicStats);

            ServiceProvider = options.BuildServiceProvider();

            // RFC 0087 periodic stats, made here as the collector reads the provider's clock.
            if (options.PeriodicStats.Mode != PeriodicStatsMode.Disabled)
            {
                var clock = ServiceProvider.GetRequiredService<TimeProvider>();
                periodicStats.Collector = new PeriodicStatsCollector(clock, options.PeriodicStats.SampleEvery)
                {
                    StartedAt = clock.GetUtcNow(),
                };
            }

            PeriodicStats = periodicStats.Collector;

            _logger = ServiceProvider.GetRequiredService<ILogger<ClusterContext>>();
            if (PeriodicStats is not null)
            {
                _periodicStatsReporter = new PeriodicStatsReporter(PeriodicStats, options.PeriodicStats,
                    InstanceId.Text, ServiceProvider.GetRequiredService<TimeProvider>(), new SystemSampler(),
                    KvInFlight, ServiceProvider.GetRequiredService<ILogger<PeriodicStatsReporter>>());
                _periodicStatsReporter.Start();
            }

            _redactor = ServiceProvider.GetRequiredService<Redactor>();
            NetworkSelector = new NetworkSelector(options,
                ServiceProvider.GetRequiredService<ILogger<NetworkSelector>>(), _redactor);
            ConfigReceiptLog = new ConfigReceiptLog(ServiceProvider.GetRequiredService<ILogger<ConfigReceiptLog>>(),
                _redactor);

            _configHandler = ServiceProvider.GetRequiredService<IConfigHandler>();
            var clusterNodeFactory = ServiceProvider.GetRequiredService<IClusterNodeFactory>();

            // The topology reads the refresher at each node change, as the refresher is created after the topology.
            Topology = new ClusterTopology(options, clusterNodeFactory,
                ServiceProvider.GetRequiredService<ILogger<ClusterTopology>>(), _redactor, _lifetime,
                RecomputeClusterFeatureSupport, () => GlobalConfigRefresher.NodesChanged());
            GlobalConfigRefresher = ServiceProvider.GetRequiredService<IConfigRefresherFactory>().CreateGlobalRefresher(this);
            ConfigPushHandler = new ConfigPushHandler(GlobalConfigRefresher,
                ServiceProvider.GetRequiredService<ILogger<ConfigPushHandler>>(), _redactor);
            _clusterBootstrap = new ClusterBootstrap(options, _lifetime,
                () => ServiceProvider.GetRequiredService<IDnsResolver>(), clusterNodeFactory, Topology,
                GlobalConfigRefresher, GetAllNodes, UpdateAppTelemetryClusterConfig, () => _configHandler.SubscribeCluster(),
                NetworkSelector, ServiceProvider.GetRequiredService<ILogger<ClusterBootstrap>>(), _redactor);
            var timeProvider = ServiceProvider.GetRequiredService<TimeProvider>();
            var openBuckets = new OpenBucketsView(Buckets);
            var httpClusterMap = ServiceProvider.GetRequiredService<IHttpClusterMapFactory>().Create(this);
            _bucketOpener = new BucketOpener(options, _lifetime, openBuckets, RegisterBucket,
                UpdateAppTelemetryBucketConfig, Topology, clusterNodeFactory,
                () => ServiceProvider.GetRequiredService<IBucketFactory>(), httpClusterMap, NetworkSelector,
                timeProvider, ServiceProvider.GetRequiredService<ILogger<BucketOpener>>(), _redactor);
            Rebootstrapper = new Rebootstrapper(options, _lifetime, openBuckets, UpdateAppTelemetryBucketConfig, Topology,
                _clusterBootstrap, clusterNodeFactory, timeProvider,
                ServiceProvider.GetRequiredService<ILogger<Rebootstrapper>>(), _redactor);

            // Dispose per-cluster meters (like LoggingMeter) when the cluster is disposed. A meter instance the
            // caller registered is not ours: it is shared with every cluster built from these options, including
            // a retry after a failed connect, so the caller disposes it.
            var meter = ServiceProvider.GetRequiredService<IMeter>();
            if (meter is IDisposable disposableMeter && meter is not NoopMeter
                && !ServiceProvider.IsRegisteredInstance(typeof(IMeter)))
            {
                _ownedObjects.Add(disposableMeter);
            }
        }

        /// <summary>
        /// The cluster config and the cluster nodes.
        /// </summary>
        internal ClusterTopology Topology { get; }

        /// <summary>
        /// Picks the network of the cluster and gives the network that each config is mapped on.
        /// </summary>
        internal NetworkSelector NetworkSelector { get; }

        /// <summary>
        /// Logs each config when the SDK parses it (RFC 0087).
        /// </summary>
        internal ConfigReceiptLog ConfigReceiptLog { get; }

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

        public ClusterConfig GlobalConfig => Topology.GlobalConfig;

        internal ConfigBase ClusterCapsConfig => Topology.ClusterCapsConfig;

        internal ClusterLabels ClusterLabels => Topology.ClusterLabels;

        internal event Action ClusterCapsChanged { add => Topology.ClusterCapsChanged += value; remove => Topology.ClusterCapsChanged -= value; }

        /// <summary>
        /// Keeps <see cref="GlobalConfig"/> up to date over KV.
        /// </summary>
        internal GlobalConfigRefresher GlobalConfigRefresher { get; }

        /// <summary>
        /// Handles the config pushes that the server sends on the KV connections of every node.
        /// </summary>
        internal ConfigPushHandler ConfigPushHandler { get; }

        internal bool HasOpenBuckets => !Buckets.IsEmpty;

        public ICluster Cluster { get; }

        public bool SupportsPreserveTtl { get; internal set; }

        public bool SupportsBinaryXattr { get; internal set; }

        public CancellationToken CancellationToken => _lifetime.CancellationToken;

        /// <summary>
        /// True once <see cref="Dispose"/> started. <see cref="CancellationToken"/> throws from then on.
        /// </summary>
        internal bool IsDisposed => _lifetime.IsDisposed;

        internal bool? HasClusterCap(string clusterCap) => Topology.HasClusterCap(clusterCap);

        internal void AssertClusterCap(string clusterCap, string message = null) => Topology.AssertClusterCap(clusterCap, message);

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
        /// Feeds a cluster config to App Telemetry.
        /// </summary>
        internal void UpdateAppTelemetryClusterConfig(ClusterConfig config) =>
            ServiceProvider.GetService<IAppTelemetryCollector>()?.OnClusterConfigUpdated(config);

        /// <summary>
        /// Feeds a bucket config to App Telemetry. Skips configs of closed buckets, because they can still be queued.
        /// </summary>
        internal void UpdateAppTelemetryBucketConfig(BucketConfig config)
        {
            if (!Buckets.ContainsKey(config.Name)) return;

            var collector = ServiceProvider.GetService<IAppTelemetryCollector>();
            collector?.OnBucketConfigUpdated(config);

            // The bucket can close during the update, after RemoveBucket dropped its endpoints. Drop them again.
            if (!Buckets.ContainsKey(config.Name))
            {
                collector?.OnConfigRemoved(config.Name);
            }
        }

        /// <summary>
        /// The version of the config that the bucket applied, or null when the bucket is not open or has no config.
        /// </summary>
        internal ConfigVersion? GetAppliedConfigVersion(string bucketName) =>
            bucketName is not null && Buckets.TryGetValue(bucketName, out var bucket)
                ? bucket.CurrentConfig?.ConfigVersion
                : null;

        public void PublishConfig(BucketConfig bucketConfig)
        {
            //Ignore any null configs if config deduping is enabled
            if (bucketConfig == null) return;
            _configHandler.PublishBucketConfig(bucketConfig);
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
            if (bucketName is null)
            {
                return GetAllNodes();
            }

            return Buckets.TryGetValue(bucketName, out var bucket) ? bucket.Nodes : [];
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
        /// Removes and disposes every node of the client, the cluster nodes and the nodes of each open bucket.
        /// </summary>
        public void RemoveAllNodes() => RemoveAllNodes(KvConnectionEnding.ClosedBySdk);

        private void RemoveAllNodes(KvConnectionEnding ending)
        {
            Topology.ClearNodes(ending);

            foreach (var bucket in Buckets)
            {
                foreach (var removedNode in bucket.Value.Nodes.Clear())
                {
                    removedNode.Dispose(ending);
                }
            }

            //The bulk paths clear the list directly, so they must recompute too.
            RecomputeClusterFeatureSupport();
        }

        public Task BootstrapGlobalAsync(CancellationToken cancellationToken = default) =>
            _clusterBootstrap.RunAsync(rebootstrap: false, cancellationToken);

        public ValueTask<IBucket> GetOrCreateBucketAsync(string name)
        {
            if (Buckets.TryGetValue(name, out var bucket))
            {
                return new ValueTask<IBucket>(bucket);
            }

            // The method is not async, as that saves an async state machine when the bucket is already open, which
            // is the most common case.
            return new ValueTask<IBucket>(_bucketOpener.OpenAsync(name));
        }

        /// <inheritdoc cref="Couchbase.Core.Bootstrapping.Rebootstrapper.SignalConfigRefreshFailed"/>
        internal void SignalConfigRefreshFailed() => Rebootstrapper.SignalConfigRefreshFailed();

        internal bool IsAwaitingEveryClusterConnection() => Topology.IsAwaitingEveryClusterConnection();

        public Task ProcessClusterMapAsync(BucketBase bucket, BucketConfig config) => Topology.ProcessClusterMapAsync(bucket, config);

        /// <summary>
        /// Applies a cluster config from the config handler.
        /// </summary>
        internal async Task ClusterConfigUpdatedAsync(ClusterConfig globalConfig)
        {
#if DEBUG
            _logger.LogDebug("Global nodes: {nodes}", this.Nodes.Count);
            foreach (var bucket in Buckets)
            {
                _logger.LogDebug("Bucket {name} nodes: {nodes}", _redactor.MetaData(bucket.Key), bucket.Value.ClusterNodes.Count());
            }
#endif

            await Topology.ApplyClusterConfigAsync(globalConfig).ConfigureAwait(false);
        }

        /// <summary>
        /// Applies the cluster capabilities and the cluster labels of a bucket config from the config handler.
        /// </summary>
        internal void BucketConfigUpdated(BucketConfig bucketConfig) => Topology.ApplyClusterPart(bucketConfig);

        public void Dispose()
        {
            if (!_lifetime.TryMarkDisposed())
            {
                return;
            }

            // Cancel first, as this tells a bucket open that waits for or holds the open lock of _bucketOpener to
            // stop before the lock is disposed below.
            try
            {
                _tokenSource?.Cancel();
            }
            catch (Exception ex)
            {
                // A cancel callback that throws must not stop the rest of the dispose, as the disposed flag is
                // already set and a second Dispose() call does nothing.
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
                    bucket.CloseReason = KvConnectionEnding.ClusterDisposed;
                    bucket.Dispose();
                }
            }

            RemoveAllNodes(KvConnectionEnding.ClusterDisposed);

            // Last, so that the final stats include the connections that the dispose closed.
            _periodicStatsReporter?.Dispose();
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
