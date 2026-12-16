using System;
using System.Linq;
using System.Runtime.InteropServices;
using Couchbase.Core.Compatibility;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

namespace Couchbase.Core.Configuration.Server
{
    internal class NodeAdapter
    {
        private string _networkResolution = string.Empty;

        public NodeAdapter()
        {
        }

        public NodeAdapter(Node node, NodesExt nodeExt, BucketConfig bucketConfig)
            : this(node, nodeExt, bucketConfig, NodeAdapterKv.Default)
        {
        }

        /// <summary>
        /// Builds the adapter of a config entry. The adapter never changes the entry.
        /// </summary>
        /// <param name="node">The nodes entry of the host, or null.</param>
        /// <param name="nodeExt">The nodesExt entry of the host, or null.</param>
        /// <param name="bucketConfig">The config of the entry.</param>
        /// <param name="kv">What the adapter does with the KV ports of the nodesExt entry.</param>
        /// <exception cref="ArgumentException">The entry has no address on the network of the config.</exception>
        internal NodeAdapter(Node node, NodesExt nodeExt, BucketConfig bucketConfig, NodeAdapterKv kv)
            : this(node, nodeExt, bucketConfig, kv, ResolveOrThrow(node, nodeExt, bucketConfig.NetworkResolution))
        {
        }

        /// <summary>
        /// Builds the adapter of a config entry on the network of the config.
        /// </summary>
        /// <param name="node">The nodes entry of the host, or null.</param>
        /// <param name="nodeExt">The nodesExt entry of the host, or null.</param>
        /// <param name="bucketConfig">The config of the entry.</param>
        /// <param name="kv">What the adapter does with the KV ports of the nodesExt entry.</param>
        /// <param name="adapter">The adapter, or null when the entry has no address on the network.</param>
        /// <returns>False when the entry has no address on the network of the config.</returns>
        internal static bool TryCreate(Node node, NodesExt nodeExt, BucketConfig bucketConfig, NodeAdapterKv kv,
            out NodeAdapter adapter)
        {
            if (!TryResolve(node, nodeExt, bucketConfig.NetworkResolution, out var address))
            {
                adapter = null;
                return false;
            }

            adapter = new NodeAdapter(node, nodeExt, bucketConfig, kv, address);
            return true;
        }

        private NodeAdapter(Node node, NodesExt nodeExt, BucketConfig bucketConfig, NodeAdapterKv kv,
            NetworkAddress address)
        {
            ConfigVersion = bucketConfig.ConfigVersion;
            IgnoreRev = bucketConfig.IgnoreRev;
            _networkResolution = bucketConfig.NetworkResolution;
            UseAlternateAddress = address.IsAlternate;
            Hostname = address.Host;

            var node1 = node;

            if (node != null)
            {
                CouchbaseApiBase = node.CouchApiBase.Replace("$HOST", Hostname);
                CouchbaseApiBaseHttps = node.CouchApiBaseHttps;
            }

            if (nodeExt != null)
            {
                CanonicalHostname = nodeExt.Hostname;
                NodeUuid = nodeExt.NodeUuid;
                NodeId = GetNodeId(nodeExt);
                ConfigureServicePorts(address.Ports);

                if (kv == NodeAdapterKv.Drop ||
                    (kv == NodeAdapterKv.Default && !address.IsAlternate && node == null && !bucketConfig.IsGlobal))
                {
                    // if using nodeExt and node is null, the KV service may not be available yet and should be disabled (set to 0)
                    // this prevents the server's data service being marked as active before it is ready
                    // see https://issues.couchbase.com/browse/JVMCBC-564, https://issues.couchbase.com/browse/NCBC-1791 and
                    // https://issues.couchbase.com/browse/NCBC-1808 for more details
                    // Only the adapter drops KV. The config entry is shared and stays as the server sent it.
                    KeyValue = 0;
                    KeyValueSsl = 0;
                    IsKvNode = false;
                }
            }
            else
            {
                if (node1 != null)
                {
                    MgmtApiSsl = node1.Ports.HttpsMgmt;
                    Moxi = node1.Ports.Proxy;
                    KeyValue = node1.Ports.Direct;
                    KeyValueSsl = node1.Ports.SslDirect;
                    ViewsSsl = node1.Ports.HttpsCapi;
                }

                Views = new Uri(CouchbaseApiBase).Port;
            }
        }

        public ConfigVersion ConfigVersion { get; internal set; }

        /// <summary>
        /// The <see cref="BucketConfig.IgnoreRev"/> of the config of this adapter. When true, a node takes this
        /// adapter even if its current adapter comes from a newer config.
        /// </summary>
        public bool IgnoreRev { get; }

        private bool UseAlternateAddress { get; }

