using System;
using Couchbase.Core.Sharding;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Couchbase.Core.Diagnostics;
using Couchbase.Core.Exceptions;
using Couchbase.Utils;

namespace Couchbase.Core.Configuration.Server
{
    //Root object
    internal class BucketConfig : IEquatable<BucketConfig>, IJsonOnDeserialized
    {
        internal const string GlobalBucketName = "CLUSTER";
        private string _networkResolution = Couchbase.NetworkResolution.Auto;
        private List<string> _bucketCaps = new();
        private Dictionary<string, IEnumerable<string>> _clusterCaps = new();
        internal ClusterLabels ClusterLabels = new();
        private List<NodesExt> _nodesExt = new();

        /// <summary>
        /// Returns the App Telemetry WebSocket URI of every node that advertises an appTelemetryPath.
        /// Alternate addresses are used only when <paramref name="networkResolution"/> selects them.
        /// </summary>
        internal IReadOnlyList<Uri> GetAppTelemetryUris(bool tlsEnabled, string networkResolution)
        {
            var uris = new List<Uri>();
            foreach (var nodeExt in NodesExt ?? [])
            {
                if (string.IsNullOrEmpty(nodeExt.AppTelemetryPath)) continue;

                var hostname = nodeExt.Hostname;
                var services = nodeExt.Services;
                if (NodeAdapter.UseAlternateNetwork(nodeExt, networkResolution))
                {
                    var alternate = nodeExt.AlternateAddresses[networkResolution == Couchbase.NetworkResolution.Auto
                        ? Couchbase.NetworkResolution.External
                        : networkResolution];
                    hostname = alternate.Hostname;
                    // An alternate address that lists ports offers only those ports.
                    services = alternate.Ports ?? services;
                }

                var port = tlsEnabled ? services?.MgmtSsl : services?.Mgmt;
                if (string.IsNullOrEmpty(hostname) || port is not > 0) continue;

                // UriBuilder adds the brackets around IPv6 hosts.
                uris.Add(new UriBuilder(tlsEnabled ? "wss" : "ws", hostname, port.Value, nodeExt.AppTelemetryPath).Uri);
            }

            return uris;
        }

        public ConfigVersion ConfigVersion { get; private set; }

        public BucketConfig()
        {
            Nodes = new List<Node>();
            VBucketServerMap = new VBucketServerMapDto();
        }

        public string NetworkResolution
        {
            get => _networkResolution;
            set
            {
                _networkResolution = value;

                // UseAlternateAddresses depends on the network resolution, and bootstrap sets it twice: first to the
                // value not yet chosen, then to the chosen one. Clear the cached value so it is computed again.
                _useAlternateAddresses = null;

                //After setting the network resolution we need to update the
                //servers used for VBucketMapping so the correct addresses are used.
                ResolveHostName();
            }
        }

        /// <summary>
        /// Sets the "effective" network resolution to be used for alternate addresses, picked by <see cref="NetworkSelector"/>.
        /// </summary>
        /// <param name="options">THe <see cref="ClusterOptions"/> for configuration.</param>
        public void SetEffectiveNetworkResolution(ClusterOptions options)
        {
            NetworkResolution = options.EffectiveNetworkResolution = NetworkSelector.Select(this, options.NetworkResolution);
        }

        /// <summary>
        /// Set to true if a GCCCP config
        /// </summary>
        [JsonIgnore]
        public bool IsGlobal => Name == GlobalBucketName;

        /// <summary>
        ///When true, we want to ignore the config revision and just accept the
        ///config provided. This happens when a DNS SRV refresh is detected and
        ///we need to "rebootstrap".
        /// </summary>
        [JsonIgnore]
        public bool IgnoreRev { get; set; }

        [JsonPropertyName("rev")] public ulong Rev { get; set; }
        [JsonPropertyName("revEpoch")] public ulong RevEpoch { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; } = GlobalBucketName;
        [JsonPropertyName("uri")] public string Uri { get; set; }
        [JsonPropertyName("streamingUri")] public string StreamingUri { get; set; }
        [JsonPropertyName("nodes")] public List<Node> Nodes { get; set; }
        [JsonPropertyName("nodesExt")] public List<NodesExt> NodesExt { get; set; }
        [JsonPropertyName("nodeLocator")] public string NodeLocator { get; set; }
        [JsonPropertyName("uuid")] public string Uuid { get; set; }
        [JsonPropertyName("ddocs")] public Ddocs Ddocs { get; set; }
        [JsonPropertyName("vBucketServerMap")] public VBucketServerMapDto VBucketServerMap { get; set; }

        [JsonPropertyName("bucketCapabilitiesVer")]
        public string BucketCapabilitiesVer { get; set; }

        [JsonPropertyName("clusterUUID")]
        public string ClusterUuid
        {
            get => ClusterLabels.ClusterUuid;
            set => ClusterLabels.ClusterUuid = value;
        }

        [JsonPropertyName("clusterName")]
        public string ClusterName
        {
            get => ClusterLabels.ClusterName;
            set => ClusterLabels.ClusterName = value;
        }

        // Field "prod" added in Couchbase Server 8.0 (value = "server") / Enterprise Analytics 1.0 (value = "analytics").
        // Assume anything that doesn't set it is an older version of Couchbase Server.
        [JsonPropertyName("prod")]
        public string Product { get; set; }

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
        [JsonPropertyName("clusterCapabilitiesVer")] public List<int> ClusterCapabilitiesVersion { get; set; }

