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
    /// Reloads the config of open buckets after a rebootstrap, on a new node at each host.
    /// </summary>
    /// <remarks>
    /// A rebootstrap starts when the nodes of the bucket return no config, which means the fetch cannot rely on them.
    /// Each fetch creates a node of its own with a full pool, and disposes it after the fetch. The bucket stays open,
    /// also when no host returns its config.
    /// </remarks>
    internal sealed class Rebootstrapper
    {
        private readonly ClusterOptions _clusterOptions;
        private readonly Func<CancellationToken> _getContextToken;
        private readonly Func<bool> _isDisposed;
        private readonly Action<BucketConfig> _updateAppTelemetryConfig;
        private readonly IClusterNodeFactory _clusterNodeFactory;
        private readonly ILogger<Rebootstrapper> _logger;
        private readonly Redactor _redactor;

        public Rebootstrapper(ClusterOptions clusterOptions, Func<CancellationToken> getContextToken,
            Func<bool> isDisposed, Action<BucketConfig> updateAppTelemetryConfig,
            IClusterNodeFactory clusterNodeFactory, ILogger<Rebootstrapper> logger, Redactor redactor)
        {
            _clusterOptions = clusterOptions;
            _getContextToken = getContextToken;
            _isDisposed = isDisposed;
            _updateAppTelemetryConfig = updateAppTelemetryConfig;
            _clusterNodeFactory = clusterNodeFactory;
            _logger = logger;
            _redactor = redactor;
        }

        /// <summary>
        /// Reloads the config of each open Couchbase bucket from the KV nodes of the cluster config that the
        /// rebootstrap fetched. The host that returned the config goes first when the config lists it, and it is not
        /// added when the config does not list it. A bucket that no host serves keeps its config, and the other buckets
        /// are still reloaded.
        /// </summary>
        /// <remarks>
        /// The hosts come from the config that the rebootstrap fetched and not from the config of the context, as a late
        /// config of the old cluster can replace the config of the context in the meantime. The config has its network
        /// set, meaning the hosts are the alternate addresses on the external network. A DNS SRV record that the config
        /// does not list can name a host that left the cluster, and this step does not try it.
        /// </remarks>
        public Task ReloadAsync(IEnumerable<BucketBase> buckets, BucketConfig clusterConfig,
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
        public async Task ReloadAsync(IEnumerable<BucketBase> buckets, IReadOnlyList<HostEndpointWithPort> hosts)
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
        public async Task ReloadAsync(BucketBase bucket, IReadOnlyList<HostEndpointWithPort> hosts)
        {
            if (bucket.BucketType != BucketType.Couchbase)
            {
                _logger.LogDebug("Bootstrapping: the rebootstrap does not reload {bucketType} bucket {name}.",
                    bucket.BucketType.GetDescription(), _redactor.MetaData(bucket.Name));
                return;
            }

            // Read once, because the property throws after the context is disposed.
            var token = _getContextToken();
            foreach (var host in hosts)
            {
                if (_isDisposed() || bucket.Disposed)
                {
                    return;
                }

                if (await TryReloadAsync(bucket, host, token).ConfigureAwait(false))
                {
                    return;
                }
            }

            if (!_isDisposed() && !bucket.Disposed)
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
                var config = await node.GetClusterMap(cancellationToken: token).ConfigureAwait(false);
                if (config is null)
                {
                    _logger.LogInformation("Bootstrapping: host {host} returned no config of bucket {name}.",
                        _redactor.SystemData(host), _redactor.MetaData(bucket.Name));
                    return false;
                }

                if (config.Equals(bucket.CurrentConfig))
                {
                    return true;
                }

                config.IgnoreRev = true;

                // The forced config can come from a cluster with lower revisions behind the same DNS name. A push from
                // that cluster can then be at or below a version that the old cluster pushed, and it must still be fetched.
                bucket.Refresher?.ForgetPushedVersions();
                await bucket.ConfigUpdatedAsync(config).ConfigureAwait(false);

                if (ReferenceEquals(bucket.CurrentConfig, config))
                {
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
