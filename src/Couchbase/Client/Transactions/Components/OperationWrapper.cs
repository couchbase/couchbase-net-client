#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Client.Transactions.Error;
using Couchbase.Client.Transactions.Error.External;
using Couchbase.Client.Transactions.Support;
using Couchbase.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Couchbase.Client.Transactions.Components;

/// <summary>
/// This class wraps most transaction calls, allowing us to properly and consistently lock/unlock
/// as needed when commit, rollback, or switching over to queryMode.
/// </summary>
internal class OperationWrapper
{
    // Only for raising errors.   When we refactor AttemptContext to make more testable, we will only
    // store a reference to some other interface that AttemptContext implements.
    private readonly AttemptContext _attemptContext;

    // this starts life as false, and isn't true until we begin performing a transactional query
    private volatile bool _isQueryMode; // false is default value when initialized

    // Guards _operationsInFlight, _tasksCompleted and _tasksCanStart. An operation passes the
    // start gate and is counted in one step under this lock (the spec's LockAndAddKVOp), so a
    // query-mode switch, commit or rollback that closes the gate always sees it in flight.
    private readonly object _lock = new object();
    private readonly SemaphoreSlim _queryLock = new(1, 1); // acts like mutex

    // Serializes closers (query-mode switch, commit, and rollback; spec: WaitForKVAndLock)
    // so only one closes the start gate and drains in-flight operations at a time.
    // WrapQueryOperationAsync acquires _queryLock then _closerLock only while !_isQueryMode;
    // CommitWithQuery and RollbackWithQuery acquire _closerLock then _queryLock only while
    // _isQueryMode is true (where WrapQueryOperationAsync skips _closerLock). This is safe
    // because _isQueryMode never goes back to false.
    private readonly SemaphoreSlim _closerLock = new(1, 1);

    // number of operations that are "in flight"
    private int _operationsInFlight;  // 0 is default value when initialized

    // Completed while no operation is in flight. Every TaskCompletionSource here runs its
    // continuations asynchronously, so that a woken waiter never runs on the thread that
    // completes it, which can hold _queryLock or _closerLock.
    private TaskCompletionSource<object?> _tasksCompleted = NewSignal();

    // Completed while operations may start (the start gate is open).
    private TaskCompletionSource<object?> _tasksCanStart = NewSignal();

    /// <summary>
    /// Test only: called after an operation has passed the start gate, before it does its work.
    /// </summary>
    internal Func<Task>? TestHookAfterStartGate { get; set; }

    /// <summary>
    /// Test only: called just before this wrapper waits for something that is not yet complete.
    /// The argument names it: <see cref="WaitPoints"/>.
    /// </summary>
    internal Action<string>? TestHookWaiting { get; set; }

    internal static class WaitPoints
    {
        public const string StartGate = "start gate";
        public const string Operations = "operations in flight";
        public const string QueryLock = "query lock";
        public const string CloserLock = "closer lock";
    }

    private readonly ILogger _logger;

    public bool IsQueryMode => _isQueryMode;

    public OperationWrapper(AttemptContext ctx, ILoggerFactory loggerFactory)
    {
        _attemptContext = ctx;
        _logger = loggerFactory.CreateLogger<OperationWrapper>();
        lock (_lock)
        {
            // start with this signaled, so we don't block anything (yet).
            _tasksCanStart.SetResult(null);
            // this too
            _tasksCompleted.SetResult(null);
        }
    }
    private async Task StartTaskAsync()
    {
        // Pass the start gate and count this operation in one step. If the gate is closed (a
        // query-mode switch, commit or rollback is waiting), wait for it to open and try again.
        while (true)
        {
            Task canStart;
            lock (_lock)
            {
                canStart = _tasksCanStart.Task;
                if (canStart.IsCompleted)
                {
                    var newCount = AddOperationLocked();
                    _logger.LogDebug("{newCount} Operations in flight", newCount);
                    break;
                }
            }

            _logger.LogDebug("Waiting for tasks to be able to start...");
            await WaitAsync(canStart, WaitPoints.StartGate).CAF();
        }

        if (TestHookAfterStartGate is { } hook)
        {
            await hook().CAF();
        }

        var builder = ErrorBuilder.CreateError(_attemptContext, ErrorClass.FailOther)
            .RaiseException(TransactionOperationFailedException.FinalError.TransactionFailed);
        switch (_attemptContext.AttemptState)
        {
            case AttemptStates.ABORTED:
            case AttemptStates.ROLLED_BACK:
                throw builder.Cause(new TransactionAlreadyAbortedException()).DoNotRollbackAttempt().Build();
            case AttemptStates.COMMITTED:
            case AttemptStates.COMPLETED:
                throw builder.Cause(new TransactionAlreadyCommittedException()).DoNotRollbackAttempt().Build();
            case AttemptStates.NOTHING_WRITTEN:
            case AttemptStates.PENDING:
                if (_attemptContext.StateFlags.IsFlagSet(StateFlags.BehaviorFlags.CommitNotAllowed))
                {
                    throw builder.Cause(new TransactionAlreadyCommittedException()).DoNotRollbackAttempt().Build();
                }
                break;
            default:
            {
                _logger?.LogDebug("AttemptState is unknown, proceeding...");
                break;
            }
        }
    }

