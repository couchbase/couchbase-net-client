using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Sharding;
using Couchbase.Diagnostics;
using Couchbase.Test.Common.Utils;
using Couchbase.KeyValue;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

#nullable enable

namespace Couchbase.UnitTests.Core;

/// <summary>
/// What an app sees from the readers that cover every KV connection of the client, for one open bucket on three KV
/// hosts and one Query only host.
/// </summary>
public class AllNodesReadersTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task DiagnosticsReport_KvEntries_HoldOneBucketEntryAndOneClusterEntryPerKvHost()
    {
        using var client = OneBucketClient.Create();

        var report = await DiagnosticsReportProvider.CreateDiagnosticsReportAsync(client.Context, "report")
            .WaitAsync(Timeout);

        AssertBucketKvEntries(client, report.Services["kv"]);
    }

    [Fact]
    public async Task DiagnosticsReport_NodeDisposedWhileTheReportIsBuilt_SkipsTheNode()
    {
        using var client = OneBucketClient.Create();
        var disposed = client.BucketNodes[OneBucketClient.KvHosts[1]];
        Mock.Get(disposed.Object.ConnectionPool).Setup(x => x.GetConnections()).Throws(new ObjectDisposedException("pool"));

        var report = await DiagnosticsReportProvider.CreateDiagnosticsReportAsync(client.Context, "report")
            .WaitAsync(Timeout);

        var bucketEntries = report.Services["kv"].Where(e => e.Scope == OneBucketClient.BucketName).ToList();
        Assert.Equal(OneBucketClient.KvHosts.Length - 1, bucketEntries.Count);
        Assert.DoesNotContain(bucketEntries, e => e.Remote == "10.0.0.2:11210");
    }

    // A reconcile can dispose a node after the reader took its list. Each pool type then reads as a node to skip.
    [Theory]
    [InlineData("channel")]
    [InlineData("dataflow")]
    [InlineData("single")]
    public async Task DiagnosticsAndPing_NodeWhosePoolIsDisposed_SkipTheNode(string poolType)
    {
        using var client = OneBucketClient.Create();
        using var bucketPool = DisposedPool(poolType);
        using var clusterPool = DisposedPool(poolType);
        client.BucketNodes[OneBucketClient.KvHosts[1]].SetupGet(n => n.ConnectionPool).Returns(bucketPool);
        client.ClusterNodes[OneBucketClient.KvHosts[1]].SetupGet(n => n.ConnectionPool).Returns(clusterPool);

        var report = await DiagnosticsReportProvider.CreateDiagnosticsReportAsync(client.Context, "report")
            .WaitAsync(Timeout);
        var ping = await DiagnosticsReportProvider.CreatePingReportAsync(client.Context, client.Context.GlobalConfig, bucketName: null,
            new PingOptions().ServiceTypes(ServiceType.KeyValue)).WaitAsync(Timeout);

        foreach (var kv in new[] { report.Services["kv"], ping.Services["kv"] })
        {
            Assert.Equal(2 * (OneBucketClient.KvHosts.Length - 1), kv.Count());
            Assert.DoesNotContain(kv, e => e.Remote == "10.0.0.2:11210");
        }
    }

    private static IConnectionPool DisposedPool(string poolType)
    {
        var initializer = new Mock<IConnectionInitializer>();
        initializer.SetupGet(i => i.EndPoint).Returns(new HostEndpointWithPort("node-1", 11210));
        var connections = new Mock<IConnectionFactory>().Object;
        var redactor = new Redactor(RedactionLevel.None);
        IConnectionPool pool = poolType switch
        {
            "channel" => new Couchbase.Core.IO.Connections.Channels.ChannelConnectionPool(initializer.Object, connections,
                new Mock<IConnectionPoolScaleController>().Object, redactor,
                NullLogger<Couchbase.Core.IO.Connections.Channels.ChannelConnectionPool>.Instance, new SteppableClock(), 1024),
            "dataflow" => new Couchbase.Core.IO.Connections.DataFlow.DataFlowConnectionPool(initializer.Object, connections,
                new Mock<IConnectionPoolScaleController>().Object, redactor,
                NullLogger<Couchbase.Core.IO.Connections.DataFlow.DataFlowConnectionPool>.Instance, 1024),
            _ => new SingleConnectionPool(initializer.Object, connections, NullLogger<IConnectionPool>.Instance)
        };
        pool.Dispose();
        return pool;
    }

    [Fact]
    public async Task DiagnosticsReport_ViewEntries_HoldOneBucketEntryPerKvHost()
    {
        using var client = OneBucketClient.Create();

        var report = await DiagnosticsReportProvider.CreateDiagnosticsReportAsync(client.Context, "report")
            .WaitAsync(Timeout);

        var views = report.Services["view"].ToList();
        Assert.All(views, e => Assert.Equal(OneBucketClient.BucketName, e.Scope));
        Assert.Equal(OneBucketClient.KvHosts.Select(h => $"{h}:11210").OrderBy(r => r, StringComparer.Ordinal).ToList(),
            views.Select(e => e.Remote ?? "").OrderBy(r => r, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task ClusterPing_KvEntries_HoldOneBucketEntryAndOneClusterEntryPerKvHost()
    {
        using var client = OneBucketClient.Create();

        var report = await DiagnosticsReportProvider.CreatePingReportAsync(client.Context, client.Context.GlobalConfig, bucketName: null,
            new PingOptions().ServiceTypes(ServiceType.KeyValue)).WaitAsync(Timeout);

        var kv = report.Services["kv"].ToList();
        AssertBucketKvEntries(client, kv);
        Assert.All(kv, e => Assert.Equal(ServiceState.Ok, e.State));
    }

    [Fact]
    public async Task BucketPing_KvEntries_HoldOnlyTheBucketEntries()
    {
        using var client = OneBucketClient.Create();

        var report = await client.Bucket.PingAsync(new PingOptions().ServiceTypes(ServiceType.KeyValue))
            .WaitAsync(Timeout);

        var kv = report.Services["kv"].ToList();
        Assert.All(kv, e => Assert.Equal(OneBucketClient.BucketName, e.Scope));
        Assert.Equal(client.BucketRemotes, kv.Select(e => e.Remote).OrderBy(r => r, StringComparer.Ordinal));
        Assert.All(kv, e => Assert.Equal(ServiceState.Ok, e.State));
    }

    [Fact]
    public async Task ClusterWaitUntilReady_WaitsForQueryOnly_AndIsOnline()
    {
        using var client = OneBucketClient.Create();
        var options = new WaitUntilReadyOptions();

        var expected = WaitUntilReadyEvaluator.ExpectedServices(client.Context, client.Context.GlobalConfig,
            options.EffectiveServiceTypes(client.Context), bucketName: null, hasCouchApi: false);
        var states = await PollClusterAsync(client.Context, options);

        Assert.Equal(new HashSet<ServiceType> { ServiceType.Query }, expected);
        Assert.Equal([ClusterState.Online], states);
    }

    [Fact]
    public async Task ClusterWaitPass_PingsNoKvConnection_AndHasNoKvEntry()
    {
        using var client = OneBucketClient.Create();

        var pass = await EvaluateClusterPassAsync(client, new WaitUntilReadyOptions());

        Assert.False(pass.Report.Services.ContainsKey("kv"));
        Assert.All(client.KvNodes, node => node.Verify(
            n => n.ExecuteOp(It.IsAny<IConnection>(), It.IsAny<IOperation>(), It.IsAny<CancellationTokenPair>()),
            Times.Never));
    }

    [Fact]
    public async Task ClusterWaitPass_NoKvClusterConnectionAndQueryUp_IsOnline()
    {
        using var client = OneBucketClient.Create();
        foreach (var node in client.ClusterNodes.Values)
        {
            OneBucketClient.RemoveConnections(node);
        }

        var pass = await EvaluateClusterPassAsync(client, new WaitUntilReadyOptions());

        Assert.Equal([ServiceType.Query], pass.Expected.ToList());
        Assert.Equal(ClusterState.Online, pass.Readiness.State);
        Assert.True(pass.Readiness.Ready);
    }

    [Fact]
    public async Task ClusterWaitPass_BucketConnectionFailsItsPing_IsOnline()
    {
        using var client = OneBucketClient.Create();
        client.FailPing(client.BucketNodes[OneBucketClient.KvHosts[1]]);

        var pass = await EvaluateClusterPassAsync(client, new WaitUntilReadyOptions());

        Assert.Equal(ClusterState.Online, pass.Readiness.State);
        Assert.True(pass.Readiness.Ready);
    }

    [Fact]
    public async Task ClusterWaitUntilReady_DataServiceOnly_IsOnlineInOnePassAndLogsAtDebug()
    {
        using var context = DataServiceOnlyContext(out var node);
        var logger = EnabledLogger();

        var states = await PollClusterAsync(context, new WaitUntilReadyOptions(), logger.Object);

        Assert.Equal([ClusterState.Online], states);
        VerifyNoServicesLogged(logger, LogLevel.Debug);
        VerifyNoServicesLogged(logger, LogLevel.Warning, Times.Never());
        node.Verify(n => n.ExecuteOp(It.IsAny<IConnection>(), It.IsAny<IOperation>(), It.IsAny<CancellationTokenPair>()),
            Times.Never);
    }

    [Fact]
    public async Task ClusterWaitUntilReady_DataServiceOnlyAskingForKv_IsOnlineInOnePassAndWarns()
    {
        using var context = DataServiceOnlyContext(out _);
        var logger = EnabledLogger();

        var states = await PollClusterAsync(context, new WaitUntilReadyOptions().ServiceTypes(ServiceType.KeyValue),
            logger.Object);

        Assert.Equal([ClusterState.Online], states);
        VerifyNoServicesLogged(logger, LogLevel.Warning);
        VerifyNoServicesLogged(logger, LogLevel.Debug, Times.Never());
    }

    [Fact]
    public async Task ClusterPing_KvClusterNodeWithNoConnection_AddsNoPingEntry()
    {
        using var client = OneBucketClient.Create();
        var node = client.ClusterNodes[OneBucketClient.KvHosts[1]];
        OneBucketClient.RemoveConnections(node);
        var connected = client.KvNodes.Where(n => n != node)
            .SelectMany(n => n.Object.ConnectionPool.GetConnections())
            .Select(c => c.EndPoint.ToString())
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToList();

        var ping = await DiagnosticsReportProvider.CreatePingReportAsync(client.Context, client.Context.GlobalConfig, bucketName: null,
            new PingOptions().ServiceTypes(ServiceType.KeyValue)).WaitAsync(Timeout);

        Assert.Equal(connected, ping.Services["kv"].Select(e => e.Remote).OrderBy(r => r, StringComparer.Ordinal));
    }

    [Fact]
    public async Task BucketWaitPass_KvClusterNodeWithNoConnection_IsOnline()
    {
        using var client = OneBucketClient.Create();
        OneBucketClient.RemoveConnections(client.ClusterNodes[OneBucketClient.KvHosts[1]]);

        using var cts = new CancellationTokenSource(Timeout);
        var pass = await WaitUntilReadyEvaluator.EvaluatePassAsync(client.Context, new WaitUntilReadyOptions(),
            OneBucketClient.BucketName, client.Bucket.CurrentConfig, HasCouchApi(client), NullLogger.Instance, cts.Token)
            .WaitAsync(Timeout);
        // Online on the first pass, so the wait has no backoff delay.
        await client.Bucket.WaitUntilReadyAsync(Timeout).WaitAsync(Timeout);

        Assert.Equal(0, pass.KvNodesWithNoConnection);
        Assert.Contains(ServiceType.KeyValue, pass.Expected);
        Assert.Equal(ClusterState.Online, pass.Readiness.State);
    }

    [Fact]
    public async Task BucketWaitPass_OneKvBucketNodeWithNoConnection_IsDegraded()
    {
        using var client = OneBucketClient.Create();
        OneBucketClient.RemoveConnections(client.BucketNodes[OneBucketClient.KvHosts[1]]);

        var wantsOnline = await EvaluateBucketPassAsync(client, new WaitUntilReadyOptions());
        var wantsDegraded = await EvaluateBucketPassAsync(client,
            new WaitUntilReadyOptions().DesiredState(ClusterState.Degraded));

        Assert.Equal(1, wantsOnline.KvNodesWithNoConnection);
        Assert.Equal(ClusterState.Degraded, wantsOnline.Readiness.State);
        Assert.False(wantsOnline.Readiness.Ready);
        Assert.True(wantsDegraded.Readiness.Ready);
    }

    [Fact]
    public async Task BucketWaitPass_LastKvBucketNodeConnects_IsOnline()
    {
        using var client = OneBucketClient.Create();
        var node = client.BucketNodes[OneBucketClient.KvHosts[1]];
        var pool = Mock.Get(node.Object.ConnectionPool);
        var connections = node.Object.ConnectionPool.GetConnections().ToList();
        OneBucketClient.RemoveConnections(node);

        var connecting = await EvaluateBucketPassAsync(client, new WaitUntilReadyOptions());
        pool.Setup(x => x.GetConnections()).Returns(connections);
        var connected = await EvaluateBucketPassAsync(client, new WaitUntilReadyOptions());

        Assert.Equal(ClusterState.Degraded, connecting.Readiness.State);
        Assert.Equal(0, connected.KvNodesWithNoConnection);
        Assert.Equal(ClusterState.Online, connected.Readiness.State);
        Assert.True(connected.Readiness.Ready);
    }

    [Fact]
    public async Task BucketWaitUntilReady_OnlyOneOfThreeKvBucketNodesConnected_ReachesDegradedNotOnline()
    {
        using var client = OneBucketClient.Create();
        OneBucketClient.RemoveConnections(client.BucketNodes[OneBucketClient.KvHosts[1]]);
        OneBucketClient.RemoveConnections(client.BucketNodes[OneBucketClient.KvHosts[2]]);
        var kvOnly = new WaitUntilReadyOptions().ServiceTypes(ServiceType.KeyValue);

        var pass = await EvaluateBucketPassAsync(client, kvOnly);
        // Degraded on the first pass, so the wait has no backoff delay.
        await client.Bucket.WaitUntilReadyAsync(Timeout,
            new WaitUntilReadyOptions().ServiceTypes(ServiceType.KeyValue).DesiredState(ClusterState.Degraded))
            .WaitAsync(Timeout);

        Assert.Equal(2, pass.KvNodesWithNoConnection);
        Assert.Equal(ClusterState.Degraded, pass.Readiness.State);
        Assert.False(pass.Readiness.Ready);
    }

    // In the tests below, the bucket node on the last KV host has no connection and counts once. It shows the rule runs.

    [Fact]
    public async Task BucketWaitPass_BucketNodeWithNoKvServiceAndNoConnection_IsNotCounted()
    {
        using var client = OneBucketClient.Create();
        var node = client.BucketNodes[OneBucketClient.KvHosts[1]];
        OneBucketClient.RemoveConnections(node);
        node.SetupGet(n => n.HasKv).Returns(false);
        OneBucketClient.RemoveConnections(client.BucketNodes[OneBucketClient.KvHosts[2]]);

        var pass = await EvaluateBucketPassAsync(client, new WaitUntilReadyOptions().ServiceTypes(ServiceType.KeyValue));

        Assert.Equal(1, pass.KvNodesWithNoConnection);
    }

    [Theory]
    [InlineData("channel")]
    [InlineData("dataflow")]
    public async Task BucketWaitPass_KvBucketNodeWhosePoolIsDisposed_IsNotCounted(string poolType)
    {
        using var client = OneBucketClient.Create();
        using var pool = DisposedPool(poolType);
        client.BucketNodes[OneBucketClient.KvHosts[1]].SetupGet(n => n.ConnectionPool).Returns(pool);
        OneBucketClient.RemoveConnections(client.BucketNodes[OneBucketClient.KvHosts[2]]);

        var pass = await EvaluateBucketPassAsync(client, new WaitUntilReadyOptions());

        Assert.Equal(1, pass.KvNodesWithNoConnection);
    }

    // A disposed SingleConnectionPool reads as a pool with no connection, so a node disposed after its IsDead check
    // counts for one pass. ClusterNode.Dispose sets IsDead before it disposes the pool.
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task BucketWaitPass_KvBucketNodeWhoseSinglePoolIsDisposed_DoesNotThrow(bool isDead, int counted)
    {
        using var client = OneBucketClient.Create();
        using var pool = DisposedPool("single");
        var node = client.BucketNodes[OneBucketClient.KvHosts[1]];
        node.SetupGet(n => n.ConnectionPool).Returns(pool);
        node.SetupGet(n => n.IsDead).Returns(isDead);
        OneBucketClient.RemoveConnections(client.BucketNodes[OneBucketClient.KvHosts[2]]);

        var pass = await EvaluateBucketPassAsync(client, new WaitUntilReadyOptions());

        Assert.Equal(counted, pass.KvNodesWithNoConnection);
    }

    [Fact]
    public async Task BucketWaitPass_KvNotExpected_CountsNothing()
    {
        using var client = OneBucketClient.Create();
        OneBucketClient.RemoveConnections(client.BucketNodes[OneBucketClient.KvHosts[2]]);

        var queryOnly = await EvaluateBucketPassAsync(client, new WaitUntilReadyOptions().ServiceTypes(ServiceType.Query));
        var withKv = await EvaluateBucketPassAsync(client, new WaitUntilReadyOptions());

        Assert.Equal(0, queryOnly.KvNodesWithNoConnection);
        Assert.Equal(ClusterState.Online, queryOnly.Readiness.State);
        Assert.Equal(1, withKv.KvNodesWithNoConnection);
    }

    [Fact]
    public async Task ForceConfigUpdate_SomeKvBucketNodesWithNoConnection_FetchesFromAConnectedNode()
    {
        using var client = OneBucketClient.Create();
        var connected = client.BucketNodes[OneBucketClient.KvHosts[0]];
        var notConnected = new[]
        {
            client.BucketNodes[OneBucketClient.KvHosts[1]],
            client.BucketNodes[OneBucketClient.KvHosts[2]]
        };
        foreach (var node in notConnected)
        {
            OneBucketClient.RemoveConnections(node);
        }

        // The pick is random, so many calls make a pick of the wrong node near certain without the rule.
        const int calls = 30;
        for (var i = 0; i < calls; i++)
        {
            await client.Bucket.ForceConfigUpdateAsync().WaitAsync(Timeout);
        }

        connected.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(),
            It.IsAny<CancellationToken>()), Times.Exactly(calls));
        foreach (var node in notConnected)
        {
            node.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Fact]
    public async Task JwtAuthenticator_ReauthenticatesEveryKvNodeOnce()
    {
        var options = new ClusterOptions()
            .WithJwtAuthentication("initial-token")
            .WithConnectionString("couchbases://localhost");
        OneBucketClient.Configure(options);
        var mockCluster = new Mock<Cluster>(options) { CallBase = true };
        mockCluster.Setup(c => c.EnsureBootstrapped()).Returns(Task.CompletedTask);
        using var cluster = mockCluster.Object;
        var context = (ClusterContext)typeof(Cluster)
            .GetField("_context", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(cluster)!;
        using var client = new OneBucketClient(context, hostWithoutFeatures: null, OneBucketClient.BucketName);

        var reached = new HashSet<IClusterNode>();
        var everyNode = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var node in client.KvNodes)
        {
            node.Setup(n => n.ReauthenticateKvConnectionsAsync(It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    lock (reached)
                    {
                        reached.Add(node.Object);
                        if (reached.Count == client.KvNodes.Count) everyNode.TrySetResult(true);
                    }
                    return Task.CompletedTask;
                });
        }

        cluster.Authenticator(new JwtAuthenticator("new-token"));
        await everyNode.Task.WaitAsync(Timeout);

        Assert.All(client.KvNodes,
            node => node.Verify(n => n.ReauthenticateKvConnectionsAsync(It.IsAny<CancellationToken>()), Times.Once));
        client.QueryNode.Verify(n => n.ReauthenticateKvConnectionsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // A bucket can be named CLUSTER. Its ping reads its own nodes and not the cluster nodes.
    [Fact]
    public async Task BucketPing_BucketNamedCluster_HoldsOnlyTheBucketEntries()
    {
        using var client = OneBucketClient.Create(bucketName: "CLUSTER");

        var report = await client.Bucket.PingAsync(new PingOptions().ServiceTypes(ServiceType.KeyValue))
            .WaitAsync(Timeout);

        var kv = report.Services["kv"].ToList();
        Assert.All(kv, e => Assert.Equal("CLUSTER", e.Scope));
        Assert.Equal(client.BucketRemotes, kv.Select(e => e.Remote).OrderBy(r => r, StringComparer.Ordinal));
    }

    [Fact]
    public async Task BucketWaitPass_BucketNamedClusterWithOneKvNodeWithNoConnection_CountsIt()
    {
        using var client = OneBucketClient.Create(bucketName: "CLUSTER");
        OneBucketClient.RemoveConnections(client.BucketNodes[OneBucketClient.KvHosts[1]]);

        var pass = await EvaluateBucketPassAsync(client, new WaitUntilReadyOptions());

        Assert.Equal(1, pass.KvNodesWithNoConnection);
        Assert.Equal(ClusterState.Degraded, pass.Readiness.State);
    }

    [Fact]
    public void FeatureSupport_EveryKvHostHasTheFeatures_IsSupported()
    {
        using var client = OneBucketClient.Create();

        Assert.True(client.Context.SupportsPreserveTtl);
        Assert.True(client.Context.SupportsBinaryXattr);
    }

    [Fact]
    public void FeatureSupport_OneKvHostLacksTheFeatures_IsNotSupported()
    {
        using var client = OneBucketClient.Create(hostWithoutFeatures: OneBucketClient.KvHosts[1]);

        Assert.False(client.Context.SupportsPreserveTtl);
        Assert.False(client.Context.SupportsBinaryXattr);
    }

    /// <remarks>
    /// The entries with no scope are the connections of the cluster nodes, one per KV host.
    /// </remarks>
    private static void AssertBucketKvEntries(OneBucketClient client, IEnumerable<IEndpointDiagnostics> entries)
    {
        var kv = entries.ToList();
        Assert.All(kv, e => Assert.True(e.Scope is null or OneBucketClient.BucketName, $"Unexpected scope {e.Scope}."));
        Assert.Equal(client.BucketRemotes, kv.Where(e => e.Scope == OneBucketClient.BucketName)
            .Select(e => e.Remote).OrderBy(r => r, StringComparer.Ordinal));
        Assert.Equal(client.ClusterRemotes, kv.Where(e => e.Scope is null)
            .Select(e => e.Remote).OrderBy(r => r, StringComparer.Ordinal));
    }

    private static async Task<WaitUntilReadyPass> EvaluateClusterPassAsync(OneBucketClient client,
        WaitUntilReadyOptions options)
    {
        using var cts = new CancellationTokenSource(Timeout);
        return await WaitUntilReadyEvaluator.EvaluatePassAsync(client.Context, options, bucketName: null,
            client.Context.GlobalConfig, hasCouchApi: false, NullLogger.Instance, cts.Token).WaitAsync(Timeout);
    }

    private static async Task<WaitUntilReadyPass> EvaluateBucketPassAsync(OneBucketClient client,
        WaitUntilReadyOptions options)
    {
        using var cts = new CancellationTokenSource(Timeout);
        return await WaitUntilReadyEvaluator.EvaluatePassAsync(client.Context, options, client.Bucket.Name,
            client.Bucket.CurrentConfig, HasCouchApi(client), NullLogger.Instance, cts.Token).WaitAsync(Timeout);
    }

    private static bool HasCouchApi(OneBucketClient client) =>
        WaitUntilReadyEvaluator.HasCouchApi(client.Bucket.CurrentConfig);

    /// <returns>The state of each pass.</returns>
    private static async Task<List<ClusterState>> PollClusterAsync(ClusterContext context, WaitUntilReadyOptions options,
        ILogger? logger = null)
    {
        using var cts = new CancellationTokenSource(Timeout);
        var states = new List<ClusterState>();
        await WaitUntilReadyEvaluator.PollAsync(context, options, bucketName: null,
            () => (context.GlobalConfig, false),
            _ => new ValueTask<bool>(true),
            states.Add,
            logger ?? NullLogger.Instance, cts.Token).WaitAsync(Timeout);
        return states;
    }

    private static Mock<ILogger> EnabledLogger()
    {
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        return logger;
    }

    private static void VerifyNoServicesLogged(Mock<ILogger> logger, LogLevel level, Times? times = null) =>
        logger.Verify(l => l.Log(level, It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("has no verifiable service")),
                null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times ?? Times.Once());

    /// <summary>
    /// A cluster with one node that runs only the data service. The node has no connection.
    /// </summary>
    private static ClusterContext DataServiceOnlyContext(out Mock<IClusterNode> node)
    {
        var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
        OneBucketClient.Configure(options);
        var context = new ClusterContext(new CancellationTokenSource(), options);
        context.Topology.GlobalConfig = new ClusterConfig
        {
            NodesExt = [new NodesExt { Hostname = "node-0", Services = new Services { Kv = 11210, Capi = 8092 } }]
        };

        node = new Mock<IClusterNode>();
        node.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort("node-0", 11210));
        node.SetupGet(x => x.HasKv).Returns(true);
        node.SetupGet(x => x.HasViews).Returns(true);
        node.SetupGet(x => x.ConnectionPool).Returns(new Mock<IConnectionPool>().Object);
        context.Topology.AddNode(node.Object);
        return context;
    }

    /// <summary>
    /// The nodes of a client with one open bucket on three KV hosts and one Query only host. Each KV host has a cluster
    /// node and a bucket node, each with one connection.
    /// </summary>
    private sealed class OneBucketClient : IDisposable
    {
        internal const string BucketName = "default";

        internal static readonly string[] KvHosts = ["node-0", "node-1", "node-2"];

        private const string QueryHost = "node-3";

        private static readonly ServerFeatures[] AllFeatures = [ServerFeatures.PreserveTtl, ServerFeatures.SubdocBinaryXattr];

        private ulong _lastConnectionId;

        internal OneBucketClient(ClusterContext context, string? hostWithoutFeatures, string bucketName)
        {
            Context = context;
            context.Topology.GlobalConfig = new ClusterConfig { NodesExt = CreateNodesExt(withQueryHost: true) };

            Bucket = new CouchbaseBucket(bucketName,
                context,
                new Mock<IScopeFactory>().Object,
                new Mock<IRetryOrchestrator>().Object,
                new Mock<IVBucketKeyMapperFactory>().Object,
                new Mock<ILogger<CouchbaseBucket>>().Object,
                new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                Config(bucketName, withQueryHost: false),
                context.ServiceProvider.GetRequiredService<IConfigRefresherFactory>());

            for (var i = 0; i < KvHosts.Length; i++)
            {
                AddKvHost(KvHosts[i], i, KvHosts[i] == hostWithoutFeatures ? [] : AllFeatures);
            }

            QueryNode = CreateNode(QueryHost, hasKv: false, connectionAddress: null, AllFeatures);
            context.Topology.AddNode(QueryNode.Object);

            context.RegisterBucket(Bucket);
            BucketRemotes = Remotes(BucketNodes.Values);
            ClusterRemotes = Remotes(KvNodes.Where(n => n.Object.Owner is null));
        }

        public ClusterContext Context { get; }

        public CouchbaseBucket Bucket { get; }

        /// <summary>
        /// Every node with KV, the cluster nodes and the bucket nodes.
        /// </summary>
        public List<Mock<IClusterNode>> KvNodes { get; } = new();

        /// <summary>
        /// The cluster node on each KV host.
        /// </summary>
        public Dictionary<string, Mock<IClusterNode>> ClusterNodes { get; } = new();

        /// <summary>
        /// The node of the bucket on each KV host.
        /// </summary>
        public Dictionary<string, Mock<IClusterNode>> BucketNodes { get; } = new();

        public Mock<IClusterNode> QueryNode { get; }

        /// <summary>
        /// The remote of each connection of the bucket, sorted.
        /// </summary>
        public List<string> BucketRemotes { get; }

        /// <summary>
        /// The remote of each connection of the cluster nodes with KV, sorted.
        /// </summary>
        public List<string> ClusterRemotes { get; }

        private static List<string> Remotes(IEnumerable<Mock<IClusterNode>> nodes) => nodes
            .SelectMany(n => n.Object.ConnectionPool.GetConnections())
            .Select(c => c.EndPoint.ToString()!)
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToList();

        public static OneBucketClient Create(string? hostWithoutFeatures = null, string bucketName = BucketName)
        {
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            Configure(options);
            return new OneBucketClient(new ClusterContext(new CancellationTokenSource(), options), hostWithoutFeatures,
                bucketName);
        }

        /// <summary>
        /// Keeps the context from the network. Configs go nowhere and every HTTP ping succeeds.
        /// </summary>
        public static void Configure(ClusterOptions options)
        {
            options.AddClusterService(new Mock<IConfigHandler>().Object);
            options.AddClusterService<ICouchbaseHttpClientFactory, MockHttpClientFactory>(new MockHttpClientFactory(() =>
                new HttpClient(FakeHttpMessageHandler.Create(_ => new HttpResponseMessage(HttpStatusCode.OK)))));
        }

        public void FailPing(Mock<IClusterNode> node) =>
            node.Setup(n => n.ExecuteOp(It.IsAny<IConnection>(), It.IsAny<IOperation>(), It.IsAny<CancellationTokenPair>()))
                .ThrowsAsync(new TimeoutException());

        public static void RemoveConnections(Mock<IClusterNode> node) =>
            Mock.Get(node.Object.ConnectionPool).Setup(x => x.GetConnections()).Returns(new List<IConnection>());

        /// <summary>
        /// Adds a cluster node with no connection. It is in no config.
        /// </summary>
        public Mock<IClusterNode> AddClusterNode(string host, bool hasKv)
        {
            var node = CreateNode(host, hasKv, connectionAddress: null, AllFeatures);
            Context.Topology.AddNode(node.Object);
            return node;
        }

        public void Dispose() => Context.Dispose();

        // The cluster node of the host sits in the context, and the node of the bucket in the bucket.
        private void AddKvHost(string host, int index, ServerFeatures[] features)
        {
            var address = new IPEndPoint(IPAddress.Parse($"10.0.0.{index + 1}"), 11210);
            var clusterNode = CreateNode(host, hasKv: true, address, features);
            Context.Topology.AddNode(clusterNode.Object);
            KvNodes.Add(clusterNode);
            ClusterNodes[host] = clusterNode;

            var node = CreateNode(host, hasKv: true, address, features);
            node.Object.Owner = Bucket;
            Bucket.Nodes.Add(node.Object);
            KvNodes.Add(node);
            BucketNodes[host] = node;
        }

        private Mock<IClusterNode> CreateNode(string host, bool hasKv, IPEndPoint? connectionAddress,
            ServerFeatures[] features)
        {
            var node = new Mock<IClusterNode>();
            node.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort(host, 11210));
            node.SetupGet(x => x.KeyEndPoints).Returns(new List<HostEndpointWithPort> { new(host, 11210) });
            node.SetupGet(x => x.HasKv).Returns(hasKv);
            node.SetupGet(x => x.HasViews).Returns(hasKv);
            node.SetupGet(x => x.HasQuery).Returns(true);
            node.SetupGet(x => x.QueryUri).Returns(new Uri($"http://{host}:8093/query/service"));
            node.SetupGet(x => x.ServerFeatures).Returns(new ServerFeatureSet(features));
            node.SetupProperty(x => x.Owner);
            node.Setup(x => x.ExecuteOp(It.IsAny<IConnection>(), It.IsAny<IOperation>(), It.IsAny<CancellationTokenPair>()))
                .ReturnsAsync(ResponseStatus.Success);

            var connections = new List<IConnection>();
            if (connectionAddress is not null)
            {
                var connection = new Mock<IConnection>();
                connection.SetupGet(x => x.ConnectionId).Returns(++_lastConnectionId);
                connection.SetupGet(x => x.EndPoint).Returns(connectionAddress);
                connection.SetupGet(x => x.LocalEndPoint).Returns(new IPEndPoint(IPAddress.Loopback, 50000));
                connections.Add(connection.Object);
            }

            var pool = new Mock<IConnectionPool>();
            pool.Setup(x => x.GetConnections()).Returns(connections);
            node.SetupGet(x => x.ConnectionPool).Returns(pool.Object);
            return node;
        }

        private static BucketConfig Config(string name, bool withQueryHost)
        {
            // A bucket config lists its KV hosts in nodes too, or the KV service of the host is not ready yet.
            var nodes = withQueryHost ? null : KvHosts.Select(host => new Node { Hostname = $"{host}:8091" }).ToList();
            return new BucketConfig { Name = name, NodesExt = CreateNodesExt(withQueryHost), Nodes = nodes! };
        }

        private static List<NodesExt> CreateNodesExt(bool withQueryHost)
        {
            var nodesExt = KvHosts
                .Select(host => new NodesExt
                {
                    Hostname = host,
                    Services = new Services { Kv = 11210, Capi = 8092, N1Ql = 8093 }
                })
                .ToList();
            if (withQueryHost)
            {
                nodesExt.Add(new NodesExt { Hostname = QueryHost, Services = new Services { N1Ql = 8093 } });
            }

            return nodesExt;
        }
    }
}
