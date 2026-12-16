#nullable enable
using System;
using System.Threading.Tasks;
using System.Linq;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Retry;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Couchbase.UnitTests.Core.Diagnostics.PeriodicStats;

// RFC 0087 "Periodic stats".
public class PeriodicStatsCollectorTests
{
    #region Attempts

    [Fact]
    public void RecordAttempt_CountsEveryAttemptAndTimesThoseWithALatency()
    {
        var collector = new PeriodicStatsCollector(new FakeTimeProvider());

        collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(2), 150, collector);
        collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(4), null, collector);
        collector.Kv.RecordAttempt(null, null, collector);

        var kv = Assert.Single(collector.Collect().Services);
        Assert.Equal(StatsService.Kv, kv.Service);
        Assert.Equal(3, kv.Attempts.Count);
        Assert.Equal(2, kv.Attempts.Recorded);
        Assert.Equal(4000, kv.Attempts.Max);
        Assert.Equal(1, kv.ServerDuration!.Recorded);
        Assert.Equal(150, kv.ServerDuration.Max);
    }

    [Fact]
    public void Max_HasTheTimeItWasReached()
    {
        var clock = new FakeTimeProvider();
        var collector = new PeriodicStatsCollector(clock);
        clock.Advance(TimeSpan.FromSeconds(42));

        collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(9), null, collector);

        Assert.Equal(42, collector.Collect().Services[0].Attempts.MaxSeconds);
    }

    [Theory]
    [InlineData(OpCode.Helo)]
    [InlineData(OpCode.SaslList)]
    [InlineData(OpCode.SaslStart)]
    [InlineData(OpCode.SaslStep)]
    [InlineData(OpCode.SelectBucket)]
    [InlineData(OpCode.GetErrorMap)]
    [InlineData(OpCode.GetClusterConfig)]
    [InlineData(OpCode.GetCidByName)]
    [InlineData(OpCode.GetSidByName)]
    [InlineData(OpCode.GetCollectionsManifest)]
    public void Housekeeping_IsNotCounted(OpCode opCode)
    {
        Assert.True(PeriodicStatsCollector.IsHousekeeping(opCode));
    }

    [Theory]
    [InlineData(OpCode.Get)]
    [InlineData(OpCode.Set)]
    [InlineData(OpCode.NoOp)] // A ping.
    [InlineData(OpCode.ObserveSeqNo)] // Durability polling.
    [InlineData(OpCode.RangeScanContinue)]
    public void OtherOps_AreCounted(OpCode opCode)
    {
        Assert.False(PeriodicStatsCollector.IsHousekeeping(opCode));
    }

    #endregion

    #region Sampling

    [Fact]
    public void ShouldTime_WithSampleEveryOne_TimesEveryRequest()
    {
        var collector = new PeriodicStatsCollector(new FakeTimeProvider());

        Assert.All(Enumerable.Range(0, 10), _ => Assert.True(collector.ShouldTime()));
    }

    [Fact]
    public void ShouldTime_WithSampleEveryFour_TimesOneInFour()
    {
        var collector = new PeriodicStatsCollector(new FakeTimeProvider(), sampleEvery: 4);

        var timed = Enumerable.Range(0, 40).Count(_ => collector.ShouldTime());

        // The count is per thread, so it may start part way through a cycle: 10, or 11 when the first is timed.
        Assert.InRange(timed, 10, 11);
    }

    [Fact]
    public void SampleEvery_BelowOne_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PeriodicStatsCollector(new FakeTimeProvider(), 0));
    }

    #endregion

    #region Errors and retries

    [Theory]
    [InlineData(typeof(UnambiguousTimeoutException), "UnambiguousTimeout")]
    [InlineData(typeof(AmbiguousTimeoutException), "AmbiguousTimeout")]
    [InlineData(typeof(RequestCanceledException), "RequestCanceled")]
    [InlineData(typeof(OperationCanceledException), "RequestCanceled")]
    [InlineData(typeof(System.Threading.Tasks.TaskCanceledException), "RequestCanceled")]
    [InlineData(typeof(CouchbaseException), "Couchbase")]
    [InlineData(typeof(InvalidOperationException), "InvalidOperation")]
    public void ErrorName_IsTheClassNameWithoutException(Type type, string expected)
    {
        Assert.Equal(expected, PeriodicStatsCollector.ErrorName(StatsService.Kv, type));
    }

    [Theory]
    [InlineData(typeof(DocumentNotFoundException))]
    [InlineData(typeof(DocumentUnretrievableException))]
    [InlineData(typeof(DocumentExistsException))]
    [InlineData(typeof(CasMismatchException))]
    [InlineData(typeof(DocumentLockedException))]
    [InlineData(typeof(PathNotFoundException))]
    [InlineData(typeof(PathExistsException))]
    [InlineData(typeof(PathMismatchException))]
    public void ExpectedKvErrors_AreNotErrors_ButAreForHttpServices(Type type)
    {
        Assert.Null(PeriodicStatsCollector.ErrorName(StatsService.Kv, type));
        Assert.NotNull(PeriodicStatsCollector.ErrorName(StatsService.Query, type));
    }

    // Many operations can fail at the same time, also while the reporter collects.
    [Fact]
    public async Task RecordError_FromManyThreads_LosesNothing()
    {
        const int threads = 8;
        const int perThread = 20_000;
        var collector = new PeriodicStatsCollector(new FakeTimeProvider());
        long Timeouts() => collector.Collect().Services.Single(s => s.Service == StatsService.Kv).Errors
            .TryGetValue("UnambiguousTimeout", out var count) ? count : 0;

        var recording = Task.WhenAll(Enumerable.Range(0, threads).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < perThread; i++)
            {
                collector.RecordError(StatsService.Kv, typeof(UnambiguousTimeoutException));
            }
        })));
        long total = 0;
        while (!recording.IsCompleted)
        {
            total += Timeouts();
        }

        await recording;
        total += Timeouts();

        Assert.Equal(threads * perThread, total);
        Assert.Equal(0, Timeouts());
    }

    [Fact]
    public void RecordError_CountsByName_AndAnExpectedErrorNotAtAll()
    {
        var collector = new PeriodicStatsCollector(new FakeTimeProvider());

        collector.RecordError(StatsService.Kv, typeof(UnambiguousTimeoutException));
        collector.RecordError(StatsService.Kv, typeof(UnambiguousTimeoutException));
        collector.RecordError(StatsService.Kv, typeof(RequestCanceledException));
        collector.RecordError(StatsService.Kv, typeof(DocumentNotFoundException));
        collector.RecordError(StatsService.Query, typeof(InternalServerFailureException));

        var window = collector.Collect();
        var kv = window.Services.Single(s => s.Service == StatsService.Kv);
        var query = window.Services.Single(s => s.Service == StatsService.Query);
        Assert.Equal(2, kv.Errors["UnambiguousTimeout"]);
        Assert.Equal(1, kv.Errors["RequestCanceled"]);
        Assert.Equal(2, kv.Errors.Count);
        Assert.Equal(1, query.Errors["InternalServerFailure"]);
        Assert.Empty(collector.Collect().Services.Single(s => s.Service == StatsService.Kv).Errors);
    }

    [Fact]
    public void RecordRetry_CountsByReason()
    {
        var collector = new PeriodicStatsCollector(new FakeTimeProvider());

        collector.RecordRetry(RetryReason.KvNotMyVBucket);
        collector.RecordRetry(RetryReason.KvNotMyVBucket);
        collector.RecordRetry(RetryReason.NoRetry);

        var retries = collector.Collect().Retries;
        Assert.Equal(2, retries[RetryReason.KvNotMyVBucket]);
        Assert.Equal(1, retries[RetryReason.NoRetry]);
        Assert.Empty(collector.Collect().Retries);
    }

    #endregion

    #region Connections

    [Fact]
    public void Connections_AreCountedByOutcome()
    {
        var collector = new PeriodicStatsCollector(new FakeTimeProvider());
        var query = collector.For(StatsService.Query);

        query.RecordConnected();
        query.RecordConnectFailed(KvConnectFailureCategory.ConnectTimeout);
        query.RecordConnectFailed(KvConnectFailureCategory.ConnectTimeout);
        query.RecordDisconnect(unexpected: true);
        query.RecordDisconnect(unexpected: false, idle: true);
        query.RecordDisconnect(unexpected: false);

        var window = collector.Collect().Services.Single(s => s.Service == StatsService.Query);
        Assert.True(window.HasActivity);
        Assert.Equal(1, window.ConnectOk);
        Assert.Equal(2, window.ConnectFailures[KvConnectFailureCategory.ConnectTimeout]);
        Assert.Equal(1, window.DisconnectUnexpected);
        Assert.Equal(2, window.DisconnectClosed);
        Assert.Equal(1, window.DisconnectIdle);
        Assert.False(collector.Collect().Services.Single(s => s.Service == StatsService.Query).HasActivity);
    }

    #endregion
}
