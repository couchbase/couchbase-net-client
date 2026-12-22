#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Couchbase.KeyValue;
using Couchbase.Client.Transactions.Components;
using Couchbase.Client.Transactions.Config;
using Couchbase.Client.Transactions.DataAccess;
using Couchbase.Client.Transactions.DataModel;
using Couchbase.Client.Transactions.Error;
using Couchbase.Client.Transactions.Internal;
using Couchbase.Client.Transactions.Internal.Test;
using Couchbase.Client.Transactions.LogUtil;
using Couchbase.Client.Transactions.Support;
using Couchbase.Core.IO.Operations;
using Couchbase.Utils;
using Couchbase.Core.IO.Transcoders;
using Microsoft.Extensions.Logging;

namespace Couchbase.Client.Transactions.Cleanup
{
    internal class Cleaner
    {
        public ICleanupTestHooks TestHooks { get; set; } = DefaultCleanupTestHooks.Instance;
        public static readonly Task NothingToDo = Task.CompletedTask;

        private readonly ICluster _cluster;
        private readonly TimeSpan? _keyValueTimeout;
        private readonly string _creatorName;
        private readonly ILogger<Cleaner> _logger;

        public Cleaner(ICluster cluster, TimeSpan? keyValueTimeout, ILoggerFactory loggerFactory, [CallerMemberName] string creatorName = nameof(Cleaner))
        {
            _cluster = cluster;
            _keyValueTimeout = keyValueTimeout;
            _creatorName = creatorName;
            _logger = loggerFactory.CreateLogger<Cleaner>();
        }

        public async Task<TransactionCleanupAttempt> ProcessCleanupRequest(CleanupRequest cleanupRequest, bool isRegular = true)
        {
            if (string.IsNullOrEmpty(cleanupRequest.AtrId))
            {
                throw new ArgumentNullException(nameof(cleanupRequest.AtrId));
            }

            _logger.LogDebug("Cleaner.{creator}: Processing cleanup request: {req}", _creatorName, cleanupRequest);
            try
            {
                await Forwards.ForwardCompatibility.Check(null, Forwards.ForwardCompatibility.CleanupEntry, cleanupRequest.ForwardCompatibility).CAF();
                await CleanupDocs(cleanupRequest).CAF();
                await CleanupAtrEntry(cleanupRequest).CAF();
                return new TransactionCleanupAttempt(
                    Success: true,
                    IsRegular: isRegular,
                    AttemptId: cleanupRequest.AttemptId,
                    AtrId: cleanupRequest.AtrId,
                    AtrBucketName: cleanupRequest.AtrCollection.Scope.Bucket.Name,
                    AtrCollectionName: cleanupRequest.AtrCollection.Name,
                    AtrScopeName: cleanupRequest.AtrCollection.Scope.Name,
                    Request: cleanupRequest,
                    FailureReason: null);
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Cleaner.{creator}: Cleanup Failed for {req}!  Reason: {ex}", _creatorName, cleanupRequest, ex);
                // TODO: publish stream of failed cleanups and their cause.
                return new TransactionCleanupAttempt(
                    Success: false,
                    IsRegular: isRegular,
                    AttemptId: cleanupRequest.AttemptId,
                    AtrId: cleanupRequest.AtrId,
                    AtrBucketName: cleanupRequest.AtrCollection.Scope.Bucket.Name,
                    AtrCollectionName: cleanupRequest.AtrCollection.Name,
                    AtrScopeName: cleanupRequest.AtrCollection.Scope.Name,
                    Request: cleanupRequest,
                    FailureReason: ex);
            }
        }

        private Task CleanupDocs(CleanupRequest cleanupRequest) => cleanupRequest.State switch
        {
            AttemptStates.NOTHING_WRITTEN => NothingToDo,
            AttemptStates.PENDING => NothingToDo,
            AttemptStates.ABORTED => CleanupDocsAborted(cleanupRequest),
            AttemptStates.COMMITTED => CleanupDocsCommitted(cleanupRequest),
            AttemptStates.COMPLETED => NothingToDo,
            AttemptStates.ROLLED_BACK => NothingToDo,
            AttemptStates.UNKNOWN => NothingToDo,
            _ => NothingToDo, // ExtUnknownATRStates
        };

