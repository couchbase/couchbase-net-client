using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Couchbase.Core.Diagnostics;
using Couchbase.Core.Exceptions;
using Couchbase.Utils;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// Holds what the server sends in every config, for the cluster and for a bucket. This is the revision, the
    /// nodesExt list, the cluster capabilities, the cluster labels and the network that the config is mapped on.
    /// </summary>
    internal abstract class ConfigBase : IJsonOnDeserialized
    {
        private Dictionary<string, IEnumerable<string>> _clusterCaps = new();
        private HashSet<string> _clusterCapsSet;
        internal ClusterLabels ClusterLabels = new();

        /// <summary>
        /// Returns the App Telemetry WebSocket URI of every node that advertises an appTelemetryPath, on the network of
        /// this config. A node with no address on that network is skipped.
        /// </summary>
        internal IReadOnlyList<Uri> GetAppTelemetryUris(bool tlsEnabled)
        {
            var uris = new List<Uri>();
            foreach (var nodeExt in NodesExt ?? [])
            {
                if (string.IsNullOrEmpty(nodeExt.AppTelemetryPath)
                    || !NodeNetworkAddress.TryResolve(nodeExt, NetworkResolution, out var hostname, out var services))
                {
                    continue;
                }

                var port = tlsEnabled ? services?.MgmtSsl : services?.Mgmt;
                if (string.IsNullOrEmpty(hostname) || port is not > 0) continue;

                // UriBuilder adds the brackets around IPv6 hosts.
                uris.Add(new UriBuilder(tlsEnabled ? "wss" : "ws", hostname, port.Value, nodeExt.AppTelemetryPath).Uri);
            }

            return uris;
        }

        /// <summary>
        /// The nodes that this config lists for its own scope, each with its address on the network of the config.
        /// For a bucket config these are the nodes of the bucket.
        /// </summary>
        internal abstract List<NodeAdapter> GetNodes();

        /// <summary>
        /// The nodes of the cluster in this config. Each nodesExt entry gives one adapter with the services of that
        /// entry.
        /// </summary>
        /// <remarks>
        /// A node with no address on the network of the config gets no adapter.
        /// </remarks>
        internal abstract List<NodeAdapter> GetClusterNodes();

        /// <summary>
        /// This method generates a list of <see cref="HostEndpointWithPort"/>'s that can be used
        /// for bootstrapping buckets.
        /// </summary>
        /// <param name="enableTls">If true, use TLS ports.</param>
        /// <returns>A list of <see cref="HostEndpointWithPort"/> for bootstrapping.</returns>
        internal IEnumerable<HostEndpointWithPort> GetBootstrapEndpoints(bool? enableTls)
        {
            var endpoints = new List<HostEndpointWithPort>();
            foreach (var nodeAdapter in GetNodes())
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

        // The network selector logs a node with no address once per config version, so the skip here is silent.
        private protected static void AddIfResolved(List<NodeAdapter> nodeAdapters, Node node, NodesExt nodeExt,
            ConfigBase config, NodeAdapterKv kv)
        {
            if (NodeAdapter.TryCreate(node, nodeExt, config, kv, out var nodeAdapter))
            {
                nodeAdapters.Add(nodeAdapter);
            }
        }

        public ConfigVersion ConfigVersion { get; private set; }

        /// <summary>
        /// The network that this config is mapped on. It is never <see cref="Couchbase.NetworkResolution.Auto"/>.
        /// </summary>
        public string NetworkResolution { get; private set; } = Couchbase.NetworkResolution.Default;

        /// <summary>
        /// Stores the network that this config is mapped on.
        /// </summary>
        internal virtual void ApplyNetwork(string network) => NetworkResolution = network;

        /// <summary>
        ///When true, we want to ignore the config revision and just accept the
        ///config provided. This happens when a DNS SRV refresh is detected and
        ///we need to "rebootstrap".
        /// </summary>
        [JsonIgnore]
        public bool IgnoreRev { get; set; }

        [JsonPropertyName("rev")] public ulong Rev { get; set; }
        [JsonPropertyName("revEpoch")] public ulong RevEpoch { get; set; }
        [JsonPropertyName("nodesExt")] public List<NodesExt> NodesExt { get; set; }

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

        public bool HasClusterCap(string sectionDotCapability) => _clusterCapsSet?.Contains(sectionDotCapability) == true;
        internal void AssertClusterCap(string clusterCap, string message = null)
        {
            if (!HasClusterCap(clusterCap))
            {
                var errorMsg = message is null ? clusterCap : $"{clusterCap}: {message}";
                throw new FeatureNotAvailableException(errorMsg);
            }
        }

        internal bool HasSameClusterCaps(ConfigBase other) =>
            _clusterCapsSet is not null && other._clusterCapsSet is not null && _clusterCapsSet.SetEquals(other._clusterCapsSet);

        public void OnDeserialized()
        {
            ConfigVersion = new ConfigVersion(RevEpoch, Rev);
        }

        protected bool HasSameClusterMembers(ConfigBase other)
        {
            // A rebootstrap can map a config of the same version on another network, which must not count as equal.
            return Rev == other.Rev && RevEpoch == other.RevEpoch &&
                   string.Equals(NetworkResolution, other.NetworkResolution) &&
                   NodesExt.AreEqual(other.NodesExt) &&
                   string.Equals(Product, other.Product) && string.Equals(ClusterUuid, other.ClusterUuid) &&
                   string.Equals(ClusterName, other.ClusterName);
        }

        protected int GetClusterMembersHashCode()
        {
            unchecked
            {
                var hashCode = (int)Rev;
                hashCode = (hashCode * 397) ^ (NodesExt != null ? NodesExt.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Product != null ? Product.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (ClusterUuid != null ? ClusterUuid.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (ClusterName != null ? ClusterName.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ NetworkResolution.GetHashCode();
                return hashCode;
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
