#nullable enable
using System;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Retry;
using Xunit;

namespace Couchbase.UnitTests.Core.Diagnostics.PeriodicStats;

// RFC 0087 "Output": the number forms and names of the stats lines.
public class PeriodicStatsFormatterTests
{
    [Theory]
    [InlineData(0, "0")]
    [InlineData(999, "999")]
    [InlineData(1000, "1k")]
    [InlineData(1100, "1.1k")]
    [InlineData(8_100, "8.1k")]
    [InlineData(9_960, "10k")]
    [InlineData(240_000, "240k")]
    [InlineData(1_200_000, "1.2M")]
    [InlineData(3_000_000_000, "3G")]
    public void Count(long value, string expected) => Assert.Equal(expected, PeriodicStatsFormatter.Count(value));

    [Theory]
    [InlineData(0, "0")]
    [InlineData(40, "0.04")]
    [InlineData(100, "0.1")]
    [InlineData(2_100, "2.1")]
    [InlineData(6_000, "6")]
    [InlineData(31_000, "31")]
    [InlineData(2_500_000, "2500")]
    public void Milliseconds(long micros, string expected) =>
        Assert.Equal(expected, PeriodicStatsFormatter.Milliseconds(micros));

    [Theory]
    [InlineData(512, "512B")]
    [InlineData(48 * 1024, "48KB")]
    [InlineData(1_258_291, "1.2MB")]
    [InlineData(1_181_116_006, "1.1GB")]
    public void Bytes(long value, string expected) => Assert.Equal(expected, PeriodicStatsFormatter.Bytes(value));

    [Theory]
    [InlineData(0, "0ms")]
    [InlineData(38, "38ms")]
    [InlineData(1_400, "1.4s")]
    [InlineData(12_000, "12s")]
    public void Duration(int ms, string expected) =>
        Assert.Equal(expected, PeriodicStatsFormatter.Duration(TimeSpan.FromMilliseconds(ms)));

    // RFC 0049 names.
    [Theory]
    [InlineData(RetryReason.KvNotMyVBucket, "KV_NOT_MY_VBUCKET")]
    [InlineData(RetryReason.SocketClosedWhileInFlight, "SOCKET_CLOSED_WHILE_IN_FLIGHT")]
    [InlineData(RetryReason.KvSyncWriteReCommitInProgress, "KV_SYNC_WRITE_RE_COMMIT_IN_PROGRESS")]
    [InlineData(RetryReason.KvErrorMapRetryIndicated, "KV_ERROR_MAP_RETRY_INDICATED")]
    [InlineData(RetryReason.ServiceResponseCodeIndicated, "SERVICE_RESPONSE_CODE_INDICATED")]
    [InlineData(RetryReason.CircuitBreakerOpen, "CIRCUIT_BREAKER_OPEN")]
    [InlineData(RetryReason.QueryPreparedStatementFailure, "QUERY_PREPARED_STATEMENT_FAILURE")]
    public void RetryName(RetryReason reason, string expected) =>
        Assert.Equal(expected, PeriodicStatsFormatter.RetryName(reason));

    [Theory]
    [InlineData("cpu  100 20 30 400 50 6 7 8 9 10", 171, 621)]
    [InlineData("cpu 1 0 0 1", 1, 2)]
    public void HostCpu_FromProcStat(string line, long busy, long total)
    {
        Assert.True(SystemSampler.TryParseHostCpu(line, out var actualBusy, out var actualTotal));
        Assert.Equal(busy, actualBusy);
        Assert.Equal(total, actualTotal);
    }

    [Theory]
    [InlineData("intr 1 2 3 4")]
    [InlineData("cpu x 1 2 3")]
    [InlineData("cpu 1 2")]
    public void HostCpu_BadLine_IsNotRead(string line) =>
        Assert.False(SystemSampler.TryParseHostCpu(line, out _, out _));

    [Fact]
    public void SystemSampler_ReadsTheProcess()
    {
        var sample = new SystemSampler().Sample();

        Assert.True(sample.HeapBytes > 0);
        Assert.True(sample.RssBytes > 0);
        Assert.True(sample.ProcessCpu > TimeSpan.Zero);
    }
}
