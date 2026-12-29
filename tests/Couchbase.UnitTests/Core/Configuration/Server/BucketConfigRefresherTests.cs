#nullable enable
using Couchbase.Core.Diagnostics.PeriodicStats;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Bootstrapping;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Sharding;
using Couchbase.Test.Common.Utils;
using Couchbase.UnitTests.Helpers;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Couchbase.UnitTests.Core.Configuration.Server;

public class BucketConfigRefresherTests(ITestOutputHelper outputHelper)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    // Bounds each wait on the refresher loop, so a regression fails instead of hanging.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Push_ServerVersionRegressed()
    {
        // server pushes (1,3), but returns (1,1)
        var initialBucketConfig = new BucketConfig() { RevEpoch = 1, Rev = 2 };
        initialBucketConfig.OnDeserialized(); // Required to properly initialize ConfigVersion
        var publishes = new AsyncCounter();
        var publishTcs = new TaskCompletionSource<BucketConfig?>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Only recorded here, never asserted here: this runs on the refresher's own loop, which swallows
        // exceptions, so a failed assertion would be lost.
        var mockBucket = CreateBucketMock(initialConfig: initialBucketConfig, onPublish: bc =>
        {
            publishes.Increment();
            publishTcs.TrySetResult(bc);
        });
        using ClusterContext mockContext = mockBucket.Context;
        var mockNode = new Mock<IClusterNode>();
        BucketConfig getClusterMapResult = new BucketConfig() { RevEpoch = 1, Rev = 1 };
        getClusterMapResult.OnDeserialized();
        IReadOnlyCollection<HostEndpointWithPort> endpoints = new List<HostEndpointWithPort>();
        mockNode.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(getClusterMapResult));
        mockNode.SetupGet(x => x.IsDead).Returns(false);
        mockNode.SetupGet(x => x.HasKv).Returns(true);
        mockNode.SetupGet(x => x.KeyEndPoints).Returns(endpoints);
        mockBucket.Nodes.Add(mockNode.Object);
        var clock = new SteppableClock();
        using var refresher = CreateRefresher(mockBucket, clock);
        refresher.Start();
        var pushedVersion = new ConfigVersion(1, 3);
        refresher.RequestRefresh(pushedVersion);

        // While the server returns an older version than was pushed, the refresher must not publish it.
        // It asks again with a backoff in that case, so reaching the backoff means the first pass ran
        // to completion.
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
        Assert.Equal(0, publishes.Count);

        // Update the version of the config that is returned. This should result in a publish.
        getClusterMapResult.Rev = 3;
        getClusterMapResult.OnDeserialized();
        clock.Advance(ConfigRefresher.InitialNullConfigRetryDelay);

        var publishedConfig = await publishTcs.Task.WaitAsync(Deadline);

        Assert.NotNull(publishedConfig);
        Assert.Equal(pushedVersion, publishedConfig!.ConfigVersion);
    }

    [Fact]
    public async Task Push_WithANodeThatHasNotConnected_FetchesFromTheConnectedNode()
    {
        var initialBucketConfig = new BucketConfig() { RevEpoch = 1, Rev = 2 };
        initialBucketConfig.OnDeserialized();
        var publishTcs = new TaskCompletionSource<BucketConfig?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockBucket = CreateBucketMock(initialConfig: initialBucketConfig, onPublish: bc => publishTcs.TrySetResult(bc));
        using ClusterContext mockContext = mockBucket.Context;
        var newConfig = new BucketConfig() { RevEpoch = 1, Rev = 3 };
        newConfig.OnDeserialized();
        // The connected node has nothing newer at first, so the first pass goes on to every node it may ask.
        var fetches = 0;
        var connected = AddNode(mockBucket, "node-0", push: true);
        connected.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(fetches++ == 0 ? null! : newConfig));
        // A node that joined after a refused bucket has never had a connection.
        var connecting = AddNode(mockBucket, "node-1", push: true);
        connecting.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
        connecting.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((BucketConfig)null!);
        var clock = new SteppableClock();
        using var refresher = CreateRefresher(mockBucket, clock);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
        connecting.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        clock.Advance(ConfigRefresher.InitialNullConfigRetryDelay);

        Assert.Equal(newConfig.ConfigVersion, (await publishTcs.Task.WaitAsync(Deadline))!.ConfigVersion);
        connecting.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Push_ServerReturnsNullThenConfig_AsksAgainAndPublishes()
    {
        // The server pushes (1,3), but the node asked has nothing newer than (1,2) and returns null.
        // The same version is not pushed again, so the refresher must ask again by itself.
        var initialBucketConfig = new BucketConfig() { RevEpoch = 1, Rev = 2 };
        initialBucketConfig.OnDeserialized();
        var publishTcs = new TaskCompletionSource<BucketConfig?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockBucket = CreateBucketMock(initialConfig: initialBucketConfig, onPublish: bc => publishTcs.TrySetResult(bc));
        using ClusterContext mockContext = mockBucket.Context;
        var mockNode = new Mock<IClusterNode>();
        var newConfig = new BucketConfig() { RevEpoch = 1, Rev = 3 };
        newConfig.OnDeserialized();
        IReadOnlyCollection<HostEndpointWithPort> endpoints = new List<HostEndpointWithPort>();
        var fetches = new AsyncCounter();
        mockNode.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult<BucketConfig>(fetches.Count < 3 ? null! : newConfig))
            .Callback(() => fetches.Increment());
        mockNode.SetupGet(x => x.IsDead).Returns(false);
        mockNode.SetupGet(x => x.HasKv).Returns(true);
        mockNode.SetupGet(x => x.KeyEndPoints).Returns(endpoints);
        mockBucket.Nodes.Add(mockNode.Object);
        var clock = new SteppableClock();
        using var refresher = CreateRefresher(mockBucket, clock);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await StepThroughRetriesAsync(clock, 3);

        var publishedConfig = await publishTcs.Task.WaitAsync(Deadline);

        Assert.NotNull(publishedConfig);
        Assert.Equal(newConfig.ConfigVersion, publishedConfig!.ConfigVersion);
        // Three nulls, then the config.
        Assert.Equal(4, fetches.Count);
    }

    [Fact]
    public async Task Push_FetchThrowsOnOneNode_PublishesFromAnotherNode()
    {
        // The server pushes (1,3). One node times out on every fetch. The other has nothing newer at first,
        // so the first pass asks both nodes in either shuffle order, and the config comes on a later pass.
        var initialBucketConfig = new BucketConfig() { RevEpoch = 1, Rev = 2 };
        initialBucketConfig.OnDeserialized();
        var publishes = new AsyncCounter();
        var publishTcs = new TaskCompletionSource<BucketConfig?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockBucket = CreateBucketMock(initialConfig: initialBucketConfig, onPublish: bc =>
        {
            publishes.Increment();
            publishTcs.TrySetResult(bc);
        });
        using ClusterContext mockContext = mockBucket.Context;
        var newConfig = new BucketConfig() { RevEpoch = 1, Rev = 3 };
        newConfig.OnDeserialized();
        IReadOnlyCollection<HostEndpointWithPort> endpoints = new List<HostEndpointWithPort>();

        var failingNode = new Mock<IClusterNode>();
        var failingFetches = new AsyncCounter();
        failingNode.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromException<BucketConfig>(new UnambiguousTimeoutException("The request has timed out.")))
            .Callback(() => failingFetches.Increment());

        var workingNode = new Mock<IClusterNode>();
        var workingFetches = new AsyncCounter();
        workingNode.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(workingFetches.Count < 1 ? null! : newConfig))
            .Callback(() => workingFetches.Increment());

        foreach (var mockNode in new[] { failingNode, workingNode })
        {
            mockNode.SetupGet(x => x.IsDead).Returns(false);
            mockNode.SetupGet(x => x.HasKv).Returns(true);
            mockNode.SetupGet(x => x.KeyEndPoints).Returns(endpoints);
            mockBucket.Nodes.Add(mockNode.Object);
        }

        var clock = new SteppableClock();
        using var refresher = CreateRefresher(mockBucket, clock);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
        clock.Advance(ConfigRefresher.InitialNullConfigRetryDelay);

        var publishedConfig = await publishTcs.Task.WaitAsync(Deadline);

        Assert.NotNull(publishedConfig);
        Assert.Equal(newConfig.ConfigVersion, publishedConfig!.ConfigVersion);
        Assert.Equal(1, publishes.Count);
        Assert.Equal(2, workingFetches.Count);
        // Two when the second pass also asks the failing node first.
        Assert.InRange(failingFetches.Count, 1, 2);
    }

    [Fact]
    public async Task Push_FetchThrowsThenReturnsConfig_AsksAgainAndPublishes()
    {
        // The server pushes (1,3), but the first fetch times out. The same version is not pushed again,
        // so the refresher must ask again by itself.
        var initialBucketConfig = new BucketConfig() { RevEpoch = 1, Rev = 2 };
        initialBucketConfig.OnDeserialized();
        var publishTcs = new TaskCompletionSource<BucketConfig?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockBucket = CreateBucketMock(initialConfig: initialBucketConfig, onPublish: bc => publishTcs.TrySetResult(bc));
        using ClusterContext mockContext = mockBucket.Context;
        var mockNode = new Mock<IClusterNode>();
        var newConfig = new BucketConfig() { RevEpoch = 1, Rev = 3 };
        newConfig.OnDeserialized();
        IReadOnlyCollection<HostEndpointWithPort> endpoints = new List<HostEndpointWithPort>();
        var fetches = new AsyncCounter();
        mockNode.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => fetches.Count < 1
                ? Task.FromException<BucketConfig>(new UnambiguousTimeoutException("The request has timed out."))
                : Task.FromResult(newConfig))
            .Callback(() => fetches.Increment());
        mockNode.SetupGet(x => x.IsDead).Returns(false);
        mockNode.SetupGet(x => x.HasKv).Returns(true);
        mockNode.SetupGet(x => x.KeyEndPoints).Returns(endpoints);
        mockBucket.Nodes.Add(mockNode.Object);
        var clock = new SteppableClock();
        using var refresher = CreateRefresher(mockBucket, clock);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
        clock.Advance(ConfigRefresher.InitialNullConfigRetryDelay);

        var publishedConfig = await publishTcs.Task.WaitAsync(Deadline);

        Assert.NotNull(publishedConfig);
        Assert.Equal(newConfig.ConfigVersion, publishedConfig!.ConfigVersion);
        // One failure, then the config.
        Assert.Equal(2, fetches.Count);
    }

    [Fact]
    public async Task Dispose_DuringFetch_StopsFetching()
    {
        // The refresher is disposed while a fetch waits on its token. The fetch then fails like a node whose
        // connections closed. The loop must leave without asking the next node, and shutdown is not a warning.
        var initialBucketConfig = new BucketConfig() { RevEpoch = 1, Rev = 2 };
        initialBucketConfig.OnDeserialized();
        var mockBucket = CreateBucketMock(initialConfig: initialBucketConfig);
        using ClusterContext mockContext = mockBucket.Context;
        IReadOnlyCollection<HostEndpointWithPort> endpoints = new List<HostEndpointWithPort>();
        var fetches = new AsyncCounter();
        for (var i = 0; i < 2; i++)
        {
            var mockNode = new Mock<IClusterNode>();
            mockNode.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Returns(async (ConfigVersion? _, TimeSpan? _, CancellationToken token) =>
                {
                    try
                    {
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    throw new SocketNotAvailableException("The connection closed.");
                })
                .Callback(() => fetches.Increment());
            mockNode.SetupGet(x => x.IsDead).Returns(false);
            mockNode.SetupGet(x => x.HasKv).Returns(true);
            mockNode.SetupGet(x => x.KeyEndPoints).Returns(endpoints);
            mockBucket.Nodes.Add(mockNode.Object);
        }

        var logger = new LoopExitLogger();
        using var refresher = CreateRefresher(mockBucket, new SteppableClock(), logger);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await fetches.WaitForAsync(1).WaitAsync(Deadline);

        refresher.Dispose();

        await logger.Exited.WaitAsync(Deadline);
        Assert.Equal(1, fetches.Count);
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public async Task Dispose_DuringRetryDelay_LeavesLoopWithoutWarning()
    {
        // The node has nothing newer, so the refresher waits for a retry on a clock that never moves.
        // Dispose must still end the loop, and shutdown is not a warning.
        var initialBucketConfig = new BucketConfig() { RevEpoch = 1, Rev = 2 };
        initialBucketConfig.OnDeserialized();
        var mockBucket = CreateBucketMock(initialConfig: initialBucketConfig);
        using ClusterContext mockContext = mockBucket.Context;
        IReadOnlyCollection<HostEndpointWithPort> endpoints = new List<HostEndpointWithPort>();
        var mockNode = new Mock<IClusterNode>();
        mockNode.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((BucketConfig)null!);
        mockNode.SetupGet(x => x.IsDead).Returns(false);
        mockNode.SetupGet(x => x.HasKv).Returns(true);
        mockNode.SetupGet(x => x.KeyEndPoints).Returns(endpoints);
        mockBucket.Nodes.Add(mockNode.Object);
        var clock = new SteppableClock();
        var logger = new LoopExitLogger();
        using var refresher = CreateRefresher(mockBucket, clock, logger);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);

        refresher.Dispose();

        await logger.Exited.WaitAsync(Deadline);
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public void GetNullConfigRetryDelay_DoublesUpToTheMaximum()
    {
        Assert.Equal(ConfigRefresher.InitialNullConfigRetryDelay, ConfigRefresher.GetNullConfigRetryDelay(0));
        Assert.Equal(TimeSpan.FromTicks(ConfigRefresher.InitialNullConfigRetryDelay.Ticks * 2), ConfigRefresher.GetNullConfigRetryDelay(1));
        Assert.Equal(ConfigRefresher.MaxNullConfigRetryDelay, ConfigRefresher.GetNullConfigRetryDelay(ConfigRefresher.MaxNullConfigRetries));
        Assert.Equal(ConfigRefresher.MaxNullConfigRetryDelay, ConfigRefresher.GetNullConfigRetryDelay(int.MaxValue));
    }

    [Fact]
    public void NullConfigRetryTracker_StopsAfterTheMaximumRetries()
    {
        var tracker = new ConfigRefresher.NullConfigRetryTracker();
        var pushed = new ConfigVersion(1, 3);
        var effective = new ConfigVersion(1, 2);

        for (var i = 0; i < ConfigRefresher.MaxNullConfigRetries; i++)
        {
            Assert.True(tracker.TryNextRetry(pushed, effective, out _));
        }

        Assert.False(tracker.TryNextRetry(pushed, effective, out _));
        Assert.Equal(ConfigRefresher.MaxNullConfigRetries, tracker.Retries);
    }

    [Fact]
    public void NullConfigRetryTracker_ExternalPublishRestartsTheCount()
    {
        // Another refresher publishes a config that moves this bucket's effective version, but it is still
        // below the pushed version. The retries then start again.
        var tracker = new ConfigRefresher.NullConfigRetryTracker();
        var pushed = new ConfigVersion(1, 5);

        for (var i = 0; i < ConfigRefresher.MaxNullConfigRetries; i++)
        {
            Assert.True(tracker.TryNextRetry(pushed, new ConfigVersion(1, 2), out _));
        }

        Assert.False(tracker.TryNextRetry(pushed, new ConfigVersion(1, 2), out _));
        Assert.True(tracker.TryNextRetry(pushed, new ConfigVersion(1, 3), out var delay));
        Assert.Equal(1, tracker.Retries);
        Assert.Equal(ConfigRefresher.InitialNullConfigRetryDelay, delay);
    }

    [Fact]
    public void NullConfigRetryTracker_NewPushedVersionRestartsTheCount()
    {
        var tracker = new ConfigRefresher.NullConfigRetryTracker();
        var effective = new ConfigVersion(1, 2);

        for (var i = 0; i < ConfigRefresher.MaxNullConfigRetries; i++)
        {
            tracker.TryNextRetry(new ConfigVersion(1, 3), effective, out _);
        }

        Assert.True(tracker.TryNextRetry(new ConfigVersion(1, 4), effective, out _));
        Assert.Equal(1, tracker.Retries);
    }

    [Fact]
    public void NullConfigRetryTracker_ResetStartsTheCountAgain()
    {
        var tracker = new ConfigRefresher.NullConfigRetryTracker();
        var pushed = new ConfigVersion(1, 3);
        ConfigVersion? effective = null;

        for (var i = 0; i < ConfigRefresher.MaxNullConfigRetries; i++)
        {
            tracker.TryNextRetry(pushed, effective, out _);
        }

        tracker.Reset();

        Assert.True(tracker.TryNextRetry(pushed, effective, out _));
        Assert.Equal(1, tracker.Retries);
    }

    [Fact]
    public async Task Wake_WithNothingDue_KeepsProcessingPushes()
    {
        // A wake-up can find nothing to do, for example after the bucket applied a config. The refresher must then
        // sleep again and still take the next push.
        var clock = new SteppableClock();
        var publishTcs = new TaskCompletionSource<BucketConfig?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: bc => publishTcs.TrySetResult(bc));
        using var context = bucket.Context;
        var node = AddNode(bucket, "node-0", push: true);
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Version(3));
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        refresher.Reschedule();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
        node.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        refresher.RequestRefresh(new ConfigVersion(1, 3));

        var publishedConfig = await publishTcs.Task.WaitAsync(Deadline);
        Assert.Equal(new ConfigVersion(1, 3), publishedConfig!.ConfigVersion);
    }

    [Fact]
    public async Task Push_ForNewerVersion_Publishes()
    {
        // server pushes (1,2), and returns (1,2)
        var initialBucketConfig = new BucketConfig()
            { RevEpoch = 1, Rev = 1 };
        var publishTcs = new TaskCompletionSource<BucketConfig?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockBucket = CreateBucketMock(
            initialConfig: initialBucketConfig, onPublish: bc => publishTcs.TrySetResult(bc));

        using ClusterContext mockContext = mockBucket.Context;
        var mockNode = new Mock<IClusterNode>();
        BucketConfig getClusterMapResult = new BucketConfig()
            { RevEpoch = 1, Rev = 2 };
        getClusterMapResult.OnDeserialized();
        IReadOnlyCollection<HostEndpointWithPort> endpoints =
            new List<HostEndpointWithPort>();
        mockNode.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(getClusterMapResult));
        mockNode.SetupGet(x => x.IsDead).Returns(false);
        mockNode.SetupGet(x => x.HasKv).Returns(true);
        mockNode.SetupGet(x => x.KeyEndPoints).Returns(endpoints);
        mockBucket.Nodes.Add(mockNode.Object);
        using var refresher = CreateRefresher(mockBucket, new SteppableClock());
        refresher.Start();
        refresher.RequestRefresh(new ConfigVersion(1, 2));

        // Asserted out here rather than inside the publish callback: the callback runs on the refresher's
        // loop, which swallows exceptions, so an assertion made there would be lost.
        var publishedConfig = await publishTcs.Task.WaitAsync(Deadline);

        Assert.NotNull(publishedConfig);
        Assert.Equal(expected: getClusterMapResult.ConfigVersion,
            actual: publishedConfig!.ConfigVersion);
    }

    [Fact]
    public async Task Push_WhenNodesReturnAnOlderVersion_AsksEveryNodeInOnePass()
    {
        // Both nodes lag behind the pushed version, so the pass asks both before it waits to ask again.
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2));
        using var context = bucket.Context;
        var nodes = new[] { AddNode(bucket, "node-0", push: true), AddNode(bucket, "node-1", push: true) };
        foreach (var node in nodes)
        {
            node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Version(3));
        }

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 4));
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);

        foreach (var node in nodes)
        {
            node.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Fact]
    public async Task Push_WhenNodesReturnAnOlderVersion_DownloadsThatVersionOnce()
    {
        // Both nodes hold version 2 of a pushed version 3. Like the server, a node answers only an older known version.
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(1));
        using var context = bucket.Context;
        var held = Version(2);
        var downloads = new AsyncCounter();
        foreach (var node in new[] { AddNode(bucket, "node-0", push: true), AddNode(bucket, "node-1", push: true) })
        {
            node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Returns((ConfigVersion? known, TimeSpan? _, CancellationToken _) =>
                {
                    if (known is { } version && version >= held.ConfigVersion)
                    {
                        return Task.FromResult<BucketConfig>(null!);
                    }

                    downloads.Increment();
                    return Task.FromResult(held);
                });
        }

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);

        Assert.Equal(1, downloads.Count);
    }

    [Fact]
    public async Task Push_WhenALaggingNodeIsFollowedByASilentNode_PublishesTheNewerConfigAtOnce()
    {
        // The bucket is at rev 2 and a node pushes rev 4. The first node asked lags and returns rev 3. The second node
        // asked does not answer until the test lets it.
        var clock = new SteppableClock();
        var published = new System.Collections.Concurrent.ConcurrentQueue<ConfigVersion>();
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: bc => published.Enqueue(bc!.ConfigVersion));
        using var context = bucket.Context;
        var calls = 0;
        var secondAsked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var silent = new TaskCompletionSource<BucketConfig?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<BucketConfig?> Answer()
        {
            if (Interlocked.Increment(ref calls) == 1) return Task.FromResult<BucketConfig?>(Version(3));
            secondAsked.TrySetResult(true);
            return silent.Task;
        }

        foreach (var host in new[] { "node-0", "node-1" })
        {
            AddNode(bucket, host, push: true)
                .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Returns((ConfigVersion? _, TimeSpan? _, CancellationToken _) => Answer());
        }

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        refresher.RequestRefresh(new ConfigVersion(1, 4));
        await secondAsked.Task.WaitAsync(Deadline);
        Assert.Equal([new ConfigVersion(1, 3)], published.ToArray());

        silent.SetResult(Version(4));
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
        Assert.Equal([new ConfigVersion(1, 3), new ConfigVersion(1, 4)], published.ToArray());
    }

    [Fact]
    public async Task Push_WhenALaggingNodeIsFollowedByTheNodeWithThePushedVersion_PublishesEachOnce()
    {
        // The bucket is at rev 2 and a node pushes rev 4. The first node asked lags and returns rev 3, and the second
        // node asked returns rev 4. The second node is asked for a config newer than rev 3.
        var clock = new SteppableClock();
        var published = new System.Collections.Concurrent.ConcurrentQueue<ConfigVersion>();
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: bc => published.Enqueue(bc!.ConfigVersion));
        using var context = bucket.Context;
        var calls = 0;
        var knownVersions = new System.Collections.Concurrent.ConcurrentQueue<ConfigVersion?>();
        foreach (var host in new[] { "node-0", "node-1" })
        {
            AddNode(bucket, host, push: true)
                .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Returns((ConfigVersion? known, TimeSpan? _, CancellationToken _) =>
                {
                    knownVersions.Enqueue(known);
                    return Task.FromResult<BucketConfig?>(Interlocked.Increment(ref calls) == 1 ? Version(3) : Version(4));
                });
        }

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        refresher.RequestRefresh(new ConfigVersion(1, 4));
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        Assert.Equal([new ConfigVersion(1, 3), new ConfigVersion(1, 4)], published.ToArray());
        Assert.Equal([new ConfigVersion(1, 2), new ConfigVersion(1, 3)], knownVersions.ToArray());
    }

    [Fact]
    public async Task Push_WhenOnePassPublishesTwice_LogsTheVersionPublishedBefore()
    {
        // The bucket is at rev 2 and a node pushes rev 4. The first node asked returns rev 3, the second rev 4.
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2));
        using var context = bucket.Context;
        var calls = 0;
        foreach (var host in new[] { "node-0", "node-1" })
        {
            AddNode(bucket, host, push: true)
                .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Returns((ConfigVersion? _, TimeSpan? _, CancellationToken _) =>
                    Task.FromResult<BucketConfig?>(Interlocked.Increment(ref calls) == 1 ? Version(3) : Version(4)));
        }

        var logger = new ListLogger<BucketConfigRefresher>(LogLevel.Debug);
        using var refresher = CreateRefresher(bucket, clock, logger);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        refresher.RequestRefresh(new ConfigVersion(1, 4));
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        Assert.Equal(
            ["New config 1.3 for default, the client had 1.2", "New config 1.4 for default, the client had 1.3"],
            logger.Log.All.Where(e => e.EventId.Id == 0).Select(e => e.Message).ToArray());
    }

    // NCBC-4346. A bucket name is metadata, so the refresher logs tag it <md>, not <sd>.
    [Fact]
    public async Task Push_WithFullRedaction_TagsTheBucketNameAsMetadata()
    {
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2));
        using var context = bucket.Context;
        AddNode(bucket, "node-0", push: true)
            .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Version(3));

        var logger = new ListLogger<BucketConfigRefresher>(LogLevel.Debug);
        using var refresher = CreateRefresher(bucket, clock, logger, RedactionLevel.Full);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        Assert.Contains("New config 1.3 for <md>default</md>, the client had 1.2", logger.Messages);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("<sd>default</sd>"));
    }

    [Fact]
    public async Task Push_WhenEveryNodeReturnsTheSameOlderVersion_PublishesItOncePerPass()
    {
        // The bucket is at rev 2 and a node pushes rev 4. Both nodes lag and return rev 3.
        var clock = new SteppableClock();
        var published = new System.Collections.Concurrent.ConcurrentQueue<ConfigVersion>();
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: bc => published.Enqueue(bc!.ConfigVersion));
        using var context = bucket.Context;
        foreach (var host in new[] { "node-0", "node-1" })
        {
            AddNode(bucket, host, push: true)
                .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Version(3));
        }

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 4));
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);

        Assert.Equal([new ConfigVersion(1, 3)], published.ToArray());
    }

    [Fact]
    public async Task Push_WhenTheNextNodeDiedDuringThePass_IsNotAsked()
    {
        // The bucket is at rev 2 and a node pushes rev 4. The first node asked returns rev 3. Every node is dead after
        // that answer, as when the published rev 3 removed the node that is next in the list.
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        var streaming = new AsyncCounter();
        var published = new System.Collections.Concurrent.ConcurrentQueue<ConfigVersion>();
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: bc => published.Enqueue(bc!.ConfigVersion),
            onStartHttpStreaming: _ => streaming.Increment(), configure: options => UseDnsSrv(options, dnsLookups, clock));
        using var context = bucket.Context;
        var calls = 0;
        foreach (var host in new[] { "node-0", "node-1" })
        {
            var node = AddNode(bucket, host, push: true);
            node.SetupGet(x => x.IsDead).Returns(() => Volatile.Read(ref calls) > 0);
            node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Returns((ConfigVersion? _, TimeSpan? _, CancellationToken _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult<BucketConfig?>(Version(3));
                });
        }

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 4));

        // The pass ends with the pushed version not found, and the loop waits to ask for it again.
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
        Assert.Equal([new ConfigVersion(1, 3)], published.ToArray());
        Assert.Equal(1, calls);
        Assert.Equal(0, streaming.Count);
        Assert.Equal(0, dnsLookups.Count);
    }

    [Fact]
    public async Task Poll_WithPushNegotiated_RunsWhenDueAndNotBefore()
    {
        // Every node negotiated brief push, and the bucket still polls them.
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2));
        using var context = bucket.Context;
        var node = AddNode(bucket, "node-0", push: true);
        var fetches = new AsyncCounter();
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback(() => fetches.Increment())
            .ReturnsAsync((BucketConfig)null!);
        using var refresher = CreateRefresher(bucket, clock);

        // The loop sleeps one full interval before the first poll.
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
        Assert.Equal(0, fetches.Count);

        clock.Advance(PollInterval);

        // Reaching the next sleep means the pass ran to completion.
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
        Assert.Equal(1, fetches.Count);
        node.Verify(x => x.GetBucketConfig(Version(2).ConfigVersion, It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task Push_ResetsThePollTimer()
    {
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2));
        using var context = bucket.Context;
        var node = AddNode(bucket, "node-0", push: true);
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Version(3));
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        clock.Advance(TimeSpan.FromSeconds(4));
        refresher.RequestRefresh(new ConfigVersion(1, 3));

        // A full interval from the push, not the 6 s that were left.
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
    }

    [Fact]
    public async Task Push_WithNothingNewer_ResetsThePollTimer()
    {
        // The node has nothing newer for every fetch of the pushed version. That is still an answer, so after the
        // last retry the next poll is a full interval away.
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2));
        using var context = bucket.Context;
        var node = AddNode(bucket, "node-0", push: true);
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((BucketConfig)null!);
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        clock.Advance(TimeSpan.FromSeconds(4));
        refresher.RequestRefresh(new ConfigVersion(1, 3));
        await StepThroughRetriesAsync(clock, ConfigRefresher.MaxNullConfigRetries);

        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
    }

    [Fact]
    public async Task Push_WhereEveryFetchFails_KeepsThePollTimer()
    {
        // No fetch of the pushed version gets an answer, so the poll stays due one interval after the start.
        var clock = new SteppableClock();
        var start = clock.GetUtcNow();
        var bucket = CreateBucketMock(initialConfig: Version(2));
        using var context = bucket.Context;
        var node = AddNode(bucket, "node-0", push: true);
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnambiguousTimeoutException("The request has timed out."));
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        clock.Advance(TimeSpan.FromSeconds(4));
        refresher.RequestRefresh(new ConfigVersion(1, 3));

        // The retries until 9.63 s, then the poll at 10 s comes before the next retry.
        await StepThroughRetriesAsync(clock, 16);
        await clock.WaitForSleepAsync(start + PollInterval - clock.GetUtcNow()).WaitAsync(Deadline);
    }

    [Fact]
    public async Task Poll_WhenANodeFails_AsksTheNextNode()
    {
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2));
        using var context = bucket.Context;
        var nodes = new[] { AddNode(bucket, "node-0", push: true), AddNode(bucket, "node-1", push: true) };
        foreach (var node in nodes)
        {
            node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new UnambiguousTimeoutException("The request has timed out."));
        }

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        clock.Advance(PollInterval);
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        // In either order, one pass asks both nodes.
        foreach (var node in nodes)
        {
            node.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Fact]
    public async Task Poll_WhenEveryNodeKeepsFailing_RebootstrapsFromDnsSrvAtMostEveryTenSeconds()
    {
        var pollInterval = TimeSpan.FromSeconds(1);
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        var bucket = CreateBucketMock(initialConfig: Version(2), configure: options =>
        {
            UseDnsSrv(options, dnsLookups, clock);
            options.ConfigPollInterval = pollInterval;
        });
        using var context = bucket.Context;
        foreach (var node in new[] { AddNode(bucket, "node-0", push: true), AddNode(bucket, "node-1", push: true) })
        {
            node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new UnambiguousTimeoutException("The request has timed out."));
        }

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);

        // Failed passes at 1 s to 10 s. The first one rebootstraps, and the next ones are within 10 s of it.
        for (var pass = 1; pass <= 10; pass++)
        {
            await RunFailedPassAsync();
        }

        Assert.Equal(1, dnsLookups.Count);

        // The pass at 11 s is 10 s after the first rebootstrap.
        await RunFailedPassAsync();
        Assert.Equal(2, dnsLookups.Count);

        async Task RunFailedPassAsync()
        {
            clock.Advance(pollInterval);
            await clock.WaitForSleepAsync(pollInterval).WaitAsync(Deadline);

            // Each rebootstrap ends before the next pass, so only the time since the last one can skip a pass.
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);
        }
    }

    [Fact]
    public async Task Poll_WhenEveryNodeIsDead_RebootstrapsFromDnsSrv()
    {
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        var bucket = CreateBucketMock(initialConfig: Version(2), configure: options => UseDnsSrv(options, dnsLookups, clock));
        using var context = bucket.Context;
        foreach (var node in new[] { AddNode(bucket, "node-0", push: true), AddNode(bucket, "node-1", push: true) })
        {
            node.SetupGet(x => x.IsDead).Returns(true);
        }

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        clock.Advance(PollInterval);
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        Assert.Equal(1, dnsLookups.Count);
    }

    [Fact]
    public async Task Poll_WithPushNegotiatedAndPollingWithPushOff_DoesNotFetch()
    {
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2),
            configure: options => options.Experiments.EnablePollingWithPushConfig = false);
        using var context = bucket.Context;
        var node = AddNode(bucket, "node-0", push: true);
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();

        for (var i = 0; i < 3; i++)
        {
            await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
            clock.Advance(PollInterval);
        }

        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
        node.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)] // Timeout.InfiniteTimeSpan
    [InlineData(100L * 24 * 60 * 60 * 1000)] // Over the Delay limit
    public async Task Poll_WithIntervalZeroInfiniteOrTooLong_SleepsAndStillTakesPushes(long pollIntervalMs)
    {
        var clock = new SteppableClock();
        var published = new TaskCompletionSource<BucketConfig?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: config => published.TrySetResult(config),
            configure: options => options.ConfigPollInterval = TimeSpan.FromMilliseconds(pollIntervalMs));
        using var context = bucket.Context;
        var node = AddNode(bucket, "node-0", push: true);
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Version(3));
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();

        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        node.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        refresher.RequestRefresh(Version(3).ConfigVersion);
        var config = await published.Task.WaitAsync(Deadline);
        Assert.Equal(Version(3).ConfigVersion, config!.ConfigVersion);
    }

    [Fact]
    public async Task Poll_WithPushNotNegotiatedAndPollingWithPushOff_Fetches()
    {
        // One node did not negotiate push, so a push can be missing.
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2),
            configure: options => options.Experiments.EnablePollingWithPushConfig = false);
        using var context = bucket.Context;
        var fetches = new AsyncCounter();
        foreach (var node in new[] { AddNode(bucket, "node-0", push: true), AddNode(bucket, "node-1", push: false) })
        {
            node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Callback(() => fetches.Increment())
                .ReturnsAsync((BucketConfig)null!);
        }

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        clock.Advance(PollInterval);
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        Assert.Equal(1, fetches.Count);
    }

    [Fact]
    public async Task Poll_DuringRebalance_RunsEverySecond()
    {
        var clock = new SteppableClock();
        var rebalancing = Version(2);
        rebalancing.VBucketServerMap = new VBucketServerMapDto { VBucketMapForward = [[0, 1]] };
        var bucket = CreateBucketMock(initialConfig: rebalancing);
        using var context = bucket.Context;
        var node = AddNode(bucket, "node-0", push: true);
        var fetches = new AsyncCounter();
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback(() => fetches.Increment())
            .ReturnsAsync((BucketConfig)null!);
        using var refresher = CreateRefresher(bucket, clock);

        refresher.Start();
        await clock.WaitForSleepAsync(BucketConfigRefresher.RebalancePollInterval).WaitAsync(Deadline);

        clock.Advance(BucketConfigRefresher.RebalancePollInterval);
        await clock.WaitForSleepAsync(BucketConfigRefresher.RebalancePollInterval).WaitAsync(Deadline);
        Assert.Equal(1, fetches.Count);
    }

    [Fact]
    public async Task Poll_WhenARebalanceStartsMidSleep_RunsWithinASecond()
    {
        // A real bucket, so applying a config is what wakes the refresher.
        var clock = new SteppableClock();
        var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
        options.ConfigPollInterval = PollInterval;
        options.AddClusterService(new Mock<IConfigHandler>().Object);
        using var context = new ClusterContext(new CancellationTokenSource(), options);
        var refresherFactory = new Mock<IConfigRefresherFactory>();
        refresherFactory.Setup(x => x.CreateBucketRefresher(It.IsAny<BucketBase>()))
            .Returns((BucketBase b) => CreateRefresher(b, clock));
        using var bucket = new CouchbaseBucket("default", context, new Mock<IScopeFactory>().Object,
            new Mock<IRetryOrchestrator>().Object, new Mock<IVBucketKeyMapperFactory> { DefaultValue = DefaultValue.Mock }.Object,
            new Mock<ILogger<CouchbaseBucket>>().Object, new Redactor(RedactionLevel.None),
            NoopRequestTracer.Instance,
            new Mock<IOperationConfigurator>().Object, new BestEffortRetryStrategy(), ServerMap(2, forward: false),
            refresherFactory.Object);
        var node = AddNode(bucket, "node-0", push: true);
        var fetches = new AsyncCounter();
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback(() => fetches.Increment())
            .ReturnsAsync((BucketConfig)null!);

        // Like a bootstrapped bucket, the bucket has node-0, so a config update keeps it.
        node.SetupGet(x => x.Owner).Returns(bucket);
        node.SetupGet(x => x.BucketName).Returns(bucket.Name);
        node.SetupProperty(x => x.NodesAdapter);
        var clusterNode = new Mock<IClusterNode>();
        clusterNode.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort("node-0", 11210));
        clusterNode.SetupProperty(x => x.NodesAdapter);
        context.Topology.AddNode(clusterNode.Object);
        bucket.ConfigRefresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        clock.Advance(TimeSpan.FromSeconds(3));
        await bucket.ConfigUpdatedAsync(ServerMap(3, forward: true));

        // More than a second passed since the last poll, so the poll runs at once.
        await fetches.WaitForAsync(1).WaitAsync(Deadline);
        await clock.WaitForSleepAsync(BucketConfigRefresher.RebalancePollInterval).WaitAsync(Deadline);
    }

    [Theory]
    [InlineData(500, 1000)]
    [InlineData(2500, 2500)]
    [InlineData(10000, 5000)]
    public async Task Fetch_TimesOutAfterThePollIntervalBetweenOneAndFiveSeconds(int pollIntervalMs, int timeoutMs)
    {
        var bucket = CreateBucketMock(initialConfig: Version(2),
            configure: options => options.ConfigPollInterval = TimeSpan.FromMilliseconds(pollIntervalMs));
        using var context = bucket.Context;
        var node = AddNode(bucket, "node-0", push: true);
        var timeout = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback((ConfigVersion? _, TimeSpan? t, CancellationToken _) => timeout.TrySetResult(t))
            .ReturnsAsync((BucketConfig)null!);
        using var refresher = CreateRefresher(bucket, new SteppableClock());
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 3));

        Assert.Equal(TimeSpan.FromMilliseconds(timeoutMs), await timeout.Task.WaitAsync(Deadline));
    }

    [Fact]
    public async Task Fetch_WhenKvServesNoConfig_SwitchesTheBucketToHttpStreaming()
    {
        var streaming = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bucket = CreateBucketMock(initialConfig: Version(2),
            onStartHttpStreaming: name => streaming.TrySetResult(name));
        using var context = bucket.Context;
        var nodes = new[] { AddNode(bucket, "node-0", push: true), AddNode(bucket, "node-1", push: true) };
        foreach (var node in nodes)
        {
            node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new DocumentNotFoundException());
        }

        var logger = new LoopExitLogger();
        using var refresher = CreateRefresher(bucket, new SteppableClock(), logger);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 3));

        Assert.Equal("default", await streaming.Task.WaitAsync(Deadline));
        await logger.Exited.WaitAsync(Deadline);

        // The switch comes after every node answered KeyNotFound.
        foreach (var node in nodes)
        {
            node.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    // NCBC-4423. The switch to HTTP streaming needs KeyNotFound from every live KV node, and a node with no connection
    // yet cannot answer.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Poll_WhenOneNodeAnswersKeyNotFoundAndAnotherHasNoConnection_KeepsPollingOverKv(
        bool firstConnectFailed)
    {
        var clock = new SteppableClock();
        var streaming = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bucket = CreateBucketMock(initialConfig: Version(2),
            onStartHttpStreaming: name => streaming.TrySetResult(name));
        using var context = bucket.Context;
        var connected = AddNode(bucket, "node-0", push: true);
        connected.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DocumentNotFoundException());
        var connecting = AddNode(bucket, "node-1", push: true);
        connecting.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
        connecting.SetupGet(x => x.HasFailedFirstConnect).Returns(firstConnectFailed);

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);

        for (var pass = 1; pass <= 2; pass++)
        {
            clock.Advance(PollInterval);
            var done = await Task.WhenAny(streaming.Task, clock.WaitForSleepAsync(PollInterval)).WaitAsync(Deadline);
            Assert.NotSame(streaming.Task, done);
        }

        connected.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        connecting.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // NCBC-4423. A node that refused the bucket at each connect counts as a failed fetch. The refusal is the KeyNotFound
    // of a select, not of a config fetch, so it does not switch the bucket to HTTP streaming.
    [Fact]
    public async Task Poll_WhenEveryNodeRefusedTheBucketAtItsFirstConnect_SignalsAndKeepsFetchingOverKv()
    {
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        var streaming = new AsyncCounter();
        var published = new TaskCompletionSource<BucketConfig?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: config => published.TrySetResult(config),
            onStartHttpStreaming: _ => streaming.Increment(), configure: options => UseDnsSrv(options, dnsLookups, clock));
        using var context = bucket.Context;
        var connected = false;
        var nodes = new[] { AddNode(bucket, "node-0", push: true), AddNode(bucket, "node-1", push: true) };
        nodes[0].SetupGet(x => x.IsAwaitingFirstConnection).Returns(() => !connected);
        nodes[0].SetupGet(x => x.HasFailedFirstConnect).Returns(() => !connected);
        nodes[0].Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Version(3));
        nodes[1].SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
        nodes[1].SetupGet(x => x.HasFailedFirstConnect).Returns(true);

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
        clock.Advance(PollInterval);
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);
        Assert.Equal(1, dnsLookups.Count);

        // The bucket now exists on node-0, and the next poll fetches its config over KV.
        connected = true;
        clock.Advance(PollInterval);

        Assert.Equal(Version(3).ConfigVersion, (await published.Task.WaitAsync(Deadline))!.ConfigVersion);
        await clock.WaitForSleepAsync(PollInterval).WaitAsync(Deadline);
        nodes[0].Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        nodes[1].Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Equal(1, dnsLookups.Count);
        Assert.Equal(0, streaming.Count);
    }

    // NCBC-4423. Only the cluster refresher polls with polling off while no cluster node has connected.
    [Fact]
    public async Task PollingOff_WhenNoNodeEverConnected_RunsNoPass()
    {
        var clock = new SteppableClock();
        var dnsLookups = new AsyncCounter();
        var bucket = CreateBucketMock(initialConfig: Version(2), configure: options =>
        {
            UseDnsSrv(options, dnsLookups, clock);
            options.EnableConfigPolling = false;
        });
        using var context = bucket.Context;
        var clusterNode = new Mock<IClusterNode>();
        clusterNode.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort("node-0", 11210));
        clusterNode.SetupGet(x => x.HasKv).Returns(true);
        clusterNode.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
        clusterNode.SetupGet(x => x.HasFailedFirstConnect).Returns(true);
        context.Topology.AddNode(clusterNode.Object);
        var nodes = new[] { AddNode(bucket, "node-0", push: true), AddNode(bucket, "node-1", push: true) };
        foreach (var node in nodes)
        {
            node.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
            node.SetupGet(x => x.HasFailedFirstConnect).Returns(true);
        }

        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        clock.Advance(PollInterval + PollInterval);
        // A wake up with nothing due goes back to sleep with no due time.
        refresher.Reschedule();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

        Assert.True(context.IsAwaitingEveryClusterConnection());
        Assert.Equal(2, clock.TimersCreated);
        Assert.Equal(0, dnsLookups.Count);
        foreach (var node in nodes)
        {
            node.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Fact]
    public async Task Fetch_WhenOneNodeAnswersKeyNotFound_PublishesFromAnotherNodeAndGoesOn()
    {
        // The other node is behind the pushed version, so the pass asks both nodes in either order.
        var clock = new SteppableClock();
        var publishTcs = new TaskCompletionSource<BucketConfig?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var streaming = new AsyncCounter();
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: bc => publishTcs.TrySetResult(bc),
            onStartHttpStreaming: _ => streaming.Increment());
        using var context = bucket.Context;
        AddNode(bucket, "node-0", push: true)
            .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DocumentNotFoundException());
        AddNode(bucket, "node-1", push: true)
            .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Version(3));
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();

        refresher.RequestRefresh(new ConfigVersion(1, 4));

        var publishedConfig = await publishTcs.Task.WaitAsync(Deadline);
        Assert.Equal(new ConfigVersion(1, 3), publishedConfig!.ConfigVersion);

        // The loop goes on and asks again for the pushed version.
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
        Assert.Equal(0, streaming.Count);
    }

    [Theory]
    [InlineData(10000, 10000)]
    [InlineData(0, 2500)] // Polling off, so the default poll interval
    public async Task Loop_WhenAPassKeepsThrowing_WaitsBeforeTheNextPass(int pollIntervalMs, int delayMs)
    {
        // Each pass throws before it sets a retry delay, so the push stays due.
        var clock = new SteppableClock();
        var delay = TimeSpan.FromMilliseconds(delayMs);
        var bucket = CreateBucketMock(initialConfig: Version(2),
            configure: options => options.ConfigPollInterval = TimeSpan.FromMilliseconds(pollIntervalMs));
        using var context = bucket.Context;
        var passes = new AsyncCounter();
        AddNode(bucket, "node-0", push: true).SetupGet(x => x.HasKv)
            .Callback(() => passes.Increment())
            .Throws(new InvalidOperationException("boom"));
        using var refresher = CreateRefresher(bucket, clock);

        // Before the start, so the push cannot end the first wait.
        refresher.RequestRefresh(Version(3).ConfigVersion);
        refresher.Start();

        await clock.WaitForSleepAsync(delay).WaitAsync(Deadline);
        Assert.Equal(1, passes.Count);

        clock.Advance(delay);
        await clock.WaitForSleepAsync(delay).WaitAsync(Deadline);
        Assert.Equal(2, passes.Count);
    }

    [Fact]
    public async Task Push_AfterRebootstrapToLowerRevisions_IsFetched()
    {
        // A cluster recreated behind the same DNS name starts again at low revisions. Polling is off, so only the
        // push can bring the next config.
        var clock = new SteppableClock();
        var published = new List<ConfigVersion>();
        var publishes = new AsyncCounter();
        var bucket = CreateCouchbaseBucket(NodeMap(99), clock, config =>
        {
            published.Add(config.ConfigVersion);
            publishes.Increment();
        }, out var node);
        using var context = bucket.Context;
        var served = Version(100);
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(served));
        bucket.ConfigRefresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        // The old cluster pushes version 100, and the refresher fetches it.
        bucket.ConfigRefresher.RequestRefresh(served.ConfigVersion);
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        served = NodeMap(5);
        await ReloadAsync(bucket).WaitAsync(Deadline);
        Assert.Equal(served.ConfigVersion, bucket.CurrentConfig!.ConfigVersion);

        served = Version(6);
        bucket.ConfigRefresher.RequestRefresh(served.ConfigVersion);
        await publishes.WaitForAsync(2).WaitAsync(Deadline);

        Assert.Equal([new ConfigVersion(1, 100), new ConfigVersion(1, 6)], published);
    }

    // NCBC-4415
    [Fact]
    public async Task Push_WhileTheRebootstrapToLowerRevisionsStoresItsConfig_IsFetched()
    {
        // The new cluster pushes version 6 once the bucket stored the forced version 5, while the rebootstrap still runs.
        // Polling is off, so only the push can bring version 6.
        var clock = new SteppableClock();
        var published = new List<ConfigVersion>();
        var publishes = new AsyncCounter();
        CouchbaseBucket? bucket = null;
        var served = Version(100);
        var pushed = false;
        var storeLogger = new CallbackLogger(message =>
        {
            if (!pushed && message == "Current revision for default is rev#1.5")
            {
                pushed = true;
                served = Version(6);
                bucket!.ConfigRefresher.RequestRefresh(served.ConfigVersion);
            }
        });
        bucket = CreateCouchbaseBucket(NodeMap(99), clock, config =>
        {
            published.Add(config.ConfigVersion);
            publishes.Increment();
        }, out var node, storeLogger);
        using var context = bucket.Context;
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(served));
        bucket.ConfigRefresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        bucket.ConfigRefresher.RequestRefresh(served.ConfigVersion);
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        served = NodeMap(5);
        await ReloadAsync(bucket).WaitAsync(Deadline);
        Assert.True(pushed);
        await publishes.WaitForAsync(2).WaitAsync(Deadline);

        Assert.Equal([new ConfigVersion(1, 100), new ConfigVersion(1, 6)], published);
    }

    [Theory]
    [InlineData(5ul)]
    [InlineData(4ul)]
    public async Task Push_AtOrBelowCurrentAfterRebootstrapToSameCluster_IsNotFetched(ulong pushedRev)
    {
        var clock = new SteppableClock();
        var bucket = CreateCouchbaseBucket(NodeMap(5), clock, _ => { }, out var node);
        using var context = bucket.Context;
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(NodeMap(5)));
        bucket.ConfigRefresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        await ReloadAsync(bucket).WaitAsync(Deadline);
        bucket.ConfigRefresher.RequestRefresh(new ConfigVersion(1, pushedRev));

        // Reaching the next sleep means a pass ran after the push.
        bucket.ConfigRefresher.Reschedule();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        // Only the rebootstrap fetched.
        node.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // NCBC-4415
    [Fact]
    public async Task PushAboveCurrent_RebootstrapReturnsAnEqualConfig_IsStillRetried()
    {
        // The node is behind the push, so the loop waits to ask again. The rebootstrap returns the config that the
        // bucket holds, and the bucket keeps the push it still waits for.
        var clock = new SteppableClock();
        var published = new List<ConfigVersion>();
        var bucket = CreateCouchbaseBucket(NodeMap(5), clock, config => published.Add(config.ConfigVersion), out var node);
        using var context = bucket.Context;
        var served = NodeMap(5);
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(served));
        bucket.ConfigRefresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        bucket.ConfigRefresher.RequestRefresh(new ConfigVersion(1, 7));
        var retryDelay = ConfigRefresher.GetNullConfigRetryDelay(0);
        await clock.WaitForSleepAsync(retryDelay).WaitAsync(Deadline);

        await ReloadAsync(bucket).WaitAsync(Deadline);
        served = NodeMap(7);
        clock.Advance(retryDelay);

        // Reaching the next long sleep means the pass after the retry delay has ended.
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        Assert.Equal([new ConfigVersion(1, 7)], published);
    }

    [Fact]
    public async Task Push_AfterResetDuringFetchOfOldPush_IsFetched()
    {
        // The pass for the old push ends after the reset, and its mark must not hide the next push. The bucket stays
        // at version 2, below the old push, as after a rebootstrap to lower revisions.
        var clock = new SteppableClock();
        var published = new List<ConfigVersion>();
        var publishes = new AsyncCounter();
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: config =>
        {
            published.Add(config!.ConfigVersion);
            publishes.Increment();
        }, configure: options => options.EnableConfigPolling = false);
        using var context = bucket.Context;
        var node = AddNode(bucket, "node-0", push: true);
        var oldFetch = new TaskCompletionSource<BucketConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetches = new AsyncCounter();
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => fetches.Count == 0 ? oldFetch.Task : Task.FromResult(Version(5)))
            .Callback(() => fetches.Increment());
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        refresher.RequestRefresh(new ConfigVersion(1, 10));
        await fetches.WaitForAsync(1).WaitAsync(Deadline);
        refresher.ForgetPushedVersions();
        oldFetch.SetResult(Version(10));
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        refresher.RequestRefresh(new ConfigVersion(1, 5));
        await publishes.WaitForAsync(2).WaitAsync(Deadline);

        Assert.Equal([new ConfigVersion(1, 10), new ConfigVersion(1, 5)], published);
    }

    // NCBC-4422
    [Fact]
    public async Task Push_BelowAVersionTheLoopGaveUpOn_IsFetched()
    {
        // No node serves version 10, so the loop gives up on it. A push of version 5 is still above the current version.
        var clock = new SteppableClock();
        var published = new List<ConfigVersion>();
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: config => published.Add(config!.ConfigVersion),
            configure: options => options.EnableConfigPolling = false);
        using var context = bucket.Context;
        BucketConfig? served = null;
        AddNode(bucket, "node-0", push: true)
            .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(served!));
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        await GiveUpOnPushAsync(refresher, clock, new ConfigVersion(1, 10));

        served = Version(5);
        refresher.RequestRefresh(served.ConfigVersion);
        await RunOneTurnAsync(refresher, clock);

        Assert.Equal([new ConfigVersion(1, 5)], published);
    }

    // NCBC-4422
    [Fact]
    public async Task Push_AfterAGiveUpOnALatePushOfTheOldCluster_IsFetched()
    {
        // The bucket moved to a cluster with lower revisions. A connection to the old cluster then delivers one late
        // push of version 100, which no node of the new cluster serves. Polling is off, so only the push can bring
        // version 6.
        var clock = new SteppableClock();
        var published = new List<ConfigVersion>();
        var bucket = CreateCouchbaseBucket(NodeMap(99), clock, config => published.Add(config.ConfigVersion), out var node);
        using var context = bucket.Context;
        BucketConfig? served = NodeMap(5);
        node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(served!));
        bucket.ConfigRefresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        await ReloadAsync(bucket).WaitAsync(Deadline);
        Assert.Equal(new ConfigVersion(1, 5), bucket.CurrentConfig!.ConfigVersion);

        served = null;
        await GiveUpOnPushAsync(bucket.ConfigRefresher, clock, new ConfigVersion(1, 100));

        served = Version(6);
        bucket.ConfigRefresher.RequestRefresh(served.ConfigVersion);
        await RunOneTurnAsync(bucket.ConfigRefresher, clock);

        Assert.Equal([new ConfigVersion(1, 6)], published);
    }

    // NCBC-4422
    [Fact]
    public async Task PollingOff_AfterAGiveUpOnAPushedVersion_FetchesNoMore()
    {
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2), configure: options => options.EnableConfigPolling = false);
        using var context = bucket.Context;
        var fetches = new AsyncCounter();
        AddNode(bucket, "node-0", push: true)
            .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback(() => fetches.Increment())
            .ReturnsAsync((BucketConfig)null!);
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        await GiveUpOnPushAsync(refresher, clock, new ConfigVersion(1, 10));
        Assert.Equal(ConfigRefresher.MaxNullConfigRetries + 1, fetches.Count);

        for (var step = 0; step < 60; step++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
        }

        await RunOneTurnAsync(refresher, clock);
        Assert.Equal(ConfigRefresher.MaxNullConfigRetries + 1, fetches.Count);
    }

    // NCBC-4422
    [Fact]
    public async Task Push_NewerThanTheChaseDuringItsLastPass_IsFetchedAfterTheGiveUp()
    {
        var clock = new SteppableClock();
        var published = new List<ConfigVersion>();
        var publishes = new AsyncCounter();
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: config =>
        {
            published.Add(config!.ConfigVersion);
            publishes.Increment();
        }, configure: options => options.EnableConfigPolling = false);
        using var context = bucket.Context;
        BucketConfigRefresher? refresher = null;
        var fetches = 0;
        AddNode(bucket, "node-0", push: true)
            .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                var fetch = ++fetches;
                if (fetch == ConfigRefresher.MaxNullConfigRetries + 1)
                {
                    // The server pushes version 11 while the last pass for version 10 runs.
                    refresher!.RequestRefresh(new ConfigVersion(1, 11));
                }

                return Task.FromResult(fetch > ConfigRefresher.MaxNullConfigRetries + 1 ? Version(11) : null!);
            });
        using (refresher = CreateRefresher(bucket, clock))
        {
            refresher.Start();
            await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

            refresher.RequestRefresh(new ConfigVersion(1, 10));
            await StepThroughRetriesAsync(clock, ConfigRefresher.MaxNullConfigRetries);
            await publishes.WaitForAsync(1).WaitAsync(Deadline);
            await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

            Assert.Equal([new ConfigVersion(1, 11)], published);
            Assert.Equal(ConfigRefresher.MaxNullConfigRetries + 2, fetches);
        }
    }

    // NCBC-4422
    [Fact]
    public async Task Push_RepeatedAfterAGiveUp_StartsOneMoreBoundedChase()
    {
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2), configure: options => options.EnableConfigPolling = false);
        using var context = bucket.Context;
        var fetches = new AsyncCounter();
        AddNode(bucket, "node-0", push: true)
            .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback(() => fetches.Increment())
            .ReturnsAsync((BucketConfig)null!);
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        await GiveUpOnPushAsync(refresher, clock, new ConfigVersion(1, 10));
        await GiveUpOnPushAsync(refresher, clock, new ConfigVersion(1, 10));
        Assert.Equal(2 * (ConfigRefresher.MaxNullConfigRetries + 1), fetches.Count);

        await RunOneTurnAsync(refresher, clock);
        Assert.Equal(2 * (ConfigRefresher.MaxNullConfigRetries + 1), fetches.Count);
    }

    // NCBC-4422
    [Fact]
    public async Task Push_StormAtRisingRevisionsDuringAFetch_FetchesOnlyTheNewest()
    {
        // In a rebalance each connection delivers each push, and the revisions rise while the first fetch is out.
        var clock = new SteppableClock();
        var published = new List<ConfigVersion>();
        var publishes = new AsyncCounter();
        var bucket = CreateBucketMock(initialConfig: Version(2), onPublish: config =>
        {
            published.Add(config!.ConfigVersion);
            publishes.Increment();
        }, configure: options => options.EnableConfigPolling = false);
        using var context = bucket.Context;
        var held = new TaskCompletionSource<BucketConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetches = new AsyncCounter();
        AddNode(bucket, "node-0", push: true)
            .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Returns(() => fetches.Count == 0 ? held.Task : Task.FromResult(Version(60)))
            .Callback(() => fetches.Increment());
        using var refresher = CreateRefresher(bucket, clock);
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

    /// <summary>
    /// Pushes one version from 8 callers at once, as when several connections deliver the same push.
    /// </summary>
    private static async Task PushFromManyCallersAsync(BucketConfigRefresher refresher, ConfigVersion version)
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
    [Fact]
    public async Task Push_OfOneVersionFromManyThreads_GivesOneFetchChase()
    {
        // Each connection of each node delivers the same push at the same moment.
        var clock = new SteppableClock();
        var bucket = CreateBucketMock(initialConfig: Version(2), configure: options => options.EnableConfigPolling = false);
        using var context = bucket.Context;
        var fetches = new AsyncCounter();
        AddNode(bucket, "node-0", push: true)
            .Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .Callback(() => fetches.Increment())
            .ReturnsAsync((BucketConfig)null!);
        using var refresher = CreateRefresher(bucket, clock);
        refresher.Start();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new AsyncCounter();
        var pushes = Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
        {
            ready.Increment();
            await gate.Task;
            refresher.RequestRefresh(new ConfigVersion(1, 10));
        })).ToArray();
        await ready.WaitForAsync(32).WaitAsync(Deadline);
        gate.SetResult(true);
        await Task.WhenAll(pushes).WaitAsync(Deadline);

        // The first retry delay means the first pass ended.
        await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
        Assert.Equal(1, fetches.Count);
        clock.Advance(ConfigRefresher.InitialNullConfigRetryDelay);
        for (var retry = 1; retry < ConfigRefresher.MaxNullConfigRetries; retry++)
        {
            var delay = ConfigRefresher.GetNullConfigRetryDelay(retry);
            await clock.WaitForSleepAsync(delay).WaitAsync(Deadline);
            clock.Advance(delay);
        }

        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
        Assert.Equal(ConfigRefresher.MaxNullConfigRetries + 1, fetches.Count);
    }

    /// <summary>
    /// Pushes a version that no node serves, and steps the clock until the loop gives up on it. Polling is off, so the
    /// loop then sleeps with no due time.
    /// </summary>
    private static async Task GiveUpOnPushAsync(BucketConfigRefresher refresher, SteppableClock clock, ConfigVersion version)
    {
        refresher.RequestRefresh(version);
        await StepThroughRetriesAsync(clock, ConfigRefresher.MaxNullConfigRetries);
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
    }

    /// <summary>
    /// Runs one more turn of a loop that sleeps with no due time. A skipped push wakes nothing, so the reschedule
    /// makes sure a turn runs, and the next sleep means it ended.
    /// </summary>
    private static async Task RunOneTurnAsync(BucketConfigRefresher refresher, SteppableClock clock)
    {
        refresher.Reschedule();
        await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
    }

    /// <summary>
    /// Steps the clock through the first <paramref name="retries"/> retries of a pushed version.
    /// </summary>
    private static async Task StepThroughRetriesAsync(SteppableClock clock, int retries)
    {
        for (var retry = 0; retry < retries; retry++)
        {
            var delay = ConfigRefresher.GetNullConfigRetryDelay(retry);
            await clock.WaitForSleepAsync(delay).WaitAsync(Deadline);
            clock.Advance(delay);
        }
    }

    /// <summary>
    /// A DNS SRV connection string. Each rebootstrap counts one lookup, finds no record and reaches no node.
    /// </summary>
    private static void UseDnsSrv(ClusterOptions options, AsyncCounter dnsLookups, TimeProvider clock)
    {
        options.AddClusterService(clock);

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
            [new HostEndpoint("node-0", 11210)], isDnsSrv: true, new Uri("couchbase://example.com"));
    }

    /// <summary>
    /// A bucket config with one node, whose vbucket map changes with the rev.
    /// </summary>
    private static BucketConfig ServerMap(ulong rev, bool forward)
    {
        var config = Version(rev);
        short[][] map = [[(short)(rev % 2)]];
        config.Nodes = [new Node { Hostname = "node-0:8091" }];
        config.NodesExt = [new NodesExt { Hostname = "node-0", Services = new Services { Kv = 11210 } }];
        config.VBucketServerMap = new VBucketServerMapDto
        {
            ServerList = ["node-0:11210"],
            VBucketMap = map,
            VBucketMapForward = forward ? map : []
        };
        return config;
    }

    private static BucketConfig Version(ulong rev)
    {
        var config = new BucketConfig { Name = "default", RevEpoch = 1, Rev = rev };
        config.OnDeserialized();
        return config;
    }

    /// <summary>
    /// A bucket config whose node map is node-0, so a rebootstrap can apply it.
    /// </summary>
    private static BucketConfig NodeMap(ulong rev)
    {
        var config = Version(rev);
        config.Nodes = [new Node { Hostname = "node-0:8091", Ports = new Ports { Direct = 11210 } }];
        config.NodesExt = [new NodesExt { Hostname = "node-0", Services = new Services { Kv = 11210 } }];
        config.VBucketServerMap = new VBucketServerMapDto { ServerList = ["node-0:11210"], VBucketMap = [[0]] };
        return config;
    }

    /// <summary>
    /// Reloads the bucket from the hosts of the connection string, as a rebootstrap does when it has no cluster config.
    /// </summary>
    private static Task ReloadAsync(CouchbaseBucket bucket)
    {
        var context = bucket.Context;
        var hosts = context.ClusterOptions.ConnectionStringValue!.GetBootstrapEndpoints(context.ClusterOptions.EnableTls)
            .ToList();
        return context.Rebootstrapper.ReloadAsync(bucket, hosts);
    }

    /// <summary>
    /// A registered Couchbase bucket with its own refresher, on the one node of <see cref="NodeMap"/>. Polling is off.
    /// </summary>
    private CouchbaseBucket CreateCouchbaseBucket(BucketConfig initialConfig, TimeProvider clock,
        Action<BucketConfig> onPublish, out Mock<IClusterNode> node, ILogger<CouchbaseBucket>? bucketLogger = null)
    {
        var configHandler = new Mock<IConfigHandler>();
        configHandler.Setup(x => x.PublishBucketConfig(It.IsAny<BucketConfig>())).Callback(onPublish);
        var options = new ClusterOptions().WithConnectionString("couchbase://node-0:11210")
            .WithPasswordAuthentication("username", "password")
            .WithLogging(new TestOutputLoggerFactory(outputHelper));
        options.EnableConfigPolling = false;
        options.AddClusterService(clock);
        options.AddClusterService(configHandler.Object);
        // A rebootstrap fetches on a new node, which is the bucket node mock here, so the fetches of a test go to one mock.
        var fetchNode = new Mock<IClusterNode>();
        var nodeFactory = new Mock<IClusterNodeFactory>();
        nodeFactory.Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>(),
                "default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => fetchNode.Object);
        options.AddClusterService(nodeFactory.Object);
        var context = new ClusterContext(new CancellationTokenSource(), options);

        var bucket = new CouchbaseBucket("default", context,
            new Mock<IScopeFactory>().Object,
            new Mock<IRetryOrchestrator>().Object,
            new Mock<IVBucketKeyMapperFactory>().Object,
            bucketLogger ?? context.ServiceProvider.GetRequiredService<ILogger<CouchbaseBucket>>(),
            new Redactor(RedactionLevel.None),
            NoopRequestTracer.Instance,
            new Mock<IOperationConfigurator>().Object,
            new BestEffortRetryStrategy(),
            initialConfig,
            context.ServiceProvider.GetRequiredService<IConfigRefresherFactory>());
        context.RegisterBucket(bucket);

        // The cluster has a node of its own on the host of the bucket node.
        node = AddNode(bucket, "node-0", push: true);
        node.SetupProperty(x => x.Owner);
        fetchNode = node;
        var clusterNode = new Mock<IClusterNode>();
        clusterNode.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort("node-0", 11210));
        clusterNode.SetupProperty(x => x.NodesAdapter);
        context.Topology.AddNode(clusterNode.Object);
        return bucket;
    }

    /// <summary>
    /// Passes each formatted message to the callback. Every level is on.
    /// </summary>
    private sealed class CallbackLogger(Action<string> onMessage) : ILogger<CouchbaseBucket>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => onMessage(formatter(state, exception));
    }

    private static Mock<IClusterNode> AddNode(BucketBase bucket, string host, bool push)
    {
        var node = new Mock<IClusterNode>();
        node.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort(host, 11210));
        node.SetupGet(x => x.HasKv).Returns(true);
        node.SetupGet(x => x.IsDead).Returns(false);
        node.SetupGet(x => x.KeyEndPoints).Returns(new List<HostEndpointWithPort> { new(host, 11210) });
        node.SetupGet(x => x.ServerFeatures).Returns(push
            ? new ServerFeatureSet([ServerFeatures.ClustermapChangeNotificationBrief])
            : ServerFeatureSet.Empty);
        bucket.Nodes.Add(node.Object);
        return node;
    }

    private BucketConfigRefresher CreateRefresher(BucketBase bucket, TimeProvider clock, ILogger? logger = null,
        RedactionLevel redactionLevel = RedactionLevel.None, [CallerMemberName] string caller = "")
    {
        // The config handler mock the bucket context publishes to.
        var configHandler = bucket.Context.ServiceProvider.GetRequiredService<IConfigHandler>();
        return new BucketConfigRefresher(bucket, configHandler, logger ?? new TestOutputLogger(outputHelper, caller),
            new Redactor(redactionLevel), clock);
    }

    /// <summary>
    /// Records warnings and completes <see cref="Exited"/> when the refresher loop ends.
    /// </summary>
    private sealed class LoopExitLogger : ILogger
    {
        private readonly TaskCompletionSource<bool> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _warnings = new();

        public Task Exited => _exited.Task;

        public IReadOnlyList<string> Warnings
        {
            get { lock (_warnings) return _warnings.ToArray(); }
        }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (logLevel >= LogLevel.Warning)
            {
                lock (_warnings) _warnings.Add(message);
            }

            if (message == "The config refresher of default stopped")
            {
                _exited.TrySetResult(true);
            }
        }
    }

    private BucketBase CreateBucketMock(
        string bucketName = "default",
        BucketConfig? initialConfig = null,
        Action<BucketConfig?>? onPublish = null,
        Action<string?>? onStartHttpStreaming = null,
        Action<ClusterOptions>? configure = null)
    {
        onPublish ??= _ => { };
        onStartHttpStreaming ??= _ => { };
        initialConfig ??= new();
        Action doNothing = () => { };
        var mockCluster = new Mock<ICluster>(MockBehavior.Strict);
        var mockConfigHandler = new Mock<IConfigHandler>(MockBehavior.Strict);
        mockConfigHandler.Setup(ch => ch.PublishBucketConfig(It.IsAny<BucketConfig>())).Callback(onPublish);
        mockConfigHandler.Setup(ch => ch.Subscribe(It.IsAny<IConfigUpdateEventSink>())).Callback(doNothing);
        mockConfigHandler.Setup(ch => ch.StartHttpStreaming(It.IsAny<string?>())).Callback(onStartHttpStreaming);
        mockConfigHandler.Setup(ch => ch.Dispose()); // the tests dispose the ClusterContext
        var clusterOptions = new ClusterOptions().WithLogging(new TestOutputLoggerFactory(outputHelper)).WithPasswordAuthentication("username", "password");
        clusterOptions.ConfigPollInterval = PollInterval;
        // The periodic stats start timers on the clock, which these tests count.
        clusterOptions.PeriodicStats.Mode = PeriodicStatsMode.Disabled;
        configure?.Invoke(clusterOptions);
        clusterOptions.AddClusterService(mockConfigHandler.Object);
        var mock = new Mock<BucketBase>(
            bucketName,
            new ClusterContext(mockCluster.Object, new CancellationTokenSource(), clusterOptions),
            new Mock<IScopeFactory>().Object,
            new Mock<IRetryOrchestrator>().Object,
            new TestOutputLogger(outputHelper, nameof(BucketConfigRefresherTests)),
            new Redactor(RedactionLevel.None),
            NoopRequestTracer.Instance,
            new Mock<IOperationConfigurator>().Object,
            new BestEffortRetryStrategy(),
            initialConfig);

        mock.SetupGet(it => it.Name).Returns(bucketName);
        mock.Setup(it => it.ConfigUpdatedAsync(It.IsAny<BucketConfig>()))
            .Returns((BucketConfig bc) =>
            {
                outputHelper.WriteLine("Config Published: bucket={0}, version={1}", bucketName, bc.ConfigVersion);
                return Task.CompletedTask;
            });
        return mock.Object;
    }
}
