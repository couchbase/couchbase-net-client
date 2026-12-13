#nullable enable
using System;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Test.Common;
using Xunit;

namespace Couchbase.UnitTests.Core.Diagnostics.Metrics;

// MetricTracker.AppTelemetry holds one static collector, so these tests must not run in parallel with tests that
// register another one.
[Collection(NonParallelDefinition.Name)]
public class AppTelemetryUnregisterTests
{
    // NCBC-4447. Two clusters in one process each register their collector, and the last one wins. When the first
    // cluster ends, it must not remove the collector of the second one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EndingAnEarlierCollector_KeepsTheCurrentCollectorRegistered(bool dispose)
    {
        using var first = new AppTelemetryCollector();
        using var second = new AppTelemetryCollector();
        try
        {
            first.Enable();
            second.Enable();

            if (dispose)
            {
                first.Dispose();
            }
            else
            {
                first.Disable();
            }

            MetricTracker.AppTelemetry.TrackOperation(TimeSpan.FromMilliseconds(1), "node1.example.com", null,
                "unregister-test-node", AppTelemetryServiceType.Query, AppTelemetryCounterType.TimedOut,
                AppTelemetryRequestType.Query);

            Assert.True(second.TryExportMetricsAndReset(out var exported));
            Assert.Contains("unregister-test-node", exported);
        }
        finally
        {
            MetricTracker.AppTelemetry.Unregister();
        }
    }
}
