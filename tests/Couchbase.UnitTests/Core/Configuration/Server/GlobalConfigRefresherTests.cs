#nullable enable
using Couchbase.Core.Diagnostics.PeriodicStats;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Test.Common.Utils;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Couchbase.UnitTests.Core.Configuration.Server;

public class GlobalConfigRefresherTests(ITestOutputHelper outputHelper)
{
    // Bounds each wait on the refresher loop, so a regression fails instead of hanging.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Poll_Waits_On_The_Injected_Clock()
    {
        // A real sleep this long would hang the test.
        var pollInterval = TimeSpan.FromSeconds(30);
        var clock = new SteppableClock();
        using var context = CreateContext(out var configHandler);
        context.ClusterOptions.ConfigPollInterval = pollInterval;

        var node = AddNode(context, "host1", owner: null);
        var polls = new AsyncCounter();
        node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback(() => polls.Increment())
            .ReturnsAsync(new ClusterConfig());

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();

        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        Assert.Equal(0, polls.Count);

        clock.Advance(pollInterval);
        await polls.WaitForAsync(1).WaitAsync(Deadline);

        // Reaching the next sleep means the pass ran to completion.
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        Assert.Equal(1, polls.Count);
    }

    [Fact]
    public async Task RequestRefreshWithNoVersion_WhenNoNodeHasANewerConfig_RunsOnePassAndNoRetry()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        using var context = CreateContext(out var configHandler);
        context.ClusterOptions.ConfigPollInterval = pollInterval;
        var fetches = new AsyncCounter();
        foreach (var host in new[] { "host1", "host2" })
        {
            AddNode(context, host, owner: null)
                .Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Callback(() => fetches.Increment())
                .ReturnsAsync((ClusterConfig)null!);
        }

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);

        refresher.RequestRefresh();

        // The pass ends at the first node that answers, and a retry would sleep for the retry delay instead.
        await fetches.WaitForAsync(1).WaitAsync(Deadline);
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        Assert.Equal(1, fetches.Count);
    }

    [Fact]
    public async Task RequestRefreshWithNoVersion_ManyDuringAPass_GiveOneMorePass()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        using var context = CreateContext(out var configHandler);
        context.ClusterOptions.ConfigPollInterval = pollInterval;
        var fetches = new AsyncCounter();
        var firstFetchMayEnd = new TaskCompletionSource<ClusterConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        AddNode(context, "host1", owner: null)
            .Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                fetches.Increment();
                return firstFetchMayEnd.Task;
            });

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);

        refresher.RequestRefresh();
        await fetches.WaitForAsync(1).WaitAsync(Deadline);
        for (var i = 0; i < 50; i++)
        {
            refresher.RequestRefresh();
        }

        firstFetchMayEnd.SetResult(null!);

        await fetches.WaitForAsync(2).WaitAsync(Deadline);
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        Assert.Equal(2, fetches.Count);
    }

    [Fact]
    public async Task Poll_WhileABucketIsOpen_AsksTheClusterNodesOnly()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        using var context = CreateContext(out var configHandler);
        context.ClusterOptions.ConfigPollInterval = pollInterval;
        var published = new List<ClusterConfig>();
        configHandler.Setup(x => x.PublishClusterConfig(It.IsAny<ClusterConfig>())).Callback((ClusterConfig c) => published.Add(c));

        var clusterNodes = new[] { AddNode(context, "host1", owner: null), AddNode(context, "host2", owner: null) };
        foreach (var clusterNode in clusterNodes)
        {
            clusterNode.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ClusterConfig { Rev = 2 });
        }

        var bucket = RegisterBucket(context);
        var bucketNode = new Mock<IClusterNode>();
        bucketNode.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort("host1", 11210));
        bucketNode.SetupGet(x => x.KeyEndPoints).Returns(new List<HostEndpointWithPort> { new("host1", 11210) });
        bucketNode.SetupGet(x => x.HasKv).Returns(true);
        bucket.Nodes.Add(bucketNode.Object);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        for (var pass = 0; pass < 3; pass++)
        {
            await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
            clock.Advance(pollInterval);
        }

        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        var asked = 0;
        foreach (var clusterNode in clusterNodes)
        {
            asked += clusterNode.Invocations.Count(i => i.Method.Name == nameof(IClusterNode.GetClusterConfig));
        }

        Assert.Equal(3, asked);
        bucketNode.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.NotEmpty(published);
        configHandler.Verify(x => x.PublishBucketConfig(It.IsAny<BucketConfig>()), Times.Never);
    }

    [Fact]
    public async Task Fetch_WhenEveryNodeAnswersKeyNotFound_SwitchesEverySubscriberToHttpStreaming()
    {
        var streaming = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var context = CreateContext(out var configHandler);
        configHandler.Setup(x => x.StartHttpStreaming(It.IsAny<string?>()))
            .Callback((string? name) => streaming.TrySetResult(name));
        var nodes = new[] { AddNode(context, "host1", owner: null), AddNode(context, "host2", owner: null) };
        foreach (var node in nodes)
        {
            node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new DocumentNotFoundException());
        }

        using var refresher = CreateRefresher(context, configHandler, new SteppableClock());
        refresher.Start();
        refresher.RequestRefresh(new ConfigVersion(1, 3));

        Assert.Null(await streaming.Task.WaitAsync(Deadline));
        foreach (var node in nodes)
        {
            node.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Poll_WhenOneNodeAnswersKeyNotFoundAndAnotherHasNoConnection_KeepsPollingOverKv(
        bool firstConnectFailed)
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var streaming = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var context = CreateContext(out var configHandler);
        context.ClusterOptions.ConfigPollInterval = pollInterval;
        configHandler.Setup(x => x.StartHttpStreaming(It.IsAny<string?>()))
            .Callback((string? name) => streaming.TrySetResult(name));
        var connected = AddNode(context, "host1", owner: null);
        connected.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DocumentNotFoundException());
        var connecting = AddNode(context, "host2", owner: null);
        connecting.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
        connecting.SetupGet(x => x.HasFailedFirstConnect).Returns(firstConnectFailed);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);

        for (var pass = 1; pass <= 2; pass++)
        {
            clock.Advance(pollInterval);
            var done = await Task.WhenAny(streaming.Task, clock.WaitForSleepAsync(pollInterval)).WaitAsync(Deadline);
            Assert.NotSame(streaming.Task, done);
        }

        connected.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task Fetch_WhenOneNodeAnswersKeyNotFound_PublishesFromAnotherNodeAndGoesOn()
    {
        // The other node is behind the pushed version, so the pass asks both nodes in either order.
        var clock = new SteppableClock();
        var streaming = new AsyncCounter();
        var published = new TaskCompletionSource<ClusterConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var context = CreateContext(out var configHandler);
        configHandler.Setup(x => x.StartHttpStreaming(It.IsAny<string?>())).Callback(() => streaming.Increment());
        configHandler.Setup(x => x.PublishClusterConfig(It.IsAny<ClusterConfig>())).Callback((ClusterConfig c) => published.TrySetResult(c));
        var refusing = AddNode(context, "host1", owner: null);
        refusing.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DocumentNotFoundException());
        AddNode(context, "host2", owner: null)
            .Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Version(3));

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        refresher.RequestRefresh(new ConfigVersion(1, 4));

        Assert.Equal(new ConfigVersion(1, 3), (await published.Task.WaitAsync(Deadline)).ConfigVersion);

        // The loop goes on and asks again for the pushed version.
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
        refusing.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Equal(0, streaming.Count);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task Fetch_WhenEveryNodeFails_RebootstrapsOnlyWithNoOpenBucket(bool bucketOpen, int expectedLookups)
    {
        // A DNS SRV connection string, so a signal of a failed refresh starts a rebootstrap.
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler, options =>
        {
            var dnsResolver = new Mock<IDnsResolver>();
            dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .Callback(() => dnsLookups.Increment())
                .ReturnsAsync(Array.Empty<HostEndpoint>());
            options.AddClusterService(dnsResolver.Object);
            // The rebootstrap then fails at once and does not start the context's own refresher.
            var nodeFactory = new Mock<IClusterNodeFactory>();
            nodeFactory.Setup(x => x.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("No node in this test."));
            options.AddClusterService(nodeFactory.Object);
            options.ConnectionStringValue = new ConnectionString(ConnectionString.Parse("couchbase://example.com"),
                [new HostEndpoint("host1", 11210)], isDnsSrv: true, new Uri("couchbase://example.com"));
            options.ConfigPollInterval = pollInterval;
        });
        AddNode(context, "host1", owner: null)
            .Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());
        using var bucket = new ConfigHandlerTests.FakeBucket(outputHelper, new SemaphoreSlim(0));
        if (bucketOpen)
        {
            context.RegisterBucket(bucket);
        }

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        clock.Advance(pollInterval);
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        Assert.Equal(expectedLookups, dnsLookups.Count);
    }

    // With a bucket open, the bucket refreshers start the rebootstrap, as it also reloads the config of every open
    // bucket.
    [Fact]
    public async Task Poll_WhenEveryNodeFailsWhileABucketIsOpen_DoesNotRebootstrap()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler, options =>
        {
            var dnsResolver = new Mock<IDnsResolver>();
            dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .Callback(() => dnsLookups.Increment())
                .ReturnsAsync(Array.Empty<HostEndpoint>());
            options.AddClusterService(dnsResolver.Object);
            options.ConnectionStringValue = new ConnectionString(ConnectionString.Parse("couchbase://example.com"),
                [new HostEndpoint("host1", 11210)], isDnsSrv: true, new Uri("couchbase://example.com"));
            options.ConfigPollInterval = pollInterval;
        });
        var fetches = new AsyncCounter();
        AddNode(context, "host1", owner: null)
            .Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback(() => fetches.Increment())
            .ThrowsAsync(new TimeoutException());
        RegisterBucket(context);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        clock.Advance(pollInterval);
        await fetches.WaitForAsync(1).WaitAsync(Deadline);
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        Assert.Equal(0, dnsLookups.Count);
    }

    [Fact]
    public async Task Push_AfterBootstrapToLowerRevisions_IsFetched()
    {
        // A DNS SRV rebootstrap can reach a cluster recreated behind the same name, which starts again at low
        // revisions. Polling is off, so only the push can bring the next config.
        var clock = new SteppableClock();
        var nodeFactory = new Mock<IClusterNodeFactory>();
        using var context = CreateContext(out var configHandler, options =>
        {
            options.WithConnectionString("couchbase://host1:11210");
            options.EnableConfigPolling = false;
            options.AddClusterService<TimeProvider>(clock);
            options.AddClusterService(nodeFactory.Object);
        });
        var published = new List<ConfigVersion>();
        var publishes = new AsyncCounter();
        configHandler.Setup(x => x.PublishClusterConfig(It.IsAny<ClusterConfig>())).Callback((ClusterConfig config) =>
        {
            published.Add(config.ConfigVersion);
            publishes.Increment();
        });
        var node = AddNode(context, "host1", owner: null);
        var served = Version(100);
        node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(served));
        nodeFactory.Setup(x => x.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(node.Object);
        context.Topology.GlobalConfig = Version(99);
        var refresher = context.GlobalConfigRefresher;
        refresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        // The old cluster pushes version 100, and the refresher fetches it.
        refresher.RequestRefresh(served.ConfigVersion);
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        served = Version(5);
        served.NodesExt = [new NodesExt { Hostname = "host1", Services = new Services { Kv = 11210 } }];
        await context.BootstrapGlobalAsync().WaitAsync(Deadline);
        Assert.Equal(served.ConfigVersion, context.GlobalConfig.ConfigVersion);

        served = Version(6);
        refresher.RequestRefresh(served.ConfigVersion);
        await publishes.WaitForAsync(2).WaitAsync(Deadline);

        Assert.Equal([new ConfigVersion(1, 100), new ConfigVersion(1, 6)], published);
    }

    [Fact]
    public async Task Poll_WithANodeThatHasNotConnected_AsksOnlyTheConnectedNode()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        using var context = CreateContext(out var configHandler);
        context.ClusterOptions.ConfigPollInterval = pollInterval;
        // The connected node fails, so each pass goes on to the next node in either order.
        var connected = AddNode(context, "host1", owner: null);
        connected.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());
        var connecting = AddNode(context, "host2", owner: null);
        connecting.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
        connecting.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClusterConfig)null!);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        for (var pass = 0; pass < 3; pass++)
        {
            await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
            clock.Advance(pollInterval);
        }
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);

        connecting.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        connected.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task PollAndPush_WithOnlyNodesThatHaveNotConnected_FetchNothingSignalNothingAndSleep()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler, options => UseDnsSrv(options, dnsLookups, pollInterval));
        var nodes = new[] { AddNode(context, "host1", owner: null), AddNode(context, "host2", owner: null) };
        foreach (var node in nodes)
        {
            node.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
        }

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        clock.Advance(pollInterval);
        // A pass that asks no node waits a full interval for the next poll.
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);

        // A pushed version that no node can be asked for goes through the retry delays, so the loop does not spin.
        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
        clock.Advance(ConfigRefresher.InitialNullConfigRetryDelay);
        await clock.WaitForSleepAsync(ConfigRefresher.GetNullConfigRetryDelay(1)).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        foreach (var node in nodes)
        {
            node.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
        Assert.Equal(0, dnsLookups.Count);
        // Two loop sleeps and two retry sleeps.
        Assert.Equal(4, clock.TimersCreated);
    }

    // NCBC-4422
    [Fact]
    public async Task Push_StormAtRisingRevisionsDuringAFetch_FetchesOnlyTheNewest()
    {
        // In a rebalance each bucket connection delivers each cluster push, and the revisions rise while the first
        // fetch is out.
        var clock = new SteppableClock();
        using var context = CreateContext(out var configHandler, options => options.EnableConfigPolling = false);
        var published = new List<ConfigVersion>();
        var publishes = new AsyncCounter();
        configHandler.Setup(x => x.PublishClusterConfig(It.IsAny<ClusterConfig>())).Callback((ClusterConfig config) =>
        {
            published.Add(config.ConfigVersion);
            publishes.Increment();
        });
        var held = new TaskCompletionSource<ClusterConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetches = new AsyncCounter();
        AddNode(context, "host1", owner: null)
            .Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => fetches.Count == 0 ? held.Task : Task.FromResult(Version(60)))
            .Callback(() => fetches.Increment());
        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        refresher.RequestRefresh(new ConfigVersion(1, 11));
        await fetches.WaitForAsync(1).WaitAsync(Deadline);
        for (ulong rev = 12; rev <= 60; rev++)
        {
            await PushFromManyCallersAsync(refresher, new ConfigVersion(1, rev));
        }

        held.SetResult(Version(11));
        await publishes.WaitForAsync(2).WaitAsync(Deadline);
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        // The held fetch, then one fetch for the newest pushed version.
        Assert.Equal([new ConfigVersion(1, 11), new ConfigVersion(1, 60)], published);
        Assert.Equal(2, fetches.Count);
    }

    [Fact]
    public async Task Push_WhenALaggingNodeIsFollowedByASilentNode_PublishesTheNewerConfigAtOnce()
    {
        // The client is at rev 2 and a node pushes rev 4. The first node asked lags and returns rev 3. The second node
        // asked does not answer until the test lets it.
        var clock = new SteppableClock();
        using var context = CreateContext(out var configHandler, options => options.EnableConfigPolling = false);
        context.Topology.GlobalConfig = Version(2);
        var published = new System.Collections.Concurrent.ConcurrentQueue<ConfigVersion>();
        configHandler.Setup(x => x.PublishClusterConfig(It.IsAny<ClusterConfig>()))
            .Callback((ClusterConfig config) => published.Enqueue(config.ConfigVersion));
        var calls = 0;
        var secondAsked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var silent = new TaskCompletionSource<ClusterConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ClusterConfig> Answer()
        {
            if (Interlocked.Increment(ref calls) == 1) return Task.FromResult(Version(3));
            secondAsked.TrySetResult(true);
            return silent.Task;
        }

        foreach (var host in new[] { "host1", "host2" })
        {
            AddNode(context, host, owner: null)
                .Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Returns((ConfigVersion? _, TimeSpan? _, CancellationToken _) => Answer());
        }

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        refresher.RequestRefresh(new ConfigVersion(1, 4));
        await secondAsked.Task.WaitAsync(Deadline);
        Assert.Equal([new ConfigVersion(1, 3)], published.ToArray());

        silent.SetResult(Version(4));
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        Assert.Equal([new ConfigVersion(1, 3), new ConfigVersion(1, 4)], published.ToArray());
    }

    /// <summary>
    /// Pushes one version from 8 callers at once, as when several connections deliver the same push.
    /// </summary>
    private static async Task PushFromManyCallersAsync(GlobalConfigRefresher refresher, ConfigVersion version)
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new AsyncCounter();
        var callers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            ready.Increment();
            await gate.Task;
            refresher.RequestRefresh(version);
        })).ToArray();
        await ready.WaitForAsync(callers.Length).WaitAsync(Deadline);
        gate.SetResult(true);
        await Task.WhenAll(callers).WaitAsync(Deadline);
    }

    // NCBC-4422
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Push_WithNoNodeToAsk_StopsAfterTheRetriesAndALaterPushIsFetched(bool nodeAwaitsFirstConnection)
    {
        // The poll is far away, so only the push runs passes. Without a node in its first connect, the cluster has no
        // KV node at all.
        var pollInterval = TimeSpan.FromMinutes(1);
        var clock = new SteppableClock();
        using var context = CreateContext(out var configHandler);
        context.ClusterOptions.ConfigPollInterval = pollInterval;
        var published = new List<ConfigVersion>();
        var publishes = new AsyncCounter();
        configHandler.Setup(x => x.PublishClusterConfig(It.IsAny<ClusterConfig>())).Callback((ClusterConfig config) =>
        {
            published.Add(config.ConfigVersion);
            publishes.Increment();
        });
        var connected = false;
        Mock<IClusterNode>? node = null;
        if (nodeAwaitsFirstConnection)
        {
            node = AddNode(context, "host1", owner: null);
            node.SetupGet(x => x.IsAwaitingFirstConnection).Returns(() => !connected);
            node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Version(3));
        }

        var logger = new WarningCounter();
        using var refresher = new GlobalConfigRefresher(context, configHandler.Object, logger,
            new Redactor(RedactionLevel.None), clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);

        refresher.RequestRefresh(new ConfigVersion(1, 3));
        var retryDelays = TimeSpan.Zero;
        for (var retry = 0; retry < ConfigRefresher.MaxNullConfigRetries; retry++)
        {
            var delay = ConfigRefresher.GetNullConfigRetryDelay(retry);
            await clock.WaitForSleepAsync(delay).WaitAsync(Deadline);
            clock.Advance(delay);
            retryDelays += delay;
        }

        // After the last retry the loop gives up and sleeps until the poll.
        await clock.WaitForSleepAsync(pollInterval - retryDelays).WaitAsync(Deadline);
        node?.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        // Only the give up logs a warning.
        Assert.Equal(1, logger.Warnings);

        if (node is null)
        {
            node = AddNode(context, "host1", owner: null);
            node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Version(3));
        }

        connected = true;
        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await publishes.WaitForAsync(1).WaitAsync(Deadline);

        Assert.Equal([new ConfigVersion(1, 3)], published);
        node.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Poll_WhenANodeThatLostItsConnectionFails_CountsTheFailure()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler, options => UseDnsSrv(options, dnsLookups, pollInterval));
        // A node that had a connection reports false, also after it loses it, so its fetch fails.
        var failing = AddNode(context, "host1", owner: null);
        failing.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SocketNotAvailableException("No connection."));
        // It never connected and its connect failed, so it is not asked and counts as a failed fetch. It answers if asked,
        // and an answer would end the failure.
        var connecting = AddNode(context, "host2", owner: null);
        connecting.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
        connecting.SetupGet(x => x.HasFailedFirstConnect).Returns(true);
        connecting.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClusterConfig)null!);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        clock.Advance(pollInterval);
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        failing.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Equal(1, dnsLookups.Count);
    }

    // NCBC-4423. A node whose first connect failed counts as a failed fetch.
    [Fact]
    public async Task Poll_WhenEveryFetchAndEveryFirstConnectFailed_SignalsTheFailure()
    {
        var (context, dnsLookups, fetches) = await RunOnePollAsync(
            asked: [new TimeoutException()],
            awaiting: [true, true]);
        using (context)
        {
            Assert.Equal(1, fetches.Count);
            Assert.Equal(1, dnsLookups.Count);
        }
    }

    // NCBC-4423. A node that is still in its first connect attempt may connect, so the pass cannot fail.
    [Fact]
    public async Task Poll_WhenEveryFetchFailedAndANodeIsInItsFirstConnect_SignalsNothing()
    {
        var (context, dnsLookups, fetches) = await RunOnePollAsync(
            asked: [new TimeoutException()],
            awaiting: [true, false]);
        using (context)
        {
            Assert.Equal(1, fetches.Count);
            Assert.Equal(0, dnsLookups.Count);
        }
    }

    // NCBC-4423. With no node to ask, the nodes whose first connect failed still fail the pass.
    [Fact]
    public async Task Poll_WithNoNodeToAskAndEveryFirstConnectFailed_SignalsTheFailure()
    {
        var (context, dnsLookups, fetches) = await RunOnePollAsync(asked: [], awaiting: [true, true]);
        using (context)
        {
            Assert.Equal(0, fetches.Count);
            Assert.Equal(1, dnsLookups.Count);
        }
    }

    // NCBC-4423
    [Fact]
    public async Task Poll_WhenOneNodeAnswersAndTheOtherFailedItsFirstConnect_SignalsNothing()
    {
        var (context, dnsLookups, fetches) = await RunOnePollAsync(asked: [null], awaiting: [true]);
        using (context)
        {
            Assert.Equal(1, fetches.Count);
            Assert.Equal(0, dnsLookups.Count);
        }
    }

    // NCBC-4423. A KeyNotFound from one node counts as a failed fetch. Only KeyNotFound from every node switches to HTTP
    // streaming.
    [Fact]
    public async Task Poll_WhenOneNodeAnswersKeyNotFoundAndTheOtherFails_SignalsTheFailure()
    {
        var (context, dnsLookups, fetches) = await RunOnePollAsync(
            asked: [new DocumentNotFoundException(), new TimeoutException()],
            awaiting: []);
        using (context)
        {
            Assert.Equal(2, fetches.Count);
            Assert.Equal(1, dnsLookups.Count);
        }
    }

    // NCBC-4423. Each node fails in one of two passes, but no pass has every node fail. No node has the pushed version,
    // so each pass asks both nodes in either order.
    [Fact]
    public async Task Push_WhenEachNodeFailsInADifferentPass_SignalsNothing()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler, options => UseDnsSrv(options, dnsLookups, pollInterval));
        var nodes = new[] { AddNode(context, "host0", owner: null), AddNode(context, "host1", owner: null) };
        FailOnlyOnFetch(nodes[0], fetch: 0);
        FailOnlyOnFetch(nodes[1], fetch: 1);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
        clock.Advance(ConfigRefresher.InitialNullConfigRetryDelay);
        // Reaching the next retry sleep means the second pass ran to completion.
        await clock.WaitForSleepAsync(ConfigRefresher.GetNullConfigRetryDelay(1)).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        foreach (var node in nodes)
        {
            node.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }
        Assert.Equal(0, dnsLookups.Count);
    }

    // NCBC-4423. A pass for a pushed version asks every node until one has that version. A node that answers with
    // nothing newer still answers, so the pass does not fail.
    [Fact]
    public async Task Push_WhenOneNodeIsBehindAndTheOtherFailedItsFirstConnect_SignalsNothing()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler, options => UseDnsSrv(options, dnsLookups, pollInterval));
        var behind = AddNode(context, "host0", owner: null);
        behind.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClusterConfig)null!);
        var failed = AddNode(context, "host1", owner: null);
        failed.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
        failed.SetupGet(x => x.HasFailedFirstConnect).Returns(true);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        refresher.RequestRefresh(new ConfigVersion(1, 3));
        // The pass ran to its end, since it waits to ask again for the pushed version.
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        behind.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Equal(0, dnsLookups.Count);
    }

    // The selector picked external, and no node of the config that the node returns has an external address. A poll
    // treats the ignored config as no new config and signals no failed refresh.
    [Fact]
    public async Task Poll_WhenTheNodeReturnsAnIgnoredConfig_PublishesNothingAndSignalsNothing()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        var fetches = new AsyncCounter();
        using var context = CreateContext(out var configHandler, options =>
        {
            UseDnsSrv(options, dnsLookups, pollInterval);
            options.NetworkResolution = NetworkResolution.External;
        });
        context.NetworkSelector.Select(ResourceHelper.ReadResource(@"Documents\Configs\private-link.json",
            InternalSerializationContext.Default.BucketConfig));
        var ignored = Version(5);
        ignored.NodesExt = [new NodesExt { Hostname = "host0", Services = new Services { Kv = 11210 } }];
        var node = AddNode(context, "host0", owner: null);
        node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback(() => fetches.Increment())
            .Returns(() => Task.FromResult(context.NetworkSelector.Map(ignored)!));
        // A node with no push support, so the loop polls.
        node.SetupGet(x => x.ServerFeatures).Returns(ServerFeatureSet.Empty);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        clock.Advance(pollInterval);
        // Reaching the next sleep means the pass ran to completion.
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        Assert.Equal(1, fetches.Count);
        configHandler.Verify(x => x.PublishClusterConfig(It.IsAny<ClusterConfig>()), Times.Never);
        Assert.Equal(0, dnsLookups.Count);
    }

    // The selector picked external, and no node of the config that each node returns has an external address. The
    // parse ignores that config, and each node answers with no config. The pass for the pushed version asks every node,
    // asks again with the retry delays, and gives up with no signal of a failed refresh.
    [Fact]
    public async Task Push_WhenEveryNodeReturnsAnIgnoredConfig_RetriesThenGivesUpAndSignalsNothing()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        var fetches = new AsyncCounter();
        using var context = CreateContext(out var configHandler, options =>
        {
            UseDnsSrv(options, dnsLookups, pollInterval);
            options.NetworkResolution = NetworkResolution.External;
        });
        context.NetworkSelector.Select(ResourceHelper.ReadResource(@"Documents\Configs\private-link.json",
            InternalSerializationContext.Default.BucketConfig));
        var ignored = Version(5);
        ignored.NodesExt = [new NodesExt { Hostname = "host0", Services = new Services { Kv = 11210 } }];
        var nodes = new[] { AddNode(context, "host0", owner: null), AddNode(context, "host1", owner: null) };
        foreach (var node in nodes)
        {
            node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Callback(() => fetches.Increment())
                .Returns(() => Task.FromResult(context.NetworkSelector.Map(ignored)!));
        }

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        refresher.RequestRefresh(new ConfigVersion(1, 5));
        for (var retry = 0; retry < ConfigRefresher.MaxNullConfigRetries; retry++)
        {
            var delay = ConfigRefresher.GetNullConfigRetryDelay(retry);
            await clock.WaitForSleepAsync(delay).WaitAsync(Deadline);
            clock.Advance(delay);
        }

        // After the last retry the loop gives up and sleeps until the next poll.
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        Assert.Equal(nodes.Length * (ConfigRefresher.MaxNullConfigRetries + 1), fetches.Count);
        configHandler.Verify(x => x.PublishClusterConfig(It.IsAny<ClusterConfig>()), Times.Never);
        Assert.Equal(0, dnsLookups.Count);
    }

    // NCBC-4423. Nodes that never connected push nothing, so with polling off the refresher polls to find the failed
    // first connects. Each pass asks no node and signals. The 10 s interval lets each signal start a rebootstrap.
    [Fact]
    public async Task PollingOff_WhenEveryClusterNodeFailedItsFirstConnect_PollsAtTheIntervalAndSignals()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler,
            options => UsePollingOff(options, dnsLookups, pollInterval, clock));
        var nodes = AddNodesAwaitingFirstConnection(context, failed: true);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        for (var pass = 1; pass <= 3; pass++)
        {
            await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);
            clock.Advance(pollInterval);
            await dnsLookups.WaitForAsync(pass).WaitAsync(Deadline);
        }
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        Assert.Equal(3, dnsLookups.Count);
        VerifyNotAsked(nodes);
    }

    // NCBC-4423
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(false, -1)]
    public async Task PollingOff_WithAnIntervalOfZeroOrLess_PollsAtTheDefaultInterval(bool enablePolling, int intervalMs)
    {
        var interval = ClusterOptions.DefaultConfigPollInterval;
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler, options =>
        {
            UsePollingOff(options, dnsLookups, TimeSpan.FromMilliseconds(intervalMs), clock);
            options.EnableConfigPolling = enablePolling;
        });
        var nodes = AddNodesAwaitingFirstConnection(context, failed: true);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(interval).WaitAsync(Deadline);
        clock.Advance(interval);
        await dnsLookups.WaitForAsync(1).WaitAsync(Deadline);
        await clock.WaitForSleepAsync(interval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        Assert.Equal(1, dnsLookups.Count);
        VerifyNotAsked(nodes);
    }

    // NCBC-4423. A connected node pushes config changes, so with polling off the refresher waits for pushes only.
    [Fact]
    public async Task PollingOff_WithOneConnectedClusterNode_SleepsWithNoDueTime()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler,
            options => UsePollingOff(options, dnsLookups, pollInterval, clock));
        var connected = AddNode(context, "host0", owner: null);
        connected.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClusterConfig)null!);
        var nodes = AddNodesAwaitingFirstConnection(context, failed: true);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        clock.Advance(pollInterval + pollInterval);
        // A wake up with nothing due goes back to sleep with no due time.
        refresher.Reschedule();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        Assert.Equal(2, clock.TimersCreated);
        Assert.Equal(0, dnsLookups.Count);
        VerifyNotAsked([connected, .. nodes]);
    }

    // NCBC-4423
    [Fact]
    public async Task PollingOff_WhenAClusterNodeConnectsAfterAPass_RunsNoFurtherPass()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler,
            options => UsePollingOff(options, dnsLookups, pollInterval, clock));
        var connected = false;
        var node = AddNode(context, "host0", owner: null);
        node.SetupGet(x => x.IsAwaitingFirstConnection).Returns(() => !connected);
        node.SetupGet(x => x.HasFailedFirstConnect).Returns(() => !connected);
        node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClusterConfig)null!);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        clock.Advance(pollInterval);
        await dnsLookups.WaitForAsync(1).WaitAsync(Deadline);
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        connected = true;
        clock.Advance(pollInterval);
        // The loop woke at the due time of its last pass and then slept with no due time.
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        var timers = clock.TimersCreated;
        clock.Advance(pollInterval + pollInterval);

        Assert.Equal(timers, clock.TimersCreated);
        Assert.Equal(1, dnsLookups.Count);
        VerifyNotAsked([node]);
    }

    // NCBC-4423. A node still in its first attempt may connect, so a pass signals nothing.
    [Fact]
    public async Task PollingOff_WhileAClusterNodeIsInItsFirstConnect_PollsAndSignalsNothing()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler,
            options => UsePollingOff(options, dnsLookups, pollInterval, clock));
        var nodes = AddNodesAwaitingFirstConnection(context, failed: true);
        nodes.AddRange(AddNodesAwaitingFirstConnection(context, failed: false, firstHost: 2));

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        for (var pass = 0; pass < 3; pass++)
        {
            await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
            clock.Advance(pollInterval);
        }
        // Reaching the next sleep means the third pass ran to completion.
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        Assert.Equal(0, dnsLookups.Count);
        VerifyNotAsked(nodes);
    }

    // NCBC-4423. The bootstrap starts the refresher before the cluster nodes join, so the loop can already sleep with
    // no due time. The reconcile that adds nodes that never connected wakes it.
    [Fact]
    public async Task PollingOff_WhenNodesJoinAfterTheLoopSleeps_PollsAtTheInterval()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        var nodeFactory = new Mock<IClusterNodeFactory>();
        using var context = CreateContext(out _, options =>
        {
            UsePollingOff(options, dnsLookups, pollInterval, clock);
            options.AddClusterService(nodeFactory.Object);
        });
        var created = new List<Mock<IClusterNode>>();
        nodeFactory.Setup(x => x.CreateClusterNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>()))
            .Returns((HostEndpointWithPort endPoint, NodeAdapter adapter) =>
            {
                var node = new Mock<IClusterNode>();
                node.SetupGet(x => x.EndPoint).Returns(endPoint);
                node.SetupGet(x => x.HasKv).Returns(true);
                node.SetupGet(x => x.KeyEndPoints).Returns(new List<HostEndpointWithPort>());
                node.SetupProperty(x => x.NodesAdapter, adapter);
                node.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
                node.SetupGet(x => x.HasFailedFirstConnect).Returns(true);
                created.Add(node);
                return node.Object;
            });
        nodeFactory.Setup(x => x.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("No node in this test."));

        var refresher = context.GlobalConfigRefresher;
        refresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        var config = Version(1);
        config.NodesExt = [new NodesExt { Hostname = "host1", Services = new Services { Kv = 11210 } }];
        context.NetworkSelector.Map(config);
        context.Topology.UpdateClusterNodesConfig(config, replace: true);
        await context.Topology.AddBootstrapNodesAsync(null!, CancellationToken.None).WaitAsync(Deadline);
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        clock.Advance(pollInterval);
        await dnsLookups.WaitForAsync(1).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        Assert.Single(created);
        VerifyNotAsked(created);
    }

    // NCBC-4423. With polling on, the passes follow the poll interval, also while no cluster node has connected.
    [Fact]
    public async Task PollingOn_WhenEveryClusterNodeFailedItsFirstConnect_PollsAtThePollInterval()
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        using var context = CreateContext(out var configHandler, options =>
        {
            UsePollingOff(options, dnsLookups, pollInterval, clock);
            options.EnableConfigPolling = true;
        });
        var nodes = AddNodesAwaitingFirstConnection(context, failed: true);

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        for (var pass = 1; pass <= 2; pass++)
        {
            await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);
            clock.Advance(pollInterval);
            await dnsLookups.WaitForAsync(pass).WaitAsync(Deadline);
        }
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        // One loop sleep before each pass and one after the last.
        Assert.Equal(3, clock.TimersCreated);
        Assert.Equal(2, dnsLookups.Count);
        VerifyNotAsked(nodes);
    }

    /// <summary>
    /// A DNS SRV client with config polling off. The context runs on <paramref name="clock"/>, so the 10 s between two
    /// rebootstraps is SDK time.
    /// </summary>
    private static void UsePollingOff(ClusterOptions options, AsyncCounter dnsLookups, TimeSpan pollInterval,
        SteppableClock clock)
    {
        UseDnsSrv(options, dnsLookups, pollInterval);
        options.EnableConfigPolling = false;
        options.AddClusterService<TimeProvider>(clock);
    }

    /// <summary>
    /// Adds two cluster KV nodes that never connected.
    /// </summary>
    private static List<Mock<IClusterNode>> AddNodesAwaitingFirstConnection(ClusterContext context, bool failed,
        int firstHost = 0)
    {
        var nodes = new List<Mock<IClusterNode>>();
        for (var host = firstHost; host < firstHost + 2; host++)
        {
            var node = AddNode(context, $"host{host}", owner: null);
            node.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
            node.SetupGet(x => x.HasFailedFirstConnect).Returns(failed);
            nodes.Add(node);
        }

        return nodes;
    }

    /// <summary>
    /// The node fails its fetch number <paramref name="fetch"/>, counted from zero, and answers with nothing newer on
    /// the others.
    /// </summary>
    private static void FailOnlyOnFetch(Mock<IClusterNode> node, int fetch)
    {
        var fetches = 0;
        node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => fetches++ == fetch
                ? Task.FromException<ClusterConfig>(new TimeoutException())
                : Task.FromResult<ClusterConfig>(null!));
    }

    private static void VerifyNotAsked(IEnumerable<Mock<IClusterNode>> nodes)
    {
        foreach (var node in nodes)
        {
            node.Verify(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    /// <summary>
    /// Runs one poll pass on a DNS SRV client, so a failed refresh shows as one DNS SRV lookup.
    /// </summary>
    /// <param name="asked">One connected node per entry. A null entry answers, an exception fails the fetch.</param>
    /// <param name="awaiting">One node per entry that never connected. True when its first connect failed.</param>
    private async Task<(ClusterContext Context, AsyncCounter DnsLookups, AsyncCounter Fetches)> RunOnePollAsync(
        Exception?[] asked, bool[] awaiting)
    {
        var pollInterval = TimeSpan.FromSeconds(10);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        var fetches = new AsyncCounter();
        var context = CreateContext(out var configHandler, options => UseDnsSrv(options, dnsLookups, pollInterval));
        var host = 0;
        foreach (var error in asked)
        {
            var node = AddNode(context, $"host{host++}", owner: null);
            var setup = node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Callback(() => fetches.Increment());
            if (error is null)
            {
                setup.ReturnsAsync((ClusterConfig)null!);
            }
            else
            {
                setup.ThrowsAsync(error);
            }
        }

        foreach (var failed in awaiting)
        {
            var node = AddNode(context, $"host{host++}", owner: null);
            node.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
            node.SetupGet(x => x.HasFailedFirstConnect).Returns(failed);
            node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Callback(() => fetches.Increment())
                .ReturnsAsync((ClusterConfig)null!);
        }

        using var refresher = CreateRefresher(context, configHandler, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        clock.Advance(pollInterval);
        // Reaching the next sleep means the pass ran to completion.
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);
        return (context, dnsLookups, fetches);
    }

    /// <summary>
    /// A DNS SRV connection string, so a signal of a failed refresh starts a rebootstrap. The rebootstrap counts one
    /// lookup and reaches no node.
    /// </summary>
    private static void UseDnsSrv(ClusterOptions options, AsyncCounter dnsLookups, TimeSpan pollInterval)
    {
        var dnsResolver = new Mock<IDnsResolver>();
        dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .Callback(() => dnsLookups.Increment())
            .ReturnsAsync(Array.Empty<HostEndpoint>());
        options.AddClusterService(dnsResolver.Object);
        var nodeFactory = new Mock<IClusterNodeFactory>();
        nodeFactory.Setup(x => x.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("No node in this test."));
        options.AddClusterService(nodeFactory.Object);
        options.ConnectionStringValue = new ConnectionString(ConnectionString.Parse("couchbase://example.com"),
            [new HostEndpoint("host1", 11210)], isDnsSrv: true, new Uri("couchbase://example.com"));
        options.ConfigPollInterval = pollInterval;
    }

    private static ClusterConfig Version(ulong rev)
    {
        var config = new ClusterConfig { RevEpoch = 1, Rev = rev };
        config.OnDeserialized();
        return config;
    }

    private static ClusterContext CreateContext(out Mock<IConfigHandler> configHandler,
        Action<ClusterOptions>? configure = null)
    {
        configHandler = new Mock<IConfigHandler>();
        var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
        // The periodic stats start timers on the clock, which these tests count.
        options.PeriodicStats.Mode = PeriodicStatsMode.Disabled;
        configure?.Invoke(options);
        options.AddClusterService(configHandler.Object);
        return new ClusterContext(new CancellationTokenSource(), options);
    }

    private static Mock<IClusterNode> AddNode(ClusterContext context, string host, IBucket? owner)
    {
        var node = new Mock<IClusterNode>();
        node.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort(host, 11210));
        node.SetupGet(x => x.HasKv).Returns(true);
        node.SetupGet(x => x.KeyEndPoints).Returns(new List<HostEndpointWithPort>());
        node.SetupGet(x => x.ServerFeatures)
            .Returns(new ServerFeatureSet([ServerFeatures.ClustermapChangeNotificationBrief]));
        node.SetupProperty(x => x.Owner, owner);
        context.Topology.AddNode(node.Object);
        return node;
    }

    /// <summary>
    /// Registers an open bucket "default" with no nodes.
    /// </summary>
    private static BucketBase RegisterBucket(ClusterContext context)
    {
        var bucket = new Mock<BucketBase> { CallBase = true };
        bucket.SetupGet(x => x.Name).Returns("default");
        bucket.Setup(x => x.Dispose());
        context.RegisterBucket(bucket.Object);
        return bucket.Object;
    }

    private GlobalConfigRefresher CreateRefresher(ClusterContext context, Mock<IConfigHandler> configHandler,
        TimeProvider clock) =>
        new(context, configHandler.Object, new TestOutputLogger(outputHelper, nameof(GlobalConfigRefresherTests)),
            new Redactor(RedactionLevel.None), clock);

    /// <summary>
    /// Counts the messages at Warning level and above.
    /// </summary>
    private sealed class WarningCounter : ILogger
    {
        private int _warnings;

        public int Warnings => Volatile.Read(ref _warnings);

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Interlocked.Increment(ref _warnings);
            }
        }
    }
}
