#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Couchbase.Client.Transactions.Config;
using Couchbase.Client.Transactions.DataAccess;
using Couchbase.Client.Transactions.DataModel;
using Couchbase.Client.Transactions.Error.Attempts;
using Couchbase.Client.Transactions.Error;
using Couchbase.Client.Transactions.Error.External;
using Couchbase.Client.Transactions.Forwards;
using Couchbase.Client.Transactions.Support;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.KeyValue;
using Microsoft.Extensions.Logging;

namespace Couchbase.Client.Transactions.Components;

internal enum Signal
{
    Continue,
    Retry,
    Completed,
    BoundsExceeded,
    ResetAndRetry
}

// This class manages the stages of a GetMulti call.   We have a couple distinct
// phases: FetchingDocuments and DocumentDisambiguation.   This is too much to
// sprinkle into the AttemptContext (one would argue we've already done too much of that).
// So, we encapsulate it here.
internal class GetMultiManager<TSpec, TResult>
    where TSpec : TransactionGetMultiSpecBase
    where TResult : TransactionGetMultiResultBase
{
    private readonly TaskLimiter _taskLimiter;
    private readonly TResult _result;
    private DateTimeOffset _deadline;
    private readonly TimeSpan _kvTimeout;
    private readonly List<TSpec> _specs;
    private readonly TransactionGetMultiMode _mode;
    private readonly bool _allowReplica;
    private readonly AttemptContext _attemptContext;
    private Phase _phase;
    private const int Concurrency = 100;
    private const int MaxRetryDelayMs = 100;

    // A KV timeout under 1 ms becomes 0 ms, which the SDK reports as a plain CouchbaseException, not a
    // timeout. So a timeout this short is treated as a deadline that has passed.
    internal static readonly TimeSpan MinOperationTimeout = TimeSpan.FromMilliseconds(1);
    private readonly ILogger<GetMultiManager<TSpec, TResult>> _logger;
    private readonly Redactor _redactor;
    private readonly TimeProvider _timeProvider;

    private enum Phase
    {
        FirstDocFetch,
        SubsequentToFirstDocFetch,
        DiscoveredDocsInT1,
        ResolvingT1AtrEntryMissing
    }


    public GetMultiManager(AttemptContext ctx, ILoggerFactory loggerFactory, TimeSpan? kvTimeout,
        List<TSpec> specs, TransactionGetMultiOptionsBase options, TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _specs = specs;
        _mode = options.Mode;
        _allowReplica = typeof(TSpec) ==
                        typeof(TransactionGetMultiReplicaFromPreferredServerGroupSpec);
        _kvTimeout = kvTimeout ?? TimeSpan.FromSeconds(2.5);
        _attemptContext = ctx;
        _logger = loggerFactory.CreateLogger<GetMultiManager<TSpec, TResult>>();
        _taskLimiter = new(Concurrency);
        _deadline = _timeProvider.GetUtcNow() + _kvTimeout;
        _phase = Phase.FirstDocFetch;
        _redactor = ctx.Redactor;

        _result = CreateResult(specs);
    }

    private void Log(LogLevel level, string msg, params object?[] args)
    {
        using (_logger.BeginScope(new Dictionary<string, object>
               {
                   ["Phase"] = _phase,
                   ["deadline_remaining"] = _deadline - _timeProvider.GetUtcNow()
               }))
        {
            // This method only forwards the template. An interpolated template does not build: see the overloads below.
#pragma warning disable CA2254
            _logger.Log(level, msg, args);
#pragma warning restore CA2254
        }
    }

    private void LogError(string message, params object?[] args) => Log(LogLevel.Error, message, args);
    private void LogWarning(string message, params object?[] args) => Log(LogLevel.Warning, message, args);
    private void LogInfo(string message, params object?[] args) => Log(LogLevel.Information, message, args);
    private void LogDebug(string message, params object?[] args) => Log(LogLevel.Debug, message, args);

#if NET6_0_OR_GREATER
    // An interpolated template binds to these overloads and fails to build. See InterpolatedLogTemplate.
    [Obsolete(InterpolatedLogTemplate.Message, error: true)]
    private void Log(LogLevel level, InterpolatedLogTemplate msg, params object?[] args) => throw new NotSupportedException();

    [Obsolete(InterpolatedLogTemplate.Message, error: true)]
    private void LogError(InterpolatedLogTemplate message, params object?[] args) => throw new NotSupportedException();

    [Obsolete(InterpolatedLogTemplate.Message, error: true)]
    private void LogWarning(InterpolatedLogTemplate message, params object?[] args) => throw new NotSupportedException();

    [Obsolete(InterpolatedLogTemplate.Message, error: true)]
    private void LogInfo(InterpolatedLogTemplate message, params object?[] args) => throw new NotSupportedException();

    [Obsolete(InterpolatedLogTemplate.Message, error: true)]
    private void LogDebug(InterpolatedLogTemplate message, params object?[] args) => throw new NotSupportedException();
#endif

    private static TResult CreateResult(List<TSpec> specs)
    {
        // we just want to create the appropriate result, given the type of spec.   Note that
        // this checks to be sure we declared this with the matching spec and result types as
        // well.
        return (specs, typeof(TResult)) switch
        {
            (List<TransactionGetMultiSpec> s, var t) when t == typeof(TransactionGetMultiResult) =>
                (TResult)(object)new TransactionGetMultiResult(s.Count),
            (List<TransactionGetMultiReplicaFromPreferredServerGroupSpec> s, var t) when t ==
                typeof(TransactionGetMultiReplicaFromPreferredServerGroupResult) =>
                (TResult)(object)new TransactionGetMultiReplicaFromPreferredServerGroupResult(
                    s.Count),
            _ => throw new InvalidArgumentException("Unexpected spec/result types.")
        };
    }

    public async Task<TResult> RunAsync()
    {
        var msDelay = 1;
        while (true)
        {
            CheckExpiry("getMulti");


            var signal = await FetchDocuments().CAF();
            switch (signal)
            {
                case Signal.Completed:
                case Signal.Continue:
                    return _result;
                case Signal.ResetAndRetry:
                    // Reset the results. The deadline is kept, as in the Java SDK: the mode's bound is set
                    // once, after the first fetch, so it applies to the retries too. NCBC-4481 records
                    // that the get-multi spec does not say this.
                    if (_phase != Phase.FirstDocFetch)
                        _phase = Phase.SubsequentToFirstDocFetch;
                    _result.ResetResults();
                    break;
                case Signal.BoundsExceeded:
                    if (_result.AllFetched())
                        return _result;
                    LogWarning("Received bounds exceeded, raising error");
                    throw ErrorBuilder.CreateError(_attemptContext, ErrorClass.FailOther)
                        .RetryTransaction().Build();
                case Signal.Retry:
                    break;
                default:
                    LogWarning("Unexpected signal {signal}", signal);
                    throw ErrorBuilder.CreateError(_attemptContext, ErrorClass.FailOther)
                        .RetryTransaction().Build();
            }

            await Task.Delay(msDelay).CAF();
            msDelay = Math.Min(msDelay * 2, MaxRetryDelayMs);
        }
    }

    // The get-multi spec: on expiry, raise TransactionOperationFailed(cause=AttemptExpired,
    // rollback=false, raise=TRANSACTION_EXPIRED).
    private void CheckExpiry(string stage)
    {
        if (_attemptContext.HasExpiredClientSide(null, stage))
        {
            throw ErrorBuilder.CreateError(_attemptContext, ErrorClass.FailExpiry)
                .Cause(new AttemptExpiredException(_attemptContext, $"Expired in '{stage}'"))
                .RaiseException(TransactionOperationFailedException.FinalError.TransactionExpired)
                .DoNotRollbackAttempt()
                .Build();
        }
    }

    private async Task<Signal> Disambiguate()
    {
        // One document: perform the standard MAV logic on it, as a get() does, and return the result.
        // This includes the transaction's own writes and tombstones.
        if (_specs.Count == 1)
        {
            return await ResolveSingleDocument().CAF();
        }

        // get the txn count ignoring _this_ transaction.
        var txns =
            _result.CountUniqueTransactionsInResults(_attemptContext._overallContext.TransactionId);
        return txns switch
        {
            0 => Signal.Continue,
            1 => await ReadSkewResolution().CAF(),
            _ => Signal.ResetAndRetry
        };
    }

    private async Task<Signal> ResolveSingleDocument()
    {
        var specResult = _result.GetMultiSpecResult(0);
        var spec = _specs[0];

        // As in a get(): a document this transaction has staged for removal is absent. A replica can
        // still have the old version.
        if (_attemptContext.StagedMutations.Find(spec.Collection, spec.Id)?.Type == StagedMutationType.Remove)
        {
            specResult.Resolve(TransactionGetResult.Empty);
            return Signal.Completed;
        }

        var fetched = specResult.Result;
        if (fetched != null)
        {
            LogDebug("One document, so performing MAV logic on {id}", _redactor.UserData(spec.Id));
            specResult.Resolve(await _attemptContext.GetMultiSingleDocumentWithMav(spec.Collection, spec.Id,
                spec.Transcoder, fetched, _allowReplica).CAF());
        }

        return Signal.Completed;
    }

    private async Task<Signal> ReadSkewResolution()
    {
        try
        {
            // Find the ATR reference of the one other transaction that Disambiguate counted. If there is
            // none, or it has no attempt id, the state is unexpected: warn, then reset and retry.
            var t1 = _result.FindFirstAtrRef(_attemptContext._overallContext.TransactionId);
            if (t1 is not var (atrRef, id) || id.AttemptId == null)
            {
                LogWarning("Read skew resolution found no other transaction with an attempt id");
                return Signal.ResetAndRetry;
            }
            LogDebug("Read skew resolution reading atr for {atrRef}", atrRef.Id);

            var atrCollection =
                await AtrRepository.GetAtrCollection(atrRef, _specs[0].Collection).CAF();

            // The ATR entry fetch has an operation timeout of the smaller of what is left of the
            // deadline and the KV read timeout. Work it out after resolving the collection, which can
            // wait for another bucket.
            var remaining = _deadline - _timeProvider.GetUtcNow();
            if (remaining < MinOperationTimeout)
            {
                return OnAtrFetchTimeout();
            }
            var atrTimeout = remaining < _kvTimeout ? remaining : _kvTimeout;

            var atr = await AtrRepository.FindEntryForTransaction(atrCollection!, atrRef.Id!, id.AttemptId,
                _redactor, atrTimeout, _logger).CAF();
            if (atr == null)
            {
                // the txn could have expired pre-commit and been cleaned up, or it could have been
                // actually committed then cleaned up.  So... we have to disambiguate these cases.
                // To do so, we re-fetch the docs in this txn...
                LogDebug("Atr {atrRef} could not be found, refetching documets", atrRef.Id);
                if (_phase == Phase.ResolvingT1AtrEntryMissing)
                {
                    var res = _result.FindFirstResult(result =>
                        (result != null && result.TransactionXattrs != null &&
                         result.TransactionXattrs?.Id?.Transactionid !=
                         _attemptContext._overallContext.TransactionId));

                    return res != null
                        ? Signal.Completed
                        : Signal.ResetAndRetry;
                }
                // mark the docs in T1 to be fetched again, so the next pass sees whether T1 committed.
                _result.IterateResults(
                    result => result?.TransactionXattrs?.Id?.Transactionid == id.Transactionid,
                    (_, idx) => _result.GetMultiSpecResult(idx).State =
                        GetMultiSpecResult.DocState.ToFetch);
                _phase = Phase.ResolvingT1AtrEntryMissing;
                return Signal.Retry;
            }

            await ForwardCompatibility
                .Check(_attemptContext, ForwardCompatibility.GetsReadingAtr,
                    atr.ForwardCompatibility).CAF();

            switch (atr.State)
            {
                case AttemptStates.ABORTED:
                case AttemptStates.PENDING:
                    return Signal.Completed;
                case AttemptStates.COMMITTED:
                    if (_phase == Phase.DiscoveredDocsInT1)
                    {
                        LogDebug(
                            "Attempt committed, phase = {phase}, marking to use postCommit results",
                            _phase);
                        _result.UsePostTransactionForAttempt(id.AttemptId);
                        return Signal.Completed;
                    }
                    LogDebug("Atr says {atrRef} has committed, so checking fetched documents", atrRef.Id!);

                    var allDocs = atr.AllDocRecords.ToList();
                    List<int> docsToFetch = [];

                    // Find the fetched documents that had no transactional metadata, absent ones too,
                    // but are in T1: we fetched them before T1 staged them, so we are skewed.
                    // A document is identified by its bucket, scope, collection and key.
                    for (var idx = 0; idx < _specs.Count; idx++)
                    {
                        var result = _result.GetMultiSpecResult(idx).Result;
                        var spec = _specs[idx];
                        if (result?.TransactionXattrs == null &&
                            allDocs.Any(r => IsSameDocument(r, spec.Collection, spec.Id)))
                        {
                            docsToFetch.Add(idx);
                        }
                    }
                    if (docsToFetch.Count == 0)
                    {
                        _result.UsePostTransactionForAttempt(id.AttemptId);
                        return Signal.Completed;
                    }

                    // Docs in T1 that had no T1 metadata: fetch them again on the next pass, and
                    // remember that we did (phase DiscoveredDocsInT1), so we do not loop.
                    LogDebug(
                        "Found docs without xattrs but in transaction, marking and retrying...");
                    _phase = Phase.DiscoveredDocsInT1;
                    foreach (var idx in docsToFetch)
                        _result.GetMultiSpecResult(idx).State =
                            GetMultiSpecResult.DocState.ToFetch;
                    return Signal.Retry;
                default:
                    LogWarning("Unexpected ATR state {state} in ReadSkewResolution", atr.State);
                    return Signal.ResetAndRetry;
            }
        }
        catch (Couchbase.Core.Exceptions.TimeoutException ex)
        {
            LogDebug("Timeout '{ex}' reading the ATR entry during ReadSkewResolution", ex.Message);
            return OnAtrFetchTimeout();
        }
        catch (TransactionOperationFailedException ex)
        {
            // pass the TransactionOperationFailedExceptions up the chain unchanged.
            LogDebug("got {ex}, propogating it upwards...", ex);
            throw;
        }
        catch (Exception ex)
        {
            var ec = ex.Classify();
            LogWarning("Exception '{ex}' during ReadSkewResolution", ex.Message);
            throw ErrorBuilder.CreateError(_attemptContext, ec, ex).RetryTransaction().Build();
        }
    }

    private static bool IsSameDocument(DocRecord record, ICouchbaseCollection collection, string id) =>
        record.Id == id &&
        record.CollectionName == collection.Name &&
        record.ScopeName == collection.Scope.Name &&
        record.BucketName == collection.Scope.Bucket.Name;

    // On a timeout of the ATR entry fetch, PrioritizeReadSkewDetection retries; any other mode
    // returns the documents it has.
    private Signal OnAtrFetchTimeout() =>
        _mode == TransactionGetMultiMode.PrioritizeReadSkewDetection
            ? Signal.Retry
            : Signal.BoundsExceeded;

    private async Task<Signal> FetchDocuments()
    {
        for (var idx = 0; idx < _specs.Count; idx++)
        {
            if (!_result.ShouldFetch(idx)) continue;

            var tuple = (spec: _specs[idx], idx);
            _taskLimiter.Run(tuple,
                async t => await FetchDocument(t.spec.Collection, t.spec.Id,
                    t.spec.Transcoder, t.idx).CAF());
        }

        await _taskLimiter.WaitAllAsync().CAF();

        // if any signals, return first one we find
        if (_result.GetFirstSignal() != null)
        {
            return _result.GetFirstSignal()!.Value;
        }

        // The bound for the rest of the operation is set once, after the first fetch.
        switch (_mode)
        {
            case TransactionGetMultiMode.DisableReadSkewDetection:
                return Signal.Completed;
            case TransactionGetMultiMode.PrioritizeLatency:
                if (_phase == Phase.FirstDocFetch)
                    _deadline = _timeProvider.GetUtcNow() + TimeSpan.FromMilliseconds(100);
                break;
            case TransactionGetMultiMode.PrioritizeReadSkewDetection:
                if (_phase == Phase.FirstDocFetch)
                    _deadline = _attemptContext._overallContext.AbsoluteExpiration;
                break;
            default:
               LogWarning("Unexpected TransactionGetMultiMode: {mode}", _mode);
                break;
        }

        if (_phase == Phase.FirstDocFetch)
        {
            _phase = Phase.SubsequentToFirstDocFetch;
        }
        return await Disambiguate().CAF();
    }

    private async Task FetchDocument(ICouchbaseCollection collection, string id,
        ITypeTranscoder? transcoder, int specIndex)
    {
        await TaskRepeater.RepeatUntilSuccessOrThrow(async () =>
        {
            try
            {
                CheckExpiry("getMultiIndividualDocument");

                // Cap each read at the KV timeout and the time left: the transaction expiry in
                // PrioritizeReadSkewDetection mode, which retries timeouts until expiry (also for fetches
                // queued beyond Concurrency), and the deadline in the other modes.
                var now = _timeProvider.GetUtcNow();
                var limit = _mode == TransactionGetMultiMode.PrioritizeReadSkewDetection
                    ? _attemptContext._overallContext.AbsoluteExpiration
                    : _deadline;
                var remaining = limit - now;
                var operationTimeout = remaining < _kvTimeout ? remaining : _kvTimeout;
                if (operationTimeout < MinOperationTimeout)
                {
                    throw new UnambiguousTimeoutException("The GetMulti deadline has passed.");
                }
                var deadline = now + operationTimeout;
                LogDebug(
                    "Fetching document {id}, allowReplica={allowReplica}",
                    _redactor.UserData(id), _allowReplica);
                var result =
                    await _attemptContext._docs
                        .LookupDocumentAsync(collection, id, deadline, transcoder,
                            _allowReplica)
                        .CAF();

                // Get and GetMulti ForwardCompat check if there is transactional metadata...
                if (result?.TransactionXattrs != null) {
                    await ForwardCompatibility.Check(_attemptContext, ForwardCompatibility.GetMulti,
                        result.TransactionXattrs?.ForwardCompatibility).CAF();
                    await ForwardCompatibility.Check(_attemptContext, ForwardCompatibility.Gets,
                        result.TransactionXattrs?.ForwardCompatibility).CAF();

                }

                // we have a doc, cram it in the results...
                _result.InsertResult(result, specIndex);
                LogDebug("Found document {id}, inserting in GetMulti result", _redactor.UserData(id));
                return RepeatAction.NoRepeat;

            }
            catch (DocumentUnretrievableException)
            {
                LogDebug("Document {idx} not retrievable", _redactor.UserData(id));
                _result.InsertResult(null, specIndex);
                return RepeatAction.NoRepeat;
            }
            catch (DocumentNotFoundException)
            {
                // just make the result null, no problems
                LogDebug("Document {id} not found, inserting in GetMulti result", _redactor.UserData(id));
                _result.InsertResult(null, specIndex);
                return RepeatAction.NoRepeat;
            }
            catch (Couchbase.Core.Exceptions.TimeoutException e)
            {
                if (_mode == TransactionGetMultiMode.PrioritizeReadSkewDetection)
                {
                    LogDebug("{e}, retrying FetchDocument for {id}", e, _redactor.UserData(id));
                    return RepeatAction.RepeatWithBackoff;
                }

                // this means our result should be just a signal
                LogDebug("{e} - setting signal to BoundsExceeded for document {id}", e, _redactor.UserData(id));
                _result.InsertSignal(Signal.BoundsExceeded, specIndex);
                return RepeatAction.NoRepeat;
            }
            catch (TransactionOperationFailedException)
            {
                throw;
            }
            catch (Exception e)
            {
                var ec = e.Classify();
                LogDebug("FetchDocument got exception {e}, {ec} for doc {id}", e, ec, _redactor.UserData(id));
                if (ec == ErrorClass.FailTransient)
                {
                    return RepeatAction.RepeatWithBackoff;
                }

                // otherwise, we need to raise a real error...
                var err = ErrorBuilder.CreateError(_attemptContext, ec, e);
                // rollback unless ec==FAIL_HARD
                if (ec == ErrorClass.FailHard) err.DoNotRollbackAttempt();
                throw err.Build();
            }
        }).CAF();
    }
}

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2025 Couchbase, Inc.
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
