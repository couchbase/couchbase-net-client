#nullable enable
using System;
using Couchbase.Core;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Exceptions;
using Xunit;

namespace Couchbase.UnitTests.Core.Diagnostics.PeriodicStats;

// RFC 0087 "Periodic stats", Configuration.
public class PeriodicStatsOptionsTests
{
    [Fact]
    public void Defaults_AreTheRfcDefaults()
    {
        var options = new ClusterOptions().PeriodicStats;

        Assert.Equal(PeriodicStatsMode.Log, options.Mode);
        Assert.Equal(TimeSpan.FromMinutes(5), options.Interval);
        Assert.Equal(5, options.SubWindows);
        Assert.Equal(1, options.SampleEvery);
        Assert.Equal(1, options.BreakdownOnOperationErrors);
        Assert.Equal(10, options.BreakdownOnOperationTimeouts);
        Assert.Equal(1, options.BreakdownOnUnexpectedDisconnects);
        Assert.Equal(90, options.BreakdownOnAvgProcessCpuPercent);
        Assert.Equal(TimeSpan.FromSeconds(1), options.BreakdownOnSdkDelay);
    }

    [Fact]
    public void Interval_BelowTenSeconds_Throws()
    {
        var options = new PeriodicStatsOptions();

        Assert.Throws<InvalidArgumentException>(() => options.Interval = TimeSpan.FromSeconds(9.9));
        options.Interval = TimeSpan.FromSeconds(10);
        Assert.Equal(TimeSpan.FromSeconds(10), options.Interval);
    }

    [Fact]
    public void SampleEvery_BelowOne_Throws()
    {
        var options = new PeriodicStatsOptions();

        Assert.Throws<InvalidArgumentException>(() => options.SampleEvery = 0);
    }

    [Fact]
    public void NegativeValues_Throw()
    {
        var options = new PeriodicStatsOptions();

        Assert.Throws<InvalidArgumentException>(() => options.SubWindows = -1);
        Assert.Throws<InvalidArgumentException>(() => options.BreakdownOnOperationErrors = -1);
        Assert.Throws<InvalidArgumentException>(() => options.BreakdownOnOperationTimeouts = -1);
        Assert.Throws<InvalidArgumentException>(() => options.BreakdownOnUnexpectedDisconnects = -1);
        Assert.Throws<InvalidArgumentException>(() => options.BreakdownOnAvgProcessCpuPercent = -1);
        Assert.Throws<InvalidArgumentException>(() => options.BreakdownOnSdkDelay = TimeSpan.FromTicks(-1));
    }

    [Fact]
    public void ZeroValues_DisableAndAreAllowed()
    {
        var options = new PeriodicStatsOptions
        {
            SubWindows = 0,
            BreakdownOnOperationErrors = 0,
            BreakdownOnOperationTimeouts = 0,
            BreakdownOnUnexpectedDisconnects = 0,
            BreakdownOnAvgProcessCpuPercent = 0,
            BreakdownOnSdkDelay = TimeSpan.Zero,
        };

        Assert.Equal(0, options.SubWindows);
    }

    [Fact]
    public void ConnectionString_SetsTheOptions()
    {
        var options = new ClusterOptions
        {
            ConnectionString = "couchbase://localhost?periodic_stats_mode=collect_only&periodic_stats_interval=60000"
                               + "&periodic_stats_sub_windows=6&periodic_stats_sample_every=10",
        };

        Assert.Equal(PeriodicStatsMode.CollectOnly, options.PeriodicStats.Mode);
        Assert.Equal(TimeSpan.FromMinutes(1), options.PeriodicStats.Interval);
        Assert.Equal(6, options.PeriodicStats.SubWindows);
        Assert.Equal(10, options.PeriodicStats.SampleEvery);
    }

    [Theory]
    [InlineData("disabled", PeriodicStatsMode.Disabled)]
    [InlineData("LOG", PeriodicStatsMode.Log)]
    public void ConnectionString_Mode_IgnoresCase(string value, PeriodicStatsMode expected)
    {
        var options = new ClusterOptions { ConnectionString = $"couchbase://localhost?periodic_stats_mode={value}" };

        Assert.Equal(expected, options.PeriodicStats.Mode);
    }

    [Theory]
    [InlineData("periodic_stats_mode=sometimes")]
    [InlineData("periodic_stats_interval=5000")]
    [InlineData("periodic_stats_sample_every=0")]
    public void ConnectionString_BadValue_Throws(string parameter)
    {
        Assert.Throws<InvalidArgumentException>(() =>
            new ClusterOptions { ConnectionString = $"couchbase://localhost?{parameter}" });
    }

    [Fact]
    public void Disabled_GivesNoCollector()
    {
        var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
        options.PeriodicStats.Mode = PeriodicStatsMode.Disabled;

        using var context = new ClusterContext(null, options);

        Assert.Null(context.PeriodicStats);
    }

    [Fact]
    public void Enabled_GivesACollectorWithTheSampleRate()
    {
        var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
        options.PeriodicStats.SampleEvery = 7;

        using var context = new ClusterContext(null, options);

        Assert.Equal(7, context.PeriodicStats!.SampleEvery);
    }
}
