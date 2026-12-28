#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Client.Transactions;
using Couchbase.Client.Transactions.Components;
using Couchbase.Client.Transactions.Config;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Transactions;

/// <summary>
/// The switch to query mode, commit and rollback must wait for every KV operation that has
/// passed the start gate (transactions spec, ExtThreadSafety: LockAndAddKVOp and
/// WaitForKVAndLock). If they do not, a KV write staged after BEGIN WORK is not committed.
/// <para>
/// The tests are deterministic. A test hook pauses a KV operation just after it passes the start
/// gate, which is the interleaving that lost a write in FIT. Every other step completes inline,
/// so each task must be complete when the step that releases it returns. The one exception is a
/// closer released by another closer: it resumes on the thread pool, so the test awaits it with
/// a backstop. No test asserts on a clock.
/// </para>
/// </summary>
public class OperationWrapperTests
{
    // Bounds the waits on a closer that resumes on the thread pool, so a regression fails
    // instead of hanging.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private static OperationWrapper CreateWrapper()
    {
        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(ITypeTranscoder))).Returns(new JsonTranscoder());
        var cluster = new Mock<ICluster>();
        cluster.Setup(c => c.ClusterServices).Returns(services.Object);
        var ctx = new AttemptContext(
            overallContext: new TransactionContext("txn-1", DateTimeOffset.UtcNow, new TransactionsConfig(), null),
            attemptId: "attempt-1",
            testHooks: null,
            redactor: new Redactor(RedactionLevel.None),
            loggerFactory: NullLoggerFactory.Instance,
            cluster: cluster.Object);
        return new OperationWrapper(ctx, NullLoggerFactory.Instance);
    }

    /// <summary>
    /// Pauses the next operation just after it passes the start gate.
    /// </summary>
    private sealed class PauseAfterStartGate
    {
        private readonly TaskCompletionSource<bool> _resume = new();

        public PauseAfterStartGate(OperationWrapper wrapper)
        {
            wrapper.TestHookAfterStartGate = async () =>
            {
                wrapper.TestHookAfterStartGate = null;
                IsPaused = true;
                await _resume.Task.ConfigureAwait(false);
            };
        }

        public bool IsPaused { get; private set; }

        public void Resume() => _resume.SetResult(true);
    }

    private static Task<string> KvOrQueryOperation(OperationWrapper wrapper, List<string> events) =>
        wrapper.WrapOperationAsync(
            () =>
            {
                events.Add("kv operation");
                return Task.FromResult("kv");
            },
            () =>
            {
                events.Add("kv operation in query mode");
                return Task.FromResult("query");
            });

    /// <summary>
    /// What the first transactional query does: BEGIN WORK, then query mode.
    /// </summary>
    private static Task<int> FirstQuery(OperationWrapper wrapper, List<string> events) =>
        wrapper.WrapQueryOperationAsync(() =>
        {
            events.Add("BEGIN WORK");
            wrapper.SetQueryMode();
            wrapper.ResetShouldBlockTaskStarting();
            return Task.FromResult(0);
        });

    [Fact]
    public async Task QueryModeSwitch_WaitsForKvOperationThatPassedTheStartGate()
    {
        using var _ = NoSynchronizationContext();
        var wrapper = CreateWrapper();
        var events = new List<string>();
        var pause = new PauseAfterStartGate(wrapper);

        var kv = KvOrQueryOperation(wrapper, events);
        Assert.True(pause.IsPaused);

        var query = FirstQuery(wrapper, events);
        Assert.Empty(events);
        Assert.False(query.IsCompleted);

        pause.Resume();

        Assert.Equal("kv", await AssertCompleted(kv));
        await AssertCompleted(query);
        Assert.Equal(new[] { "kv operation", "BEGIN WORK" }, events);
    }

    [Fact]
    public async Task Commit_WaitsForKvOperationThatPassedTheStartGate()
    {
        using var _ = NoSynchronizationContext();
        var wrapper = CreateWrapper();
        var events = new List<string>();
        var pause = new PauseAfterStartGate(wrapper);

        var kv = KvOrQueryOperation(wrapper, events);
        Assert.True(pause.IsPaused);

        var commit = wrapper.WaitOnTasksThenPerformUnderLockAsync(() =>
        {
            events.Add("commit");
            return Task.CompletedTask;
        });
        Assert.Empty(events);
        Assert.False(commit.IsCompleted);

        pause.Resume();

        await AssertCompleted(kv);
        await AssertCompleted(commit);
        Assert.Equal(new[] { "kv operation", "commit" }, events);
    }

    [Fact]
    public async Task KvOperationStartedDuringQueryModeSwitch_RunsInQueryMode()
    {
        using var _ = NoSynchronizationContext();
        var wrapper = CreateWrapper();
        var events = new List<string>();
        var beginWork = new TaskCompletionSource<bool>();

        var query = wrapper.WrapQueryOperationAsync(async () =>
        {
            events.Add("BEGIN WORK started");
            await beginWork.Task.ConfigureAwait(false);
            wrapper.SetQueryMode();
            wrapper.ResetShouldBlockTaskStarting();
            return 0;
        });
        Assert.Equal(new[] { "BEGIN WORK started" }, events);

        var kv = KvOrQueryOperation(wrapper, events);
        Assert.False(kv.IsCompleted);

        beginWork.SetResult(true);

        await AssertCompleted(query);
        Assert.Equal("query", await AssertCompleted(kv));
        Assert.Equal(new[] { "BEGIN WORK started", "kv operation in query mode" }, events);
    }

    [Fact]
    public async Task CommitWaitingWithFirstQuery_RunsAfterTheQueryInQueryMode()
    {
        using var _ = NoSynchronizationContext();
        var wrapper = CreateWrapper();
        var events = new List<string>();
        var pause = new PauseAfterStartGate(wrapper);
        var queryDone = new TaskCompletionSource<bool>();

        var kv = KvOrQueryOperation(wrapper, events);
        Assert.True(pause.IsPaused);

        var query = wrapper.WrapQueryOperationAsync(async () =>
        {
            events.Add("BEGIN WORK");
            wrapper.SetQueryMode();
            wrapper.ResetShouldBlockTaskStarting();
            await queryDone.Task.ConfigureAwait(false);
            events.Add("query done");
            return 0;
        });
        var commit = Commit(wrapper, events);
        Assert.Empty(events);

        pause.Resume();

        await AssertCompleted(kv);
        Assert.Equal(new[] { "kv operation", "BEGIN WORK" }, events);
        Assert.False(commit.IsCompleted);

        queryDone.SetResult(true);

        // The commit waits on a SemaphoreSlim, which resumes its waiter on the thread pool.
        await AssertCompleted(query);
        await commit.WaitAsync(Deadline);
        Assert.Equal(new[] { "kv operation", "BEGIN WORK", "query done", "commit, query mode: True" }, events);
    }

    [Fact]
    public async Task FirstQueryWaitingWithCommit_DoesNotSendBeginWorkDuringTheCommit()
    {
        using var _ = NoSynchronizationContext();
        var wrapper = CreateWrapper();
        var events = new List<string>();
        var pause = new PauseAfterStartGate(wrapper);
        var commitDone = new TaskCompletionSource<bool>();

        var kv = KvOrQueryOperation(wrapper, events);
        Assert.True(pause.IsPaused);

        var commit = wrapper.WaitOnTasksThenPerformUnderLockAsync(async () =>
        {
            events.Add($"commit, query mode: {wrapper.IsQueryMode}");
            await commitDone.Task.ConfigureAwait(false);
            events.Add("commit done");
        });
        var query = FirstQuery(wrapper, events);
        Assert.Empty(events);

        pause.Resume();

        await AssertCompleted(kv);
        Assert.Equal(new[] { "kv operation", "commit, query mode: False" }, events);
        Assert.False(query.IsCompleted);

        commitDone.SetResult(true);

        // The query waits on a SemaphoreSlim, which resumes its waiter on the thread pool.
        await AssertCompleted(commit);
        await query.WaitAsync(Deadline);
        Assert.Equal(new[] { "kv operation", "commit, query mode: False", "commit done", "BEGIN WORK" }, events);
    }

    [Fact]
    public async Task FirstQueryWithoutBeginWork_OpensTheStartGate()
    {
        using var _ = NoSynchronizationContext();
        var wrapper = CreateWrapper();
        var events = new List<string>();

        // An implicit transaction sets query mode but sends no BEGIN WORK, so nothing in the
        // operation opens the gate.
        await AssertCompleted(wrapper.WrapQueryOperationAsync(() =>
        {
            wrapper.SetQueryMode();
            return Task.FromResult(0);
        }));

        Assert.Equal("query", await AssertCompleted(KvOrQueryOperation(wrapper, events)));
    }

    private static Task Commit(OperationWrapper wrapper, List<string> events) =>
        wrapper.WaitOnTasksThenPerformUnderLockAsync(() =>
        {
            events.Add($"commit, query mode: {wrapper.IsQueryMode}");
            return Task.CompletedTask;
        });

    [Fact]
    public async Task ClosingAClosedStartGate_DoesNotStrandWaitingOperations()
    {
        using var _ = NoSynchronizationContext();
        var wrapper = CreateWrapper();
        var events = new List<string>();

        wrapper.SetShouldBlockTaskStarting();
        var kv = KvOrQueryOperation(wrapper, events);
        Assert.False(kv.IsCompleted);

        wrapper.SetShouldBlockTaskStarting();
        wrapper.ResetShouldBlockTaskStarting();

        Assert.Equal("kv", await AssertCompleted(kv));
    }

    /// <summary>
    /// xUnit sets a SynchronizationContext. While one is set, .NET queues an await continuation
    /// instead of running it inline when the awaited task completes. Clearing it makes every
    /// release run the released code inline, so the order of steps is fixed.
    /// </summary>
    private static IDisposable NoSynchronizationContext()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        return new RestoreContext(previous);
    }

    private sealed class RestoreContext : IDisposable
    {
        private readonly SynchronizationContext? _previous;

        public RestoreContext(SynchronizationContext? previous) => _previous = previous;

        public void Dispose() => SynchronizationContext.SetSynchronizationContext(_previous);
    }

    private static Task<T> AssertCompleted<T>(Task<T> task)
    {
        Assert.True(task.IsCompleted, "The task waits on something that nothing completes.");
        return task;
    }

    private static Task AssertCompleted(Task task)
    {
        Assert.True(task.IsCompleted, "The task waits on something that nothing completes.");
        return task;
    }
}
