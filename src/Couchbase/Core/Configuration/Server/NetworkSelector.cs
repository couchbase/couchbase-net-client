#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// Picks the network of the cluster and gives the network that each config must be mapped on.
    /// </summary>
    /// <remarks>
    /// With <see cref="NetworkResolution.Auto"/> the pick compares each seed host of the connection string with
    /// every address of every node. A match picks the network of that address. With no match the pick is
    /// <see cref="NetworkResolution.External"/> when a node has an external address, and
    /// <see cref="NetworkResolution.Default"/> if not. An explicit network is picked on the first config in which
    /// a node has an address on it. A normal config never changes the pick. Only a rebootstrap from new DNS SRV
    /// records picks again, see <see cref="SelectAgain"/>.
    /// </remarks>
    internal sealed partial class NetworkSelector
    {
        private readonly ClusterOptions _options;
        private readonly ILogger<NetworkSelector> _logger;
        private readonly Redactor _redactor;

        // The text of a missing pick in the log of a pick again.
        private const string NoPick = "none";

        private string? _selected;

        // 1 once the missing requested network is logged, so that it is logged once for each selection (RFC 0087).
        private int _missingLogged;

        // The newest config of each name that the selector has seen, as the parse runs on every not-my-vbucket reply
        // and every poll, and before the SDK drops an older config. It is kept per name: revisions of the cluster
        // config and of each bucket config cannot be compared. A config at or below the newest logs nothing, and
        // that check is lock-free, as most configs repeat the newest.
        private readonly ConcurrentDictionary<string, Seen> _seen = new(StringComparer.Ordinal);

        /// <summary>
        /// Creates the selector of one cluster.
        /// </summary>
        /// <remarks>
        /// The options are read at pick time and not here, as the DNS SRV lookup replaces the connection string
        /// after the cluster context is built.
        /// </remarks>
        public NetworkSelector(ClusterOptions options, ILogger<NetworkSelector> logger, Redactor redactor)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        }

        /// <summary>
        /// The picked network, or null until a pick is made.
        /// </summary>
        public string? Selected => Volatile.Read(ref _selected);

        /// <summary>
        /// Returns the network that <paramref name="config"/> must be mapped on, or null when the SDK must ignore
        /// the config as no node has an address on the picked network.
        /// </summary>
        public string? Select(BucketConfig config)
        {
            var selected = Volatile.Read(ref _selected);
            if (selected is null)
            {
                var requested = Requested;
                var picked = PickFromConnectionString(config, requested, out var seedMatched);
                if (picked is null)
                {
                    return MissingRequestedNetwork(config, requested, previous: null);
                }

                // Two configs can be parsed at once before a pick is stored. One wins and the other uses its pick.
                var winner = Interlocked.CompareExchange(ref _selected, picked, null);
                if (winner is null)
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        LogNetworkPicked(picked, requested, Reason(picked, requested, seedMatched),
                            Available(config));
                    }

                    selected = picked;
                }
                else
                {
                    selected = winner;
                }
            }

            if (selected == NetworkResolution.Default)
            {
                return NetworkResolution.Default;
            }

            return CheckPickedNetwork(config, selected);
        }

        /// <summary>
        /// Picks the network again on <paramref name="config"/> and the seed hosts of the connection string, stores
        /// the pick in place of the current one, and returns the network that <paramref name="config"/> must be
        /// mapped on. A rebootstrap from new DNS SRV records calls this, as the records can lead to another cluster.
        /// </summary>
        /// <remarks>
        /// The new pick comes from the config that the rebootstrap fetched and replaces the old pick in one write,
        /// which means a late config of the old cluster is mapped on the new pick or ignored. For an explicit
        /// network that no node has, no pick is stored and the config is mapped on the default addresses, as on a
        /// first config, and the next config in which a node has the network picks it. This never returns null.
        /// </remarks>
        public string SelectAgain(BucketConfig config)
        {
            // The new cluster can have lower config versions, so the repeated logs start again.
            _seen.Clear();
            Volatile.Write(ref _missingLogged, 0);

            var requested = Requested;
            var picked = PickFromConnectionString(config, requested, out var seedMatched);
            var previous = Interlocked.Exchange(ref _selected, picked);

            if (picked is null)
            {
                return MissingRequestedNetwork(config, requested, previous ?? NoPick);
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogNetworkPickedAgain(picked, requested, Reason(picked, requested, seedMatched), Available(config),
                    previous ?? NoPick);
            }

            if (picked == NetworkResolution.Default)
            {
                return NetworkResolution.Default;
            }

            // A node has the picked network, so this only logs the nodes that have no address on it.
            return CheckPickedNetwork(config, picked) ?? picked;
        }

        private string? PickFromConnectionString(BucketConfig config, string requested, out bool seedMatched)
        {
            var tls = _options.EffectiveEnableTls;
            var seeds = requested == NetworkResolution.Auto
                ? NetworkSeed.FromConnectionString(_options.ConnectionStringValue, tls)
                : Array.Empty<NetworkSeed>();

            return Pick(config, requested, seeds, tls, out seedMatched);
        }

        // Until a config has the requested network, the SDK maps each config on the default addresses. That is
        // logged once, and not for each config, until the SDK selects again.
        private string MissingRequestedNetwork(BucketConfig config, string requested, string? previous)
        {
            if (Interlocked.Exchange(ref _missingLogged, 1) == 0 && _logger.IsEnabled(LogLevel.Warning))
            {
                if (previous is null)
                {
                    LogRequestedNetworkMissing(requested, Available(config));
                }
                else
                {
                    LogRequestedNetworkMissingAgain(requested, Available(config), previous);
                }
            }

            return NetworkResolution.Default;
        }

        // The reason in the selection line (RFC 0087): the user gave the network, a seed host matched an address on
        // it, or no seed host matched and the fallback rule picked it.
        private static string Reason(string picked, string requested, bool seedMatched)
        {
            if (requested != NetworkResolution.Auto)
            {
                return "the network was set in the options";
            }

            if (seedMatched)
            {
                return "a seed node matched one of them";
            }

            return picked == NetworkResolution.Default
                ? "no seed node matched any address, so using the default"
                : $"no seed node matched any address, so using \"{picked}\" as a node has addresses on it";
        }

        /// <summary>
        /// The networks of <paramref name="config"/>, as the selection line lists them: "default", then each
        /// alternate network in the order of the first node that has it.
        /// </summary>
        internal static string Available(BucketConfig config)
        {
            var names = new List<string> { NetworkResolution.Default };
            if (config.NodesExt is { } nodes)
            {
                foreach (var node in nodes)
                {
                    if (node.AlternateAddresses is null)
                    {
                        continue;
                    }

                    foreach (var network in node.AlternateAddresses.Keys)
                    {
                        if (!names.Contains(network))
                        {
                            names.Add(network);
                        }
                    }
                }
            }

            return "\"" + string.Join("\", \"", names) + "\"";
        }

        private string Requested
        {
            get
            {
                var requested = _options.NetworkResolution;
                return string.IsNullOrWhiteSpace(requested) ? NetworkResolution.Auto : requested;
            }
        }

        /// <summary>
        /// Creates the error of a fetch from <paramref name="host"/> whose config the SDK ignored, which fails that
        /// host so that the next host is tried.
        /// </summary>
        internal CouchbaseException CreateConfigIgnoredException(HostEndpointWithPort host) =>
            new($"The config from {_redactor.SystemData(host)} has no node with an address on network {Selected}, " +
                "which the SDK picked. The SDK ignores it.");

        private string? CheckPickedNetwork(BucketConfig config, string network)
        {
            var nodes = config.NodesExt;
            var found = 0;
            var missing = 0;
            if (nodes is not null)
            {
                foreach (var node in nodes)
                {
                    if (NodeNetworkAddress.TryResolve(node, network, out _, out _))
                    {
                        found++;
                    }
                    else
                    {
                        missing++;
                    }
                }
            }

            if (found == 0)
            {
                if (TryRecordNewest(config, null, null, 0, out _, out _) && _logger.IsEnabled(LogLevel.Error))
                {
                    LogConfigIgnored(Describe(config), config.ConfigVersion, network);
                }

                return null;
            }

            // A node can lack the address for many revisions, as during a rebalance, so the error is logged when the
            // set of such nodes changes and not on each revision.
            if (TryRecordNewest(config, nodes, network, missing, out var withoutAddress, out var changed)
                && changed && withoutAddress is not null && _logger.IsEnabled(LogLevel.Error))
            {
                LogNodesWithoutAddress(_redactor.SystemData(string.Join(", ", withoutAddress)), network,
                    Describe(config), config.ConfigVersion);
            }

            return network;
        }

        /// <summary>
        /// Records <paramref name="config"/> as the newest config of its name. It returns false and records nothing
        /// when the config is not newer than the newest, so that a config at the same revision, or an older one that
        /// arrives late, logs nothing. Only one thread records a given newer config.
        /// </summary>
        /// <param name="config">The config.</param>
        /// <param name="nodes">The nodes of the config, or null to keep the nodes without an address as they are.</param>
        /// <param name="network">The picked network, or null to keep the nodes without an address as they are.</param>
        /// <param name="missing">How many nodes have no address on <paramref name="network"/>.</param>
        /// <param name="withoutAddress">The host names of the nodes that have no address on the network, or null for
        /// none.</param>
        /// <param name="changed">True when that set of nodes is not the set of the previous newest config.</param>
        private bool TryRecordNewest(BucketConfig config, List<NodesExt>? nodes, string? network, int missing,
            out string[]? withoutAddress, out bool changed)
        {
            var name = config.Name ?? BucketConfig.GlobalBucketName;
            var version = config.ConfigVersion;
            _seen.TryGetValue(name, out var previous);
            while (true)
            {
                if (previous is not null && version <= previous.Version)
                {
                    withoutAddress = null;
                    changed = false;
                    return false;
                }

                var previousSet = previous?.WithoutAddress;
                if (network is null || SameNodesWithoutAddress(previousSet, nodes, network, missing))
                {
                    withoutAddress = previousSet;
                    changed = false;
                }
                else
                {
                    withoutAddress = missing == 0 ? null : NodesWithoutAddress(nodes!, network, missing);
                    changed = true;
                }

                var next = new Seen(version, withoutAddress);
                var stored = previous is null ? _seen.TryAdd(name, next) : _seen.TryUpdate(name, next, previous);
                if (stored)
                {
                    return true;
                }

                _seen.TryGetValue(name, out previous);
            }
        }

        // Compares the set with the nodes of the config, with no string built.
        private static bool SameNodesWithoutAddress(string[]? previous, List<NodesExt>? nodes, string network,
            int missing)
        {
            if (previous is null || missing == 0)
            {
                return previous is null && missing == 0;
            }

            if (previous.Length != missing || nodes is null)
            {
                return false;
            }

            var i = 0;
            foreach (var node in nodes)
            {
                if (NodeNetworkAddress.TryResolve(node, network, out _, out _))
                {
                    continue;
                }

                if (i >= previous.Length || !string.Equals(previous[i], node.Hostname, StringComparison.Ordinal))
                {
                    return false;
                }

                i++;
            }

            return i == previous.Length;
        }

        private static string[] NodesWithoutAddress(List<NodesExt> nodes, string network, int missing)
        {
            var hosts = new string[missing];
            var i = 0;
            foreach (var node in nodes)
            {
                if (i < hosts.Length && !NodeNetworkAddress.TryResolve(node, network, out _, out _))
                {
                    hosts[i++] = node.Hostname;
                }
            }

            return hosts;
        }

        // The config as the log lines name it, with the bucket name redacted as metadata.
        private string Describe(BucketConfig config) =>
            config.Name is null || config.Name == BucketConfig.GlobalBucketName
                ? "the cluster-level config"
                : $"the config for bucket [{_redactor.MetaData(config.Name)}]";

        /// <summary>
        /// The pick rule. It returns null for an explicit network that no node has an address on.
        /// </summary>
        /// <param name="config">The config to pick from.</param>
        /// <param name="requested">The network the user asked for.</param>
        /// <param name="seeds">The seed hosts of the connection string, used only for <see cref="NetworkResolution.Auto"/>.</param>
        /// <param name="tls">True when the SDK connects with TLS, which selects the ports to compare.</param>
        internal static string? Pick(BucketConfig config, string requested, IReadOnlyList<NetworkSeed> seeds, bool tls) =>
            Pick(config, requested, seeds, tls, out _);

        internal static string? Pick(BucketConfig config, string requested, IReadOnlyList<NetworkSeed> seeds, bool tls,
            out bool seedMatched)
        {
            seedMatched = false;
            if (requested == NetworkResolution.Default)
            {
                return NetworkResolution.Default;
            }

            var nodes = config.NodesExt;
            if (requested != NetworkResolution.Auto)
            {
                return AnyNodeHas(nodes, requested) ? requested : null;
            }

            if (nodes is null)
            {
                return NetworkResolution.Default;
            }

            foreach (var node in nodes)
            {
                if (SeedMatches(seeds, node.Hostname, node.Services, tls))
                {
                    seedMatched = true;
                    return NetworkResolution.Default;
                }

                if (node.AlternateAddresses is null)
                {
                    continue;
                }

                foreach (var network in node.AlternateAddresses.Keys)
                {
                    if (NodeNetworkAddress.TryResolve(node, network, out var host, out var ports)
                        && SeedMatches(seeds, host, ports, tls))
                    {
                        seedMatched = true;
                        return network;
                    }
                }
            }

            return AnyNodeHas(nodes, NetworkResolution.External)
                ? NetworkResolution.External
                : NetworkResolution.Default;
        }

        private static bool AnyNodeHas(List<NodesExt>? nodes, string network)
        {
            if (nodes is null)
            {
                return false;
            }

            foreach (var node in nodes)
            {
                if (NodeNetworkAddress.TryResolve(node, network, out _, out _))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool SeedMatches(IReadOnlyList<NetworkSeed> seeds, string? host, Services? ports, bool tls)
        {
            if (string.IsNullOrEmpty(host) || ports is null)
            {
                return false;
            }

            var kvPort = tls ? ports.KvSsl : ports.Kv;
            var managerPort = tls ? ports.MgmtSsl : ports.Mgmt;
            for (var i = 0; i < seeds.Count; i++)
            {
                var seed = seeds[i];
                if (seed.Host is null || !HostsEqual(seed.Host, host!))
                {
                    continue;
                }

                // A port that the config does not list is 0 and matches no seed.
                if ((kvPort > 0 && seed.KvPort == kvPort) || (managerPort > 0 && seed.ManagerPort == managerPort))
                {
                    return true;
                }
            }

            return false;
        }

        // The seed host has no brackets. A config host can hold an IPv6 address in brackets.
        private static bool HostsEqual(string seedHost, string configHost)
        {
            if (configHost.Length > 2 && configHost[0] == '[' && configHost[configHost.Length - 1] == ']')
            {
                return seedHost.Length == configHost.Length - 2
                       && string.Compare(seedHost, 0, configHost, 1, seedHost.Length,
                           StringComparison.OrdinalIgnoreCase) == 0;
            }

            return string.Equals(seedHost, configHost, StringComparison.OrdinalIgnoreCase);
        }

        // RFC 0087 "Network type selection".
        [LoggerMessage(0, LogLevel.Information,
            "Using the cluster's \"{network}\" addresses to connect (network={requested}): {reason}.  Available: {available}")]
        private partial void LogNetworkPicked(string network, string requested, string reason, string available);

        [LoggerMessage(4, LogLevel.Information,
            "Using the cluster's \"{network}\" addresses to connect (network={requested}): {reason}.  Available: {available}.  Selected again after a DNS SRV rebootstrap, in place of \"{previous}\".")]
        private partial void LogNetworkPickedAgain(string network, string requested, string reason, string available,
            string previous);

        // The SDK uses the default addresses until a config has the requested network, so the line names "default".
        [LoggerMessage(1, LogLevel.Warning,
            "Using the cluster's \"default\" addresses to connect (network={requested}): no addresses named \"{requested}\" are in the config, so using the default until a config has them.  Available: {available}")]
        private partial void LogRequestedNetworkMissing(string requested, string available);

        [LoggerMessage(5, LogLevel.Warning,
            "Using the cluster's \"default\" addresses to connect (network={requested}): no addresses named \"{requested}\" are in the config, so using the default until a config has them.  Available: {available}.  Selected again after a DNS SRV rebootstrap, in place of \"{previous}\".")]
        private partial void LogRequestedNetworkMissingAgain(string requested, string available, string previous);

        [LoggerMessage(2, LogLevel.Error,
            "No node in {config} at revision {revision} has an address on network {network}. The SDK ignores this config and keeps its current one.")]
        private partial void LogConfigIgnored(string config, ConfigVersion revision, string network);

        [LoggerMessage(3, LogLevel.Error,
            "Nodes {nodes} have no address on network {network}, in {config} at revision {revision}. The SDK creates no connection to them.")]
        private partial void LogNodesWithoutAddress(Redacted<string> nodes, string network, string config,
            ConfigVersion revision);

        private sealed class Seen(ConfigVersion version, string[]? withoutAddress)
        {
            public ConfigVersion Version { get; } = version;

            // The host names of the nodes with no address on the picked network, in config order, or null for none.
            public string[]? WithoutAddress { get; } = withoutAddress;
        }
    }

    /// <summary>
    /// A seed host of the connection string with the ports that it can match on a node address.
    /// </summary>
    [StructLayout(LayoutKind.Auto)]
    internal readonly struct NetworkSeed
    {
        private const int DefaultKvPort = 11210;
        private const int DefaultKvTlsPort = 11207;
        private const int DefaultManagerPort = 8091;
        private const int DefaultManagerTlsPort = 18091;

        public NetworkSeed(string host, int? kvPort, int? managerPort)
        {
            Host = StripBrackets(host);
            KvPort = kvPort;
            ManagerPort = managerPort;
        }

        /// <summary>
        /// The host name or IP address, with no brackets around an IPv6 address.
        /// </summary>
        public string Host { get; }

        public int? KvPort { get; }

        public int? ManagerPort { get; }

        /// <summary>
        /// Builds the seeds of <paramref name="connectionString"/>.
        /// </summary>
        /// <remarks>
        /// A host with no port gets the default KV and manager ports for the TLS mode. A host with a port keeps it
        /// as its KV port, or as its manager port with the http scheme.
        /// </remarks>
        public static IReadOnlyList<NetworkSeed> FromConnectionString(ConnectionString? connectionString, bool tls)
        {
            if (connectionString is null || connectionString.Hosts.Count == 0)
            {
                return Array.Empty<NetworkSeed>();
            }

            var hosts = connectionString.Hosts;
            var seeds = new NetworkSeed[hosts.Count];
            for (var i = 0; i < hosts.Count; i++)
            {
                var host = hosts[i];
                if (host.Port is null)
                {
                    seeds[i] = new NetworkSeed(host.Host,
                        tls ? DefaultKvTlsPort : DefaultKvPort,
                        tls ? DefaultManagerTlsPort : DefaultManagerPort);
                }
                else if (connectionString.Scheme == Scheme.Http)
                {
                    seeds[i] = new NetworkSeed(host.Host, null, host.Port);
                }
                else
                {
                    seeds[i] = new NetworkSeed(host.Host, host.Port, null);
                }
            }

            return seeds;
        }

        private static string StripBrackets(string host) =>
            host.Length > 2 && host[0] == '[' && host[host.Length - 1] == ']'
                ? host.Substring(1, host.Length - 2)
                : host;
    }
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2026 Couchbase, Inc.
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
