#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Couchbase.Management.Analytics;
using Couchbase.Utils;

namespace Couchbase.Core.Configuration.Server
{
    internal static class BucketConfigExtensions
    {
        public static bool HasVBucketMapChanged(this BucketConfig config, BucketConfig? other)
        {
            if (other == null)
            {
                return true;
            }

            return !Equals(config.VBucketServerMap, other.VBucketServerMap);
        }

        /// <summary>
        /// Whether the config has a vBucket map. Before 7.6.2 the server can send the config of a new
        /// Couchbase bucket before it has built the map (MB-60405).
        /// </summary>
        public static bool HasVBucketMap(this BucketConfig config) =>
            config.VBucketServerMap?.VBucketMap is { Length: > 0 };

        public static bool HasClusterNodesChanged(this BucketConfig config, BucketConfig? other)
        {
            if (other == null)
            {
                return true;
            }
            return !(config.NodesExt.AreEqual(other.NodesExt) && config.Nodes.AreEqual(other.Nodes));
        }

        public static void MergeClusterLabels(this BucketConfig incomingConfig, BucketConfig currentConfig)
        {
            if (incomingConfig.ClusterLabels.Equals(currentConfig.ClusterLabels)) return;

            // Prefer incoming values (latest from server), fall back to current values
            var name = incomingConfig.ClusterLabels.ClusterName ?? currentConfig.ClusterLabels.ClusterName;
            var uuid = incomingConfig.ClusterLabels.ClusterUuid ?? currentConfig.ClusterLabels.ClusterUuid;

            // Apply to both so labels are correct regardless of which config is used going forward
            incomingConfig.ClusterLabels.ClusterName = name;
            incomingConfig.ClusterLabels.ClusterUuid = uuid;
            currentConfig.ClusterLabels.ClusterName = name;
            currentConfig.ClusterLabels.ClusterUuid = uuid;
        }
        public static bool HasConfigChanges(this BucketConfig newConfig, BucketConfig? oldConfig, string bucketName)
        {
            //Wrong bucket name - configs are broadcast so keep on going
            if (!string.Equals(newConfig.Name, bucketName))
            {
                return false;
            }

            //first config received matches the bucket name
            if (oldConfig == null)
            {
                return true;
            }

            // Compare versions first, so a duplicate skips the deep compare of the vbucket map.
            return newConfig.IsNewerThan(oldConfig) && !newConfig.Equals(oldConfig);
        }
        public static bool IsNewerThan(this BucketConfig newConfig, BucketConfig? oldConfig)
        {
            if (newConfig.IgnoreRev) return true; //in this case, its a DNS SRV refresh so ignore and just accept the config
            if (oldConfig == null) return true; //true we don't have a config yet so this is the new one
            if (ReferenceEquals(oldConfig, newConfig)) return false; // shouldn't happen

            if (newConfig.RevEpoch > oldConfig.RevEpoch) //new one is older than the current
                return true;
            if(newConfig.RevEpoch < oldConfig.RevEpoch) //new one is newer
            {
                return false;
            }

            return newConfig.Rev > oldConfig.Rev; //fall back for older behavior
        }

        /// <summary>
        /// This method generates a list of <see cref="HostEndpointWithPort"/>'s that can be used
        /// for bootstrapping buckets.
        /// </summary>
        /// <param name="bucketConfig">The <see cref="BucketConfig"/> reference which was returned from the server.</param>
        /// <param name="enableTls">If true, use TLS ports.</param>
        /// <returns>A list of <see cref="HostEndpointWithPort"/> for bootstrapping.</returns>
        public static IEnumerable<HostEndpointWithPort> GetBootstrapEndpoints(this BucketConfig bucketConfig, bool? enableTls)
        {
            var endpoints = new List<HostEndpointWithPort>();
            foreach (var nodeAdapter in bucketConfig.GetNodes())
            {
                if (nodeAdapter.IsKvNode)
                {
                    endpoints.Add(new HostEndpointWithPort(nodeAdapter.Hostname,
                        enableTls.GetValueOrDefault(false) ?
                        nodeAdapter.KeyValueSsl : nodeAdapter.KeyValue));
                }
            }

            return endpoints;
        }

