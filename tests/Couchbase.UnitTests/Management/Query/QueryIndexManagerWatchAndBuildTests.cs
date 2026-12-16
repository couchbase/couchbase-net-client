#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.KeyValue;
using Couchbase.Management.Query;
using Couchbase.Query;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Management.Query
{
    /// <summary>
    /// WatchIndexesAsync and BuildDeferredIndexesAsync against RFC 0054. The watch waits on a
    /// <see cref="TimerSignallingTimeProvider"/>, so no test waits on the wall clock.
    /// </summary>
    public class QueryIndexManagerWatchAndBuildTests
    {
        private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);

        #region WatchIndexesAsync

        [Fact]
        public async Task Watch_AllOnline_Succeeds_After_One_Poll()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "online") });
            var manager = Manager(client, new TimerSignallingTimeProvider());

            await manager.WatchIndexesAsync("b", new[] { "idx" });

            Assert.Single(client.Calls);
        }

        [Fact]
        public async Task Watch_Waits_Until_Online_With_Exponential_Backoff_Capped_At_One_Second()
        {
            var polls = 0;
            var client = new ScriptedQueryClient(_ =>
                new[] { Index("idx", ++polls < 8 ? "building" : "online") });
            var time = new TimerSignallingTimeProvider();
            var manager = Manager(client, time);

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" });
            await time.AdvanceTimersUntilAsync(watch, Backstop);

            await watch;
            Assert.Equal(8, polls);
            Assert.Equal(new[] { 50, 100, 200, 400, 800, 1000, 1000 },
                time.TimerDueTimes.Select(t => (int)t.TotalMilliseconds));
        }

        [Fact]
        public async Task Watch_Timeout_Limits_The_Whole_Watch_And_Throws_UnambiguousTimeout()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "deferred") });
            var time = new TimerSignallingTimeProvider();
            var manager = Manager(client, time);

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().Timeout(TimeSpan.FromSeconds(3)));
            await time.AdvanceTimersUntilAsync(watch, Backstop);

            var ex = await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => watch);
            Assert.Contains("idx -> deferred", ex.Message);
            Assert.Equal(TimeSpan.FromSeconds(3), time.TimerDueTimes.Aggregate(TimeSpan.Zero, (a, t) => a + t));
        }

        [Fact]
        public async Task Watch_Passes_The_Remaining_Time_To_Each_Poll()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "deferred") });
            var time = new TimerSignallingTimeProvider();
            var manager = Manager(client, time);

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().Timeout(TimeSpan.FromSeconds(1)));
            await time.AdvanceTimersUntilAsync(watch, Backstop);
            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => watch);

            Assert.Equal(TimeSpan.FromSeconds(1), client.Calls[0].Timeout);
            Assert.Equal(TimeSpan.FromMilliseconds(950), client.Calls[1].Timeout);
        }

        [Fact]
        public async Task Watch_Infinite_Timeout_Polls_Until_Online()
        {
            var polls = 0;
            var client = new ScriptedQueryClient(_ =>
                new[] { Index("idx", ++polls < 200 ? "building" : "online") });
            var time = new TimerSignallingTimeProvider(hasDeadline: false);
            var manager = Manager(client, time, new ClusterOptions { ManagementTimeout = TimeSpan.FromSeconds(12) });

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().Timeout(Timeout.InfiniteTimeSpan));
            await time.AdvanceTimersUntilAsync(watch, Backstop);

            await watch;
            Assert.Equal(200, polls);
            // Each poll gets the configured management timeout: the server needs a finite one.
            Assert.All(client.Calls, c => Assert.Equal(TimeSpan.FromSeconds(12), c.Timeout));
        }

        // A timeout too long for the timer or HttpClient.Timeout means no deadline.
        [Theory]
        [InlineData(30)]
        [InlineData(50)]
        [InlineData(-1)]
        public async Task Watch_Timeout_Longer_Than_The_Timer_Allows_Means_No_Deadline(int days)
        {
            var timeout = days < 0 ? TimeSpan.MaxValue : TimeSpan.FromDays(days);
            var polls = 0;
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", ++polls < 3 ? "building" : "online") });
            var time = new TimerSignallingTimeProvider(hasDeadline: false);
            var manager = Manager(client, time);

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" }, new WatchQueryIndexOptions().Timeout(timeout));
            await time.AdvanceTimersUntilAsync(watch, Backstop);

            await watch;
            Assert.Equal(3, polls);
            Assert.All(client.Calls, c => Assert.Equal(ClusterOptions.Default.ManagementTimeout, c.Timeout));
        }

        [Fact]
        public async Task Watch_Zero_Timeout_Throws_Timeout_Without_A_Poll()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "online") });
            var manager = Manager(client, new FakeTimeProvider());

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => manager.WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().Timeout(TimeSpan.Zero)));
            Assert.Empty(client.Calls);
        }

        [Fact]
        public async Task Watch_Already_Cancelled_Throws_OperationCanceled_Without_A_Poll()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "online") });
            var manager = Manager(client, new FakeTimeProvider());
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.WatchIndexesAsync("b",
                new[] { "idx" }, new WatchQueryIndexOptions().CancellationToken(cts.Token)));
            Assert.Equal(cts.Token, ex.CancellationToken);
            Assert.Empty(client.Calls);
        }

        [Fact]
        public async Task Watch_Null_Index_Name_Throws_InvalidArgument()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "online") });
            var manager = Manager(client, new FakeTimeProvider());

            await Assert.ThrowsAsync<InvalidArgumentException>(() =>
                manager.WatchIndexesAsync("b", new[] { "idx", null! }));
            Assert.Empty(client.Calls);
        }

        // The query timeout is sent in whole milliseconds, so a remainder under 1 ms must not become "0ms".
        [Fact]
        public async Task Watch_Poll_Gets_At_Least_One_Millisecond()
        {
            var time = new FakeTimeProvider();
            var polls = 0;
            var client = new ScriptedQueryClient(_ =>
            {
                if (++polls == 1)
                {
                    // The first poll and the wait after it leave 0.5 ms.
                    time.Advance(TimeSpan.FromTicks(9_495_000)); // 949.5 ms; FromMilliseconds rounds to whole ms on .NET Framework
                }

                return new[] { Index("idx", polls < 2 ? "building" : "online") };
            });
            var manager = Manager(client, time);

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().Timeout(TimeSpan.FromSeconds(1)));
            time.Advance(TimeSpan.FromMilliseconds(50));
            await watch.WaitAsync(Backstop);

            Assert.Equal(TimeSpan.FromMilliseconds(1), client.Calls[1].Timeout);
        }

        [Fact]
        public async Task Watch_Negative_Timeout_Throws_InvalidArgument()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "online") });
            var manager = Manager(client, new TimerSignallingTimeProvider());

            await Assert.ThrowsAsync<InvalidArgumentException>(() => manager.WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().Timeout(TimeSpan.FromSeconds(-1))));
            Assert.Empty(client.Calls);
        }

        // A poll can time out on its own before the watch's deadline, for example on the server. The watch polls again.
        [Fact]
        public async Task Watch_Poll_That_Times_Out_Before_The_Deadline_Is_Sent_Again()
        {
            var polls = 0;
            var client = new ScriptedQueryClient(_ => ++polls == 1
                ? throw new AmbiguousTimeoutException("The poll timed out.")
                : new[] { Index("idx", "online") });
            var time = new TimerSignallingTimeProvider();
            var manager = Manager(client, time);

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().Timeout(TimeSpan.FromSeconds(3)));
            await time.AdvanceTimersUntilAsync(watch, Backstop);

            await watch;
            Assert.Equal(2, polls);
        }

        [Fact]
        public async Task Watch_Poll_Timeouts_Until_The_Deadline_Throw_The_Watch_Timeout()
        {
            var client = new ScriptedQueryClient(_ => throw new AmbiguousTimeoutException("The poll timed out."));
            var time = new TimerSignallingTimeProvider();
            var manager = Manager(client, time);

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().Timeout(TimeSpan.FromSeconds(3)));
            await time.AdvanceTimersUntilAsync(watch, Backstop);

            var ex = await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => watch);
            Assert.IsType<AmbiguousTimeoutException>(ex.InnerException);
        }

        [Fact]
        public async Task Collection_Watch_Duration_Limits_The_Whole_Watch()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "deferred") });
            var time = new TimerSignallingTimeProvider();
            var collectionManager = CollectionManager(Manager(client, time));

            var watch = collectionManager.WatchIndexesAsync(new[] { "idx" }, TimeSpan.FromMilliseconds(200),
                new WatchQueryIndexOptions());
            await time.AdvanceTimersUntilAsync(watch, Backstop);

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => watch);
            Assert.Equal(TimeSpan.FromMilliseconds(200), time.TimerDueTimes.Aggregate(TimeSpan.Zero, (a, t) => a + t));
        }

        [Fact]
        public async Task Watch_Unknown_Name_Throws_IndexNotFound()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("other", "online") });
            var manager = Manager(client, new TimerSignallingTimeProvider());

            await Assert.ThrowsAsync<IndexNotFoundException>(() => manager.WatchIndexesAsync("b", new[] { "typo" }));
        }

        [Fact]
        public async Task Watch_No_Indexes_Throws_IndexNotFound()
        {
            var client = new ScriptedQueryClient(_ => Array.Empty<QueryIndex>());
            var manager = Manager(client, new TimerSignallingTimeProvider());

            await Assert.ThrowsAsync<IndexNotFoundException>(() => manager.WatchIndexesAsync("b", new[] { "idx" }));
        }

        [Fact]
        public async Task Watch_Primary_Waits_For_The_Primary_Index()
        {
            var polls = 0;
            var client = new ScriptedQueryClient(_ => new[]
            {
                Index("#primary", ++polls < 3 ? "deferred" : "online", isPrimary: true),
                Index("idx", "online")
            });
            var time = new TimerSignallingTimeProvider();
            var manager = Manager(client, time);

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" }, new WatchQueryIndexOptions().WatchPrimary(true));
            await time.AdvanceTimersUntilAsync(watch, Backstop);

            await watch;
            Assert.Equal(3, polls);
        }

        [Fact]
        public async Task Watch_Primary_Without_A_Primary_Index_Throws_IndexNotFound()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "online") });
            var manager = Manager(client, new TimerSignallingTimeProvider());

            await Assert.ThrowsAsync<IndexNotFoundException>(() =>
                manager.WatchIndexesAsync("b", Array.Empty<string>(), new WatchQueryIndexOptions().WatchPrimary(true)));
        }

        [Fact]
        public async Task Watch_Without_WatchPrimary_Ignores_An_Offline_Primary_Index()
        {
            var client = new ScriptedQueryClient(_ => new[]
            {
                Index("#primary", "deferred", isPrimary: true),
                Index("idx", "online")
            });
            var manager = Manager(client, new TimerSignallingTimeProvider());

            await manager.WatchIndexesAsync("b", new[] { "idx" });
        }

        [Fact]
        public async Task Watch_Cancelled_Between_Polls_Throws_OperationCanceled()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "deferred") });
            var time = new TimerSignallingTimeProvider();
            var manager = Manager(client, time);
            using var cts = new CancellationTokenSource();

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" }, new WatchQueryIndexOptions().CancellationToken(cts.Token));
            await time.WaitForTimerAsync(Backstop);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
        }

        [Fact]
        public async Task Watch_Bucket_Level_Polls_The_Default_Collection()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "online") });
            var manager = Manager(client, new TimerSignallingTimeProvider());

            await manager.WatchIndexesAsync("b", new[] { "idx" });

            var call = Assert.Single(client.Calls);
            Assert.Contains("keyspace_id=$collectionName", call.Statement);
            Assert.Equal("_default", call.Parameters["$scopeName"]);
            Assert.Equal("_default", call.Parameters["$collectionName"]);
        }

        [Fact]
        public async Task Watch_Collection_Level_Polls_That_Collection()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "online") });
            var collectionManager = CollectionManager(Manager(client, new TimerSignallingTimeProvider()));

            await collectionManager.WatchIndexesAsync(new[] { "idx" }, TimeSpan.FromSeconds(5), new WatchQueryIndexOptions());

            var call = Assert.Single(client.Calls);
            Assert.Contains("keyspace_id=$collectionName", call.Statement);
            Assert.Equal("s", call.Parameters["$scopeName"]);
            Assert.Equal("c", call.Parameters["$collectionName"]);
        }

        [Fact]
        public async Task Watch_Deadline_Is_The_Timeout()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("idx", "online") });
            var time = new TimerSignallingTimeProvider();

            await Manager(client, time).WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().Timeout(TimeSpan.FromSeconds(3)));

            Assert.Equal(new[] { TimeSpan.FromSeconds(3) }, time.DeadlineDueTimes);
        }

        // The query's own timeout ends when it returns the result, so the watch must stop a stall in the rows.
        [Theory]
        [InlineData(StallAt.Query)]
        [InlineData(StallAt.Rows)]
        public async Task Watch_Stalled_Poll_Ends_At_The_Timeout(StallAt stallAt)
        {
            var client = new StallingQueryClient(stallAt);
            var time = new TimerSignallingTimeProvider();
            var manager = Manager(client, time);

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().Timeout(TimeSpan.FromSeconds(3)));
            await client.Stalled.WaitAsync(Backstop);
            time.Advance(TimeSpan.FromSeconds(3));

            var ex = await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => watch.WaitAsync(Backstop));
            Assert.Contains("still not ready after", ex.Message);
        }

        // The query client reports the caller's cancellation as a timeout. The watch reports it as a cancellation.
        [Theory]
        [InlineData(StallAt.Query)]
        [InlineData(StallAt.Rows)]
        public async Task Watch_Cancelled_During_A_Poll_Throws_OperationCanceled(StallAt stallAt)
        {
            var client = new StallingQueryClient(stallAt);
            var manager = Manager(client, new TimerSignallingTimeProvider());
            using var cts = new CancellationTokenSource();

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().CancellationToken(cts.Token));
            await client.Stalled.WaitAsync(Backstop);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.WaitAsync(Backstop));
        }

        // The result owns the response stream and the HTTP client, so a poll that ends during the rows must dispose it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Watch_Poll_Ended_During_The_Rows_Disposes_The_Result(bool cancel)
        {
            var client = new StallingQueryClient(StallAt.Rows);
            var time = new TimerSignallingTimeProvider();
            var manager = Manager(client, time);
            using var cts = new CancellationTokenSource();

            var watch = manager.WatchIndexesAsync("b", new[] { "idx" },
                new WatchQueryIndexOptions().Timeout(TimeSpan.FromSeconds(3)).CancellationToken(cts.Token));
            await client.Stalled.WaitAsync(Backstop);
            if (cancel)
            {
                cts.Cancel();
            }
            else
            {
                time.Advance(TimeSpan.FromSeconds(3));
            }

            await Assert.ThrowsAnyAsync<Exception>(() => watch.WaitAsync(Backstop));
            var result = Assert.Single(client.Results);
            Assert.True(result.Disposed);
        }

        #endregion

        #region BuildDeferredIndexesAsync

        [Fact]
        public async Task Build_Sends_One_Statement_For_All_Deferred_Indexes_Of_The_Collection()
        {
            var client = new ScriptedQueryClient(_ => new[]
            {
                Index("i1", "deferred"),
                Index("i2", "deferred"),
                Index("i3", "online"),
                Index("i4", "building"),
                Index("i5", "pending")
            });
            var manager = Manager(client, new TimerSignallingTimeProvider());

            await manager.BuildDeferredIndexesAsync("b",
                new BuildDeferredQueryIndexOptions { ScopeNameValue = "s", CollectionNameValue = "c" });

            Assert.Equal(2, client.Calls.Count);
            Assert.Equal("s", client.Calls[0].Parameters["$scopeName"]);
            Assert.Equal("c", client.Calls[0].Parameters["$collectionName"]);
            Assert.Equal("BUILD INDEX ON `b`.`s`.`c`(`i1`,`i2`) USING GSI;", client.Calls[1].Statement);
        }

        [Fact]
        public async Task Build_Bucket_Level_Lists_And_Builds_The_Default_Collection()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("i1", "deferred") });
            var manager = Manager(client, new TimerSignallingTimeProvider());

            await manager.BuildDeferredIndexesAsync("b");

            Assert.Equal(2, client.Calls.Count);
            Assert.Equal("_default", client.Calls[0].Parameters["$scopeName"]);
            Assert.Equal("_default", client.Calls[0].Parameters["$collectionName"]);
            Assert.Equal("BUILD INDEX ON `b`(`i1`) USING GSI;", client.Calls[1].Statement);
        }

        [Fact]
        public async Task Build_Gives_The_Build_Only_The_Time_The_List_Left()
        {
            var time = new FakeTimeProvider();
            var client = new ScriptedQueryClient(_ =>
            {
                time.Advance(TimeSpan.FromSeconds(2));
                return new[] { Index("i1", "deferred") };
            });
            var manager = Manager(client, time);

            await manager.BuildDeferredIndexesAsync("b",
                new BuildDeferredQueryIndexOptions().Timeout(TimeSpan.FromSeconds(5)));

            Assert.Equal(2, client.Calls.Count);
            Assert.Equal(TimeSpan.FromSeconds(5), client.Calls[0].Timeout);
            Assert.Equal(TimeSpan.FromSeconds(3), client.Calls[1].Timeout);
        }

        [Fact]
        public async Task Build_Throws_Timeout_Without_A_Build_When_The_List_Used_All_The_Time()
        {
            var time = new FakeTimeProvider();
            var client = new ScriptedQueryClient(_ =>
            {
                time.Advance(TimeSpan.FromSeconds(5));
                return new[] { Index("i1", "deferred") };
            });
            var manager = Manager(client, time);

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => manager.BuildDeferredIndexesAsync("b",
                new BuildDeferredQueryIndexOptions().Timeout(TimeSpan.FromSeconds(5))));
            Assert.Single(client.Calls);
        }

        [Fact]
        public async Task Build_Negative_Timeout_Throws_InvalidArgument()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("i1", "deferred") });
            var manager = Manager(client, new FakeTimeProvider());

            await Assert.ThrowsAsync<InvalidArgumentException>(() => manager.BuildDeferredIndexesAsync("b",
                new BuildDeferredQueryIndexOptions().Timeout(TimeSpan.FromSeconds(-1))));
            Assert.Empty(client.Calls);
        }

        // Without a deadline, the list and the BUILD get the management timeout, as the server needs a finite one.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Build_Without_A_Deadline_Sends_The_Management_Timeout(bool maxValue)
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("i1", "deferred") });
            var manager = Manager(client, new FakeTimeProvider(),
                new ClusterOptions { ManagementTimeout = TimeSpan.FromSeconds(12) });

            await manager.BuildDeferredIndexesAsync("b", new BuildDeferredQueryIndexOptions()
                .Timeout(maxValue ? TimeSpan.MaxValue : Timeout.InfiniteTimeSpan));

            Assert.Equal(2, client.Calls.Count);
            Assert.All(client.Calls, c => Assert.Equal(TimeSpan.FromSeconds(12), c.Timeout));
        }

        [Fact]
        public async Task Build_Zero_Timeout_Throws_Timeout_Without_A_Query()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("i1", "deferred") });
            var manager = Manager(client, new FakeTimeProvider());

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => manager.BuildDeferredIndexesAsync("b",
                new BuildDeferredQueryIndexOptions().Timeout(TimeSpan.Zero)));
            Assert.Empty(client.Calls);
        }

        [Fact]
        public async Task Build_Already_Cancelled_Throws_OperationCanceled_Without_A_Query()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("i1", "deferred") });
            var manager = Manager(client, new FakeTimeProvider());
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.BuildDeferredIndexesAsync("b",
                new BuildDeferredQueryIndexOptions().CancellationToken(cts.Token)));
            Assert.Equal(cts.Token, ex.CancellationToken);
            Assert.Empty(client.Calls);
        }

        // The query timeout is sent in whole milliseconds, so a remainder under 1 ms must not become "0ms".
        [Fact]
        public async Task Build_Gets_At_Least_One_Millisecond()
        {
            var time = new FakeTimeProvider();
            var client = new ScriptedQueryClient(_ =>
            {
                time.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(5000));
                return new[] { Index("i1", "deferred") };
            });
            var manager = Manager(client, time);

            await manager.BuildDeferredIndexesAsync("b",
                new BuildDeferredQueryIndexOptions().Timeout(TimeSpan.FromSeconds(5)));

            Assert.Equal(2, client.Calls.Count);
            Assert.Equal(TimeSpan.FromMilliseconds(1), client.Calls[1].Timeout);
        }

        [Fact]
        public async Task Build_Ignores_An_Index_Without_A_Name()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("i1", "deferred"), Index(null!, "deferred") });
            var manager = Manager(client, new FakeTimeProvider());

            await manager.BuildDeferredIndexesAsync("b");

            Assert.Equal("BUILD INDEX ON `b`(`i1`) USING GSI;", client.Calls[1].Statement);
        }

        [Fact]
        public async Task Build_Without_Deferred_Indexes_Sends_No_Build()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("i1", "online") });
            var manager = Manager(client, new TimerSignallingTimeProvider());

            await manager.BuildDeferredIndexesAsync("b");

            var call = Assert.Single(client.Calls);
            Assert.StartsWith("SELECT", call.Statement);
        }

        // The list's own timeout ends when it returns the result, so the build must stop a stall in the rows.
        [Theory]
        [InlineData(StallAt.Query)]
        [InlineData(StallAt.Rows)]
        public async Task Build_Stalled_List_Ends_At_The_Timeout_Without_A_Build(StallAt stallAt)
        {
            var client = new StallingQueryClient(stallAt);
            var time = new TimerSignallingTimeProvider();
            var manager = Manager(client, time);

            var build = manager.BuildDeferredIndexesAsync("b",
                new BuildDeferredQueryIndexOptions().Timeout(TimeSpan.FromSeconds(3)));
            await client.Stalled.WaitAsync(Backstop);
            time.Advance(TimeSpan.FromSeconds(3));

            var ex = await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => build.WaitAsync(Backstop));
            Assert.Contains("before the deferred indexes could be built", ex.Message);
            var statement = Assert.Single(client.Statements);
            Assert.StartsWith("SELECT", statement);
        }

        // The query client reports the caller's cancellation as a timeout. The build reports it as a cancellation.
        [Theory]
        [InlineData(StallAt.Query)]
        [InlineData(StallAt.Rows)]
        public async Task Build_Cancelled_During_The_List_Throws_OperationCanceled(StallAt stallAt)
        {
            var client = new StallingQueryClient(stallAt);
            var manager = Manager(client, new TimerSignallingTimeProvider());
            using var cts = new CancellationTokenSource();

            var build = manager.BuildDeferredIndexesAsync("b",
                new BuildDeferredQueryIndexOptions().CancellationToken(cts.Token));
            await client.Stalled.WaitAsync(Backstop);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build.WaitAsync(Backstop));
            Assert.Single(client.Statements);
        }

        [Fact]
        public async Task Build_Cancelled_During_The_Build_Throws_OperationCanceled()
        {
            var client = new StallingQueryClient(StallAt.Query, stallOnlyBuild: true);
            var manager = Manager(client, new TimerSignallingTimeProvider());
            using var cts = new CancellationTokenSource();

            var build = manager.BuildDeferredIndexesAsync("b",
                new BuildDeferredQueryIndexOptions().CancellationToken(cts.Token));
            await client.Stalled.WaitAsync(Backstop);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build.WaitAsync(Backstop));
            Assert.Equal(2, client.Statements.Count);
            Assert.StartsWith("BUILD", client.Statements[1]);
        }

        [Fact]
        public async Task Every_Statement_Disposes_Its_Result()
        {
            var client = new ScriptedQueryClient(_ => new[] { Index("i1", "deferred") });
            var manager = Manager(client, new TimerSignallingTimeProvider());

            await manager.GetAllIndexesAsync("b");
            await manager.BuildDeferredIndexesAsync("b");
            await manager.CreateIndexAsync("b", "i2", new[] { "f" });
            await manager.CreatePrimaryIndexAsync("b");
            await manager.DropIndexAsync("b", "i2");
            await manager.DropPrimaryIndexAsync("b");

            Assert.Equal(7, client.Results.Count);
            Assert.All(client.Results, r => Assert.True(r.Disposed));
        }

        #endregion

        #region Helpers

        private static QueryIndex Index(string name, string state, bool isPrimary = false) =>
            new() { Name = name, State = state, IsPrimary = isPrimary };

        private static QueryIndexManager Manager(IQueryClient client, TimeProvider time,
            ClusterOptions? clusterOptions = null) =>
            new(client, new Mock<ILogger<QueryIndexManager>>().Object, new Redactor(RedactionLevel.None),
                timeProvider: time, clusterOptions: clusterOptions);

        private static CollectionQueryIndexManager CollectionManager(IQueryIndexManager inner)
        {
            var scope = new Mock<IScope>();
            scope.Setup(s => s.Name).Returns("s");
            var collection = new Mock<ICouchbaseCollection>();
            collection.Setup(c => c.Name).Returns("c");
            collection.Setup(c => c.Scope).Returns(scope.Object);
            var bucket = new Mock<IBucket>();
            bucket.Setup(b => b.Name).Returns("b");
            return new CollectionQueryIndexManager(inner, bucket.Object, collection.Object);
        }

        /// <summary>
        /// A <see cref="FakeTimeProvider"/> that records each timer's due time and signals its creation,
        /// so a test can advance the clock only once the watch is waiting. A watch first starts its deadline
        /// timer: that one is kept apart, in <see cref="DeadlineDueTimes"/>, and does not signal. A watch with
        /// no deadline (pass <c>hasDeadline: false</c>) or a zero timeout starts no deadline timer: use a plain
        /// <see cref="FakeTimeProvider"/> for a zero timeout.
        /// </summary>
        private sealed class TimerSignallingTimeProvider : FakeTimeProvider
        {
            private readonly SemaphoreSlim _timerCreated = new(0);
            private bool _deadlineSeen;

            /// <param name="hasDeadline">False when the watch has an infinite timeout, so it starts no deadline timer.</param>
            public TimerSignallingTimeProvider(bool hasDeadline = true) => _deadlineSeen = !hasDeadline;

            public List<TimeSpan> TimerDueTimes { get; } = new();

            public List<TimeSpan> DeadlineDueTimes { get; } = new();

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                var timer = base.CreateTimer(callback, state, dueTime, period);
                lock (TimerDueTimes)
                {
                    if (!_deadlineSeen)
                    {
                        _deadlineSeen = true;
                        DeadlineDueTimes.Add(dueTime);
                        return timer;
                    }

                    TimerDueTimes.Add(dueTime);
                }

                _timerCreated.Release();
                return timer;
            }

            public async Task WaitForTimerAsync(TimeSpan backstop)
            {
                Assert.True(await _timerCreated.WaitAsync(backstop), "The watch did not start a timer.");
            }

            /// <summary>Fires each timer the task starts until the task completes.</summary>
            public async Task AdvanceTimersUntilAsync(Task task, TimeSpan backstop)
            {
                while (true)
                {
                    // Cancel the wait when the task wins, so that no backstop timer is left running.
                    using var stop = new CancellationTokenSource();
                    var timer = _timerCreated.WaitAsync(backstop, stop.Token);
                    var first = await Task.WhenAny(task, timer).ConfigureAwait(false);
                    if (first == task)
                    {
                        stop.Cancel();
                        return;
                    }

                    Assert.True(await timer, "The watch neither completed nor started a timer.");
                    TimeSpan due;
                    lock (TimerDueTimes) due = TimerDueTimes[TimerDueTimes.Count - 1];
                    Advance(due);
                }
            }
        }

        private sealed record QueryCall(string Statement, IDictionary<string, object?> Parameters, TimeSpan? Timeout);

        /// <summary>
        /// Records each statement with its named parameters and timeout. SELECTs return the rows the
        /// script gives; other statements return no rows.
        /// </summary>
        private sealed class ScriptedQueryClient : IQueryClient
        {
            private readonly Func<string, IEnumerable<QueryIndex>> _indexes;

            public ScriptedQueryClient(Func<string, IEnumerable<QueryIndex>> indexes) => _indexes = indexes;

            public List<QueryCall> Calls { get; } = new();

            public List<ITrackedResult> Results { get; } = new();

            public DateTime? LastActivity => null;

            public int InvalidateQueryCache() => 0;

            public void UpdateClusterCapabilities(ClusterCapabilities clusterCapabilities)
            {
            }

            public Task<IQueryResult<T>> QueryAsync<T>(string statement, QueryOptions options, IRequest? request = null,
                CancellationToken attemptToken = default)
            {
                var timeout = options.TimeoutValue;
                options.Statement(statement);
                Calls.Add(new QueryCall(statement, options.GetFormValues(), timeout));

                IEnumerable<T> rows = statement.StartsWith("SELECT", StringComparison.Ordinal)
                    ? _indexes(statement).Cast<T>().ToList()
                    : Array.Empty<T>();
                var result = new RowsResult<T>(rows);
                Results.Add(result);
                return Task.FromResult<IQueryResult<T>>(result);
            }
        }

        public enum StallAt
        {
            Query,
            Rows
        }

        /// <summary>
        /// A query client whose query never ends by itself: it waits on the token in the query, as for a slow
        /// server, or in the rows. A cancelled query ends as the real client reports it, with a timeout exception.
        /// With <c>stallOnlyBuild</c>, a SELECT returns one deferred index and only the BUILD stalls.
        /// </summary>
        private sealed class StallingQueryClient : IQueryClient
        {
            private readonly StallAt _stallAt;
            private readonly bool _stallOnlyBuild;
            private readonly TaskCompletionSource<bool> _stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public StallingQueryClient(StallAt stallAt, bool stallOnlyBuild = false)
            {
                _stallAt = stallAt;
                _stallOnlyBuild = stallOnlyBuild;
            }

            public Task Stalled => _stalled.Task;

            public List<string> Statements { get; } = new();

            public List<ITrackedResult> Results { get; } = new();

            public DateTime? LastActivity => null;

            public int InvalidateQueryCache() => 0;

            public void UpdateClusterCapabilities(ClusterCapabilities clusterCapabilities)
            {
            }

            public async Task<IQueryResult<T>> QueryAsync<T>(string statement, QueryOptions options, IRequest? request = null,
                CancellationToken attemptToken = default)
            {
                Statements.Add(statement);
                if (_stallOnlyBuild && statement.StartsWith("SELECT", StringComparison.Ordinal))
                {
                    return new RowsResult<T>(new[] { Index("i1", "deferred") }.Cast<T>().ToList());
                }

                if (_stallAt == StallAt.Rows)
                {
                    var result = new StalledRowsResult<T>(_stalled);
                    Results.Add(result);
                    return result;
                }

                _stalled.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.Infinite, options.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException e)
                {
                    throw new AmbiguousTimeoutException("The query was timed out via the Token.", e);
                }

                throw new InvalidOperationException("The query cannot end without a cancellation.");
            }
        }

        /// <summary>A fake query result that records whether it was disposed.</summary>
        private interface ITrackedResult
        {
            bool Disposed { get; }
        }

        private sealed class StalledRowsResult<T> : IQueryResult<T>, ITrackedResult
        {
            private readonly TaskCompletionSource<bool> _stalled;

            public StalledRowsResult(TaskCompletionSource<bool> stalled) => _stalled = stalled;

            public async IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            {
                _stalled.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                yield break;
            }

            public IAsyncEnumerable<T> Rows => this;

            public QueryMetaData? MetaData => null;

            public List<Error> Errors { get; } = new();

            public RetryReason RetryReason => RetryReason.NoRetry;

            public bool Disposed { get; private set; }

            public void Dispose() => Disposed = true;
        }

        private sealed class RowsResult<T> : IQueryResult<T>, ITrackedResult
        {
            private readonly IEnumerable<T> _rows;

            public RowsResult(IEnumerable<T> rows) => _rows = rows;

            public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
                _rows.ToAsyncEnumerable().GetAsyncEnumerator(cancellationToken);

            public IAsyncEnumerable<T> Rows => this;
            public QueryMetaData? MetaData => null;
            public List<Error> Errors { get; } = new();
            public RetryReason RetryReason => RetryReason.NoRetry;

            public bool Disposed { get; private set; }

            public void Dispose() => Disposed = true;
        }

        #endregion
    }
}
