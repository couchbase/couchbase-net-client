using System;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Xunit;

namespace Couchbase.UnitTests.Core.Diagnostics.Metrics;

[Collection("AppTelemetry")]
public class AppTelemetryCounterTests
{
    private const string Node = "node1.example.com";
    private const string NodeUuid = "abc123";
    private const string Bucket = "travel-sample";

    // NCBC-4449. As in the Java SDK, a timed out or canceled request also counts in the total. The export adds the
    // timed out and canceled counts to the total.
    [Theory]
    [InlineData(AppTelemetryCounterType.TimedOut, "sdk_kv_r_timedout")]
    [InlineData(AppTelemetryCounterType.Canceled, "sdk_kv_r_canceled")]
    public void IncrementMetrics_TimedOutOrCanceled_AlsoCountsInTheTotal(AppTelemetryCounterType counterType,
        string counterName)
    {
        using var collector = CreateCollector();

        collector.IncrementMetrics(TimeSpan.FromMilliseconds(5), Node, null, NodeUuid,
            AppTelemetryServiceType.KeyValue, counterType, AppTelemetryRequestType.KvRetrieval, Bucket);

        Assert.True(collector.TryExportMetricsAndReset(out var exported));
        Assert.Equal(1, CounterValue(exported, counterName));
        Assert.Equal(1, CounterValue(exported, "sdk_kv_r_total"));
        Assert.DoesNotContain("_duration_milliseconds_count", exported);
    }

    [Fact]
    public void IncrementMetrics_Total_CountsOnce()
    {
        using var collector = CreateCollector();

        collector.IncrementMetrics(TimeSpan.FromMilliseconds(5), Node, null, NodeUuid,
            AppTelemetryServiceType.KeyValue, AppTelemetryCounterType.Total, AppTelemetryRequestType.KvRetrieval, Bucket);

        Assert.True(collector.TryExportMetricsAndReset(out var exported));
        Assert.Equal(1, CounterValue(exported, "sdk_kv_r_total"));
    }

    // A late response after a timeout adds a histogram point only. The timeout already counted the request.
    [Fact]
    public void RecordLatency_AddsAHistogramPointAndNoCounter()
    {
        using var collector = CreateCollector();

        collector.RecordLatency(TimeSpan.FromMilliseconds(5), Node, null, NodeUuid,
            AppTelemetryRequestType.KvRetrieval, Bucket);

        Assert.True(collector.TryExportMetricsAndReset(out var exported));
        Assert.Contains("sdk_kv_retrieval_duration_milliseconds_count{", exported);
        Assert.DoesNotContain("_r_total", exported);
        Assert.DoesNotContain("_r_timedout", exported);
    }

    private static AppTelemetryCollector CreateCollector()
    {
        var collector = new AppTelemetryCollector();
        collector.Enable();
        // Enable registers the collector for every test, so operations from tests that run in parallel would add counts.
        MetricTracker.AppTelemetry.Unregister();
        return collector;
    }

    private static long CounterValue(string exported, string counterName)
    {
        foreach (var line in exported.Split('\n'))
        {
            if (line.StartsWith(counterName + "{", StringComparison.Ordinal))
            {
                return long.Parse(line.Substring(line.LastIndexOf(' ') + 1).Trim());
            }
        }

        return 0;
    }
}
