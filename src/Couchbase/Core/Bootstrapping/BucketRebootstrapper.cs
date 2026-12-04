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
    /// The rebootstrap starts because the connections of the bucket returned no config, so the fetch uses a new
    /// node, never a node of the bucket. Such a node opens a full pool, and it is disposed after the fetch. The
    /// rebootstrap never disposes the bucket.
    /// </remarks>
    internal sealed class BucketRebootstrapper
    {
        private readonly ClusterContext _context;
        private readonly IClusterNodeFactory _clusterNodeFactory;
        private readonly ILogger _logger;
        private readonly Redactor _redactor;

        public BucketRebootstrapper(ClusterContext context, IClusterNodeFactory clusterNodeFactory, ILogger logger,
            Redactor redactor)
        {
            _context = context;
            _clusterNodeFactory = clusterNodeFactory;
            _logger = logger;
            _redactor = redactor;
        }

        /// <summary>
        /// Reloads the config of each open Couchbase bucket from the KV nodes of the cluster config that the
        /// rebootstrap fetched, with the host that returned it first. A bucket that no host serves keeps its config,
        /// and the other buckets are still reloaded.
        /// </summary>
        /// <remarks>
        /// The config is the one that the rebootstrap fetched, not the config that the context holds, because a late
        /// config of the old cluster can replace that meanwhile. The config has its network set, so on the external
        /// network the hosts are the alternate addresses. A DNS SRV record that the config does not list is not tried,
        /// as it can be a host that left the cluster.
        /// </remarks>
        public async Task ReloadAsync(IEnumerable<BucketBase> buckets, BucketConfig clusterConfig,
            HostEndpointWithPort answered)
        {
            var hosts = clusterConfig.GetBootstrapEndpoints(_context.ClusterOptions.EnableTls).ToList();
            if (hosts.Remove(answered))
            {
                hosts.Insert(0, answered);
            }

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
            var token = _context.CancellationToken;
            foreach (var host in hosts)
            {
                if (_context.IsDisposed || bucket.Disposed)
                {
                    return;
                }

                if (await TryReloadAsync(bucket, host, token).ConfigureAwait(false))
                {
                    return;
                }
            }

            if (!_context.IsDisposed && !bucket.Disposed)
            {
                _logger.LogWarning("Bootstrapping: no host returned the config of bucket {name}, so it keeps its config " +
                                   "until the next rebootstrap.", _redactor.MetaData(bucket.Name));
            }
        }

        /// <summary>
        /// Fetches the config of the bucket on a new node at the host and forces it on the bucket. Returns true when the
        /// bucket then holds the fetched config, or already held an equal one.
        /// </summary>
        /// <remarks>
        /// The bucket drops a config equal to its own also when it is forced, which is the common case on a healthy
        /// cluster. It also drops a config with no vBucket map, and keeps its config when the apply fails. In both cases
        /// the next host is tried.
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

                var current = bucket.CurrentConfig;
                config.IgnoreRev = true;

                // The forced config can come from a cluster with lower revisions behind the same DNS name, so a push
                // from that cluster must not be skipped as at or below a version the old cluster pushed.
                (bucket as CouchbaseBucket)?.ConfigRefresher.ForgetPushedVersions();
                await bucket.ConfigUpdatedAsync(config).ConfigureAwait(false);

                if (ReferenceEquals(bucket.CurrentConfig, config))
                {
                    _context.UpdateAppTelemetryConfig(config);
                    return true;
                }

                if (config.Equals(current))
                {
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
