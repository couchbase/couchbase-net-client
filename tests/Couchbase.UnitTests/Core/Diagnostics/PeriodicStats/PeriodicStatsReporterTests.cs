#nullable enable
using System;
using System.Threading;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.Retry;
using Couchbase.UnitTests.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace Couchbase.UnitTests.Core.Diagnostics.PeriodicStats;

// RFC 0087 "Periodic stats": output, windows, breakdowns and delivery.
public class PeriodicStatsReporterTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 14, 2, 30, TimeSpan.Zero);
    private const long Gb = 1L << 30;

    private sealed class FakeSampler : ISystemSampler
    {
        public int ProcessorCount { get; set; } = 4;

        // Host CPU counters that do not move give no host CPU, as on a platform that does not report it.
        public SystemSample Next { get; set; } = new(TimeSpan.Zero, 0, 0, Gb, null, 2 * Gb, 2 * Gb, 0,
            TimeSpan.Zero, null, null);

        public Exception? Error { get; set; }

        public SystemSample Sample() => Error is null ? Next : throw Error;
    }

    private sealed class Harness : IDisposable
    {
        public Harness(Action<PeriodicStatsOptions>? configure = null, DateTimeOffset? start = null,
            Exception? samplerError = null)
        {
            Sampler.Error = samplerError;
            Clock = new FakeTimeProvider(start ?? Start);
            Options = new PeriodicStatsOptions { OnReport = report => Reports.Add(report) };
            configure?.Invoke(Options);
            Collector = new PeriodicStatsCollector(Clock, Options.SampleEvery) { StartedAt = Clock.GetUtcNow() };
            Reporter = new PeriodicStatsReporter(Collector, Options, "d6ee3fed6505a311", Clock, Sampler,
                () => KvInFlight, Logger);
            Reporter.Start();
        }

        public FakeTimeProvider Clock { get; }
        public PeriodicStatsOptions Options { get; }
        public PeriodicStatsCollector Collector { get; }
        public FakeSampler Sampler { get; } = new();
        public ListLogger<PeriodicStatsReporter> Logger { get; } = new();
        public PeriodicStatsReporter Reporter { get; }
        public List<PeriodicStatsReport> Reports { get; } = new();
        public long KvInFlight { get; set; }

        public IReadOnlyList<string> Logged => Logger.Entries.Where(e => e.Level == LogLevel.Information)
            .Select(e => e.Message).ToList();

        // Moves the clock one second at a time, as the sampler runs once a second.
        public void AdvanceTo(DateTimeOffset time)
        {
            while (Clock.GetUtcNow() < time)
            {
                var step = time - Clock.GetUtcNow();
                Clock.Advance(step < TimeSpan.FromSeconds(1) ? step : TimeSpan.FromSeconds(1));
            }
        }

        public void Dispose() => Reporter.Dispose();
    }

    private static DateTimeOffset At(int hour, int minute, int second = 0) =>
        new(2026, 12, 15, hour, minute, second, TimeSpan.Zero);

    #region Windows

    [Theory]
    [InlineData("14:02:30", "14:03:00")]
    [InlineData("14:03:00", "14:04:00")]
    [InlineData("14:04:59", "14:05:00")]
    public void NextBoundary_IsTheNextWholeMinuteWithTheDefaults(string now, string expected)
    {
        using var harness = new Harness();

        var boundary = harness.Reporter.NextBoundary(DateTimeOffset.Parse("2026-12-15T" + now + "Z"));

        Assert.Equal(DateTimeOffset.Parse("2026-12-15T" + expected + "Z"), boundary);
    }

    // The timers live as long as the cluster, so they must not keep the ExecutionContext of the code that made it.
    [Fact]
    public void Timers_DoNotCaptureTheExecutionContext()
    {
        var clock = new FlowRecordingTimeProvider();
        var options = new PeriodicStatsOptions();
        using var reporter = new PeriodicStatsReporter(new PeriodicStatsCollector(clock), options, "instance", clock,
            new FakeSampler(), () => 0, new ListLogger<PeriodicStatsReporter>());

        reporter.Start();

        Assert.Equal([true, true], clock.FlowSuppressed);
        Assert.False(ExecutionContext.IsFlowSuppressed());
    }

    // An exception on a timer thread ends the process. FakeTimeProvider runs the callbacks in Advance, so one would
    // come out of AdvanceTo.
    [Fact]
    public void SystemValuesCannotBeRead_TheStatsGoOn()
    {
        var error = new InvalidOperationException("no CPU time");
        using var harness = new Harness(samplerError: error);
        harness.Collector.RecordError(StatsService.Query, typeof(ParsingFailureException));
        harness.KvInFlight = 7;

        harness.AdvanceTo(At(14, 5));
        harness.AdvanceTo(At(14, 10));
        harness.Reporter.Dispose();

        Assert.Equal(2, harness.Reports.Count);
        Assert.Contains("ParsingFailure=1", harness.Reports[0].Text);
        Assert.Contains("inflight max=7", harness.Reports[1].Text);
        Assert.All(harness.Logger.Entries.Where(e => e.Message.Contains("could not")),
            e => Assert.Equal(LogLevel.Debug, e.Level));
        Assert.Contains(harness.Logger.Entries, e => e.Message.Contains("could not read the system values"));
    }

    // The CPU counters are cumulative, so a gap must not turn into a peak. Here the process uses one core of four.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SystemValuesReadAgain_TheCpuHasNoFalsePeak(bool failsFromTheStart)
    {
        var error = new InvalidOperationException("no CPU time");
        using var harness = new Harness(start: At(14, 0), samplerError: failsFromTheStart ? error : null);
        for (var second = 1; second <= 300; second++)
        {
            harness.Sampler.Error = second <= 20 && (failsFromTheStart || second > 10) ? error : null;
            // A process that has run for long already, when the first values are late.
            var used = (failsFromTheStart ? 1000 : 0) + second;
            harness.Sampler.Next = harness.Sampler.Next with { ProcessCpu = TimeSpan.FromSeconds(used) };
            harness.AdvanceTo(At(14, 0).AddSeconds(second));
        }

        Assert.Contains("cpu proc avg=25% max=25%", Assert.Single(harness.Reports).Text);
    }

    // The boundary timer runs once, so a boundary that fails must still start the next one.
    [Fact]
    public void BoundaryFails_TheNextOneStillRuns()
    {
        var clock = new FakeTimeProvider(At(14, 0));
        var collector = new PeriodicStatsCollector(clock) { StartedAt = clock.GetUtcNow() };
        var reports = new List<PeriodicStatsReport>();
        var logger = new ListLogger<PeriodicStatsReporter>();
        var sampler = new FailingProcessorCountSampler();
        using var reporter = new PeriodicStatsReporter(collector, new PeriodicStatsOptions { OnReport = reports.Add },
            "instance", clock, sampler, () => 0, logger);
        reporter.Start();

        sampler.Fail = true;
        clock.Advance(TimeSpan.FromMinutes(1));
        sampler.Fail = false;
        for (var minute = 2; minute <= 5; minute++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Single(reports);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("could not close a window"));
    }

    // Fails outside the read of the system values.
    private sealed class FailingProcessorCountSampler : ISystemSampler
    {
        private readonly FakeSampler _inner = new();

        public bool Fail { get; set; }

        public int ProcessorCount => Fail ? throw new InvalidOperationException("no cores") : _inner.ProcessorCount;

        public SystemSample Sample() => _inner.Sample();
    }

    private sealed class FlowRecordingTimeProvider : FakeTimeProvider
    {
        public List<bool> FlowSuppressed { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            FlowSuppressed.Add(ExecutionContext.IsFlowSuppressed());
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Fact]
    public void NextBoundary_UnevenSubWindows_StayInsideTheInterval()
    {
        using var harness = new Harness(o =>
        {
            o.Interval = TimeSpan.FromSeconds(10);
            o.SubWindows = 3;
        });

        var boundaries = new List<DateTimeOffset>();
        var time = At(14, 0);
        for (var i = 0; i < 6; i++)
        {
            time = harness.Reporter.NextBoundary(time);
            boundaries.Add(time);
        }

        Assert.Contains(At(14, 0, 10), boundaries);
        Assert.Contains(At(14, 0, 20), boundaries);
        Assert.Equal(6, boundaries.Distinct().Count());
        Assert.All(boundaries.Zip(boundaries.Skip(1), (a, b) => b - a),
            gap => Assert.InRange(gap, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public void FirstInterval_IsPartial_AndEndsOnTheIntervalBoundary()
    {
        using var harness = new Harness();

        harness.AdvanceTo(At(14, 4, 59));
        Assert.Empty(harness.Logged);

        harness.AdvanceTo(At(14, 5));

        var text = Assert.Single(harness.Logged);
        Assert.StartsWith("Periodic stats for instance d6ee3fed6505a311, 14:02:30 to 14:05:00 UTC", text);
        Assert.Single(harness.Reports);
    }

    [Fact]
    public void EachInterval_IsEmittedOnce()
    {
        using var harness = new Harness(o =>
        {
            o.Interval = TimeSpan.FromMinutes(1);
            o.SubWindows = 2;
        });

        harness.AdvanceTo(At(14, 6));

        Assert.Equal(4, harness.Logged.Count);
        Assert.StartsWith("Periodic stats for instance d6ee3fed6505a311, 14:05:00 to 14:06:00 UTC",
            harness.Logged[3]);
    }

    [Fact]
    public void Dispose_EmitsTheFinalPartialInterval()
    {
        var harness = new Harness();
        harness.AdvanceTo(At(14, 5, 20));
        harness.Collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(1), null, harness.Collector);

        harness.Dispose();

        Assert.Equal(2, harness.Logged.Count);
        var final = harness.Logged[1];
        Assert.StartsWith("Periodic stats for instance d6ee3fed6505a311, 14:05:00 to 14:05:20 UTC, final", final);
        Assert.Contains("kv    n=1 ", final);

        harness.Dispose();
        Assert.Equal(2, harness.Logged.Count);
    }

    #endregion

    #region Output

    [Fact]
    public void Text_ShowsEachLine()
    {
        using var harness = new Harness();
        var collector = harness.Collector;
        harness.AdvanceTo(At(14, 3, 12));
        for (var i = 0; i < 1500; i++)
        {
            collector.Kv.RecordAttempt(TimeSpan.FromTicks(4000), 100, collector);
        }

        collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(31), 6000, collector);
        collector.RecordError(StatsService.Kv, typeof(UnambiguousTimeoutException));
        collector.Kv.RecordConnected();
        collector.RecordRetry(RetryReason.KvNotMyVBucket);
        collector.For(StatsService.Query).RecordAttempt(TimeSpan.FromMilliseconds(12), null, collector);
        harness.KvInFlight = 1100;

        harness.AdvanceTo(At(14, 5));

        var text = Assert.Single(harness.Logged);
        output.WriteLine(text);
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        Assert.Equal(
            "Periodic stats for instance d6ee3fed6505a311, 14:02:30 to 14:05:00 UTC", lines[0]);
        Assert.Equal(
            "kv    n=1.5k err=1(UnambiguousTimeout=1) srv/app ms p50=0.1/0.42 p99=0.1/0.42 max=6/31@14:03:12" +
            " · connect ok=1 fail=0 · disconnect unexpected=0 closed=0", lines[1]);
        Assert.Equal("query n=1 err=0 ms p50=12 p99=12 max=12@14:03:12", lines[2]);
        Assert.Equal(
            "net   retry KV_NOT_MY_VBUCKET=1 · inflight max=1.1k(retry_wait=0) · sched_lag max=0ms",
            lines[3]);
        Assert.Equal(
            "sys   cpu proc avg=0% max=0% · heap avg=1GB max=1GB/2GB · rss max=2GB · gc n=0 total=0ms",
            lines[4]);
        Assert.Equal(5, lines.Count);
    }

    [Fact]
    public void Text_ServiceWithNoActivity_HasNoLine()
    {
        using var harness = new Harness();
        harness.Collector.For(StatsService.Search);

        harness.AdvanceTo(At(14, 5));

        var text = Assert.Single(harness.Logged);
        Assert.DoesNotContain("kv ", text);
        Assert.DoesNotContain("search", text);
        Assert.Contains("net ", text);
        Assert.Contains("sys ", text);
    }

    [Fact]
    public void Text_WithSampling_ShowsTheRateAndSampMax()
    {
        using var harness = new Harness(o => o.SampleEvery = 100);
        harness.Collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(2), null, harness.Collector);

        harness.AdvanceTo(At(14, 5));

        var text = Assert.Single(harness.Logged);
        Assert.Contains(", sample=1/100", text.Split('\n')[0]);
        Assert.Contains(" samp_max=-/2@", text);
        Assert.DoesNotContain(" max=-/2", text);
    }

    [Fact]
    public void Text_UsesSystemSamples()
    {
        using var harness = new Harness();
        var sampler = harness.Sampler;

        // 4 cores: 2 s of CPU in each second is 50%.
        for (var second = 1; second <= 150; second++)
        {
            sampler.Next = sampler.Next with
            {
                ProcessCpu = TimeSpan.FromSeconds(2 * second),
                HostBusy = 60 * second,
                HostTotal = 100 * second,
                HeapBytes = second == 95 ? 3 * Gb / 2 : Gb,
                HeapAfterGcBytes = Gb / 2,
                RssBytes = 2 * Gb,
                GcCount = second / 10,
                GcPauseTotal = TimeSpan.FromMilliseconds(4 * second),
                LastGcIndex = second / 10,
                LastGcPause = TimeSpan.FromMilliseconds(second == 100 ? 38 : 2),
            };
            harness.AdvanceTo(Start.AddSeconds(second));
        }

        var text = Assert.Single(harness.Logged);
        var sys = text.Split('\n').Single(line => line.StartsWith("sys"));
        Assert.Equal(
            "sys   cpu proc avg=50% max=50% host avg=60% max=60% · heap avg=1GB max=1.5GB/2GB after_gc=512MB" +
            " · rss max=2GB · gc n=15 total=600ms max=38ms@14:04:10",
            sys.TrimEnd('\r'));
    }

    [Fact]
    public void Text_SchedLag_IsHowLateTheSamplerRan()
    {
        using var harness = new Harness();
        harness.AdvanceTo(At(14, 3, 10));

        // One step of 4 seconds: the sampler runs 3 seconds late.
        harness.Clock.Advance(TimeSpan.FromSeconds(4));
        harness.AdvanceTo(At(14, 5));

        Assert.Contains("sched_lag max=3s", Assert.Single(harness.Logged));
    }

    [Fact]
    public void Text_InFlight_CountsHttpAndRetryWaits()
    {
        using var harness = new Harness();
        harness.KvInFlight = 3;
        harness.Collector.HttpStarted();
        harness.Collector.RetryWaitStarted();
        harness.Collector.RetryWaitStarted();
        harness.AdvanceTo(At(14, 3));
        harness.Collector.HttpEnded();
        harness.Collector.RetryWaitEnded();
        harness.Collector.RetryWaitEnded();
        harness.KvInFlight = 0;

        harness.AdvanceTo(At(14, 5));

        Assert.Contains("inflight max=6(retry_wait=2)", Assert.Single(harness.Logged));
    }

    #endregion

    #region Breakdowns

    [Fact]
    public void Breakdown_UnexpectedDisconnect_AddsSubWindowLines()
    {
        using var harness = new Harness();
        harness.AdvanceTo(At(14, 3, 30));
        harness.Collector.Kv.RecordDisconnect(unexpected: true);
        harness.Collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(1), 200, harness.Collector);

        harness.AdvanceTo(At(14, 5));

        var text = Assert.Single(harness.Logged);
        output.WriteLine(text);
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        Assert.EndsWith(" · issue detected: kv disconnects=1≥1", lines[0]);
        Assert.StartsWith("kv    n=1 ", lines[1]);
        Assert.Equal(
            " └ 14:02:30 kv    n=0 err=0 srv/app ms p50=-/- p99=-/- max=-/-" +
            " · connect ok=0 fail=0 · disconnect unexpected=0 closed=0", lines[2]);
        Assert.Equal(
            " └ 14:03 kv    n=1 err=0 srv/app ms p50=0.2/1 p99=0.2/1 max=0.2/1" +
            " · connect ok=0 fail=0 · disconnect unexpected=1 closed=0", lines[3]);
        Assert.StartsWith(" └ 14:04 kv    n=0 ", lines[4]);
        Assert.StartsWith("net ", lines[5]);
        Assert.StartsWith(" └ 14:02:30 net ", lines[6]);
        Assert.StartsWith("sys ", lines[9]);
        Assert.StartsWith(" └ 14:04 sys ", lines[12]);
        Assert.DoesNotContain("@", lines[12]);
        Assert.Equal(13, lines.Count);
    }

    [Theory]
    [InlineData(typeof(InternalServerFailureException), 1, "kv req_errors=1≥1")]
    [InlineData(typeof(UnambiguousTimeoutException), 10, "kv req_timeouts=10≥10")]
    [InlineData(typeof(AmbiguousTimeoutException), 10, "kv req_timeouts=10≥10")]
    public void Breakdown_ErrorsAndTimeouts_HaveTheirOwnThresholds(Type error, int count, string issue)
    {
        using var harness = new Harness();
        for (var i = 0; i < count; i++)
        {
            harness.Collector.RecordError(StatsService.Kv, error);
        }

        harness.AdvanceTo(At(14, 5));

        Assert.EndsWith("issue detected: " + issue, Assert.Single(harness.Logged).Split('\n')[0].TrimEnd('\r'));
    }

    [Fact]
    public void Breakdown_BelowThreshold_HasNoSubWindowLines()
    {
        using var harness = new Harness();
        for (var i = 0; i < 9; i++)
        {
            harness.Collector.RecordError(StatsService.Kv, typeof(UnambiguousTimeoutException));
        }

        harness.AdvanceTo(At(14, 5));

        var text = Assert.Single(harness.Logged);
        Assert.DoesNotContain("issue detected", text);
        Assert.DoesNotContain("└", text);
    }

    [Fact]
    public void Breakdown_ExpectedKvError_TriggersNothing()
    {
        using var harness = new Harness();
        harness.Collector.RecordError(StatsService.Kv, typeof(DocumentNotFoundException));

        harness.AdvanceTo(At(14, 5));

        Assert.DoesNotContain("issue detected", Assert.Single(harness.Logged));
    }

    [Fact]
    public void Breakdown_ThresholdZero_DisablesTheTrigger()
    {
        using var harness = new Harness(o => o.BreakdownOnRequestErrors = 0);
        harness.Collector.RecordError(StatsService.Query, typeof(InternalServerFailureException));

        harness.AdvanceTo(At(14, 5));

        Assert.DoesNotContain("issue detected", Assert.Single(harness.Logged));
    }

    [Fact]
    public void Breakdown_OneSubWindow_GivesTheIssueButNoSubWindowLines()
    {
        using var harness = new Harness(o => o.SubWindows = 1);
        harness.Collector.RecordError(StatsService.Query, typeof(InternalServerFailureException));

        harness.AdvanceTo(At(14, 5));

        var text = Assert.Single(harness.Logged);
        Assert.Contains("issue detected: query req_errors=1≥1", text);
        Assert.DoesNotContain("└", text);
    }

    [Fact]
    public void Breakdown_AverageCpu()
    {
        using var harness = new Harness(o => o.BreakdownOnAvgProcessCpuPercent = 50);
        for (var second = 1; second <= 150; second++)
        {
            harness.Sampler.Next = harness.Sampler.Next with { ProcessCpu = TimeSpan.FromSeconds(2 * second) };
            harness.AdvanceTo(Start.AddSeconds(second));
        }

        Assert.Contains("issue detected: cpu avg=50%≥50%", Assert.Single(harness.Logged));
    }

    // RFC 0087: in a breakdown, each service line and each of its sub-window lines is followed by a req line.
    [Fact]
    public void Breakdown_SdkDelay_AddsReqLines()
    {
        using var harness = new Harness();
        harness.AdvanceTo(At(14, 3, 30));
        harness.Collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(62), 300, harness.Collector);
        harness.Collector.Kv.Requests.Record(new RequestPhaseValues(Sdk: 400, Encode: 800, Queue: 1_500, IoWait: 2_400_000,
            Net: 61_000, Srv: 300, Stream: 0, Retry: 0));
        harness.Collector.Kv.Requests.Record(RequestPhase.User, 2_000_000);

        harness.AdvanceTo(At(14, 5));

        var text = Assert.Single(harness.Logged);
        output.WriteLine(text);
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        Assert.EndsWith(" · issue detected: kv sdk_delay io_wait=2.4s≥1s", lines[0]);
        Assert.StartsWith("kv    n=1 ", lines[1]);
        Assert.Equal(
            "      req max ms encode=0.8 sdk=0.4 queue=1.5 io_wait=2400 net=61 srv=0.3 retry=0 user=2000", lines[2]);
        Assert.StartsWith(" └ 14:02:30 kv    n=0 ", lines[3]);
        Assert.StartsWith(" └ 14:03 kv    n=1 ", lines[4]);
        Assert.Equal(
            " └ 14:03 kv    req max ms encode=0.8 sdk=0.4 queue=1.5 io_wait=2400 net=61 srv=0.3 retry=0 user=2000",
            lines[5]);
        // No request finished in the other sub-windows, so they have no req line.
        Assert.StartsWith(" └ 14:04 kv    n=0 ", lines[6]);
        Assert.StartsWith("net ", lines[7]);
    }

    [Theory]
    [InlineData((int) RequestPhase.Sdk, "kv sdk_delay sdk=1s≥1s")]
    [InlineData((int) RequestPhase.User, "kv sdk_delay user=1s≥1s")]
    public void Breakdown_SdkDelay_NamesTheLargestOfSdkIoWaitAndUser(int phase, string issue)
    {
        using var harness = new Harness();
        harness.Collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(1), null, harness.Collector);
        harness.Collector.Kv.Requests.Record(new RequestPhaseValues(0, 0, 0, IoWait: 999_999, 0, null, 0, 0));
        harness.Collector.Kv.Requests.Record((RequestPhase) phase, 1_000_000);

        harness.AdvanceTo(At(14, 5));

        Assert.EndsWith("issue detected: " + issue, Assert.Single(harness.Logged).Split('\n')[0].TrimEnd('\r'));
    }

    [Fact]
    public void Breakdown_SdkDelay_BelowTheThresholdOrOtherPhases_TriggerNothing()
    {
        using var harness = new Harness();
        harness.Collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(1), null, harness.Collector);
        harness.Collector.Kv.Requests.Record(new RequestPhaseValues(Sdk: 999_999, Encode: 5_000_000,
            Queue: 5_000_000, IoWait: 0, Net: 5_000_000, Srv: 5_000_000, Stream: 0, Retry: 5_000_000));

        harness.AdvanceTo(At(14, 5));

        Assert.DoesNotContain("issue detected", Assert.Single(harness.Logged));
    }

    [Fact]
    public void Breakdown_SdkDelayZero_DisablesTheTrigger()
    {
        using var harness = new Harness(o => o.BreakdownOnSdkDelay = TimeSpan.Zero);
        harness.Collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(1), null, harness.Collector);
        harness.Collector.Kv.Requests.Record(RequestPhase.User, 60_000_000);

        harness.AdvanceTo(At(14, 5));

        Assert.DoesNotContain("issue detected", Assert.Single(harness.Logged));
    }

    [Fact]
    public void Breakdown_HttpReqLine_HasTheHttpPhases_AndSampling()
    {
        using var harness = new Harness(o =>
        {
            o.SampleEvery = 4;
            o.BreakdownOnRequestErrors = 1;
        });
        harness.Collector.For(StatsService.Query).RecordAttempt(TimeSpan.FromMilliseconds(95), null,
            harness.Collector);
        harness.Collector.For(StatsService.Query).Requests.Record(new RequestPhaseValues(Sdk: 1_200, Encode: 0,
            Queue: 0, IoWait: 0, Net: 12_000, Srv: null, Stream: 83_000, Retry: 0));
        harness.Collector.RecordError(StatsService.Query, typeof(InternalServerFailureException));

        harness.AdvanceTo(At(14, 5));

        var lines = Assert.Single(harness.Logged).Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        Assert.Equal("      req samp_max ms sdk=1.2 net=12 retry=0 stream=83", lines[2]);
    }

    [Fact]
    public void Report_JsonHasTheReqMaxima()
    {
        using var harness = new Harness();
        harness.Collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(3), 100, harness.Collector);
        harness.Collector.Kv.Requests.Record(new RequestPhaseValues(7, 1, 4, 2, 3, null, 0, 0));

        harness.AdvanceTo(At(14, 5));

        using var json = JsonDocument.Parse(Assert.Single(harness.Reports).Json);
        var req = json.RootElement.GetProperty("services")[0].GetProperty("requestMaxUs");
        Assert.Equal(7, req.GetProperty("sdk").GetInt64());
        Assert.Equal(4, req.GetProperty("queue").GetInt64());
        Assert.Equal(2, req.GetProperty("io_wait").GetInt64());
        Assert.False(req.TryGetProperty("srv", out _));
        Assert.False(req.TryGetProperty("user", out _));
    }

    #endregion

    #region Delivery

    [Fact]
    public void CollectOnly_DeliversButDoesNotLog()
    {
        using var harness = new Harness(o => o.Mode = PeriodicStatsMode.CollectOnly);

        harness.AdvanceTo(At(14, 5));

        Assert.Empty(harness.Logged);
        var report = Assert.Single(harness.Reports);
        Assert.StartsWith("Periodic stats for instance", report.Text);
    }

    [Fact]
    public void Report_HasTheLoggedTextAndJson()
    {
        using var harness = new Harness();
        harness.Collector.Kv.RecordAttempt(TimeSpan.FromMilliseconds(3), 100, harness.Collector);
        harness.Collector.RecordError(StatsService.Kv, typeof(RequestCanceledException));
        harness.Collector.RecordRetry(RetryReason.SocketClosedWhileInFlight);

        harness.AdvanceTo(At(14, 5));

        var report = Assert.Single(harness.Reports);
        Assert.Equal(Assert.Single(harness.Logged), report.Text);
        using var json = JsonDocument.Parse(report.Json);
        var root = json.RootElement;
        Assert.Equal("d6ee3fed6505a311", root.GetProperty("instance").GetString());
        var kv = root.GetProperty("services")[0];
        Assert.Equal("kv", kv.GetProperty("service").GetString());
        Assert.Equal(1, kv.GetProperty("attempts").GetInt64());
        Assert.Equal(1, kv.GetProperty("errors").GetProperty("RequestCanceled").GetInt64());
        Assert.Equal(3000, kv.GetProperty("latencyUs").GetProperty("max").GetInt64());
        Assert.Equal(1, root.GetProperty("net").GetProperty("retries").GetProperty("SOCKET_CLOSED_WHILE_IN_FLIGHT")
            .GetInt64());
        Assert.Equal(3, root.GetProperty("subWindows").GetArrayLength());
    }

    [Fact]
    public void Callback_ThatThrows_IsLoggedAndTheStatsGoOn()
    {
        var calls = 0;
        using var harness = new Harness(o =>
        {
            o.Interval = TimeSpan.FromMinutes(1);
            o.OnReport = _ =>
            {
                calls++;
                throw new InvalidOperationException("boom");
            };
        });

        harness.AdvanceTo(At(14, 5));

        Assert.Equal(3, calls);
        Assert.Equal(3, harness.Logged.Count);
        Assert.Equal(3, harness.Logger.Entries.Count(e =>
            e.Level == LogLevel.Warning && e.Message.Contains("PeriodicStatsOptions.OnReport")));
    }

    #endregion
}