    /// <summary>
    /// Counts one more operation in flight. The caller holds <see cref="_lock"/>.
    /// </summary>
    private int AddOperationLocked()
    {
        if (++_operationsInFlight == 1)
        {
            // We were at 0 and now are not, so waiters must wait for this operation.
            _tasksCompleted = NewSignal();
        }

        return _operationsInFlight;
    }

    private void EndTask()
    {
        TaskCompletionSource<object?>? completed = null;
        int newCount;
        lock (_lock)
        {
            newCount = --_operationsInFlight;
            if (newCount == 0)
            {
                completed = _tasksCompleted;
            }
        }

        _logger.LogDebug("After decrementing, {newCount} operations in flight", newCount);

        // Complete outside _lock so continuations do not start while this thread holds _lock.
        completed?.TrySetResult(null);
    }

    /// <summary>
    /// Runs a query, one at a time. The first query switches to query mode: it closes the start
    /// gate, waits for the operations in flight, and runs BEGIN WORK. Pass
    /// <paramref name="isApplicationQuery"/> for a query the application runs with
    /// <c>QueryAsync</c>: in query mode it is then counted in flight like a KV operation, so that
    /// a commit or rollback waits for it (spec: commit, rollback and each query hold the
    /// AttemptContext lock for their duration). Do not pass it for a KV operation in query mode
    /// (already counted by <see cref="WrapOperationAsync{T}"/>), or for COMMIT and ROLLBACK
    /// (they run as the closer).
    /// </summary>
    public async Task<T> WrapQueryOperationAsync<T>(Func<Task<T>> operation, bool isApplicationQuery = false)
    {
        while (true)
        {
            // Pass the start gate before _queryLock: a closer keeps the gate closed until it has
            // run COMMIT or ROLLBACK, which needs _queryLock.
            var counted = false;
            try
            {
                if (isApplicationQuery && _isQueryMode)
                {
                    // StartTaskAsync counts this operation before anything in it can throw.
                    counted = true;
                    await StartTaskAsync().CAF();
                }

                // We only do one query at a time so get the lock
                await WaitAsync(_queryLock.WaitAsync(), WaitPoints.QueryLock).CAF();
                try
                {
                    if (_isQueryMode)
                    {
                        if (isApplicationQuery && !counted)
                        {
                            // Another query switched to query mode while this one waited for
                            // _queryLock. Start again, to pass the start gate and be counted.
                            continue;
                        }

                        return await operation().CAF();
                    }

                    return await SwitchToQueryModeAsync(operation).CAF();
                }
                finally
                {
                    _queryLock.Release();
                }
            }
            finally
            {
                if (counted)
                {
                    EndTask();
                }
            }
        }
    }

    /// <summary>
    /// Runs the first query, which switches to query mode. The caller holds <see cref="_queryLock"/>.
    /// </summary>
    private async Task<T> SwitchToQueryModeAsync<T>(Func<Task<T>> operation)
    {
        // A commit or rollback must not run at the same time, so take the closer lock for the
        // whole switch.
        await WaitAsync(_closerLock.WaitAsync(), WaitPoints.CloserLock).CAF();
        try
        {
            // Close the start gate, drain in-flight KV operations, and count this query
            // under one lock acquisition (this path bypasses WrapOperationAsync).
            SetShouldBlockTaskStarting();
            _logger.LogDebug("Waiting for in-flight operations to complete...");
            await WaitForNoOperationsAsync(addThisOperation: true).CAF();

            try
            {
                // Check the staged mutations only now: a KV operation that was in flight can
                // have staged one (spec: check before executing BEGIN WORK).
                ThrowIfStagedMutationsPreventQueryMode();

                // ok now we can call the operation. BEGIN WORK opens the start gate once
                // query mode is set.
                return await operation().CAF();
            }
            finally
            {
                EndTask();
            }
        }
        finally
        {
            // Open the gate if the operation did not (for example, an implicit transaction
            // sends no BEGIN WORK, or the checks above refused the query). Opening an open gate
            // does nothing.
            ResetShouldBlockTaskStarting();
            _closerLock.Release();
        }
    }

