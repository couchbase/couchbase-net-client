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

    // number of operations that are "in flight"
    private int _operationsInFlight;  // 0 is default value when initialized

    // Completed while no operation is in flight.
    private TaskCompletionSource<object?> _tasksCompleted = new();

    // Completed while operations may start (the start gate is open).
    private TaskCompletionSource<object?> _tasksCanStart = new();

    /// <summary>
    /// Test only: called after an operation has passed the start gate, before it does its work.
    /// </summary>
    internal Func<Task>? TestHookAfterStartGate { get; set; }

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
            await canStart.CAF();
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
            _tasksCompleted = new TaskCompletionSource<object?>();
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

        // Completed outside the lock, so that waiters do not continue while holding it.
        completed?.TrySetResult(null);
    }

    // This should make sure we do one query at a time.  We call the QueryWrapper function in AttemptContext
    // wrapped by this, so all query calls are similarly safe.   We probably just wrap the QueryWrapper
    // with this.  We should be able to safely call this within the WrapOperation call.
    public async Task<T> WrapQueryOperationAsync<T>(Func<Task<T>> operation)
    {
        // if there are binary docs in txn already, then nope!
        if (_attemptContext.StagedMutations.ContainsBinaryContent())
        {
            throw ErrorBuilder.CreateError(_attemptContext,
                ErrorClass.FailOther,
                new FeatureNotAvailableException(
                    "No queries are allowed in transactions with binary documents")).Build();
        }
        // if we had a KV operation that had set an Expiry, we cannot support that either.
        if (_attemptContext.StagedMutations.ContainsExpiry())
        {
            throw ErrorBuilder.CreateError(_attemptContext,
                ErrorClass.FailOther,
                new FeatureNotAvailableException(
                    "No queries are allowed in transactions with expiry")).Build();
        }
        try
        {
            // We only do one query at a time so get the lock
            await _queryLock.WaitAsync().CAF();

            // if we are already in query mode, we can just proceed to call the operation and return
            if (_isQueryMode) return await operation().CAF();

            // Not in query mode so first lets temporarily block new operations...
            SetShouldBlockTaskStarting();

            // then wait for in-flight kv ops to complete...
            _logger.LogDebug("Waiting for in-flight operations to complete...");
            await WaitForTaskCompletion().CAF();

            // We didn't come through WrapOperationAsync, so count this operation here, so that a
            // commit or rollback waits for it.
            lock (_lock)
            {
                var newCount = AddOperationLocked();
                _logger.LogDebug("{newCount} tasks in flight (counting this one), continuing...", newCount);
            }

            try
            {
                // ok now we can call the operation
                return await operation().CAF();
            } finally {
                EndTask();
            }
        } finally {
            _queryLock.Release();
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
        try
        {
            SetShouldBlockTaskStarting();
            await WaitForTaskCompletion().CAF();
            _logger.LogDebug("Waiting for tasks completed...");
            await operation().CAF();
        } finally {
            ResetShouldBlockTaskStarting();
        }
    }

    public void SetQueryMode()
    {
        if (_isQueryMode) return;
        _logger.LogDebug("QueryMode set");
        _isQueryMode = true;
    }

    public void SetShouldBlockTaskStarting()
    {
        lock (_lock)
        {
            // Replace the gate only if it is open. Replacing a closed gate would leave the
            // operations that wait on it waiting forever.
            if (_tasksCanStart.Task.IsCompleted)
            {
                _tasksCanStart = new TaskCompletionSource<object?>();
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
        }

        // Opened outside the lock, so that waiting operations do not continue while holding it.
        canStart.TrySetResult(null);
        _logger.LogDebug("New Operations are unblocked");
    }

    public Task TasksCanStart()
    {
        lock (_lock)
        {
            return _tasksCanStart.Task;
        }
    }

    public void ResetQueryMode()
    {
        _isQueryMode = false;
    }
    public Task WaitForTaskCompletion()
    {
        lock(_lock)
        {
            return _tasksCompleted.Task;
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
