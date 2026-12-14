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
    internal class BucketConfig : ConfigBase, IEquatable<BucketConfig>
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