    private void ThrowIfStagedMutationsPreventQueryMode()
    {
        string? reason = null;
        if (_attemptContext.StagedMutations.ContainsBinaryContent())
        {
            reason = "No queries are allowed in transactions with binary documents";
        }
        else if (_attemptContext.StagedMutations.ContainsExpiry())
        {
            reason = "No queries are allowed in transactions with expiry";
        }

        if (reason is null)
        {
            return;
        }

        // The spec adds this error to the errors list, so that a commit fails too.
        var error = ErrorBuilder.CreateError(_attemptContext, ErrorClass.FailOther,
            new FeatureNotAvailableException(reason)).Build();
        _attemptContext.SaveErrorWrapper(error);
        throw error;
    }

    /// <summary>
    /// Waits until no operation is in flight. If <paramref name="addThisOperation"/> is set,
    /// counts the caller as in flight in the same locked step, so that nothing can see zero
    /// operations between the wait and the count.
    /// </summary>
    private async Task WaitForNoOperationsAsync(bool addThisOperation)
    {
        while (true)
        {
            Task completed;
            lock (_lock)
            {
                if (_operationsInFlight == 0)
                {
                    if (addThisOperation)
                    {
                        var newCount = AddOperationLocked();
                        _logger.LogDebug("{newCount} tasks in flight (counting this one), continuing...", newCount);
                    }

                    return;
                }

                completed = _tasksCompleted.Task;
            }

            await WaitAsync(completed, WaitPoints.Operations).CAF();
        }
    }

    public async Task<T> WrapOperationAsync<T>(Func<Task<T>> kvOperation, Func<Task<T>> queryOperation)
    {
        try
        {
            await StartTaskAsync().CAF();
            if (_isQueryMode)
            {
                if (_attemptContext.StagedMutations.ContainsBinaryContent())
                {
                    throw ErrorBuilder.CreateError(_attemptContext, ErrorClass.FailOther,
                        new  FeatureNotAvailableException("Queries are disallowed when binary documents are part of the transaction")).Build();
                }
                return await queryOperation().CAF();
            }
            return await kvOperation().CAF();
        }
        finally {
            EndTask();
        }
    }
    public async Task WrapOperationAsync(Func<Task> kvOperation, Func<Task> queryOperation)
    {
        try
        {
            await StartTaskAsync().CAF();
            if (_isQueryMode)
            {
                await queryOperation().CAF();
            } else{
                await kvOperation().CAF();
            }
        }
        finally {
            EndTask();
        }
    }

    public async Task WaitOnTasksThenPerformUnderLockAsync(Func<Task> operation)
    {
        // Wait for a query-mode switch, or another commit or rollback, to finish first.
        await WaitAsync(_closerLock.WaitAsync(), WaitPoints.CloserLock).CAF();
        try
        {
            SetShouldBlockTaskStarting();
            await WaitForNoOperationsAsync(addThisOperation: false).CAF();
            _logger.LogDebug("Waiting for tasks completed...");
            await operation().CAF();
        }
        finally
        {
            ResetShouldBlockTaskStarting();
            _closerLock.Release();
        }
    }

    public void SetQueryMode()
    {
        if (_isQueryMode) return;
        _logger.LogDebug("QueryMode set");
        _isQueryMode = true;
    }

    private void SetShouldBlockTaskStarting()
    {
        lock (_lock)
        {
            // Replace only an open gate so waiters already awaiting a closed gate observe its opening.
            if (_tasksCanStart.Task.IsCompleted)
            {
                _tasksCanStart = NewSignal();
            }
        }
        _logger.LogDebug("New operations are blocked temporarily...");
    }
    public void ResetShouldBlockTaskStarting()
    {
        TaskCompletionSource<object?> canStart;
        lock (_lock)
        {
            canStart = _tasksCanStart;
            if (canStart.Task.IsCompleted)
            {
                return;
            }

            // Publish a pre-completed gate under _lock so any subsequent close allocates a
            // fresh closed gate. Completing the unshared instance here invokes no continuations.
            var open = NewSignal();
            open.SetResult(null);
            _tasksCanStart = open;
        }

        // Complete the old gate outside _lock so continuations do not start while this thread holds _lock.
        canStart.TrySetResult(null);
        _logger.LogDebug("New Operations are unblocked");
    }

    private static TaskCompletionSource<object?> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task WaitAsync(Task task, string waitPoint)
    {
        if (!task.IsCompleted)
        {
            TestHookWaiting?.Invoke(waitPoint);
        }

        return task;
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
