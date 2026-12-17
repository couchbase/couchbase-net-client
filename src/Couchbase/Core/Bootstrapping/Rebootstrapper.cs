using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Logging;
using Couchbase.Management.Buckets;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

namespace Couchbase.Core.Bootstrapping
{
    /// <summary>
    /// Bootstraps the cluster again from the connection string when a config refresh finds no node that returns a
    /// config, and limits how often that starts. With a DNS SRV connection string it then reloads the config of each
    /// open bucket, on a new node at each host.
    /// </summary>
    /// <remarks>
    /// A rebootstrap starts when the nodes return no config, which means the bucket reload cannot rely on them.
    /// Each fetch creates a node of its own with a full pool, and disposes it after the fetch. The bucket stays open,
    /// also when no host returns its config. A rebootstrap that gets DNS SRV records picks the network again on the
    /// cluster config of its seed, and the bucket reload maps each bucket config on that network.
    /// </remarks>
    internal sealed class Rebootstrapper
    {
        private readonly ClusterOptions _clusterOptions;
        private readonly ClusterLifetime _lifetime;
        private readonly OpenBucketsView _openBuckets;
        private readonly Action<BucketConfig> _updateAppTelemetryConfig;
        private readonly ClusterTopology _topology;
        private readonly ClusterBootstrap _clusterBootstrap;
        private readonly IClusterNodeFactory _clusterNodeFactory;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<Rebootstrapper> _logger;
        private readonly Redactor _redactor;
        private readonly object _rebootstrapLock = new();
        private long? _lastRebootstrap;

        /// <summary>
        /// The shortest time between the starts of two rebootstraps from the connection string.
        /// </summary>
        internal static readonly TimeSpan MinTimeBetweenRebootstraps = TimeSpan.FromSeconds(10);

        internal Rebootstrapper(ClusterOptions clusterOptions, ClusterLifetime lifetime, OpenBucketsView openBuckets,
            Action<BucketConfig> updateAppTelemetryConfig, ClusterTopology topology, ClusterBootstrap clusterBootstrap,
            IClusterNodeFactory clusterNodeFactory, TimeProvider timeProvider, ILogger<Rebootstrapper> logger,
            Redactor redactor)
        {
            _clusterOptions = clusterOptions;
            _lifetime = lifetime;
            _openBuckets = openBuckets;
            _updateAppTelemetryConfig = updateAppTelemetryConfig;
            _topology = topology;
            _clusterBootstrap = clusterBootstrap;
            _clusterNodeFactory = clusterNodeFactory;
            _timeProvider = timeProvider;
            _logger = logger;
            _redactor = redactor;
        }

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
            if (!dnsSrv && (!_openBuckets.IsEmpty || !_topology.IsAwaitingEveryClusterConnection()))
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
                    await ReloadAsync(_openBuckets.Snapshot(), fetched.Config, fetched.Host)
                        .ConfigureAwait(false);
                    return;
                }

