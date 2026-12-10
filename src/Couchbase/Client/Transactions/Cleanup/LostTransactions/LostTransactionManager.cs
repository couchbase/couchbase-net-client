#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.KeyValue;
using Couchbase.Client.Transactions.DataAccess;
using Couchbase.Client.Transactions.Internal.Test;
using Couchbase.Client.Transactions.Support;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Couchbase.Client.Transactions.Cleanup.LostTransactions
{
    internal interface ILostTransactionManager : IAsyncDisposable
    {
        // TODO: When we implement ExtCustomMetadataCollection, we'll need an overload that handles that
        Task StartAsync(CancellationToken token);
    }

    internal class LostTransactionManager : IAsyncDisposable
    {
        private readonly ILogger<LostTransactionManager> _logger;
        private readonly ILoggerFactory _loggerFactory;

        // Why Lazy<T> and not just T?  Turns out, we _never_ want our function which creates a
        // PerCollectionCleaner to be called more than once for the same key.  GetOrAdd actually calls the
        // generating function for the value under contention when it doesn't actually end up doing an insert
        // because someone else got there first.   The Lazy<T> insures the actual initialization of the lazy is
        // only done once.   You can see tests fail when this isn't the case.
        //
        // This must be an instance field, not static: one LostTransactionManager exists per Cluster (see
        // Transactions.cs), and DisposeAsync() below tears down every PerCollectionCleaner in this dictionary.
        // A static dictionary made that cross-instance: closing any one Cluster's Transactions (e.g. a
        // short-lived connection opened just to run a test) would GetOrAdd-reuse another still-open Cluster's
        // cleaner for a shared keyspace, then dispose it and remove its client record out from under that
        // other, still-active Cluster - silently killing its lost cleanup with no error anywhere. This is
        // exactly the mechanism behind lost-cleanup entries that are never picked up despite the cleaner
        // logging clean, complete passes throughout.
        private readonly ConcurrentDictionary<Keyspace, Lazy<PerCollectionCleaner>>
            _collectionsToClean = new();

        private readonly ICluster _cluster;
        private readonly Redactor _redactor;
        private readonly TimeSpan _cleanupWindow;
        private readonly TimeSpan? _keyValueTimeout;
        private readonly CancellationTokenSource _overallCancellation = new();
        private readonly TimeProvider _timeProvider;

        public string ClientUuid { get; }
        public ICleanupTestHooks TestHooks { get; set; } = DefaultCleanupTestHooks.Instance;
        public List<Keyspace> CollectionsBeingCleaned => _collectionsToClean.Keys.ToList();

        public void AddCollection(ICouchbaseCollection collection)
        {
            // we need to add _only_ if the collection isn't already being cleaned...
            _logger.LogInformation("AddCollection called, currently cleaning {count} collections",
                _collectionsToClean.Count);
            // We already hold a live collection here, so seed the cache to avoid re-resolving.
            // Force the lazy's Value so the cleaner is actually created.
            var keyspace = new Keyspace(collection);
            _ = _collectionsToClean.GetOrAdd(keyspace,
                ks => new Lazy<PerCollectionCleaner>(() => CleanerForCollection(ks, resolved: collection))).Value;
        }

        // Register a configured collection by keyspace; the collection resolves lazily on the cleaner's
        // loop. Synchronous — no resolution, no blocking.
        private void RegisterCollection(Keyspace keyspace)
        {
            _ = _collectionsToClean.GetOrAdd(keyspace,
                ks => new Lazy<PerCollectionCleaner>(() => CleanerForCollection(ks))).Value;
        }

        internal LostTransactionManager(ICluster cluster, ILoggerFactory loggerFactory, TimeSpan cleanupWindow, TimeSpan? keyValueTimeout, string? clientUuid = null, List<Keyspace>? collections = null, TimeProvider? timeProvider = null, Redactor? redactor = null)
        {
            ClientUuid = clientUuid ?? Guid.NewGuid().ToString();
            _logger = loggerFactory.CreateLogger<LostTransactionManager>();
            _loggerFactory = loggerFactory;
            _cluster = cluster;
            _redactor = redactor ?? new Redactor(RedactionLevel.None);
            _cleanupWindow = cleanupWindow;
            _keyValueTimeout = keyValueTimeout;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _logger.LogDebug("Starting LostTransactionManager");

            // No configured collections: nothing to register up front (the common no-transactions case).
            if (collections is null or { Count: 0 }) return;

            // Register configured collections synchronously by keyspace; each resolves lazily on its
            // cleaner's loop (no blocking).
            foreach (var keyspace in collections)
            {
                _logger.LogDebug("Registering configured cleanup collection {keyspace}", _redactor.MetaData(keyspace));
                RegisterCollection(keyspace);
            }
            _logger.LogDebug("LostTransactionManager {clientUuid} started with {count} collections to be cleaned",
                ClientUuid, _collectionsToClean.Count);
        }

        public void Start()
        {

        }

        public async ValueTask DisposeAsync()
        {
            _logger.LogDebug("LostTransactionManager being disposed");
            _overallCancellation.Cancel();
            await RemoveClientEntries().CAF();
            _logger.LogDebug("LostTransactionManager disposed");
        }

        private async Task RemoveClientEntries()
        {

            while (!_collectionsToClean.IsEmpty)
            {
                var buckets = _collectionsToClean.ToArray();
                List<Task> disposeTasks = new();
                // populate disposeTasks with all the DisposeAsync tasks first.
                foreach (var bkt in buckets)
                {
                    _logger.LogDebug("Shutting down cleaner for '{bkt}'", _redactor.MetaData(bkt.Key));
                    disposeTasks.Add(bkt.Value.Value.DisposeAsync().AsTask());
                }
                try
                {
                    // now wait for them to all be done....
                    _logger.LogDebug("Waiting for {count} PerCollectionCleaner tasks to complete", disposeTasks.Count);
                    await Task.WhenAll(disposeTasks).CAF();
                    _logger.LogDebug("All cleanup tasks completed");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Error while shutting down lost transaction cleanup : {ex}", ex);
                }
                finally
                {
                    // now remove them from the CollectionsToClean Dictionary.
                    foreach (var bkt in buckets)
                    {
                        var success = _collectionsToClean.TryRemove(bkt.Key, out _);
                        _logger.LogDebug(
                            "Removed cleaner '{bkt}' from collections to clean {status}", _redactor.MetaData(bkt.Key),
                            success ? "successfully" : "unsuccessfully");
                    }
                }
            }
            _logger.LogDebug("Client entries all removed.");
        }

        private PerCollectionCleaner CleanerForCollection(Keyspace keyspace, ICouchbaseCollection? resolved = null)
        {
            _logger.LogDebug("New cleaner for {collection}", _redactor.MetaData(keyspace));
            var repository = new CleanerRepository(keyspace, _cluster, _keyValueTimeout, resolved);
            var cleaner = new Cleaner(_cluster, _keyValueTimeout, _loggerFactory, creatorName: nameof(LostTransactionManager));
            var perCollectionCleaner = new PerCollectionCleaner(ClientUuid, cleaner, repository, _cleanupWindow, _loggerFactory, onCollectionNotFound: RemoveFromCleanupSet, timeProvider: _timeProvider, redactor: _redactor) { TestHooks = TestHooks };

            // Started here rather than in the constructor: TestHooks is assigned by the initializer above, and
            // the first cleanup cycle reads it before doing anything else.
            perCollectionCleaner.Start();
            return perCollectionCleaner;
        }

        // Invoked by a PerCollectionCleaner when the server reports its collection as not found; drops the
        // dictionary entry (the cleaner stops its own timer).
        private void RemoveFromCleanupSet(Keyspace keyspace)
        {
            var success = _collectionsToClean.TryRemove(keyspace, out _);
            _logger.LogInformation(
                "Collection {keyspace} reported as not found by server; removed from cleanup set {status}", _redactor.MetaData(keyspace),
                success ? "successfully" : "unsuccessfully");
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
