using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.Logging;
using Couchbase.Management.Buckets;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Couchbase.Core
{
    /// <summary>
    /// Holds the cluster nodes and the newest cluster configs. It applies each new config to the cluster nodes and to
    /// the nodes of each bucket. A config that adds or removes a node is applied under the config lock, and a config
    /// that keeps the same nodes takes no lock.
    /// </summary>
    internal sealed class ClusterTopology
    {
        private readonly ClusterOptions _clusterOptions;
        private readonly ILogger<ClusterTopology> _logger;
        private readonly Redactor _redactor;
        private readonly IClusterNodeFactory _clusterNodeFactory;
        private ConfigBase _clusterCapsConfig;
        private ClusterLabelsAtVersion _clusterLabels;
        private ConfigBase _clusterNodesConfig;
        private ConfigBase _reconciledClusterNodesConfig;
        private readonly ClusterLifetime _lifetime;
        private readonly Action _recomputeClusterFeatureSupport;
        private readonly Action _clusterNodesChanged;
        private readonly SemaphoreSlim _configMutex = new(1, 1);

        internal ClusterTopology(ClusterOptions clusterOptions, IClusterNodeFactory clusterNodeFactory,
            ILogger<ClusterTopology> logger, Redactor redactor, ClusterLifetime lifetime,
            Action recomputeClusterFeatureSupport, Action clusterNodesChanged)
        {
            _clusterOptions = clusterOptions;
            _clusterNodeFactory = clusterNodeFactory;
            _logger = logger;
            _redactor = redactor;
            _lifetime = lifetime;
            _recomputeClusterFeatureSupport = recomputeClusterFeatureSupport;
            _clusterNodesChanged = clusterNodesChanged;
        }

        /// <summary>
        /// The cluster nodes. Each has no bucket and follows <see cref="ClusterNodesConfig"/>. The nodes of a bucket
        /// live in <see cref="BucketBase.Nodes"/> only.
        /// </summary>
        internal ClusterNodeList Nodes { get; } = new();

        internal ClusterConfig GlobalConfig { get; set; }

        /// <summary>
        /// The newest config from any source that carries cluster capabilities. A bucket config is often newer than
        /// <see cref="GlobalConfig"/>, so it can bring new capabilities first after an upgrade.
        /// </summary>
        internal ConfigBase ClusterCapsConfig => Volatile.Read(ref _clusterCapsConfig);

        /// <summary>
        /// Raised when <see cref="ClusterCapsConfig"/> changes the set of cluster capabilities.
        /// </summary>
        internal event Action ClusterCapsChanged;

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
        internal void UpdateClusterCapsConfig(ConfigBase config, bool replace = false)
        {
            // A config with no capabilities must not erase the known ones.
            if (config.ClusterCapabilities is not { Count: > 0 }) return;

            ConfigBase current;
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
        /// The cluster labels of the newest config that carries a cluster name or UUID, or null while none is known.
        /// Spans and metrics read them.
        /// </summary>
        internal ClusterLabels ClusterLabels => Volatile.Read(ref _clusterLabels)?.Labels;

        /// <summary>
        /// Takes the cluster labels of the config if it carries any and is newer, or always when
        /// <paramref name="replace"/> is set. A newer config with no name keeps the known name, and the same goes for
        /// the UUID. A replace takes the labels of the config as they are, and forgets the labels when it has none.
        /// </summary>
        internal void UpdateClusterLabels(ConfigBase config, bool replace = false)
        {
            var name = config.ClusterName;
            var uuid = config.ClusterUuid;

            if (name is null && uuid is null)
            {
                // A config with no labels must not erase the known ones, or block a config of the same version that has
                // them. A replace forgets the labels, and the next config that has labels sets them at any version.
                if (replace) Volatile.Write(ref _clusterLabels, null);
                return;
            }

            ClusterLabelsAtVersion current;
            ClusterLabelsAtVersion next;
            do
            {
                current = Volatile.Read(ref _clusterLabels);

                // Bucket and cluster configs share one revision space, and lagging nodes send older configs late.
                if (!replace && current is not null && config.ConfigVersion <= current.Version) return;

                var known = current?.Labels;
                var fallback = replace ? null : known;
                var nextName = name ?? fallback?.ClusterName;
                var nextUuid = uuid ?? fallback?.ClusterUuid;
                var labels = known is not null && known.IsSame(nextName, nextUuid)
                    ? known
                    : new ClusterLabels(nextName, nextUuid);
                next = new ClusterLabelsAtVersion(labels, config.ConfigVersion);
            }
            while (!ReferenceEquals(Interlocked.CompareExchange(ref _clusterLabels, next, current), current));
        }

        /// <summary>
        /// The cluster labels with the version of the config they come from, so one swap moves both.
        /// </summary>
        private sealed class ClusterLabelsAtVersion(ClusterLabels labels, ConfigVersion version)
        {
            public ClusterLabels Labels { get; } = labels;
            public ConfigVersion Version { get; } = version;
        }

        /// <summary>
        /// The newest config of any kind. The cluster nodes follow its node list, because a bucket config is often
        /// newer than the cluster config.
        /// </summary>
        internal ConfigBase ClusterNodesConfig => Volatile.Read(ref _clusterNodesConfig);

        /// <summary>
        /// Stores the config as <see cref="ClusterNodesConfig"/> if it is newer or forced, or always when
        /// <paramref name="replace"/> is set.
        /// </summary>
        internal void UpdateClusterNodesConfig(ConfigBase config, bool replace = false)
        {
            ConfigBase current;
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
        private bool IsOlderThanClusterNodesConfig(ConfigBase config) =>
            !config.IgnoreRev && ClusterNodesConfig is { } view && config.ConfigVersion < view.ConfigVersion;

        /// <summary>
        /// Whether the cluster nodes already follow this config, so a config at its revision needs no node work.
        /// </summary>
        private bool IsReconciled(ConfigBase view) =>
            ReferenceEquals(Volatile.Read(ref _reconciledClusterNodesConfig), view);

        internal void AddNode(IClusterNode node)
        {
            _logger.LogDebug("Adding node {endPoint} to {nodes}.", _redactor.SystemData(node.EndPoint), Nodes.Count);

            if (Nodes.Add(node))
            {
                _logger.LogDebug("Added node {endPoint} to {nodes}", _redactor.SystemData(node.EndPoint), Nodes.Count);

                _recomputeClusterFeatureSupport();
            }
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
            if (_lifetime.IsDisposed)
            {
                node.Dispose(KvConnectionEnding.ClusterDisposed);
                return false;
            }

            AddNode(node);
            if (!_lifetime.IsDisposed)
            {
                return true;
            }

            // ClearNodes disposes the node when it got there first.
            RemoveNode(node, KvConnectionEnding.ClusterDisposed);
            return false;
        }

        internal bool RemoveNode(IClusterNode removedNode, KvConnectionEnding ending = null)
        {
            _logger.LogDebug(
                "Removing node {endPoint} from {nodes}.", _redactor.SystemData(removedNode.EndPoint), Nodes);
            if (Nodes.Remove(removedNode))
            {
                _logger.LogDebug(
                    "Removed node {endPoint} from {nodes}", _redactor.SystemData(removedNode.EndPoint), Nodes);
                removedNode.Dispose(ending ?? KvConnectionEnding.ClosedBySdk);

                //A node leaving can restore a feature the whole cluster now offers.
                _recomputeClusterFeatureSupport();
                return true;
            }
            return false;
        }

        /// <summary>
        /// Removes and disposes every cluster node.
        /// </summary>
        internal void ClearNodes(KvConnectionEnding ending = null)
        {
            ending ??= KvConnectionEnding.ClosedBySdk;
            foreach (var removedNode in Nodes.Clear())
            {
                removedNode.Dispose(ending);
            }
        }

        /// <summary>
        /// True when a live KV cluster node exists and none of them ever had a connection.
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

        /// <summary>
        /// Stores the config of a bootstrap as <see cref="GlobalConfig"/>, <see cref="ClusterCapsConfig"/>,
        /// <see cref="ClusterLabels"/> and <see cref="ClusterNodesConfig"/>, in place of any newer one, under the config
        /// lock.
        /// </summary>
        internal async Task StoreBootstrapConfigAsync(ClusterConfig config)
        {
            // The wait ignores a dispose, as the caller's seed handover handles one and closes the seed.
            await _configMutex.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                GlobalConfig = config;
                UpdateClusterCapsConfig(config, replace: true);
                UpdateClusterLabels(config, replace: true);
                UpdateClusterNodesConfig(config, replace: true);
            }
            finally
            {
                _configMutex.Release();
            }
        }

        /// <summary>
        /// Makes the bootstrap seed the cluster node of its entry in <see cref="ClusterNodesConfig"/>, then runs the
        /// cluster reconcile that a config apply runs, under the config lock. The other nodes join at once and connect
        /// in the background.
        /// </summary>
        /// <remarks>
        /// The seed is disposed when no entry has its address, as with a Private Link endpoint or an IP seed. On a
        /// rebootstrap it is also disposed when a cluster node for its entry exists and has connected, so that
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
                        nodeAdapter.LogNetworkMapping(_logger, _redactor);
                    }

                    seedTaken = seed is not null && TryAddSeed(seed, entries, NodeMatch.GetEndPoints(entries, _clusterOptions));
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
        /// Adds the seed as a cluster node when an entry has its address. Returns false when the caller keeps the seed
        /// and must dispose it.
        /// </summary>
        private bool TryAddSeed(IClusterNode seed, List<NodeAdapter> entries, List<HostEndpointWithPort> endPoints)
        {
            if (_lifetime.IsDisposed)
            {
                return false;
            }

            for (var i = 0; i < entries.Count; i++)
            {
                if (!NodeMatch.IsNodeOf(seed, endPoints[i], entries[i]))
                {
                    continue;
                }

                if (NodeMatch.FindNode(new List<IClusterNode>(Nodes), endPoints[i], entries[i]) is { } existing)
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

                // A false return means the seed is already disposed, and the caller must not dispose it again.
                TryAddNodeUnlessDisposed(seed);
                return true;
            }

            _logger.LogInformation("Bootstrapping: removing seed node [{node}], as no map node has its address.",
                _redactor.SystemData(seed.EndPoint));
            return false;
        }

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
        internal Task ProcessClusterMapAsync(BucketBase bucket, BucketConfig config)
        {
            _logger.LogDebug("ProcessClusterMap: bucket {bucketName}, revision {revision}", _redactor.MetaData(bucket.Name),
                config.ConfigVersion);
            List<NodeAdapter> mapNodes;
            List<HostEndpointWithPort> endPoints;
            try
            {
                mapNodes = config.GetNodes();
                endPoints = NodeMatch.GetEndPoints(mapNodes, _clusterOptions);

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
                if (NodeMatch.FindKvEntry(node, mapNodes, endPoints) < 0)
                {
                    return false;
                }
            }

            for (var i = 0; i < mapNodes.Count; i++)
            {
                if (mapNodes[i].IsKvNode && NodeMatch.FindNode(nodes, endPoints[i], mapNodes[i]) is null)
                {
                    return false;
                }
            }

            foreach (var node in nodes)
            {
                node.NodesAdapter = mapNodes[NodeMatch.FindKvEntry(node, mapNodes, endPoints)];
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
            if (bucket.Disposed || _lifetime.IsDisposed)
            {
                return;
            }

            var nodes = bucket.Nodes.Snapshot();
            List<IClusterNode> kept = new(mapNodes.Count);
            List<IClusterNode> left = null;
            foreach (var node in nodes)
            {
                var entry = NodeMatch.FindKvEntry(node, mapNodes, endPoints);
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
                    node.Dispose(KvConnectionEnding.NodeRemoved(config.ConfigVersion));
                }
            }

            // Dispose does not take the config lock. It sets its flag before it clears the nodes, so a clear that ran
            // before the replace is caught here.
            if (bucket.Disposed || _lifetime.IsDisposed)
            {
                foreach (var node in bucket.Nodes.Clear())
                {
                    node.Dispose();
                }
            }

            _recomputeClusterFeatureSupport();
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
                    nodeAdapter.LogNetworkMapping(_logger, _redactor);

                    if (!nodeAdapter.IsKvNode || NodeMatch.FindNode(nodes, endPoints[i], nodeAdapter) is not null)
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

        /// <summary>
        /// Brings the cluster nodes in line with a config, under the config lock. Each entry of
        /// <see cref="ConfigBase.GetClusterNodes"/> gets a cluster node, also a host where a bucket has a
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
        private void ReconcileClusterNodes(ConfigBase config)
        {
            var changed = false;
            while (true)
            {
                if (_lifetime.IsDisposed)
                {
                    return;
                }

                var entries = config.GetClusterNodes();
                var endPoints = NodeMatch.GetEndPoints(entries, _clusterOptions);

                foreach (var node in Nodes)
                {
                    // A node with no adapter is the seed of a server before 6.5, which has no cluster config.
                    if (node.NodesAdapter != null && !NodeMatch.IsInMap(node, entries, endPoints))
                    {
                        _logger.LogDebug("Removing node {endPoint}, as config revision {rev} does not list it.",
                            _redactor.SystemData(node.EndPoint), config.ConfigVersion);
                        RemoveNode(node, KvConnectionEnding.NodeRemoved(config.ConfigVersion));
                        changed = true;
                    }
                }

                var nodes = new List<IClusterNode>(Nodes);
                for (var i = 0; i < entries.Count; i++)
                {
                    if (NodeMatch.HasNodeAt(nodes, endPoints[i], entries[i]))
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
                        _clusterNodesChanged();
                    }

                    return;
                }

                _logger.LogDebug("Reconciling the nodes again for revision {rev}, as it replaced revision {old}.",
                    newerView.ConfigVersion, config.ConfigVersion);
                config = newerView;
            }
        }

        private ConfigBase GetNewerClusterNodesConfig(ConfigBase config) =>
            ClusterNodesConfig is { } view && view.ConfigVersion > config.ConfigVersion ? view : null;

        /// <summary>
        /// The lock free form of <see cref="ReconcileClusterNodes"/>. When the view needs no node created or
        /// removed, it gives the nodes their view adapter, marks the view as reconciled and returns true.
        /// Otherwise it changes nothing and returns false.
        /// </summary>
        private bool TryMatchClusterNodes(ConfigBase view)
        {
            if (IsReconciled(view))
            {
                return true;
            }

            var entries = view.GetClusterNodes();
            var endPoints = NodeMatch.GetEndPoints(entries, _clusterOptions);
            // Another thread can change the list during the match, so match against one snapshot.
            var nodes = new List<IClusterNode>(Nodes);

            foreach (var node in nodes)
            {
                if (node.NodesAdapter != null && !NodeMatch.IsInMap(node, entries, endPoints))
                {
                    return false;
                }
            }

            for (var i = 0; i < entries.Count; i++)
            {
                if (!NodeMatch.HasNodeAt(nodes, endPoints[i], entries[i]))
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

        private static void SetAdapter(List<IClusterNode> nodes, HostEndpointWithPort endPoint, NodeAdapter nodeAdapter)
        {
            foreach (var node in nodes)
            {
                if (NodeMatch.IsNodeOf(node, endPoint, nodeAdapter))
                {
                    node.NodesAdapter = nodeAdapter;
                }
            }
        }

        /// <summary>
        /// Applies the part of a config that every config carries, the cluster capabilities and the cluster labels.
        /// </summary>
        internal void ApplyClusterPart(ConfigBase config)
        {
            UpdateClusterCapsConfig(config);
            UpdateClusterLabels(config);
        }

        /// <summary>
        /// Applies a cluster config from the config handler. It updates the cluster capabilities, then
        /// <see cref="GlobalConfig"/> and the cluster nodes, under the config lock.
        /// </summary>
        internal async Task ApplyClusterConfigAsync(ClusterConfig globalConfig)
        {
            ApplyClusterPart(globalConfig);

            using var cts = new CancellationTokenSource();
            await _configMutex.WaitAsync(cts.Token).ConfigureAwait(false);

            try
            {
                _logger.LogDebug("Got global config revision: {rev}", globalConfig.Rev);

                // Compare versions first, so a duplicate skips the compare of the nodes.
                var current = GlobalConfig;
                if (current is not null && (!globalConfig.IsNewerThan(current) || globalConfig.Equals(current)))
                {
                    return;
                }

                // A newer bucket config can have removed nodes that this config still lists. So an older config
                // changes no node, but it is still the newest cluster config and the poll sends its version.
                // A config at the revision of a reconciled view has no node work left.
                var view = ClusterNodesConfig;
                ConfigBase target = globalConfig;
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
