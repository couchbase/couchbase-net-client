using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.Collections;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Sharding;
using Couchbase.Core.Utils;
using Couchbase.KeyValue;
using Couchbase.KeyValue.RangeScan;
using Couchbase.Management.Collections;
using Couchbase.Management.Views;
using Couchbase.Utils;
using Couchbase.Views;
using Microsoft.Extensions.Logging;
using JsonSerializer = System.Text.Json.JsonSerializer;

#nullable enable

namespace Couchbase
{
    internal sealed class CouchbaseBucket : BucketBase
    {
        private readonly IVBucketKeyMapperFactory _vBucketKeyMapperFactory;
#pragma warning disable CS0618 // Type or member is obsolete
        private readonly LazyService<IViewClient> _viewClientLazy;
#pragma warning restore CS0618 // Type or member is obsolete
#pragma warning disable CS0618 // Type or member is obsolete
        private readonly LazyService<IViewIndexManagerFactory> _viewManagerLazy;
#pragma warning restore CS0618 // Type or member is obsolete
        private readonly LazyService<ICollectionManagerFactory> _collectionManagerLazy;
        private readonly SemaphoreSlim _configMutex = new(1, 1);
        private readonly TimeProvider _timeProvider;

        // It isn't imperative that race conditions accessing these fields the first time must
        // always return the same singleton. In the unlikely event two threads access them the
        // first time simultaneously one may receive a temporary extra instance but that's okay.
#pragma warning disable CS0618 // Type or member is obsolete
        private IViewIndexManager? _viewIndexManager;
#pragma warning restore CS0618 // Type or member is obsolete
        private ICouchbaseCollectionManager? _collectionManager;

        private volatile int _disposed;

        internal CouchbaseBucket(string name, ClusterContext context, IScopeFactory scopeFactory, IRetryOrchestrator retryOrchestrator,
            IVBucketKeyMapperFactory vBucketKeyMapperFactory, ILogger<CouchbaseBucket> logger, Redactor redactor,
            IRequestTracer tracer, IOperationConfigurator operationConfigurator, IRetryStrategy retryStrategy, BucketConfig config, IConfigRefresherFactory configRefresherFactory)
            : base(name, context, scopeFactory, retryOrchestrator, logger, redactor, tracer, operationConfigurator, retryStrategy, config)
        {
            _vBucketKeyMapperFactory = vBucketKeyMapperFactory ?? throw new ArgumentNullException(nameof(vBucketKeyMapperFactory));

#pragma warning disable CS0618 // Type or member is obsolete
            _viewClientLazy = new LazyService<IViewClient>(context.ServiceProvider);
#pragma warning restore CS0618 // Type or member is obsolete
#pragma warning disable CS0618 // Type or member is obsolete
            _viewManagerLazy = new LazyService<IViewIndexManagerFactory>(context.ServiceProvider);
#pragma warning restore CS0618 // Type or member is obsolete
            _collectionManagerLazy = new LazyService<ICollectionManagerFactory>(context.ServiceProvider);
            _timeProvider = context.ServiceProvider.GetRequiredService<TimeProvider>();
            ConfigRefresher = configRefresherFactory.CreateBucketRefresher(this);
        }

        /// <summary>
        /// Keeps <see cref="BucketBase.CurrentConfig"/> up to date over KV.
        /// </summary>
        internal BucketConfigRefresher ConfigRefresher { get; }

        /// <inheritdoc />
        internal override BucketConfigRefresher? Refresher => ConfigRefresher;

        [Obsolete("The View service has been deprecated use the Query service instead.")]
        public override IViewIndexManager ViewIndexes =>
            _viewIndexManager ??= _viewManagerLazy.GetValueOrThrow().Create(Name);

        /// <summary>
        /// The Collection Management API.
        /// </summary>
        /// <remarks>Volatile</remarks>
        public override ICouchbaseCollectionManager Collections =>
            _collectionManager ??= _collectionManagerLazy.GetValueOrThrow().Create(this);

        public override async Task ConfigUpdatedAsync(BucketConfig newConfig)
        {
            // Drop configs of other buckets, and versions that are not newer, before waiting on the mutex.
            if (!newConfig.HasConfigChanges(CurrentConfig, Name))
            {
                return;
            }

            // Before 7.6.2 the server can send the config of a new bucket before it has a vbucket map (MB-60405).
            // Keep the current config and key mapper. The next config has the map.
            if (!newConfig.HasVBucketMap())
            {
                Logger.LogInformation(LoggingEvents.ConfigEvent,
                    "Encountered bucket config with empty VBucketMap for rev#{revision} on {bucketName}, dropping it",
                    newConfig.ConfigVersion, Redactor.MetaData(Name));
                return;
            }

            using var cts = _timeProvider.CreateCancellationTokenSource(Context.ClusterOptions.ConfigUpdatingTimeout);
            await _configMutex.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                // Another call can apply a config while this one waits, so this check decides.
                var current = ConfigSnapshot;
                if (!newConfig.HasConfigChanges(current.Config, Name))
                {
                    return;
                }

                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(
                        "Processing cluster map for #rev{revision} on {bucketName} - old rev#{oldRevision}",
                        newConfig.ConfigVersion, Redactor.MetaData(Name), current.Config?.ConfigVersion);
                }

