#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Xunit;

namespace Couchbase.UnitTests.Core.Diagnostics.PeriodicStats;

// RFC 0087 "Periodic stats": p50 and p99 may be approximate, max is exact with the time it was first reached.
public class LatencyRecorderTests
{
    private sealed class FixedTime(long seconds) : IMaxTime
    {
        public long Seconds { get; set; } = seconds;
        public long SecondsNow() => Seconds;
    }

    #region Bins

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(1000)]
    [InlineData(123_456_789)]
    [InlineData(LatencyBins.MaxValue)]
    public void Index_PutsTheValueInABinThatHoldsIt(long value)
    {
        var index = LatencyBins.Index(value);

        Assert.InRange(index, 0, LatencyBins.Count - 1);
        Assert.True(value <= LatencyBins.UpperBound(index), $"{value} > upper bound {LatencyBins.UpperBound(index)}");
        Assert.True(index == 0 || value > LatencyBins.UpperBound(index - 1),
            $"{value} <= upper bound of the bin before, {LatencyBins.UpperBound(index - 1)}");
    }

    [Fact]
    public void Bins_AreContiguousAndAtMostOneEighthWide()
    {
        for (var i = 1; i < LatencyBins.Count; i++)
        {
            var lower = LatencyBins.UpperBound(i - 1) + 1;
            var upper = LatencyBins.UpperBound(i);
            Assert.Equal(i, LatencyBins.Index(lower));
            Assert.Equal(i, LatencyBins.Index(upper));
            Assert.True(upper - lower + 1 <= Math.Max(1, lower / 8), $"bin {i} is {lower}..{upper}");
        }
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(long.MaxValue, LatencyBins.Count - 1)]
    public void Index_ClampsValuesOutOfRange(long value, int expected)
    {
        Assert.Equal(expected, LatencyBins.Index(value));
    }

    #endregion

    #region Recording

    [Fact]
    public void Collect_GivesCountPercentilesAndExactMax()
    {
        var recorder = new LatencyRecorder(4);
        var time = new FixedTime(10);
        for (var value = 1; value <= 1000; value++)
        {
            recorder.Record(value, time);
        }

        recorder.Count();

        var snapshot = recorder.Collect();

        Assert.Equal(1001, snapshot.Count);
        Assert.Equal(1000, snapshot.Recorded);
        Assert.Equal(1000, snapshot.Max);
        Assert.Equal(10, snapshot.MaxSeconds);
        Assert.InRange(snapshot.Percentile(0.5), 500, 500 * 9 / 8);
        Assert.InRange(snapshot.Percentile(0.99), 990, 1000);
    }

    [Fact]
    public void Percentile_IsNeverAboveTheMax()
    {
        var recorder = new LatencyRecorder(1);
        recorder.Record(1000, new FixedTime(0));

        Assert.Equal(1000, recorder.Collect().Percentile(0.99));
    }

    [Fact]
    public void Collect_GivesOnlyWhatWasRecordedSinceTheLastCollect()
    {
        var recorder = new LatencyRecorder(2);
        var time = new FixedTime(0);
        recorder.Record(500, time);
        recorder.Record(600, time);
        recorder.Collect();

        recorder.Record(20, time);
        var second = recorder.Collect();

        Assert.Equal(1, second.Count);
        Assert.Equal(1, second.Recorded);
        Assert.Equal(20, second.Max);
        Assert.Equal(20, second.Percentile(0.99));
        Assert.Equal(1, second.Bins.Sum());
    }

    [Fact]
    public void Collect_WithNothingRecorded_IsEmpty()
    {
        var recorder = new LatencyRecorder(2);
        recorder.Record(5, new FixedTime(0));
        recorder.Collect();

        var snapshot = recorder.Collect();

        Assert.Equal(0, snapshot.Count);
        Assert.Equal(0, snapshot.Max);
        Assert.Equal(0, snapshot.Percentile(0.5));
    }

    [Fact]
    public void Max_KeepsTheTimeItWasFirstReached()
    {
        var recorder = new LatencyRecorder(1);
        var time = new FixedTime(5);
        recorder.Record(300, time);
        time.Seconds = 6;
        recorder.Record(300, time);
        recorder.Record(100, time);

        var snapshot = recorder.Collect();

        Assert.Equal(300, snapshot.Max);
        Assert.Equal(5, snapshot.MaxSeconds);
    }

    [Fact]
    public void Max_AcrossStripes_KeepsTheEarlierOfTwoEqualValues()
    {
        Assert.True(LatencyRecorder.Pack(300, 5) > LatencyRecorder.Pack(300, 6));
        Assert.True(LatencyRecorder.Pack(301, 6) > LatencyRecorder.Pack(300, 5));
        Assert.Equal(300, LatencyRecorder.MaxOf(LatencyRecorder.Pack(300, 5)));
        Assert.Equal(5, LatencyRecorder.SecondsOf(LatencyRecorder.Pack(300, 5)));
    }

    [Fact]
    public void Add_SumsTheBinsAndKeepsTheEarlierOfEqualMaxima()
    {
        var recorder = new LatencyRecorder(1);
        recorder.Record(40, new FixedTime(1));
        var first = recorder.Collect();
        recorder.Record(40, new FixedTime(70));
        recorder.Record(10, new FixedTime(70));
        var second = recorder.Collect();

        var sum = first.Add(second);

        Assert.Equal(3, sum.Count);
        Assert.Equal(3, sum.Recorded);
        Assert.Equal(40, sum.Max);
        Assert.Equal(1, sum.MaxSeconds);
        Assert.Equal(3, sum.Bins.Sum());
    }

    [Fact]
    public async Task Record_FromManyThreads_LosesNothing()
    {
        const int threads = 8;
        const int each = 20_000;
        var recorder = new LatencyRecorder(threads);
        var time = new FixedTime(0);
        using var start = new Barrier(threads);

        var tasks = Enumerable.Range(0, threads).Select(t => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < each; i++)
            {
                recorder.Record(t * 1000 + i % 1000, time);
            }
        }, TaskCreationOptions.LongRunning)).ToArray();

        // Collect while the threads record: what one collect does not see, the next does.
        long counted = 0;
        while (!tasks.All(task => task.IsCompleted))
        {
            counted += recorder.Collect().Count;
        }

        await Task.WhenAll(tasks);
        var last = recorder.Collect();
        counted += last.Count;

        Assert.Equal(threads * each, counted);
    }

    #endregion
}