        private async Task CleanupAtrEntry(CleanupRequest cleanupRequest)
        {
            using var logScope = _logger.BeginMethodScope();
            _logger.LogInformation("Cleaning up atr entry: {atr}/{attemptId}", cleanupRequest.AtrId, cleanupRequest.AttemptId);
            try
            {
                await TestHooks.BeforeAtrRemove(cleanupRequest.AtrId).CAF();
                var prefix = $"{TransactionFields.AtrFieldAttempts}.{cleanupRequest.AttemptId}";
                var specs = new List<MutateInSpec>();
                if (cleanupRequest.State == AttemptStates.PENDING)
                {
                    specs.Add(MutateInSpec.Insert(
                        $"{prefix}.{TransactionFields.AtrFieldPendingSentinel}",
                        0, isXattr: true));
                }

                specs.Add(MutateInSpec.Remove(prefix, isXattr: true));

                var mutateResult = await cleanupRequest.AtrCollection.MutateInAsync(cleanupRequest.AtrId, specs,
                    opts => opts.Timeout(_keyValueTimeout)
                                .Durability(cleanupRequest.GetDurabilityLevel())).CAF();

                if (mutateResult?.MutationToken.SequenceNumber != 0)
                {
                    _logger.LogInformation("Attempt {attemptId}: ATR {atr} cleaned up.", cleanupRequest.AttemptId, cleanupRequest.AtrId);
                }
                else
                {
                    _logger.LogWarning("Attempt {attemptId}: ATR {atr} cleanup failed on MutateIn.", cleanupRequest.AttemptId, cleanupRequest.AtrId);
                }
            }
            catch (Exception ex)
            {
                var ec = ex.Classify();
                if (ec == ErrorClass.FailPathNotFound)
                {
                    _logger.LogDebug("PathNotFound by the time cleanup attempted: {atr}/{attemptId}", cleanupRequest.AtrId, cleanupRequest.AttemptId);
                    return;
                }

                _logger.LogWarning("Failed to cleanup ATR {atr}/{attemptId}: {reason}", cleanupRequest.AtrId, cleanupRequest.AttemptId, ex);

                throw;
            }
        }

        private async Task CleanupDocsAborted(CleanupRequest cleanupRequest)
        {
            using var logScope = _logger.BeginMethodScope();
            foreach (var dr in cleanupRequest.InsertedIds)
            {
                await CleanupDoc(dr, requireCrc32ToMatchStaging: false, attemptId: cleanupRequest.AttemptId,
                    perDoc: async (op) =>
                    {
                        await TestHooks.BeforeRemoveDoc(dr.Id).CAF();
                        var collection = await dr.GetCollection(_cluster).CAF();
                        if (op.IsDeleted)
                        {
                            await collection.MutateInAsync(dr.Id, specs =>
                                    specs.Remove(TransactionFields.TransactionInterfacePrefixOnly, isXattr: true),
                                opts => opts.Cas(op.Cas)
                                    .Durability(cleanupRequest.GetDurabilityLevel())
                                    .AccessDeleted(true)
                                    .PreserveTtl(collection.SupportsPreserveTtl())
                                    .Timeout(_keyValueTimeout)).CAF();
                        }
                        else
                        {
                            await collection.RemoveAsync(dr.Id, opts => opts.Cas(op.Cas)
                                .Durability(cleanupRequest.GetDurabilityLevel())
                                .Timeout(_keyValueTimeout)).CAF();
                        }
                    }).CAF();
            }

            var replacedOrRemoved = cleanupRequest.ReplacedIds.Concat(cleanupRequest.RemovedIds);
            foreach (var dr in replacedOrRemoved)
            {
                await CleanupDoc(dr, requireCrc32ToMatchStaging: false, attemptId: cleanupRequest.AttemptId,
                    perDoc: async (op) =>
                    {
                        await TestHooks.BeforeRemoveLinks(dr.Id).CAF();
                        var collection = await dr.GetCollection(_cluster).CAF();
                        await collection.MutateInAsync(dr.Id, specs =>
                                specs.Remove(TransactionFields.TransactionInterfacePrefixOnly, isXattr: true),
                            opts => opts.Cas(op.Cas)
                                .AccessDeleted(true)
                                .PreserveTtl(collection.SupportsPreserveTtl())
                                .Timeout(_keyValueTimeout)).CAF();
                    }).CAF();
            }
        }

