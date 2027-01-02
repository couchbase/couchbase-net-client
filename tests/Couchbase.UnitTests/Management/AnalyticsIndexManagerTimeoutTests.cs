#nullable enable
using System;
using System.Threading;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.Retry;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.Logging;
using Couchbase.Management.Analytics;
using Couchbase.UnitTests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Management;

/// <summary>
/// NCBC-4345: a SQL++ call of the analytics index manager without a timeout uses the
/// management timeout of the cluster (RFC 0054). Before, nine of the ten calls sent a zero
/// timeout, and the HttpClient rejected it with ArgumentOutOfRangeException.
/// </summary>
public class AnalyticsIndexManagerTimeoutTests
{
    private static readonly TimeSpan ManagementTimeout = TimeSpan.FromSeconds(42);

    private static async Task<IAnalyticsResult<T>> EmptyResult<T>()
    {
        var body = new MemoryStream(Encoding.UTF8.GetBytes("{\"results\":[],\"status\":\"success\"}"));
        var result = new StreamingAnalyticsResult<T>(body, new DefaultSerializer());
        await result.InitializeAsync();
        return result;
    }

    /// <summary>Runs one manager call and returns the analytics options that it sent.</summary>
    private static async Task<AnalyticsOptions> Capture(Func<IAnalyticsIndexManager, Task> call, ClusterOptions? clusterOptions)
    {
        AnalyticsOptions? sent = null;
        var client = new Mock<IAnalyticsClient>();
        client.Setup(c => c.QueryAsync<dynamic>(It.IsAny<string>(), It.IsAny<AnalyticsOptions>(), It.IsAny<IRequest>(), It.IsAny<CancellationToken>()))
            .Callback<string, AnalyticsOptions, IRequest, CancellationToken>((_, o, _, _) => sent = o)
            .Returns(EmptyResult<dynamic>);
        client.Setup(c => c.QueryAsync<AnalyticsDataset>(It.IsAny<string>(), It.IsAny<AnalyticsOptions>(), It.IsAny<IRequest>(), It.IsAny<CancellationToken>()))
            .Callback<string, AnalyticsOptions, IRequest, CancellationToken>((_, o, _, _) => sent = o)
            .Returns(EmptyResult<AnalyticsDataset>);
        client.Setup(c => c.QueryAsync<AnalyticsIndex>(It.IsAny<string>(), It.IsAny<AnalyticsOptions>(), It.IsAny<IRequest>(), It.IsAny<CancellationToken>()))
            .Callback<string, AnalyticsOptions, IRequest, CancellationToken>((_, o, _, _) => sent = o)
            .Returns(EmptyResult<AnalyticsIndex>);

        var manager = new AnalyticsIndexManager(NullLogger<AnalyticsIndexManager>.Instance, client.Object,
            new Redactor(RedactionLevel.None), Mock.Of<IServiceUriProvider>(),
            new MockHttpClientFactory(new HttpClient()), clusterOptions: clusterOptions);

        await call(manager);
        return Assert.IsType<AnalyticsOptions>(sent);
    }

    private static readonly Dictionary<string, string> Fields = new() { ["name"] = "string" };

    /// <summary>Each call: with default options, and with the given timeout.</summary>
    private static readonly Dictionary<string, (Func<IAnalyticsIndexManager, Task> noOptions, Func<IAnalyticsIndexManager, TimeSpan, Task> withTimeout)> Calls = new()
    {
        ["CreateDataverse"] = (m => m.CreateDataverseAsync("dv"), (m, t) => m.CreateDataverseAsync("dv", new CreateAnalyticsDataverseOptions().Timeout(t))),
        ["DropDataverse"] = (m => m.DropDataverseAsync("dv"), (m, t) => m.DropDataverseAsync("dv", new DropAnalyticsDataverseOptions().Timeout(t))),
        ["CreateDataset"] = (m => m.CreateDatasetAsync("ds", "b"), (m, t) => m.CreateDatasetAsync("ds", "b", new CreateAnalyticsDatasetOptions().Timeout(t))),
        ["DropDataset"] = (m => m.DropDatasetAsync("ds"), (m, t) => m.DropDatasetAsync("ds", new DropAnalyticsDatasetOptions().Timeout(t))),
        ["GetAllDatasets"] = (m => m.GetAllDatasetsAsync(), (m, t) => m.GetAllDatasetsAsync(new GetAllAnalyticsDatasetsOptions().Timeout(t))),
        ["CreateIndex"] = (m => m.CreateIndexAsync("ds", "ix", Fields), (m, t) => m.CreateIndexAsync("ds", "ix", Fields, new CreateAnalyticsIndexOptions().Timeout(t))),
        ["DropIndex"] = (m => m.DropIndexAsync("ds", "ix"), (m, t) => m.DropIndexAsync("ds", "ix", new DropAnalyticsIndexOptions().Timeout(t))),
        ["GetAllIndexes"] = (m => m.GetAllIndexesAsync(), (m, t) => m.GetAllIndexesAsync(new GetAllAnalyticsIndexesOptions().Timeout(t))),
        ["ConnectLink"] = (m => m.ConnectLinkAsync(), (m, t) => m.ConnectLinkAsync(new ConnectAnalyticsLinkOptions().Timeout(t))),
        ["DisconnectLink"] = (m => m.DisconnectLinkAsync(), (m, t) => m.DisconnectLinkAsync(new DisconnectAnalyticsLinkOptions().Timeout(t))),
    };

    public static IEnumerable<object[]> CallNames()
    {
        foreach (var name in Calls.Keys)
        {
            yield return new object[] { name };
        }
    }

    [Theory]
    [MemberData(nameof(CallNames))]
    public async Task NoTimeout_UsesTheConfiguredManagementTimeout(string call)
    {
        var sent = await Capture(Calls[call].noOptions, new ClusterOptions { ManagementTimeout = ManagementTimeout });

        Assert.Equal(ManagementTimeout, sent.TimeoutValue);
    }

    [Theory]
    [MemberData(nameof(CallNames))]
    public async Task ZeroTimeout_UsesTheConfiguredManagementTimeout(string call)
    {
        var sent = await Capture(m => Calls[call].withTimeout(m, TimeSpan.Zero),
            new ClusterOptions { ManagementTimeout = ManagementTimeout });

        Assert.Equal(ManagementTimeout, sent.TimeoutValue);
    }

    [Theory]
    [MemberData(nameof(CallNames))]
    public async Task ExplicitTimeout_IsSent(string call)
    {
        var timeout = TimeSpan.FromSeconds(7);
        var sent = await Capture(m => Calls[call].withTimeout(m, timeout),
            new ClusterOptions { ManagementTimeout = ManagementTimeout });

        Assert.Equal(timeout, sent.TimeoutValue);
    }

    [Theory]
    [MemberData(nameof(CallNames))]
    public async Task NoClusterOptions_UsesTheDefaultManagementTimeout(string call)
    {
        var sent = await Capture(Calls[call].noOptions, clusterOptions: null);

        Assert.Equal(ClusterOptions.Default.ManagementTimeout, sent.TimeoutValue);
    }
}
