using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using DnsClient;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Couchbase.Core.Bootstrapping
{
    /// <summary>
    /// Gets the first cluster config. It looks up the DNS SRV records, tries each seed host until one returns a config,
    /// then hands the seed to the topology.
    /// </summary>
    internal sealed class ClusterBootstrap
    {
        private readonly ClusterOptions _clusterOptions;
        private readonly ILogger<ClusterBootstrap> _logger;
        private readonly Redactor _redactor;
        private readonly IClusterNodeFactory _clusterNodeFactory;
        private readonly ClusterTopology _topology;
        private readonly GlobalConfigRefresher _globalConfigRefresher;
        private readonly ClusterLifetime _lifetime;
        private readonly Func<IDnsResolver> _getDnsResolver;
        private readonly Func<List<IClusterNode>> _getAllNodes;
        private readonly Action<BucketConfig> _updateAppTelemetryConfig;
        private readonly Action _subscribeToConfigUpdates;
        private readonly NetworkSelector _networkSelector;

        // True after the first DNS SRV lookup, so the next ones are logged as re-resolutions.
        private bool _lookedUpDnsSrv;

        // True after the WARN about the record name of the other service, so it is logged once.
        private bool _warnedOtherService;

        internal ClusterBootstrap(ClusterOptions clusterOptions, ClusterLifetime lifetime,
            Func<IDnsResolver> getDnsResolver, IClusterNodeFactory clusterNodeFactory, ClusterTopology topology,
            GlobalConfigRefresher globalConfigRefresher, Func<List<IClusterNode>> getAllNodes,
            Action<BucketConfig> updateAppTelemetryConfig, Action subscribeToConfigUpdates,
            NetworkSelector networkSelector, ILogger<ClusterBootstrap> logger, Redactor redactor)
        {
            _networkSelector = networkSelector;
            _clusterOptions = clusterOptions;
            _lifetime = lifetime;
            _getDnsResolver = getDnsResolver;
            _clusterNodeFactory = clusterNodeFactory;
            _topology = topology;
            _globalConfigRefresher = globalConfigRefresher;
            _getAllNodes = getAllNodes;
            _updateAppTelemetryConfig = updateAppTelemetryConfig;
            _subscribeToConfigUpdates = subscribeToConfigUpdates;
            _logger = logger;
            _redactor = redactor;
        }

        /// <summary>
        /// Bootstraps the cluster from the hosts of the connection string, or from the DNS SRV records.
        /// </summary>
        /// <param name="rebootstrap">True when a bootstrap ran before. When this run also gets DNS SRV records, the
        /// records can lead to another cluster, and the SDK picks the network again on the config of the seed.</param>
        /// <param name="cancellationToken">Cancels the bootstrap.</param>
        /// <returns>The cluster config that the bootstrap stored and the host that returned it, or null when it stored
        /// none, as with a server before 6.5.</returns>
        internal async Task<(BucketConfig Config, HostEndpointWithPort Host)?> RunAsync(bool rebootstrap,
            CancellationToken cancellationToken)
        {
            if (_clusterOptions.ConnectionStringValue == null)
            {
                ThrowHelper.ThrowInvalidOperationException("ConnectionString has not been set.");
            }

            // Read once, because the read throws after the context is disposed and a seed would then miss its cleanup.
            var contextToken = _lifetime.CancellationToken;

            // Combine the input CancellationToken with the Dispose token, we'll cancel if either is triggered
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(contextToken, cancellationToken);

            try
            {
                bool bootstrappedFromDnsSrv = false;
                if (_clusterOptions.ConnectionStringValue.IsValidDnsSrv())
                {
                    try
                    {
                        // Always try to use DNS SRV to bootstrap if connection string is valid
                        // It can be disabled by returning an empty URI list from IDnsResolver
                        var dnsResolver = _getDnsResolver();

                        //if we have a cached original DNS SRV uri we can use that to bootstrap
                        var bootstrapUri = _clusterOptions.ConnectionStringValue.IsDnsSrv
                            ? _clusterOptions.ConnectionStringValue.DnsSrvUri
                            : _clusterOptions.ConnectionStringValue.GetDnsBootStrapUri();

                        var lookup = await DnsSrvLookup.LookupAsync(dnsResolver, bootstrapUri, cts.Token)
                            .ConfigureAwait(false);
                        if (lookup is not null)
                        {
                            var connectionString = _clusterOptions.ConnectionStringValue;
                            DnsSrvLog.Log(_logger, _redactor, bootstrapUri.Host, lookup, _lookedUpDnsSrv,
                                connectionString.IsDnsSrv ? connectionString.Hosts.ToList() : null);
                            if (!_warnedOtherService)
                            {
                                _warnedOtherService = DnsSrvLog.WarnIfOtherService(_logger, _redactor,
                                    bootstrapUri.Host, lookup, _clusterOptions.EffectiveEnableTls);
                            }

                            _lookedUpDnsSrv = true;

                            if (lookup.Targets.Count > 0)
                            {
                                _clusterOptions.ConnectionStringValue =
                                    new ConnectionString(connectionString, lookup.Targets, true, bootstrapUri);
                                bootstrappedFromDnsSrv = true;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // Don't trap OperationCanceledException if the caller requested cancellation
                        throw;
                    }
                    catch (DnsResponseException) when (cancellationToken.IsCancellationRequested)
                    {
                        // DnsClient wraps OperationCanceledException in a DnsResponseException
                        throw new OperationCanceledException(cancellationToken);
                    }
                    catch (Exception) when (contextToken.IsCancellationRequested)
                    {
                        // The cluster closed during the lookup, which is no problem to report.
                    }
                    catch (Exception exception)
                    {
                        // The lookup gives its own failures as an outcome, so this is unexpected.
                        _logger.LogWarning(exception, "The DNS SRV lookup could not complete, so the SDK uses the hosts of the connection string.");
                    }
                }

                //defer throwing exceptions until all nodes have been tried.
                //if this is non null that means and we haven't bootstrapped
                //then bootstrapping has failed and we can throw the agg exception
                List<ExceptionDispatchInfo> exceptions = null;
                BucketConfig config = null;
                (BucketConfig Config, HostEndpointWithPort Host)? stored = null;

                //Try to bootstrap each node in the servers list - either from DNS-SRV lookup or from client configuration
                foreach (var server in _clusterOptions.ConnectionStringValue.GetBootstrapEndpoints(_clusterOptions
                             .EnableTls))
                {
                    IClusterNode node = null;
                    try
                    {
                        cts.Token.ThrowIfCancellationRequested();

                        _logger.LogDebug("Bootstrapping: global bootstrapping with node {server}", server);
                        node = await _clusterNodeFactory
                            .CreateAndConnectAsync(server, cts.Token)
                            .ConfigureAwait(false);

                        config = rebootstrap && bootstrappedFromDnsSrv
                            ? await node.GetClusterMapAndPickNetwork(cts.Token).ConfigureAwait(false)
                            : await node.GetClusterMap(cancellationToken: cts.Token).ConfigureAwait(false);
                        if (config is null)
                        {
                            // The selector ignored the config, as no node has an address on the picked network.
                            throw _networkSelector.CreateConfigIgnoredException(server);
                        }

                        // Pushes and node views seen before can come from an older cluster behind the same DNS name.
                        _globalConfigRefresher.ForgetPushedVersions();
                        foreach (var existingNode in _getAllNodes())
                        {
                            existingNode.ForgetNodesAdapterVersion();
                        }
                        config.Name = BucketConfig.GlobalBucketName;

                        // Bootstrap replaces both, so a DNS SRV move to a cluster with lower revisions takes effect.
                        await _topology.StoreBootstrapConfigAsync(config).ConfigureAwait(false);

                        stored = (config, server);
                        _updateAppTelemetryConfig(config);

                        // A server with no cluster config never gets here, so nothing polls for one.
                        _globalConfigRefresher.Start();

                        // The seed is connected to a DNS SRV record, which can differ from the address of the node
                        // on the picked network, so the seed is dropped and the topology connects to that address.
                        if (bootstrappedFromDnsSrv && config.NetworkResolution != NetworkResolution.Default)
                        {
                            node.Dispose(KvConnectionEnding.Closed("reconnecting to the alternate address"));
                            node = null;
                        }

                        //ignore the exceptions since at least one node bootstrapped
                        exceptions?.Clear();
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // Don't trap OperationCanceledException if the caller requested cancellation
                        node?.Dispose();
                        throw;
                    }
                    catch (Exception e)
                    {
                        if (e is CouchbaseException cbe && cbe.Context is KeyValueErrorContext ctx)
                        {
                            if (ctx.Status == ResponseStatus.BucketNotConnected)
                            {
                                _topology.AddNode(node); //GCCCP is not supported - pre-6.5 server fall back to CCCP like SDK 2
                                return null;
                            }
                        }

                        // The pool of a seed keeps reconnecting until it is disposed.
                        node?.Dispose();

                        // something else failed, try the next hostname
                        _logger.LogDebug(e,
                            "Bootstrapping: attempted global bootstrapping on endpoint {endpoint} has failed.",
                            server);

                        //hold on to the exception to create agg exception if none complete.
                        (exceptions ??= []).Add(ExceptionDispatchInfo.Capture(e));

                        //skip to next endpoint and try again
                        continue;
                    }

                    try
                    {
                        //Server is 6.5 and greater and supports GC3P. The other cluster nodes join at once and connect
                        //in the background. The seed is connected, so only a dispose stops this step, not the caller.
                        await _topology.AddBootstrapNodesAsync(node, contextToken).ConfigureAwait(false);
                        return (config, server);
                    }
                    catch (Exception e)
                    {
                        _logger.LogDebug(e,
                            "Bootstrapping: attempted global bootstrapping on endpoint {endpoint} has failed.",
                            _redactor.MetaData(server));
                    }
                }

                if (exceptions is { Count: > 0 })
                {
                    //for backwards compatibility return an auth exception if one exists (logs will show others).
                    var authException = exceptions.FirstOrDefault(
                        static e => e.SourceException.GetType() == typeof(AuthenticationFailureException));

                    authException?.Throw();

                    //Not an auth exception but still cannot bootstrap so return all the exceptions
                    throw new AggregateException("Bootstrapping has failed!",
                        exceptions.Select(static p => p.SourceException));
                }

                return stored;
            }
            finally
            {
                //subscribe for config updates
                _subscribeToConfigUpdates();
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
