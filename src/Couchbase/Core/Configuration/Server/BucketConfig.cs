using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Sharding;
using Couchbase.Utils;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// The config of one bucket. It adds the bucket name, the nodes list, the vBucket map and the bucket capabilities.
    /// </summary>
    internal sealed class BucketConfig : ConfigBase, IEquatable<BucketConfig>
    {
        internal const string GlobalBucketName = "CLUSTER";
        private List<string> _bucketCaps = new();

        public BucketConfig()
        {
            Nodes = new List<Node>();
            VBucketServerMap = new VBucketServerMapDto();
        }

        /// <summary>
        /// Stores <paramref name="network"/> and maps the vBucket server list on it.
        /// </summary>
        /// <remarks>
        /// ServerList[i] belongs to NodesExt[i] (RFC 48). An entry whose node has no address on the network, or that
        /// has no node, keeps the text that the server sent. No node has that endpoint, which means an operation for
        /// its vBuckets finds no node and is retried. The parser calls this before the config is used, so nothing
        /// built from the server list exists yet.
        /// </remarks>
        internal override void ApplyNetwork(string network)
        {
            base.ApplyNetwork(network);
            if (network == Couchbase.NetworkResolution.Default || NodesExt is null
                || VBucketServerMap?.ServerList is not { } serverList)
            {
                return;
            }

            var count = Math.Min(serverList.Length, NodesExt.Count);
            for (var i = 0; i < count; i++)
            {
                if (NodeNetworkAddress.TryResolve(NodesExt[i], network, out var host, out var ports))
                {
                    var port = ports.Kv > 0 ? ports.Kv : ports.KvSsl;
                    serverList[i] = $"{host}:{port}";
                }
            }
        }

        /// <summary>
        /// Set to true if a GCCCP config
        /// </summary>
        [JsonIgnore]
        public bool IsGlobal => Name == GlobalBucketName;

        [JsonPropertyName("name")] public string Name { get; set; } = GlobalBucketName;
        [JsonPropertyName("uri")] public string Uri { get; set; }
        [JsonPropertyName("streamingUri")] public string StreamingUri { get; set; }
        [JsonPropertyName("nodes")] public List<Node> Nodes { get; set; }
        [JsonPropertyName("nodeLocator")] public string NodeLocator { get; set; }
        [JsonPropertyName("uuid")] public string Uuid { get; set; }
        [JsonPropertyName("ddocs")] public Ddocs Ddocs { get; set; }
        [JsonPropertyName("vBucketServerMap")] public VBucketServerMapDto VBucketServerMap { get; set; }

        [JsonPropertyName("bucketCapabilitiesVer")]
        public string BucketCapabilitiesVer { get; set; }

        [JsonPropertyName("bucketCapabilities")]
        public List<string> BucketCapabilities
        {
            get => _bucketCaps;
            set
            {
                _bucketCaps = value;

                // because checking caps may be on a hot path, we copy them into a set for O(1) lookup
                if (value is not null)
                {
                    _bucketCapsSet = new HashSet<string>(value);
                }
                else
                {
                    _bucketCapsSet = new();
                }
            }
        }

        /// <summary>
        /// Maps each unique ServerGroup to the indexes of the nodes it contains, in <see cref="VBucketServerMap"/>'s ServerList.
        /// Example: { "group_1": [0, 1, 2], "group_2": [3, 4, 5], ... }
        /// </summary>
        /// <remarks>
        /// ServerList[i] is the node at NodesExt[i], so nodes are matched by position, as the Java SDK does.
        /// Host names do not match on the external network, and ports are 0 when the server offers only TLS.
        /// NodesExt entries past the end of ServerList are cluster nodes outside the bucket. RFC 48 bounds NodesExt
        /// by the nodes list, which has the length of ServerList.
        /// The table is built on first read. A published config only gets host name rewrites, which keep positions.
        /// </remarks>
        [JsonIgnore]
        public Dictionary<string, int[]> ServerGroupNodeIndexes => _serverGroupNodeIndexes ??= BuildServerGroupNodeIndexes();

        private Dictionary<string, int[]> BuildServerGroupNodeIndexes()
        {
            var serverList = VBucketServerMap?.ServerList ?? [];
            var nodesExt = NodesExt ?? [];
            var nodeCount = Math.Min(serverList.Length, nodesExt.Count);

            var groups = new Dictionary<string, List<int>>();
            for (var i = 0; i < nodeCount; i++)
            {
                var serverGroup = nodesExt[i].ServerGroup;
                if (string.IsNullOrEmpty(serverGroup)) continue;

                if (!groups.TryGetValue(serverGroup, out var indexes))
                {
                    groups[serverGroup] = indexes = new List<int>();
                }
                indexes.Add(i);
            }

            var result = new Dictionary<string, int[]>(groups.Count);
            foreach (var group in groups)
            {
                result.Add(group.Key, group.Value.ToArray());
            }
            return result;
        }

        public bool HasBucketCap(string capability) => _bucketCapsSet?.Contains(capability) == true;
        internal void AssertBucketCap(string bucketCap, string message = null)
        {
            if (!HasBucketCap(bucketCap))
            {
                var errorMsg = message is null ? bucketCap : $"{bucketCap}: {message}";
                throw new FeatureNotAvailableException(errorMsg);
            }
        }

        /// <summary>
        /// The nodes of the bucket, each with its address on the network of the config.
        /// </summary>
        /// <remarks>
        /// A node with no address on that network gets no adapter. The skip comes after nodes and nodesExt are paired
        /// by index, so the other nodes keep their pairs.
        /// </remarks>
        internal override List<NodeAdapter> GetNodes()
        {
            var nodes = Nodes;
            var nodesExt = NodesExt;

            var nodesCount = nodes?.Count;
            var nodesExtCount = nodesExt?.Count;
            var nodeAdapters = new List<NodeAdapter>(Math.Max(nodesCount ?? 0, nodesExtCount ?? 0));

            if (nodesExt == null || nodesExt.Count < nodes?.Count)
            {
                foreach (var node in nodes ?? [])
                {
                    AddIfResolved(nodeAdapters, node, null, this, NodeAdapterKv.Default);
                }
            }
            else if (nodes?.Count == nodesExt.Count)
            {
                for (var i = 0; i < nodesExt.Count; i++)
                {
                    AddIfResolved(nodeAdapters, nodes[i], nodesExt[i], this, NodeAdapterKv.Default);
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
                        AddIfResolved(nodeAdapters, nodes[i], nodesExt[i], this, NodeAdapterKv.Default);
                    }
                    else
                    {
                        AddIfResolved(nodeAdapters, null, nodesExt[i], this, NodeAdapterKv.Drop);
                    }
                }
            }
            else
            {
                // A cluster config has no nodes list, and each of its nodesExt entries keeps its KV ports.
                var kv = IsGlobal ? NodeAdapterKv.Keep : NodeAdapterKv.Default;
                foreach (var nodeExt in nodesExt)
                {
                    AddIfResolved(nodeAdapters, null, nodeExt, this, kv);
                }
            }

            if (nodeAdapters.Count == 0)
            {
                throw new ServiceMissingException(
                    $"No node adapters selected.  nodes = {nodesCount}, nodesExt = {nodesExtCount}");
            }

            return nodeAdapters;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A bucket config can list a KV host in nodesExt before its nodes list holds it, and that host is still a KV
        /// node of the cluster. <see cref="GetNodes"/> gives the nodes of the bucket. It keeps such an entry for its
        /// other services, with no KV (NCBC-2422).
        /// A config with no nodesExt gives the <see cref="GetNodes"/> list.
        /// A node with no address on the network of the config gets no adapter.
        /// </remarks>
        internal override List<NodeAdapter> GetClusterNodes()
        {
            var nodes = Nodes;
            var nodesExt = NodesExt;
            if (nodesExt is not { Count: > 0 })
            {
                return GetNodes();
            }

            var nodeAdapters = new List<NodeAdapter>(nodesExt.Count);
            for (var i = 0; i < nodesExt.Count; i++)
            {
                // The same index pairing as GetNodes (RFC 48), as the adapter reads the host of the node when
                // nodesExt has none.
                var node = i < (nodes?.Count ?? 0) ? nodes[i] : null;
                AddIfResolved(nodeAdapters, node, nodesExt[i], this, NodeAdapterKv.Keep);
            }

            return nodeAdapters;
        }

        public bool Equals(BucketConfig other)
        {
            if (other == null) return false;

            return HasSameClusterMembers(other) && string.Equals(Name, other.Name) && string.Equals(Uri, other.Uri) &&
                   string.Equals(StreamingUri, other.StreamingUri) && string.Equals(NodeLocator, other.NodeLocator) &&
                   Equals(VBucketServerMap, other.VBucketServerMap) && Nodes.AreEqual(other.Nodes);
        }

        public override bool Equals(object obj)
        {
            if (obj == null) return false;
            if (obj.GetType() != this.GetType()) return false;
            return Equals((BucketConfig)obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                var hashCode = GetClusterMembersHashCode();
                hashCode = (hashCode * 397) ^ (Name != null ? Name.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Uri != null ? Uri.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (StreamingUri != null ? StreamingUri.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Nodes != null ? Nodes.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (NodeLocator != null ? NodeLocator.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Uuid != null ? Uuid.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Ddocs != null ? Ddocs.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (VBucketServerMap != null ? VBucketServerMap.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (BucketCapabilitiesVer != null ? BucketCapabilitiesVer.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (BucketCapabilities != null ? BucketCapabilities.GetHashCode() : 0);
                return hashCode;
            }
        }

        public static bool operator ==(BucketConfig left, BucketConfig right)
        {
            return Equals(left, right);
        }

        public static bool operator !=(BucketConfig left, BucketConfig right)
        {
            return !Equals(left, right);
        }

        private Dictionary<string, int[]> _serverGroupNodeIndexes;
        private HashSet<string> _bucketCapsSet;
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