        private async Task CleanupDocsCommitted(CleanupRequest cleanupRequest)
        {
            using var logScope = _logger.BeginMethodScope();
            var insertedOrReplaced = cleanupRequest.InsertedIds.Concat(cleanupRequest.ReplacedIds);
            var durabilityLevel = cleanupRequest.GetDurabilityLevel();
            foreach (var dr in insertedOrReplaced)
            {
                await CleanupDoc(dr, requireCrc32ToMatchStaging: true, attemptId: cleanupRequest.AttemptId,
                    perDoc: async (op) =>
                    {
                        await TestHooks.BeforeCommitDoc(dr.Id).CAF();
                        await CommitStagedDoc(op, durabilityLevel).CAF();
                    }).CAF();
            }

            foreach (var dr in cleanupRequest.RemovedIds)
            {
                await CleanupDoc(dr, requireCrc32ToMatchStaging: true, attemptId: cleanupRequest.AttemptId,
                    perDoc: async (op) =>
                    {
                        await TestHooks.BeforeRemoveDocStagedForRemoval(dr.Id).CAF();
                        var collection = await dr.GetCollection(_cluster).CAF();

                        await collection.RemoveAsync(dr.Id, opts => opts.Cas(op.Cas)
                            .Durability(durabilityLevel)
                            .Timeout(_keyValueTimeout)).CAF();
                    }).CAF();
            }
        }

        /// <summary>
        /// Commits one staged insert or replace from a COMMITTED attempt.
        /// </summary>
        /// <remarks>
        /// The staged bytes are written exactly as they were staged, JSON or binary. Decoding and
        /// encoding them again can change the document (number and date formats, for example), and
        /// this cleaner may not have the serializer that staged them.
        /// </remarks>
        internal Task CommitStagedDoc(DocumentLookupResult op, DurabilityLevel durabilityLevel)
        {
            var content = op.StagedContent?.ContentAs<byte[]>()
                ?? throw new InvalidOperationException("The document has no staged content to commit.");
            return UnstageInsertOrRemove(op, content, durabilityLevel);
        }

        private async Task UnstageInsertOrRemove(DocumentLookupResult op, byte[] content,
            DurabilityLevel durabilityLevel)
        {
            var coll = op.DocumentCollection;
            if (op.IsDeleted)
            {
                // InsertAsync has no flags option; the persisted flags are whatever the transcoder's
                // GetFormat returns. Pin them to the staged flags (txn.aux.uf) — we did not stage
                // this doc, so re-deriving from the transcoder would not preserve the user's flags.
                await coll.InsertAsync(op.Id, content,
                    options =>
                    {
                        options.Durability(durabilityLevel)
                            // RawBinaryTranscoder writes the staged bytes unchanged, whatever the flags.
                            .Transcoder(new FixedFlagsTranscoder(new RawBinaryTranscoder(), op.StagedContent!.Flags));
                        if (op.Expiry.HasValue) options.Expiry(TransactionExpiry.ToServerExpiry(op.Expiry.Value));
                    }).CAF();
            }
            else
            {
                await coll.MutateInAsync(op.Id, specs =>
                    specs.Remove(TransactionFields.TransactionInterfacePrefixOnly, isXattr: true)
                        .SetDoc(content), opts =>
                {
                    opts.Durability(durabilityLevel)
                        .Transcoder(op.StagedContent?.Transcoder)
                        // Use the flags recorded at staging time (txn.aux.uf), not flags
                        // re-derived from this cleaner's transcoder — we did not stage this doc.
                        .Flags(op.StagedContent!.Flags)
                        .Timeout(_keyValueTimeout)
                        .Cas(op.Cas)
                        .PreserveTtl(coll.SupportsPreserveTtl());
                    if (op.Expiry.HasValue)
                    {
                        opts.Expiry(TransactionExpiry.ToServerExpiry(op.Expiry.Value));
                        opts.PreserveTtl(false);
                    }
                }).CAF();
            }
        }

        public async Task CleanupDoc(DocRecord dr, bool requireCrc32ToMatchStaging, Func<DocumentLookupResult, Task> perDoc, string attemptId)
        {
            await TestHooks.BeforeDocGet(dr.Id).CAF();
            var collection = await dr.GetCollection(_cluster).CAF();
            var docLookupResult = await DocumentRepository.LookupDocumentAsync(collection, dr.Id, _keyValueTimeout, fullDocument: false).CAF();

            if (docLookupResult.TransactionXattrs == null)
            {
                return;
            }

            if (docLookupResult.TransactionXattrs.Id?.AttemptId != attemptId)
            {
                return;
            }

            if (requireCrc32ToMatchStaging && !string.IsNullOrEmpty(docLookupResult.DocumentMetadata?.Crc32c))
            {
                if (docLookupResult.DocumentMetadata?.Crc32c != docLookupResult.TransactionXattrs.Operation?.Crc32)
                {
                    // "the world has moved on", continue as success
                    return;
                }
            }

            // If we reach here, the document is unchanged from staging, and it's safe to proceed
            await perDoc(docLookupResult).ConfigureAwait(false);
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
