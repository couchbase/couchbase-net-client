#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.Logging;
using Couchbase.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.Diagnostics.PeriodicStats;

// RFC 0087 "Periodic stats": the cluster runs the stats, and HTTP requests count under the service they go to.
public class PeriodicStatsWiringTests
{
    // Nothing here waits for time to pass. This only bounds a test that hangs.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(10);

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }

    private static ClusterOptions Options(Action<PeriodicStatsOptions>? configure = null)
    {
        var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
        configure?.Invoke(options.PeriodicStats);
        return options;
    }

    [Fact]
    public void Cluster_DisposeDeliversTheFinalInterval()
    {
        var reports = new List<PeriodicStatsReport>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 14, 0, 10, TimeSpan.Zero));
        var options = Options(o => o.OnReport = reports.Add);
        options.AddClusterService<TimeProvider>(clock);
        var context = new ClusterContext(null, options);
        Assert.NotNull(context.PeriodicStats);
        clock.Advance(TimeSpan.FromSeconds(5));

        context.Dispose();

        var report = Assert.Single(reports);
        Assert.StartsWith($"Periodic stats for instance {context.InstanceId.Text}, 14:00:10 to 14:00:15 UTC, final",
            report.Text);
    }

    [Fact]
    public void Cluster_Disabled_HasNoStats()
    {
        var reports = new List<PeriodicStatsReport>();
        var context = new ClusterContext(null, Options(o =>
        {
            o.Mode = PeriodicStatsMode.Disabled;
            o.OnReport = reports.Add;
        }));

        context.Dispose();

        Assert.Null(context.PeriodicStats);
        Assert.Empty(reports);
    }

    [Fact]
    public async Task HttpClientFactory_CountsOnlyAServiceClient()
    {
        // A clock that does not move, so no window can end between the act and the assert.
        var options = Options();
        options.AddClusterService<TimeProvider>(new FakeTimeProvider());
        using var context = new ClusterContext(null, options);
        var factory = new CouchbaseHttpClientFactory(context, NullLogger<CouchbaseHttpClientFactory>.Instance,
            new Redactor(RedactionLevel.None), new Mock<ICertificateValidationCallbackFactory>().Object);
        factory._sharedHandler = new StubHandler();

        using (var housekeeping = factory.Create())
        {
            await housekeeping.GetStringAsync("http://node:8091/pools/default").WaitAsync(Backstop);
        }

        using (var query = factory.Create(StatsService.Query))
        {
            await query.GetStringAsync("http://node:8093/query/service").WaitAsync(Backstop);
        }

        var services = context.PeriodicStats.Collect().Services;
        Assert.Equal(1, services.Single(s => s.Service == StatsService.Query).Attempts.Count);
        Assert.Equal(0, services.Single(s => s.Service == StatsService.Kv).Attempts.Count);
        Assert.DoesNotContain(services, s => s.Service == StatsService.Management);
    }

    [Theory]
    [InlineData(ServiceType.Query, (int) StatsService.Query)]
    [InlineData(ServiceType.Analytics, (int) StatsService.Analytics)]
    [InlineData(ServiceType.Search, (int) StatsService.Search)]
    [InlineData(ServiceType.Views, (int) StatsService.Views)]
    [InlineData(ServiceType.Management, (int) StatsService.Management)]
    [InlineData(ServiceType.Eventing, (int) StatsService.Eventing)]
    public void Ping_CountsUnderThePingedService(ServiceType pinged, int expected)
    {
        Assert.Equal((StatsService) expected, DiagnosticsReportProvider.StatsServiceOf(pinged));
    }

    [Fact]
    public void Ping_OfConfig_IsNotCounted()
    {
        Assert.Null(DiagnosticsReportProvider.StatsServiceOf(ServiceType.Config));
    }
}