        /// <summary>
        /// The host and ports of an entry on one network.
        /// </summary>
        [StructLayout(LayoutKind.Auto)]
        private readonly struct NetworkAddress(string host, Services ports, bool isAlternate)
        {
            public string Host { get; } = host;

            /// <summary>
            /// The ports on the network, or null for an entry with no nodesExt entry.
            /// </summary>
            public Services Ports { get; } = ports;

            public bool IsAlternate { get; } = isAlternate;
        }

        private static NetworkAddress ResolveOrThrow(Node node, NodesExt nodeExt, string network)
        {
            if (!TryResolve(node, nodeExt, network, out var address))
            {
                ThrowHelper.ThrowArgumentException($"The node has no address on the network {network}.",
                    nameof(nodeExt));
            }

            return address;
        }

        private static bool TryResolve(Node node, NodesExt nodeExt, string network, out NetworkAddress address)
        {
            if (nodeExt is null)
            {
                // An entry with no nodesExt entry has only its default address.
                address = new NetworkAddress(ParseHostname(node?.Hostname), null, false);
                return true;
            }

            if (!NodeNetworkAddress.TryResolve(nodeExt, network, out var host, out var ports))
            {
                address = default;
                return false;
            }

            // A nodesExt entry with no host name on the default network takes the host of its nodes entry.
            if (string.IsNullOrWhiteSpace(host))
            {
                host = node?.Hostname;
            }

            address = new NetworkAddress(ParseHostname(host), ports, network != NetworkResolution.Default);
            return true;
        }

        private static string ParseHostname(string hostname)
        {
            if (hostname is null || hostname.IndexOf(':') < 0)
            {
                return hostname;
            }

            var parts = hostname.Split(':');
            switch (parts.Length)
            {
                case 1: // hostname or IPv4 no port
                    hostname = parts[0];
                    break;
                case 2: // hostname or IPv4 with port
                    hostname = parts[0];
                    break;
                default: // IPv6
                    // is it [a:b:c:d]:<port>
                    if (parts.First().StartsWith("[") && parts[parts.Length - 2].EndsWith("]"))
                    {
                        hostname = string.Join(":", parts.Take(parts.Length - 1));
                    }
                    else
                    {
                        hostname = string.Join(":", parts);
                    }

                    break;
            }

            return hostname;
        }

        private void ConfigureServicePorts(Services services)
        {
            MgmtApi = services.Mgmt;
            MgmtApiSsl = services.MgmtSsl;
            KeyValue = services.Kv;
            KeyValueSsl = services.KvSsl;
            Views = services.Capi;
            ViewsSsl = services.CapiSsl;
            Moxi = services.Moxi;
            Projector = services.Projector;
            IndexAdmin = services.IndexAdmin;
            IndexScan = services.IndexScan;
            IndexHttp = services.IndexHttp;
            IndexStreamInit = services.IndexStreamInit;
            IndexStreamCatchup = services.IndexStreamCatchup;
            IndexStreamMaint = services.IndexStreamMaint;
            N1Ql = services.N1Ql;
            N1QlSsl = services.N1QlSsl;
            Fts = services.Fts;
            FtsSsl = services.FtsSsl;
            Analytics = services.Cbas;
            AnalyticsSsl = services.CbasSsl;
            Eventing = services.EventingAdminPort;
            EventingSsl = services.EventingSSL;
            IsKvNode = KeyValue > 0 || KeyValueSsl > 0;
        }

        /// <summary>
        /// This Hostname can be either the Canonical address, or the Alternate address.
        /// This can be determined using the <see cref="UseAlternateAddress"/> property.
        /// </summary>
        public string Hostname { get; set; }

        /// <summary>
        /// Returns the canonical hostname of the node.
        /// </summary>
        public string CanonicalHostname { get; set; }

        /// <summary>
        /// Returns the alternate hostname if it is being used, otherwise null.
        /// </summary>
        public string AlternateHostname => UseAlternateAddress ? Hostname : null;

        /// <summary>
        /// Identifies the node. It is the default network host and management port, which stay unique
        /// when nodes share a host on an alternate network. Null when the config has no nodesExt entry.
        /// </summary>
        public HostEndpointWithPort? NodeId { get; set; }

        /// <summary>
        /// The <see cref="NodeId"/> of a nodesExt entry, or null when the entry has no host name.
        /// </summary>
        internal static HostEndpointWithPort? GetNodeId(NodesExt nodeExt) =>
            string.IsNullOrEmpty(nodeExt.Hostname)
                ? null
                : new HostEndpointWithPort(nodeExt.Hostname,
                    nodeExt.Services.Mgmt > 0 ? nodeExt.Services.Mgmt : nodeExt.Services.MgmtSsl);

