#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Couchbase.Client.Transactions;
using Couchbase.Client.Transactions.Components;
using Couchbase.Client.Transactions.Config;
using Couchbase.Client.Transactions.Error.External;
using Couchbase.Client.Transactions.Internal;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.KeyValue;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using WaitPoints = Couchbase.Client.Transactions.Components.OperationWrapper.WaitPoints;

namespace Couchbase.UnitTests.Transactions;

/// <summary>
/// The switch to query mode, commit and rollback must wait for every operation in flight
/// (transactions spec, ExtThreadSafety: LockAndAddKVOp and WaitForKVAndLock). If they do not,
/// a KV write staged after BEGIN WORK is not committed.
/// <para>
/// The tests are deterministic. A test hook pauses a KV operation just after it passes the start
/// gate, which is the interleaving that lost a write in FIT. Another hook reports each time the
/// wrapper starts to wait, so a test proves that a step is blocked where it should be before it
/// releases the step that blocks it. The wrapper resumes its waiters on the thread pool, so the
/// tests await each step with a backstop that fails a regression instead of hanging. No test
/// asserts on a clock.
/// </para>
/// </summary>
public class OperationWrapperTests
{
    // Bounds every wait, so a regression fails instead of hanging.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task QueryModeSwitch_WaitsForKvOperationThatPassedTheStartGate()
    {
        var (wrapper, _) = CreateWrapper();
        var waits = new WaitLog(wrapper);
        var events = new EventLog();
        var pause = new PauseAfterStartGate(wrapper);

        var kv = KvOrQueryOperation(wrapper, events);
        Assert.True(pause.IsPaused);

        var query = FirstQuery(wrapper, events);
        await waits.Reached(WaitPoints.Operations);
        Assert.Empty(events.Snapshot());

        pause.Resume();

        Assert.Equal("kv", await kv.WaitAsync(Deadline));
        await query.WaitAsync(Deadline);
        Assert.Equal(new[] { "kv operation", "BEGIN WORK" }, events.Snapshot());
    }

    [Fact]
    public async Task Commit_WaitsForKvOperationThatPassedTheStartGate()
    {
        var (wrapper, _) = CreateWrapper();
        var waits = new WaitLog(wrapper);
        var events = new EventLog();
        var pause = new PauseAfterStartGate(wrapper);

        var kv = KvOrQueryOperation(wrapper, events);
        Assert.True(pause.IsPaused);

        var commit = Commit(wrapper, events);
        await waits.Reached(WaitPoints.Operations);
        Assert.Empty(events.Snapshot());

        pause.Resume();

        await kv.WaitAsync(Deadline);
        await commit.WaitAsync(Deadline);
        Assert.Equal(new[] { "kv operation", "COMMIT, query mode: False" }, events.Snapshot());
    }

    [Fact]
    public async Task KvOperationStartedDuringQueryModeSwitch_RunsInQueryMode()
    {
        var (wrapper, _) = CreateWrapper();
        var waits = new WaitLog(wrapper);
        var events = new EventLog();
        var beginWork = new TaskCompletionSource<bool>();

        var query = wrapper.WrapQueryOperationAsync(async () =>
        {
            events.Add("BEGIN WORK started");
            await beginWork.Task.ConfigureAwait(false);
            wrapper.SetQueryMode();
            wrapper.ResetShouldBlockTaskStarting();
            return 0;
        });
        Assert.Equal(new[] { "BEGIN WORK started" }, events.Snapshot());

        var kv = KvOrQueryOperation(wrapper, events);
        await waits.Reached(WaitPoints.StartGate);

        beginWork.SetResult(true);

        await query.WaitAsync(Deadline);
        Assert.Equal("query", await kv.WaitAsync(Deadline));
        Assert.Equal(new[] { "BEGIN WORK started", "kv operation in query mode" }, events.Snapshot());
    }

    [Fact]
    public async Task CommitWaitingWithFirstQuery_RunsAfterTheQueryInQueryMode()
    {
        var (wrapper, _) = CreateWrapper();
        var waits = new WaitLog(wrapper);
        var events = new EventLog();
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
        await waits.Reached(WaitPoints.CloserLock);
        Assert.Empty(events.Snapshot());

        pause.Resume();

        await kv.WaitAsync(Deadline);
        await events.Seen("BEGIN WORK");
        Assert.Equal(new[] { "kv operation", "BEGIN WORK" }, events.Snapshot());
        Assert.False(commit.IsCompleted);

        queryDone.SetResult(true);

        await query.WaitAsync(Deadline);
        await commit.WaitAsync(Deadline);
        Assert.Equal(new[] { "kv operation", "BEGIN WORK", "query done", "COMMIT, query mode: True" },
            events.Snapshot());
    }