        [JsonPropertyName("clusterCapabilities")]
        public Dictionary<string, IEnumerable<string>> ClusterCapabilities
        {
            get => _clusterCaps;
            set
            {
                _clusterCaps = value;
                if (value is not null)
                {
                    _clusterCapsSet = new();

                    // because checking the cluster caps is now on a semi-hot path,
                    // we copy the caps into a set for O(1) lookup
                    // The list of capabilities is small enough that we could optimize it into an enum flag check,
                    // if needed, but we would then not be able to support checking for caps by string
                    foreach (var kvp in value)
                    {
                        var section = kvp.Key;
                        var caps = kvp.Value;
                        foreach (var cap in caps)
                        {
                            _clusterCapsSet.Add($"{section}.{cap}");
                        }
                    }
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

        public bool HasClusterCap(string sectionDotCapability) => _clusterCapsSet?.Contains(sectionDotCapability) == true;
        internal void AssertClusterCap(string clusterCap, string message = null)
        {
            if (!HasClusterCap(clusterCap))
            {
                var errorMsg = message is null ? clusterCap : $"{clusterCap}: {message}";
                throw new FeatureNotAvailableException(errorMsg);
            }
        }

        internal bool HasSameClusterCaps(BucketConfig other) =>
            _clusterCapsSet is not null && other._clusterCapsSet is not null && _clusterCapsSet.SetEquals(other._clusterCapsSet);

        public bool Equals(BucketConfig other)
        {
            if (other == null) return false;

            return Rev == other.Rev && RevEpoch == other.RevEpoch && string.Equals(Name, other.Name) && string.Equals(Uri, other.Uri) &&
                   string.Equals(StreamingUri, other.StreamingUri) && string.Equals(NodeLocator, other.NodeLocator) &&
                   Equals(VBucketServerMap, other.VBucketServerMap) && (NodesExt.AreEqual(other.NodesExt) && Nodes.AreEqual(other.Nodes))
                   && string.Equals(Product, other.Product) && string.Equals(ClusterUuid, other.ClusterUuid) && string.Equals(ClusterName, other.ClusterName);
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
                var hashCode = (int)Rev;
                hashCode = (hashCode * 397) ^ (Name != null ? Name.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Uri != null ? Uri.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (StreamingUri != null ? StreamingUri.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Nodes != null ? Nodes.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (NodesExt != null ? NodesExt.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (NodeLocator != null ? NodeLocator.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Uuid != null ? Uuid.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Ddocs != null ? Ddocs.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (VBucketServerMap != null ? VBucketServerMap.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (BucketCapabilitiesVer != null ? BucketCapabilitiesVer.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (BucketCapabilities != null ? BucketCapabilities.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Product != null ? Product.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (ClusterUuid != null ? ClusterUuid.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (ClusterName != null ? ClusterName.GetHashCode() : 0);
                return hashCode;
            }
        }

        public void OnDeserialized()
        {
            ConfigVersion = new ConfigVersion(RevEpoch, Rev);
        }

        public static bool operator ==(BucketConfig left, BucketConfig right)
        {
            return Equals(left, right);
        }

        public static bool operator !=(BucketConfig left, BucketConfig right)
        {
            return !Equals(left, right);
        }

        /// <summary>
        /// Replaces each vBucket server address with the alternate address of its node, when the config uses an
        /// alternate network.
        /// </summary>
        /// <remarks>
        /// serverList[i] is the KV address of nodes[i], and the nodes of the bucket come first in nodesExt, in the
        /// same order (RFC 48). So serverList[i] is the node of nodesExt[i]. A host name match is not used:
        /// "10.0.0.1" is a substring of "10.0.0.10:11210", and on a shared host every entry matches. The result
        /// comes from nodesExt alone, so a second call gives the same list.
        /// </remarks>
        public void ResolveHostName()
        {
            if (NodesExt is null || !UseAlternateAddresses)
            {
                return;
            }

            var serverList = VBucketServerMap.ServerList;
            var count = Math.Min(serverList.Length, NodesExt.Count);
            for (var i = 0; i < count; i++)
            {
                // A node with no alternate address on this network throws. A config update is then logged and
                // dropped by the config handler, and a bootstrap fails.
                var alternateAddress = NodesExt[i].AlternateAddresses[NetworkResolution];
                var port = alternateAddress.Ports.Kv > 0 ? alternateAddress.Ports.Kv : alternateAddress.Ports.KvSsl;
                serverList[i] = $"{alternateAddress.Hostname}:{port}";
            }
        }

        private bool? _useAlternateAddresses;
        private Dictionary<string, int[]> _serverGroupNodeIndexes;
        private HashSet<string> _bucketCapsSet;
        private HashSet<string> _clusterCapsSet;

        public bool UseAlternateAddresses
        {
            get
            {
                // One read of the field, as the NetworkResolution setter can clear it between two reads.
                var useAlternateAddresses = _useAlternateAddresses;
                if (useAlternateAddresses is null)
                {
                    useAlternateAddresses = NodesExt?.Any(x => x.HasAlternateAddress && NetworkResolution == Couchbase.NetworkResolution.External) ?? false;
                    _useAlternateAddresses = useAlternateAddresses;
                }
                return useAlternateAddresses.Value;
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