                // Every accepted config updates the nodes, so no port or address change is missed.
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(LoggingEvents.ConfigEvent,
                        "Updating cluster nodes for rev#{revision} on {bucketName}",
                        newConfig.ConfigVersion, Redactor.MetaData(Name));
                }
                await Context.ProcessClusterMapAsync(this, newConfig).ConfigureAwait(false);

                // The key mapper reads only the config, so a node change alone needs no new one.
                IKeyMapper? newKeymapper = null;
                if (newConfig.HasVBucketMapChanged(current.Config) || newConfig.IgnoreRev)
                {
                    if (Logger.IsEnabled(LogLevel.Debug))
                    {
                        Logger.LogDebug(LoggingEvents.ConfigEvent,
                            "Updating VB key mapper for rev#{revision} on {bucketName}",
                            newConfig.ConfigVersion, Redactor.MetaData(Name));
                    }

                    newKeymapper = _vBucketKeyMapperFactory.Create(newConfig);
                }

                // Every accepted config is stored, also with the same nodes and map, for its rev, caps and server groups.
                // It is stored last, so a failed apply keeps the old config and the same version is tried again.
                // The key mapper of an unchanged vBucket server map stays valid for the new config.
                ConfigSnapshot = new ConfigSnapshot(newConfig, newKeymapper ?? ConfigSnapshot.KeyMapper);
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(LoggingEvents.ConfigEvent,
                        "Current revision for {bucketName} is rev#{revision}", Redactor.MetaData(Name),
                        newConfig.ConfigVersion);
                }

                // Only a new map can change the forward map, which sets the poll interval.
                if (newKeymapper is not null)
                {
                    ConfigRefresher.Reschedule();
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(LoggingEvents.ConfigEvent, ex, "Error processing cluster map rev#{config}",
                    newConfig.ConfigVersion);
            }
            finally
            {
                _configMutex.Release();
            }
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug(LoggingEvents.ConfigEvent, "The last pushed revision for {bucketName} is rev#{revision}",
                    Redactor.MetaData(Name), CurrentConfig?.ConfigVersion);
            }
        }

        public override async Task ForceConfigUpdateAsync()
        {
            // A node with no connection fails the fetch at once, so it is the last choice.
            var nodes = Nodes.Snapshot();
            var configNode = nodes.RandomOrDefault(static x => x.HasKv && x.ConnectionPool.HasConnection())
                             ?? nodes.RandomOrDefault(static x => x.HasKv);
            if (configNode is not null)
            {
                try
                {
                    var config = await configNode.GetBucketConfig(CurrentConfig?.ConfigVersion).ConfigureAwait(false);
                    Context.PublishConfig(config);
                }
                catch (Exception ex)
                {
                    // Best effort. The operation that asked for it goes on to its retry.
                    Logger.LogDebug(LoggingEvents.ConfigEvent, ex, "Forcing a config update of {name} failed.",
                        Redactor.MetaData(Name));
                }
            }
        }

        //TODO move Uri storage to ClusterNode - IBucket owns BucketConfig though
        private Uri GetViewUri()
        {
            var clusterNode = Context.GetRandomNodeForService(ServiceType.Views, Name);
            if (clusterNode?.ViewsUri == null)
            {
                throw new ServiceMissingException("Views Service cannot be located.");
            }
            return clusterNode.ViewsUri;
        }

        /// <inheritdoc />
        [Obsolete("The View service has been deprecated use the Query service instead.")]
        public override async Task<IViewResult<TKey, TValue>> ViewQueryAsync<TKey, TValue>(string designDocument, string viewName, ViewOptions? options = null)
        {
            options ??= new ViewOptions();
            // create old style query
            var query = new ViewQuery(GetViewUri().ToString())
            {
                UseSsl = Context.ClusterOptions.EffectiveEnableTls
            };

            //Normalize to new naming convention for public API RFC#51
            var staleState = StaleState.None;
            if (options.ScanConsistencyValue == ViewScanConsistency.RequestPlus)
            {
                staleState = StaleState.False;
            }
            if (options.ScanConsistencyValue == ViewScanConsistency.UpdateAfter)
            {
                staleState = StaleState.UpdateAfter;
            }
            if (options.ScanConsistencyValue == ViewScanConsistency.NotBounded)
            {
                staleState = StaleState.Ok;
            }

            query.Bucket(Name);
            query.From(designDocument, viewName);
            query.Stale(staleState);
            query.Limit(options.LimitValue);
            query.Skip(options.SkipValue);
            query.StartKey(options.StartKeyValue);
            query.StartKeyDocId(options.StartKeyDocIdValue);
            query.EndKey(options.EndKeyValue);
            query.EndKeyDocId(options.EndKeyDocIdValue);
            query.InclusiveEnd(options.InclusiveEndValue);
            query.Group(options.GroupValue);
            query.GroupLevel(options.GroupLevelValue);
            query.Key(options.KeyValue);
            query.Keys(options.KeysValue);
            query.Reduce(options.ReduceValue);
            query.Development(options.DevelopmentValue);
            query.Debug(options.DebugValue);
            query.Namespace(options.NamespaceValue);
            query.OnError(options.OnErrorValue == ViewErrorMode.Stop);
            query.Timeout = options.TimeoutValue ?? Context.ClusterOptions.ViewTimeout;
            query.Serializer = options.SerializerValue;
            query.RetryStrategy = options.RetryStrategyValue ?? RetryStrategy;
            query.ExpectedErrorType = options.ExpectedErrorValue;
            query.RequestSpan(options.RequestSpanValue);

            if (options.ViewOrderingValue == ViewOrdering.Decesending)
            {
                query.Desc();
            }
            else
            {
                query.Asc();
            }

            if (options.FullSetValue.HasValue && options.FullSetValue.Value)
            {
                query.FullSet();
            }

            foreach (var kvp in options.RawParameters)
            {
                query.Raw(kvp.Key, kvp.Value);
            }

            async Task<IViewResult<TKey, TValue>> Func()
            {
                var client1 = _viewClientLazy.GetValueOrThrow();
                return await client1.ExecuteAsync<TKey, TValue>(query).ConfigureAwait(false);
            }

            return await RetryOrchestrator.RetryAsync(Func, query).ConfigureAwait(false);
        }

        // Runs on every dispatch so a retry uses the latest vBucket map.
        private short SelectReplica(GetReplicaStrategy strategy, VBucket vBucket, IOperation op)
        {
            try
            {
                return strategy.SelectReplica(vBucket.Replicas, vBucket.NumReplicas, vBucket.ServerCount);
            }
            catch (KeyValueException e) when (e.Context is null)
            {
                e.Context = new KeyValueErrorContext
                {
                    BucketName = Name,
                    ClientContextId = op.Opaque.ToStringInvariant(),
                    DocumentKey = op.Key,
                    Status = ResponseStatus.None,
                    CollectionName = op.CName,
                    ScopeName = op.SName,
                    OpCode = op.OpCode,
                    DispatchedFrom = op.LastDispatchedFrom,
                    DispatchedTo = op.LastDispatchedTo,
                    RetryReasons = op.RetryReasons
                };
                throw;
            }
        }

        internal override async Task<ResponseStatus> SendAsync(IOperation op, CancellationTokenPair tokenPair)
        {
            // One snapshot, so the config version stamped on the op is the one its key was mapped with.
            var snapshot = ConfigSnapshot;
            var keyMapper = snapshot.KeyMapper;
            if (keyMapper == null) ThrowHelper.ThrowInvalidOperationException($"Bucket {Name} is not bootstrapped.");

            if (op.RequiresVBucketId)
            {
                VBucket vBucket = MapVBucket(keyMapper, op, snapshot.Config?.ConfigVersion);

                HostEndpointWithPort? endPoint;
                if (op.ReplicaStrategy is { } strategy)
                {
                    endPoint = vBucket.LocateReplica(SelectReplica(strategy, vBucket, op));
                }
                else if (op.ReplicaIdx is { } replicaNumber and >= 0)
                {
                    // With no node at that chain position the send throws below and the op is retried.
                    var server = vBucket.ReplicaServerIndex(replicaNumber);
                    endPoint = server >= 0 ? vBucket.LocateReplica(server) : null;
                }
                else
                {
                    endPoint = vBucket.LocatePrimary();
                }

                op.VBucketId = vBucket.Index;
                op.ConfigVersion = snapshot.Config?.ConfigVersion;

                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(
                        "Mapping op {OpCode} to {Endpoint} for key {Key} and opaque {Opaque} using configVersion: {ConfigVersion}",
                        op.OpCode, Redactor.SystemData(endPoint), Redactor.OperationKey(op), op.Opaque, vBucket.ToString());
                }

                if (Nodes.TryGet(endPoint.GetValueOrDefault(), out var clusterNode))
                {
                    var status = await clusterNode.SendAsync(op, tokenPair).ConfigureAwait(false);
                    if (status == ResponseStatus.VBucketBelongsToAnotherServer)
                    {
                        op.NotMyVBucketConfigVersion = snapshot.Config?.ConfigVersion;
                    }
                    return status;
                }

                //We could not find a candidate node to send so put into the retry queue
                //its likely were between cluster map updates and we'll try again later
                throw new NodeNotAvailableException(
                    $"Cannot find a Couchbase Server node for {endPoint}.");
            }

            //Send CID request only to nodes in the VBucketMap
            if (op is GetCid getCid)
            {
                var key = getCid.CoerceKey;
                var vBucket = (VBucket)keyMapper.MapKey(key);
                var endPoint = vBucket.LocatePrimary();

                if (Nodes.TryGet(endPoint.GetValueOrDefault(), out var clusterNode))
                {
                    return await clusterNode.SendAsync(op, tokenPair).ConfigureAwait(false);
                }

                //We could not find a candidate node to send so put into the retry queue
                //its likely were between cluster map updates and we'll try again later
                throw new NodeNotAvailableException(
                    $"Cannot find a Couchbase Server node for {endPoint}.");
            }

            //Make sure we use a node with the data service
            var node = Nodes.RandomOrDefault(static x => x.HasKv);
            if (node == null)
                throw new NodeNotAvailableException(
                    $"Cannot find a Couchbase Server node for executing {op.GetType()}.");

            return await node.SendAsync(op, tokenPair).ConfigureAwait(false);
        }

        private static VBucket MapVBucket(IKeyMapper keyMapper, IOperation op, ConfigVersion? configVersion)
        {
            if (!(op is IPreMappedVBucketOperation preMappedOp))
            {
                // for normal, non-management ops, use the Key to lookup the VBucketId.
                var vBucket = (VBucket)keyMapper.MapKey(op.EncodedKey);

                if (op.NotMyVBucketConfigVersion is { } refusedVersion)
                {
                    var forward = keyMapper is VBucketKeyMapper vkm && vkm.TryGetForwardVBucket(vBucket.Index, out var f)
                        ? (VBucket)f
                        : null;
                    vBucket = NotMyVBucketRetry.Select(vBucket, forward, refusedVersion, configVersion,
                        op.ReplicaStrategy, op.ReplicaIdx);
                }

                return vBucket;
            }

            if (preMappedOp.VBucketId.HasValue)
            {
                // RangeScan ops do not have the Key set, so look up the vBucket directly from the ID
                var vkm = (VBucketKeyMapper)keyMapper;
                return (VBucket)vkm[preMappedOp.VBucketId.Value];
            }

            throw new InvalidOperationException("Could not map VBucket using Key or VBucketId");
        }

        internal override async Task BootstrapAsync(IClusterNode node)
        {
            try
            {
                Logger.LogInformation("Bootstrapping: server negotiation started for {name}.", Redactor.MetaData(Name));
                if (SupportsCollections)
                {
                    Manifest = await node.GetManifest().ConfigureAwait(false);
                }

                // Written without _configMutex. Nothing else applies a config yet: the bucket subscribes to the config
                // handler after this method returns, its refresher starts at the end of it, and a rebootstrap reloads
                // only the open buckets. A mutex would not make an earlier write safe either, as this older config
                // would then replace a newer one.
                var config = CurrentConfig!;
                ConfigSnapshot = new ConfigSnapshot(config, _vBucketKeyMapperFactory.Create(config));
                await Context.ProcessClusterMapAsync(this, config).ConfigureAwait(false);

                // The first bucket config does not go through the config handler, so its cluster capabilities and
                // labels are applied here, as it can be newer than the cluster config.
                Context.BucketConfigUpdated(config);

                Logger.LogInformation("Bootstrapping: server negotiation completed for {name}.",
                    Redactor.MetaData(Name));
            }
            catch (CouchbaseException e) when (e.Context is KeyValueErrorContext {Status: ResponseStatus.NotSupported})
            {
                throw new NotSupportedException();
            }

            ConfigRefresher.Start();
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                base.Dispose();
                ConfigRefresher.Dispose();
            }
        }

        public override ValueTask DisposeAsync()
        {
            try
            {
                Dispose();
                return default;
            }
            catch (Exception ex)
            {
                return new ValueTask(Task.FromException(ex));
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