    [Fact]
    public async Task FirstQueryWaitingWithCommit_DoesNotSendBeginWorkDuringTheCommit()
    {
        var (wrapper, _) = CreateWrapper();
        var waits = new WaitLog(wrapper);
        var events = new EventLog();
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
        await waits.Reached(WaitPoints.CloserLock);
        Assert.Empty(events.Snapshot());

        pause.Resume();

        await kv.WaitAsync(Deadline);
        await events.Seen("commit, query mode: False");
        Assert.Equal(new[] { "kv operation", "commit, query mode: False" }, events.Snapshot());
        Assert.False(query.IsCompleted);

        commitDone.SetResult(true);

        await commit.WaitAsync(Deadline);
        await query.WaitAsync(Deadline);
        Assert.Equal(new[] { "kv operation", "commit, query mode: False", "commit done", "BEGIN WORK" },
            events.Snapshot());
    }

    [Fact]
    public async Task FirstQueryWithoutBeginWork_OpensTheStartGate()
    {
        var (wrapper, _) = CreateWrapper();
        var events = new EventLog();

        // An implicit transaction sets query mode but sends no BEGIN WORK, so nothing in the
        // operation opens the gate.
        await wrapper.WrapQueryOperationAsync(() =>
        {
            wrapper.SetQueryMode();
            return Task.FromResult(0);
        }).WaitAsync(Deadline);

        Assert.Equal("query", await KvOrQueryOperation(wrapper, events).WaitAsync(Deadline));
    }

    [Fact]
    public async Task CommitInQueryMode_WaitsForApplicationQueryInFlight()
    {
        var (wrapper, _) = CreateWrapper();
        var events = new EventLog();
        await FirstQuery(wrapper, events).WaitAsync(Deadline);
        var waits = new WaitLog(wrapper);
        var releaseQuery = new TaskCompletionSource<bool>();

        var query = ApplicationQuery(wrapper, events, releaseQuery.Task);
        await events.Seen("query started");

        var commit = Commit(wrapper, events);
        await waits.Reached(WaitPoints.Operations);
        Assert.False(commit.IsCompleted);

        releaseQuery.SetResult(true);

        await query.WaitAsync(Deadline);
        await commit.WaitAsync(Deadline);
        Assert.Equal(new[] { "BEGIN WORK", "query started", "query done", "COMMIT, query mode: True" },
            events.Snapshot());
    }

    [Fact]
    public async Task ApplicationQueryWaitingForTheQueryModeSwitch_IsCountedInQueryMode()
    {
        var (wrapper, _) = CreateWrapper();
        var waits = new WaitLog(wrapper);
        var events = new EventLog();
        var beginWork = new TaskCompletionSource<bool>();
        var releaseQuery = new TaskCompletionSource<bool>();

        var first = wrapper.WrapQueryOperationAsync(async () =>
        {
            events.Add("BEGIN WORK started");
            await beginWork.Task.ConfigureAwait(false);
            wrapper.SetQueryMode();
            wrapper.ResetShouldBlockTaskStarting();
            return 0;
        });

        // This query sees no query mode yet, so it waits for _queryLock without being counted.
        var query = ApplicationQuery(wrapper, events, releaseQuery.Task);
        await waits.Reached(WaitPoints.QueryLock);

        beginWork.SetResult(true);
        await first.WaitAsync(Deadline);
        await events.Seen("query started");

        var commit = Commit(wrapper, events);
        await waits.Reached(WaitPoints.Operations);
        Assert.False(commit.IsCompleted);

        releaseQuery.SetResult(true);

        await query.WaitAsync(Deadline);
        await commit.WaitAsync(Deadline);
        Assert.Equal(new[] { "BEGIN WORK started", "query started", "query done", "COMMIT, query mode: True" },
            events.Snapshot());
    }

    [Theory]
    [InlineData(true, "No queries are allowed in transactions with binary documents")]
    [InlineData(false, "No queries are allowed in transactions with expiry")]
    public async Task QueryModeSwitch_RefusesWhatAKvOperationInFlightStaged(bool binary, string reason)
    {
        var (wrapper, ctx) = CreateWrapper();
        var waits = new WaitLog(wrapper);
        var events = new EventLog();
        var pause = new PauseAfterStartGate(wrapper);

        var kv = wrapper.WrapOperationAsync(
            () =>
            {
                events.Add("kv operation");
                ctx.StagedMutations.Add(binary
                    ? StagedInsert(new Flags { DataFormat = DataFormat.Binary }, expiry: null)
                    : StagedInsert(flags: null, expiry: DateTimeOffset.UtcNow.AddMinutes(5)));
                return Task.FromResult("kv");
            },
            () => Task.FromResult("query"));
        Assert.True(pause.IsPaused);

        // Nothing is staged yet, so the query passes any check that runs before the wait.
        var query = FirstQuery(wrapper, events);
        await waits.Reached(WaitPoints.Operations);

        pause.Resume();

        Assert.Equal("kv", await kv.WaitAsync(Deadline));
        var error = await Assert.ThrowsAsync<TransactionOperationFailedException>(() => query.WaitAsync(Deadline));
        var cause = Assert.IsType<FeatureNotAvailableException>(error.Cause);
        Assert.Equal(reason, cause.Message);
        Assert.Equal(new[] { "kv operation" }, events.Snapshot());
        Assert.False(wrapper.IsQueryMode);
        Assert.Contains(error, ctx.PreviousErrors);

        // The refused switch opened the start gate again.
        Assert.Equal("kv", await KvOrQueryOperation(wrapper, events).WaitAsync(Deadline));
    }