                // A server before 6.5 has no cluster config. The hosts are the DNS SRV records of the last lookup that
                // returned records, read once as the list can be shuffled on each read.
                _logger.LogInformation("Bootstrapping: the rebootstrap stored no cluster config. It reloads the buckets " +
                                       "from the hosts of the connection string.");
                var hosts = _clusterOptions.ConnectionStringValue.GetBootstrapEndpoints(_clusterOptions.EnableTls).ToList();
                await ReloadAsync(_openBuckets.Snapshot(), hosts).ConfigureAwait(false);
            }
            catch (Exception) when (_lifetime.IsDisposed)
            {
                // Dispose cancels the bootstrap, which is not a failure.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Bootstrapping: the rebootstrap from the connection string failed.");
            }
        }

        /// <summary>
        /// Reloads the config of each open Couchbase bucket from the KV nodes of the cluster config that the
        /// rebootstrap fetched. The host that returned the config goes first when the config lists it, and it is not
        /// added when the config does not list it. A bucket that no host serves keeps its config, and the other buckets
        /// are still reloaded.
        /// </summary>
        /// <remarks>
        /// The hosts come from the config that the rebootstrap fetched and not from the config of the context, as a late
        /// config of the old cluster can replace the config of the context in the meantime. The config is mapped on the
        /// network that the rebootstrap picked, meaning the hosts are the addresses of the nodes on that network. A DNS
        /// SRV record that the config does not list can name a host that left the cluster, and this step does not try it.
        /// </remarks>
        internal Task ReloadAsync(IEnumerable<BucketBase> buckets, ClusterConfig clusterConfig,
            HostEndpointWithPort answered)
        {
            var hosts = clusterConfig.GetBootstrapEndpoints(_clusterOptions.EnableTls).ToList();
            if (hosts.Remove(answered))
            {
                hosts.Insert(0, answered);
            }

            return ReloadAsync(buckets, hosts);
        }

        /// <summary>
        /// Reloads the config of each open Couchbase bucket from the hosts. A bucket that no host serves keeps its
        /// config, and the other buckets are still reloaded.
        /// </summary>
        internal async Task ReloadAsync(IEnumerable<BucketBase> buckets, IReadOnlyList<HostEndpointWithPort> hosts)
        {
            foreach (var bucket in buckets)
            {
                await ReloadAsync(bucket, hosts).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Tries the hosts in order until one gives the bucket its config, in one pass with no wait. A bucket that no
        /// host serves keeps its config, and the next failed refresh starts a new rebootstrap. Only a Couchbase bucket
        /// is reloaded, over KV only.
        /// </summary>
        internal async Task ReloadAsync(BucketBase bucket, IReadOnlyList<HostEndpointWithPort> hosts)
        {
            if (bucket.BucketType != BucketType.Couchbase)
            {
                _logger.LogDebug("Bootstrapping: the rebootstrap does not reload {bucketType} bucket {name}.",
                    bucket.BucketType.GetDescription(), _redactor.MetaData(bucket.Name));
                return;
            }

            // Read once, because the read throws after the context is disposed.
            var token = _lifetime.CancellationToken;
            foreach (var host in hosts)
            {
                if (_lifetime.IsDisposed || bucket.Disposed)
                {
                    return;
                }

                if (await TryReloadAsync(bucket, host, token).ConfigureAwait(false))
                {
                    return;
                }
            }

            if (!_lifetime.IsDisposed && !bucket.Disposed)
            {
                _logger.LogWarning("Bootstrapping: no host returned the config of bucket {name}. The bucket keeps its " +
                                   "config until the next rebootstrap.", _redactor.MetaData(bucket.Name));
            }
        }

        /// <summary>
        /// Fetches the config of the bucket on a new node at the host. Returns true when the fetched config equals the
        /// config of the bucket, or when the bucket stores the fetched config.
        /// </summary>
        /// <remarks>
        /// An equal config has the same cluster and the same version, which is the common case on a healthy cluster.
        /// The bucket then keeps its pushed versions and gets no apply. Any other config is forced on the bucket. The
        /// bucket drops a config with no vBucket map, and keeps its config when the apply fails. In both cases the next
        /// host is tried.
        /// </remarks>
        private async Task<bool> TryReloadAsync(BucketBase bucket, HostEndpointWithPort host, CancellationToken token)
        {
            _logger.LogInformation("Bootstrapping: reloading the config of bucket {name} from host {host}.",
                _redactor.MetaData(bucket.Name), _redactor.SystemData(host));
            IClusterNode node = null;
            try
            {
                node = await _clusterNodeFactory.CreateAndConnectAsync(host, null, bucket.Name, token)
                    .ConfigureAwait(false);
                var config = await node.GetBucketConfig(cancellationToken: token).ConfigureAwait(false);
                if (config is null)
                {
                    _logger.LogInformation("Bootstrapping: host {host} returned no config of bucket {name}.",
                        _redactor.SystemData(host), _redactor.MetaData(bucket.Name));
                    return false;
                }

                if (config.Equals(bucket.CurrentConfig))
                {
                    // The bucket keeps its config, which can be newer than the cluster config of this rebootstrap.
                    _topology.ApplyClusterPart(config);
                    return true;
                }

                config.IgnoreRev = true;

                // The forced config can come from a cluster with lower revisions behind the same DNS name. A push from
                // that cluster can then be at or below a version that the old cluster pushed, and it must still be fetched.
                bucket.Refresher?.ForgetPushedVersions();
                await bucket.ConfigUpdatedAsync(config).ConfigureAwait(false);

                if (ReferenceEquals(bucket.CurrentConfig, config))
                {
                    _topology.ApplyClusterPart(config);
                    _updateAppTelemetryConfig(config);
                    return true;
                }

                _logger.LogInformation("Bootstrapping: bucket {name} did not apply config {version} from host {host}.",
                    _redactor.MetaData(bucket.Name), config.ConfigVersion, _redactor.SystemData(host));
                return false;
            }
            catch (Exception e)
            {
                _logger.LogInformation(e, "Bootstrapping: host {host} did not return the config of bucket {name}.",
                    _redactor.SystemData(host), _redactor.MetaData(bucket.Name));
                return false;
            }
            finally
            {
                node?.Dispose();
            }
        }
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