        public string NodeUuid { get; set; }
        public string CouchbaseApiBase { get; set; }
        public string CouchbaseApiBaseHttps { get; set; }
        public int MgmtApi { get; set; }
        public int MgmtApiSsl { get; set; }
        public int Views { get; set; }
        public int ViewsSsl { get; set; }
        public int Moxi { get; set; }
        public int KeyValue { get; set; }
        public int KeyValueSsl { get; set; }
        public int Projector { get; set; }
        public int IndexAdmin { get; set; }
        public int IndexScan { get; set; }
        public int IndexHttp { get; set; }
        public int IndexStreamInit { get; set; }
        public int IndexStreamCatchup { get; set; }
        public int IndexStreamMaint { get; set; }
        public int N1Ql { get; set; }
        public int N1QlSsl { get; set; }
        public int Fts { get; set; }
        public int FtsSsl { get; set; }
        public int Analytics { get; set; }
        public int AnalyticsSsl { get; set; }
        public int Eventing { get; set; }
        public int EventingSsl { get; set; }

        /// <summary>
        /// Gets a value indicating whether this instance is view node.
        /// </summary>
        /// <value>
        ///     <c>true</c> if this instance is view node; otherwise, <c>false</c>.
        /// </value>
        public bool IsViewNode => Views > 0 || ViewsSsl > 0;

        /// <summary>
        /// Gets a value indicating whether this instance is data node.
        /// </summary>
        /// <value>
        ///     <c>true</c> if this instance is data node; otherwise, <c>false</c>.
        /// </value>
        public bool IsKvNode { get; private set; } = true;

        /// <summary>
        /// Gets a value indicating whether this instance is query node.
        /// </summary>
        /// <value>
        /// 	<c>true</c> if this instance is query node; otherwise, <c>false</c>.
        /// </value>
        public bool IsQueryNode => N1Ql > 0 || N1QlSsl > 0;

        /// <summary>
        /// Gets a value indicating whether this instance is search node.
        /// </summary>
        /// <value>
        /// <c>true</c> if this instance is search node; otherwise, <c>false</c>.
        /// </value>
        public bool IsSearchNode => Fts > 0 || FtsSsl > 0;

        /// <summary>
        /// Gets a value indicating whether this instance is an analytics node.
        /// </summary>
        /// <value>
        /// <c>true</c> if this instance is analytics node; otherwise, <c>false</c>.
        /// </value>
        public bool IsAnalyticsNode => Analytics > 0 || AnalyticsSsl > 0;

        /// <summary>
        /// Gets a value indicating if this instance is an Eventing Service node.
        /// </summary>
        /// <value>
        /// <c>true</c> if this instance is eventing node; otherwise, <c>false</c>.
        /// </value>
        public bool IsEventingNode => Eventing > 0 || EventingSsl > 0;

        /// <summary>
        /// Gets a value indicating if this instance is a Management service node.
        /// </summary>
        /// /// <value>
        /// <c>true</c> if this instance is management node; otherwise, <c>false</c>.
        /// </value>
        public bool IsManagementNode => MgmtApi > 0 || MgmtApiSsl > 0;

        /// <summary>
        /// Logs the network mapping of the node at Information, with a constant template and the host names tagged
        /// as system data.
        /// </summary>
        internal void LogNetworkMapping(ILogger logger, Redactor redactor)
        {
            if (!logger.IsEnabled(LogLevel.Information))
            {
                return;
            }

            if (UseAlternateAddress)
            {
                logger.LogInformation(
                    "NetworkResolution [{networkResolution}] using alternate mapping {canonicalHost} to {host} - rev {configVersion}.",
                    _networkResolution, redactor.SystemData(CanonicalHostname), redactor.SystemData(Hostname),
                    ConfigVersion);
            }
            else
            {
                logger.LogInformation("NetworkResolution [{networkResolution}] using default {host} - rev {configVersion}",
                    _networkResolution, redactor.SystemData(CanonicalHostname), ConfigVersion);
            }
        }
    }

    /// <summary>
    /// What a <see cref="NodeAdapter"/> does with the KV ports of its nodesExt entry.
    /// </summary>
    internal enum NodeAdapterKv
    {
        /// <summary>
        /// Drop the KV ports of an entry with no nodes entry, unless the config is global or uses an alternate
        /// network.
        /// </summary>
        Default,

        /// <summary>
        /// Keep the KV ports. The cluster node list uses this, as the host runs the KV service.
        /// </summary>
        Keep,

        /// <summary>
        /// Drop the KV ports on every network. A bucket config uses this for an entry past the end of its nodes
        /// list (RFC 48), as that host does not hold the bucket.
        /// </summary>
        Drop
    }
}

#region [ License information          ]

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2019 Couchbase, Inc.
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

#endregion