    private static (OperationWrapper Wrapper, AttemptContext Context) CreateWrapper()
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
        return (new OperationWrapper(ctx, NullLoggerFactory.Instance), ctx);
    }

    private static StagedMutation StagedInsert(Flags? flags, DateTimeOffset? expiry)
    {
        var bucket = new Mock<IBucket>();
        bucket.Setup(b => b.Name).Returns("default");
        var scope = new Mock<IScope>();
        scope.Setup(s => s.Name).Returns("_default");
        scope.Setup(s => s.Bucket).Returns(bucket.Object);
        var collection = new Mock<ICouchbaseCollection>();
        collection.Setup(c => c.Name).Returns("_default");
        collection.Setup(c => c.Scope).Returns(scope.Object);
        var doc = TransactionGetResult.FromInsert(collection.Object, "doc-1",
            new Mock<IContentAsWrapper>().Object, "txn-1", "attempt-1", "atr-1",
            "default", "_default", "_default", updatedCas: 1, isDeleted: false);
        return new StagedMutation(doc, ReadOnlyMemory<byte>.Empty, flags, StagedMutationType.Insert,
            expiry: expiry);
    }

    private static Task<string> KvOrQueryOperation(OperationWrapper wrapper, EventLog events) =>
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
    private static Task<int> FirstQuery(OperationWrapper wrapper, EventLog events) =>
        wrapper.WrapQueryOperationAsync(() =>
        {
            events.Add("BEGIN WORK");
            wrapper.SetQueryMode();
            wrapper.ResetShouldBlockTaskStarting();
            return Task.FromResult(0);
        });

    /// <summary>
    /// A query that the application runs with QueryAsync, held until <paramref name="release"/>.
    /// </summary>
    private static Task<int> ApplicationQuery(OperationWrapper wrapper, EventLog events, Task release) =>
        wrapper.WrapQueryOperationAsync(async () =>
        {
            events.Add("query started");
            await release.ConfigureAwait(false);
            events.Add("query done");
            return 0;
        }, isApplicationQuery: true);

    /// <summary>
    /// What a commit does: wait as the closer, then in query mode send COMMIT through the query
    /// wrapper (closer lock, then query lock), as CommitWithQuery does.
    /// </summary>
    private static Task Commit(OperationWrapper wrapper, EventLog events) =>
        wrapper.WaitOnTasksThenPerformUnderLockAsync(async () =>
        {
            if (!wrapper.IsQueryMode)
            {
                events.Add("COMMIT, query mode: False");
                return;
            }

            await wrapper.WrapQueryOperationAsync(() =>
            {
                events.Add("COMMIT, query mode: True");
                return Task.FromResult(0);
            }).ConfigureAwait(false);
        });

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

    /// <summary>
    /// The steps the operations took, in order. Steps can run on the thread pool.
    /// </summary>
    private sealed class EventLog
    {
        private readonly object _lock = new();
        private readonly List<string> _events = new();
        private readonly Dictionary<string, TaskCompletionSource<bool>> _seen = new();

        public void Add(string step)
        {
            TaskCompletionSource<bool> seen;
            lock (_lock)
            {
                _events.Add(step);
                seen = SeenLocked(step);
            }

            seen.TrySetResult(true);
        }

        public Task Seen(string step)
        {
            lock (_lock)
            {
                return SeenLocked(step).Task.WaitAsync(Deadline);
            }
        }

        public string[] Snapshot()
        {
            lock (_lock)
            {
                return _events.ToArray();
            }
        }

        private TaskCompletionSource<bool> SeenLocked(string step)
        {
            if (!_seen.TryGetValue(step, out var seen))
            {
                seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _seen[step] = seen;
            }

            return seen;
        }
    }

    /// <summary>
    /// Records each time the wrapper starts to wait, by <see cref="WaitPoints"/>.
    /// </summary>
    private sealed class WaitLog
    {
        private readonly object _lock = new();
        private readonly List<string> _waits = new();
        private readonly List<(string Point, TaskCompletionSource<bool> Reached)> _pending = new();

        public WaitLog(OperationWrapper wrapper) => wrapper.TestHookWaiting = Record;

        /// <summary>
        /// Completes once the wrapper has started to wait at <paramref name="point"/>.
        /// </summary>
        public Task Reached(string point)
        {
            lock (_lock)
            {
                if (_waits.Contains(point))
                {
                    return Task.CompletedTask;
                }

                var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending.Add((point, reached));
                return reached.Task.WaitAsync(Deadline);
            }
        }

        private void Record(string point)
        {
            List<TaskCompletionSource<bool>> reached;
            lock (_lock)
            {
                _waits.Add(point);
                reached = _pending.Where(p => p.Point == point).Select(p => p.Reached).ToList();
                _pending.RemoveAll(p => p.Point == point);
            }

            foreach (var r in reached)
            {
                r.TrySetResult(true);
            }
        }
    }
}