        /// <summary>
        /// The nodes of the bucket, each with its address on the network of the config.
        /// </summary>
        /// <remarks>
        /// A node with no address on that network gets no adapter. The skip comes after nodes and nodesExt are paired
        /// by index, so the other nodes keep their pairs.
        /// </remarks>
        public static List<NodeAdapter> GetNodes(this BucketConfig bucketConfig)
        {
            var nodes = bucketConfig.Nodes;
            var nodesExt = bucketConfig.NodesExt;

            var nodesCount = nodes?.Count;
            var nodesExtCount = nodesExt?.Count;
            var nodeAdapters = new List<NodeAdapter>(Math.Max(nodesCount ?? 0, nodesExtCount ?? 0));

            if (nodesExt == null || nodesExt.Count < nodes?.Count)
            {
                foreach (var node in nodes ?? [])
                {
                    AddIfResolved(nodeAdapters, node, null, bucketConfig, NodeAdapterKv.Default);
                }
            }
            else if (nodes?.Count == nodesExt.Count)
            {
                for (var i = 0; i < nodesExt.Count; i++)
                {
                    AddIfResolved(nodeAdapters, nodes![i], nodesExt[i], bucketConfig, NodeAdapterKv.Default);
                }
            }
            else if (nodesExt.Count > nodes?.Count && nodes?.Count > 0)
            {
                // RFC 48: only the nodesExt entries that pair by index with nodes host the bucket. The server lists
                // the nodes of the bucket first, then the other nodes of the cluster, for example a node that joins
                // or leaves in a rebalance (NCBC-2422). Such an entry keeps its other services but has no KV for the
                // bucket. A host name match is not used: "10.0.0.1" is a substring of "10.0.0.10:8091", and on a
                // shared host every entry matches.
                for (var i = 0; i < nodesExt.Count; i++)
                {
                    if (i < nodes.Count)
                    {
                        AddIfResolved(nodeAdapters, nodes![i], nodesExt[i], bucketConfig, NodeAdapterKv.Default);
                    }
                    else
                    {
                        AddIfResolved(nodeAdapters, null, nodesExt[i], bucketConfig, NodeAdapterKv.Drop);
                    }
                }
            }
            else
            {
                foreach (var nodeExt in nodesExt)
                {
                    AddIfResolved(nodeAdapters, null, nodeExt, bucketConfig, NodeAdapterKv.Default);
                }
            }

            if (nodeAdapters.Count == 0)
            {
                throw new ServiceMissingException(
                    $"No node adapters selected.  nodes = {nodesCount}, nodesExt = {nodesExtCount}");
            }

            return nodeAdapters;
        }

        /// <summary>
        /// The nodes of the cluster in a config of any kind. Each nodesExt entry gives one adapter with the services
        /// of that entry. A bucket config can list a KV host in nodesExt before its nodes list holds it, and that host
        /// is still a KV node of the cluster.
        /// </summary>
        /// <remarks>
        /// <see cref="GetNodes"/> gives the nodes of the bucket. It keeps such an entry for its other services, with no
        /// KV (NCBC-2422).
        /// A config with no nodesExt gives the <see cref="GetNodes"/> list.
        /// A node with no address on the network of the config gets no adapter.
        /// </remarks>
        public static List<NodeAdapter> GetClusterNodes(this BucketConfig bucketConfig)
        {
            var nodes = bucketConfig.Nodes;
            var nodesExt = bucketConfig.NodesExt;
            if (nodesExt is not { Count: > 0 })
            {
                return bucketConfig.GetNodes();
            }

            var nodeAdapters = new List<NodeAdapter>(nodesExt.Count);
            for (var i = 0; i < nodesExt.Count; i++)
            {
                // The same index pairing as GetNodes (RFC 48), as the adapter reads the host of the node when
                // nodesExt has none.
                var node = i < (nodes?.Count ?? 0) ? nodes![i] : null;
                AddIfResolved(nodeAdapters, node, nodesExt[i], bucketConfig, NodeAdapterKv.Keep);
            }

            return nodeAdapters;
        }

        // The network selector logs a node with no address once per config version, so the skip here is silent.
        private static void AddIfResolved(List<NodeAdapter> nodeAdapters, Node? node, NodesExt? nodeExt,
            BucketConfig bucketConfig, NodeAdapterKv kv)
        {
            if (NodeAdapter.TryCreate(node, nodeExt, bucketConfig, kv, out var nodeAdapter))
            {
                nodeAdapters.Add(nodeAdapter);
            }
        }

        public static ClusterCapabilities GetClusterCapabilities(this BucketConfig config)
        {
            return new ClusterCapabilities
            {
                Capabilities = config.ClusterCapabilities,
                Version = config.ClusterCapabilitiesVersion
            };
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
