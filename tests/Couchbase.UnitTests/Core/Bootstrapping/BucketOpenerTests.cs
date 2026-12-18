using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Bootstrapping;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Sharding;
using Couchbase.Management.Buckets;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Moq;
using Xunit;
using UnambiguousTimeoutException = Couchbase.Core.Exceptions.UnambiguousTimeoutException;
using static Couchbase.UnitTests.Core.ClusterContextTestHelpers;

namespace Couchbase.UnitTests.Core.Bootstrapping
{
    [Collection("ClusterContext")]
    public class BucketOpenerTests
    {
        #region Dispose vs. in-flight bucket open

        /// <summary>
        /// BucketOpener.OpenAsync holds _semaphore for the duration of the bootstrap attempt.
        /// If Dispose() runs concurrently and disposes the semaphore before this call gets back to
        /// releasing it, the bare _semaphore.Release() in its finally block used to throw
        /// ObjectDisposedException - discarding whatever the bootstrap attempt actually produced and
        /// replacing it with an unrelated, confusing exception.
        /// </summary>
        [Fact]
        public async Task GetOrCreateBucketAsync_DisposedWhileInFlight_ThrowsCancellationInsteadOfObjectDisposedException()
        {
            // Completing connectGate is deliberately deferred until after Dispose() has returned
            // (see below), rather than done from this callback. RunContinuationsAsynchronously only
            // keeps its continuation off Cancel()'s call stack - it does not guarantee that
            // continuation loses the race against the rest of Dispose(). Only recording that
            // cancellation happened here, and completing connectGate afterwards, makes "the semaphore
            // is already disposed before Release() is attempted" a sequenced fact instead of a race.
            var connectGate = new TaskCompletionSource<IClusterNode>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancellationObserved = false;
            var reachedGate = new AsyncCounter();
            var nodeFactoryMock = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            SetupSeedOrBucketNode(nodeFactoryMock, null, (_, _, token) =>
            {
                token.Register(() => cancellationObserved = true);
                reachedGate.Increment();
                return connectGate.Task;
            });

            var options = new ClusterOptions().WithConnectionString("couchbase://node1").WithPasswordAuthentication("username", "password");
            options.EnableDnsSrvResolution = false;
            options.AddClusterService<IClusterNodeFactory>(nodeFactoryMock.Object);

            var context = new ClusterContext(new CancellationTokenSource(), options);

            // Starts BucketOpener.OpenAsync, which acquires _semaphore and blocks inside
            // CreateAndConnectAsync - simulating a bucket open still in flight when shutdown begins.
            var bucketTask = context.GetOrCreateBucketAsync("default").AsTask();

            // Waits for the call to actually be inside CreateAndConnectAsync with its cancellation
            // callback registered, rather than guessing at how long that takes.
            await reachedGate.WaitForAsync(1);

            context.Dispose();

            // Dispose() is synchronous and Cancel() runs registrations synchronously, so by the time
            // Dispose() returns here, cancellation has already been observed and _semaphore has
            // already been disposed - deterministically, not a race with the continuation below.
            Assert.True(cancellationObserved);

            // Only now let the blocked bootstrap attempt unblock and reach its finally block, with
            // the semaphore's disposal already guaranteed to have happened first.
            connectGate.TrySetCanceled();

            // If a regression drops the Cancel() call in Dispose(), bucketTask never completes and
            // this hangs. That is deliberate: CI runs with --blame-hang, which turns a hang into a
            // named failure plus a dump, whereas a wall-clock bound turns a slow agent into one.
            var ex = await Record.ExceptionAsync(() => bucketTask);

            // connectGate is deterministically cancelled above, so assert that outcome directly
            // rather than merely "not ObjectDisposedException" - which would also pass for an
            // unrelated failure that never actually preserved the cancellation result.
            Assert.IsType<TaskCanceledException>(ex);
        }

        /// <summary>
        /// Cancellation is cooperative, and several of the awaits inside
        /// CreateAndBootStrapBucketAsync (the node connect, GetBucketConfig, BootstrapAsync) don't
        /// observe the token Dispose() cancels. So a bootstrap can still complete successfully after
        /// Dispose() has already drained Buckets - without a guard, GetOrCreateBucketAsync would
        /// hand back a "successfully bootstrapped" bucket owned by an already-disposed context, and
        /// nothing would ever dispose it.
        /// </summary>
        [Fact]
        public async Task GetOrCreateBucketAsync_BootstrapCompletesAfterDispose_DisposesLateBucketInsteadOfReturningIt()
        {
            // config-error.json has a matching Nodes + NodesExt entry for 10.143.194.101, and already
            // carries "cccp" in bucketCapabilities and a non-null vBucketServerMap.
            var config = ResourceHelper.ReadResource(@"Documents\Configs\config-error.json",
                InternalSerializationContext.Default.BucketConfig);

            var endpoint = new HostEndpointWithPort("10.143.194.101", 11210);

            var mockNode = new Mock<IClusterNode>();
            mockNode.SetupGet(n => n.EndPoint).Returns(endpoint);
            mockNode.SetupGet(n => n.KeyEndPoints).Returns([endpoint]);
            mockNode.Setup(n => n.GetBucketConfig(null, null, It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(config));
            var nodeFactoryMock = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            SetupSeedOrBucketNode(nodeFactoryMock, endpoint, (_, _, _) => Task.FromResult(mockNode.Object));

            var mockConfigHandler = new Mock<IConfigHandler>();

            // BootstrapAsync never observes cancellation, simulating the real, cancellation-unaware
            // awaits noted above.
            var bootstrapGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reachedBootstrap = new AsyncCounter();
            LateBucket lateBucket = null;
            var bucketFactoryMock = new Mock<IBucketFactory>();
            ClusterContext context = null;
            bucketFactoryMock.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<BucketType>(), It.IsAny<BucketConfig>()))
                .Returns((string name, BucketType _, BucketConfig _) =>
                {
                    lateBucket = new LateBucket(name, context, bootstrapGate.Task, reachedBootstrap);
                    return lateBucket;
                });

            var options = new ClusterOptions().WithConnectionString("couchbase://10.143.194.101").WithPasswordAuthentication("username", "password");
            options.EnableDnsSrvResolution = false;
            options.AddClusterService<IBucketFactory>(bucketFactoryMock.Object);
            options.AddClusterService<IConfigHandler>(mockConfigHandler.Object);
            options.AddClusterService<IClusterNodeFactory>(nodeFactoryMock.Object);

            context = new ClusterContext(new CancellationTokenSource(), options);

            // Starts the bootstrap, which reaches BootstrapAsync and blocks there - simulating a
            // bucket open still in flight, past the point of no return, when shutdown begins.
            var bucketTask = context.GetOrCreateBucketAsync("default").AsTask();

            // Waits for the bootstrap to actually be parked inside BootstrapAsync.
            await reachedBootstrap.WaitForAsync(1).WaitAsync(Deadline);

            context.Dispose();

            // Let the "late" bootstrap complete now that the context is already disposed.
            bootstrapGate.SetResult(true);

            var ex = await Record.ExceptionAsync(() => bucketTask);

            Assert.IsType<ObjectDisposedException>(ex);
            Assert.NotNull(lateBucket);
            Assert.True(lateBucket.DisposeCalled);

            // RegisterBucket subscribed the late bucket to _configHandler before we ever knew the
            // context was disposed; DisposeAsync() must unsubscribe it too, or the disposed bucket
            // stays referenced by the subscriber list forever.
            mockConfigHandler.Verify(x => x.Subscribe(lateBucket), Times.Once);
            mockConfigHandler.Verify(x => x.Unsubscribe(lateBucket), Times.Once);
        }

        // A bootstrap that fails after Dispose() throws its own error, and the open tries no other endpoint.
        [Fact]
        public async Task GetOrCreateBucketAsync_FirstBootstrapFailsAfterDispose_ThrowsItsErrorAndDisposesBucketWithoutRetryingSecondEndpoint()
        {
            var config = ResourceHelper.ReadResource(@"Documents\Configs\config-error.json",
                InternalSerializationContext.Default.BucketConfig);

            var endpoint1 = new HostEndpointWithPort("10.143.194.101", 11210);

            var mockNode1 = new Mock<IClusterNode>();
            mockNode1.SetupGet(n => n.EndPoint).Returns(endpoint1);
            mockNode1.SetupGet(n => n.KeyEndPoints).Returns([endpoint1]);
            mockNode1.Setup(n => n.GetBucketConfig(null, null, It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(config));

            // The gate lets BootstrapAsync fail after Dispose() has run.
            var bootstrapGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reachedBootstrap = new AsyncCounter();
            LateBucket lateBucket = null;
            var bucketFactoryMock = new Mock<IBucketFactory>();
            ClusterContext context = null;
            bucketFactoryMock.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<BucketType>(), It.IsAny<BucketConfig>()))
                .Returns((string name, BucketType _, BucketConfig _) =>
                {
                    lateBucket = new LateBucket(name, context, bootstrapGate.Task, reachedBootstrap, bootstrapSucceeds: false);
                    return lateBucket;
                });

            var secondEndpointCalled = false;
            var nodeFactoryMock = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            SetupSeedOrBucketNode(nodeFactoryMock, endpoint1, (_, _, _) => Task.FromResult(mockNode1.Object));
            SetupSeedOrBucketNode(nodeFactoryMock, new HostEndpointWithPort("10.143.194.103", 11210), (_, _, _) =>
            {
                secondEndpointCalled = true;
                return Task.FromException<IClusterNode>(new InvalidOperationException("second endpoint should never be attempted"));
            });

            var options = new ClusterOptions().WithConnectionString("couchbase://10.143.194.101,10.143.194.103?random_seed_nodes=false").WithPasswordAuthentication("username", "password");
            options.EnableDnsSrvResolution = false;
            options.AddClusterService<IBucketFactory>(bucketFactoryMock.Object);
            options.AddClusterService<IClusterNodeFactory>(nodeFactoryMock.Object);

            context = new ClusterContext(new CancellationTokenSource(), options);

            // Starts the bootstrap against the first endpoint, which reaches BootstrapAsync and
            // blocks there - simulating a bucket open still in flight when shutdown begins.
            var bucketTask = context.GetOrCreateBucketAsync("default").AsTask();

            // Waits for the bootstrap to actually be parked inside BootstrapAsync.
            await reachedBootstrap.WaitForAsync(1).WaitAsync(Deadline);

            context.Dispose();

            bootstrapGate.SetResult(true);

            var ex = await Record.ExceptionAsync(() => bucketTask);

            Assert.Same(LateBucket.BootstrapError, ex);
            Assert.NotNull(lateBucket);
            Assert.True(lateBucket.DisposeCalled);
            Assert.False(secondEndpointCalled);
        }

        /// <summary>
        /// With more than one bootstrap endpoint, a disposal-triggered cancellation on the first
        /// endpoint must propagate immediately. Falling through to the generic retry handler would
        /// try a second, already-doomed endpoint - whose very first move (reading CancellationToken)
        /// throws ObjectDisposedException against the now-disposed _tokenSource, replacing the
        /// meaningful cancellation with the confusing exception this whole fix exists to avoid.
        /// </summary>
        [Fact]
        public async Task GetOrCreateBucketAsync_DisposedDuringFirstEndpoint_DoesNotRetrySecondEndpoint()
        {
            var connectGate = new TaskCompletionSource<IClusterNode>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondEndpointCalled = false;
            var reachedFirstEndpoint = new AsyncCounter();

            var nodeFactoryMock = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            SetupSeedOrBucketNode(nodeFactoryMock, new HostEndpointWithPort("node1", 11210), (_, _, token) =>
            {
                token.Register(() => connectGate.TrySetCanceled(token));
                reachedFirstEndpoint.Increment();
                return connectGate.Task;
            });
            SetupSeedOrBucketNode(nodeFactoryMock, new HostEndpointWithPort("node2", 11210), (_, _, _) =>
            {
                secondEndpointCalled = true;
                return Task.FromException<IClusterNode>(new InvalidOperationException("node2 should never be attempted"));
            });

            var options = new ClusterOptions().WithConnectionString("couchbase://node1,node2?random_seed_nodes=false").WithPasswordAuthentication("username", "password");
            options.EnableDnsSrvResolution = false;
            options.AddClusterService<IClusterNodeFactory>(nodeFactoryMock.Object);

            var context = new ClusterContext(new CancellationTokenSource(), options);

            var bucketTask = context.GetOrCreateBucketAsync("default").AsTask();

            // Waits for the first endpoint's connect attempt to actually be in flight.
            await reachedFirstEndpoint.WaitForAsync(1);

            context.Dispose();

            var ex = await Record.ExceptionAsync(() => bucketTask);

            Assert.IsType<TaskCanceledException>(ex);
            Assert.False(secondEndpointCalled);
        }

        /// <summary>
        /// The opposite case: an ObjectDisposedException unrelated to the ClusterContext's own
        /// disposal (e.g. some other, already-disposed resource on the first node) must not disable
        /// the existing per-endpoint fallback - the loop should still try the next endpoint.
        /// </summary>
        [Fact]
        public async Task GetOrCreateBucketAsync_UnrelatedObjectDisposedExceptionOnFirstEndpoint_StillTriesSecondEndpoint()
        {
            var nodeFactoryMock = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            SetupSeedOrBucketNode(nodeFactoryMock, new HostEndpointWithPort("node1", 11210),
                (_, _, _) => Task.FromException<IClusterNode>(new ObjectDisposedException("unrelated-connection")));
            SetupSeedOrBucketNode(nodeFactoryMock, new HostEndpointWithPort("node2", 11210),
                (_, _, _) => Task.FromException<IClusterNode>(new InvalidOperationException("node2 was attempted")));

            var options = new ClusterOptions().WithConnectionString("couchbase://node1,node2?random_seed_nodes=false").WithPasswordAuthentication("username", "password");
            options.EnableDnsSrvResolution = false;
            options.AddClusterService<IClusterNodeFactory>(nodeFactoryMock.Object);

            using var context = new ClusterContext(new CancellationTokenSource(), options);

            var ex = await Record.ExceptionAsync(() => context.GetOrCreateBucketAsync("default").AsTask());

            Assert.IsType<InvalidOperationException>(ex);
        }

        #endregion

        #region Bucket open waits for a vBucket map

        // The clock counts sleeps by duration, so this differs from the 2.5s sleeps of the bucket's config refresher.
        private static readonly TimeSpan MapFetchInterval = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan MapWaitTimeout = TimeSpan.FromSeconds(1);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GetOrCreateBucketAsync_FirstConfigsHaveNoMap_WaitsForTheMap(bool httpStreaming)
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var configs = new Queue<BucketConfig>([
                OneNodeBucketConfig("node1", map: false),
                OneNodeBucketConfig("node1", map: false),
                OneNodeBucketConfig("node1", map: true)
            ]);
            fixture.AddUnassignedNode("node1", configs.Dequeue, httpStreaming);

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await clock.WaitForSleepAsync(MapFetchInterval).WaitAsync(Deadline);
            Assert.False(open.IsCompleted);
            clock.Advance(MapFetchInterval);
            await clock.WaitForSleepAsync(MapFetchInterval).WaitAsync(Deadline);
            clock.Advance(MapFetchInterval);
            var bucket = Assert.IsType<CouchbaseBucket>(await open.WaitAsync(Deadline));

            Assert.Empty(configs);
            Assert.NotNull(bucket.KeyMapper);
            fixture.ConfigHandler.Verify(x => x.Subscribe(bucket), Times.Once);
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_NoMapUntilTheDeadline_FailsAndLeavesNothingBehind()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var fetches = 0;
            var node = fixture.AddUnassignedNode("node1", () =>
            {
                fetches++;
                return OneNodeBucketConfig("node1", map: false);
            });

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await clock.WaitForSleepAsync(MapFetchInterval).WaitAsync(Deadline);
            clock.Advance(MapWaitTimeout);

            await Assert.ThrowsAsync<BucketNotFoundException>(() => open.WaitAsync(Deadline));
            Assert.Equal(2, fetches);
            Assert.Empty(fixture.CreatedBuckets);
            Assert.Null(node.Object.Owner);
            fixture.AssertClusterNodesKept();
            node.Verify(x => x.Dispose(), Times.Once);
            fixture.ConfigHandler.Verify(x => x.Subscribe(It.IsAny<IConfigUpdateEventSink>()), Times.Never);
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_NoMapUntilTheDeadline_LogsAWarning()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: false));

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await clock.WaitForSleepAsync(MapFetchInterval).WaitAsync(Deadline);
            clock.Advance(MapWaitTimeout);

            await Assert.ThrowsAsync<BucketNotFoundException>(() => open.WaitAsync(Deadline));
            fixture.Logger.Verify(x => x.Log(LogLevel.Warning, It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("has no vBucket map after the KvTimeout")),
                null, It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.Once);
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_FirstNodeHasNoMapUntilTheDeadline_OpensOnTheNextNode()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1", "node2");
            var node1 = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: false));
            var node2 = fixture.SetupNewNode("node2", () => OneNodeBucketConfig("node2", map: true));

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await clock.WaitForSleepAsync(MapFetchInterval).WaitAsync(Deadline);
            clock.Advance(MapWaitTimeout);
            var bucket = Assert.IsType<CouchbaseBucket>(await open.WaitAsync(Deadline));

            Assert.Same(bucket, Assert.Single(fixture.CreatedBuckets));
            Assert.Null(node1.Object.Owner);
            node1.Verify(x => x.Dispose(), Times.Once);
            Assert.Same(node2.Object, Assert.Single(bucket.Nodes));
            fixture.AssertClusterNodesKept();
            Assert.NotNull(bucket.KeyMapper);
            fixture.ConfigHandler.Verify(x => x.Subscribe(It.IsAny<IConfigUpdateEventSink>()), Times.Once);
            fixture.ConfigHandler.Verify(x => x.Subscribe(bucket), Times.Once);
        }

        // A bucket config newer than the cluster config lists another node, as after a rebalance.
        [Fact]
        public async Task GetOrCreateBucketAsync_ViewNewerThanGlobalConfig_SeedsFromTheView()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var globalConfig = new ClusterConfig
            {
                Rev = 1,
                NodesExt = [new NodesExt { Hostname = "node1", Services = new Services { Kv = 11210 } }]
            };
            globalConfig.OnDeserialized();
            fixture.Context.Topology.GlobalConfig = globalConfig;
            var view = OneNodeBucketConfig("node2", map: true);
            view.Rev = 5;
            view.OnDeserialized();
            fixture.Context.Topology.UpdateClusterNodesConfig(view);
            var node1Asked = false;
            fixture.SetupFailedConnect("node1", () => node1Asked = true);
            var node2 = fixture.SetupNewNode("node2", () => OneNodeBucketConfig("node2", map: true));

            var bucket = Assert.IsType<CouchbaseBucket>(
                await fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline));

            Assert.False(node1Asked);
            Assert.Same(node2.Object, Assert.Single(bucket.Nodes));
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_NoNodeHasAMap_WaitsOncePerOpen()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1", "node2");
            var node1 = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: false));
            var node2Fetches = 0;
            var node2 = fixture.SetupNewNode("node2", () =>
            {
                node2Fetches++;
                return OneNodeBucketConfig("node2", map: false);
            });

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await clock.WaitForSleepAsync(MapFetchInterval).WaitAsync(Deadline);
            clock.Advance(MapWaitTimeout);

            await Assert.ThrowsAsync<BucketNotFoundException>(() => open.WaitAsync(Deadline));
            Assert.Equal(1, node2Fetches);
            fixture.Logger.Verify(x => x.Log(LogLevel.Warning, It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("has no vBucket map after the KvTimeout")),
                null, It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.Exactly(2));
            Assert.Empty(fixture.CreatedBuckets);
            fixture.AssertClusterNodesKept();
            node1.Verify(x => x.Dispose(), Times.Once);
            node2.Verify(x => x.Dispose(), Times.Once);
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_FirstHostFailsAfterTheKvTimeout_WaitsForTheMapOnTheNextHost()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1", "node2");
            fixture.SetupFailedConnect("node1", () => clock.Advance(TimeSpan.FromTicks(2 * MapWaitTimeout.Ticks)));
            var configs = new Queue<BucketConfig>([
                OneNodeBucketConfig("node2", map: false),
                OneNodeBucketConfig("node2", map: true)
            ]);
            var node2 = fixture.SetupNewNode("node2", configs.Dequeue);

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await Task.WhenAny(clock.WaitForSleepAsync(MapFetchInterval), open).WaitAsync(Deadline);
            Assert.False(open.IsCompleted);
            clock.Advance(MapFetchInterval);
            var bucket = Assert.IsType<CouchbaseBucket>(await open.WaitAsync(Deadline));

            Assert.Empty(configs);
            Assert.Same(node2.Object, Assert.Single(bucket.Nodes));
            Assert.NotNull(bucket.KeyMapper);
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_PollIntervalAboveTheKvTimeout_WaitsOnlyTheKvTimeout()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            fixture.Context.ClusterOptions.ConfigPollFloorInterval = TimeSpan.FromTicks(5 * MapWaitTimeout.Ticks);
            var fetches = 0;
            fixture.AddUnassignedNode("node1", () =>
            {
                fetches++;
                return OneNodeBucketConfig("node1", map: false);
            });

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await clock.WaitForSleepAsync(MapWaitTimeout).WaitAsync(Deadline);
            clock.Advance(MapWaitTimeout);

            await Assert.ThrowsAsync<BucketNotFoundException>(() => open.WaitAsync(Deadline));
            Assert.Equal(2, fetches);
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_FetchFailsOnceWhileWaitingForAMap_OpensOnTheSameNode()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var fetches = 0;
            var node = fixture.AddUnassignedNode("node1", () => ++fetches switch
            {
                1 => OneNodeBucketConfig("node1", map: false),
                2 => throw new TimeoutException(),
                _ => OneNodeBucketConfig("node1", map: true)
            });

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await clock.WaitForSleepAsync(MapFetchInterval).WaitAsync(Deadline);
            clock.Advance(MapFetchInterval);
            await clock.WaitForSleepAsync(MapFetchInterval).WaitAsync(Deadline);
            Assert.False(open.IsCompleted);
            clock.Advance(MapFetchInterval);
            var bucket = Assert.IsType<CouchbaseBucket>(await open.WaitAsync(Deadline));

            Assert.Equal(3, fetches);
            Assert.NotNull(bucket.KeyMapper);
            Assert.Same(node.Object, Assert.Single(bucket.Nodes));
            Assert.Same(bucket, node.Object.Owner);
            fixture.AssertClusterNodesKept();
            node.Verify(x => x.Dispose(), Times.Never);
            node.Verify(x => x.Dispose(It.IsAny<KvConnectionEnding>()), Times.Never);
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_FetchFailsUntilTheDeadline_FailsAndDisposesItsNode()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var fetches = 0;
            var node = fixture.AddUnassignedNode("node1", () => ++fetches == 1
                ? OneNodeBucketConfig("node1", map: false)
                : throw new TimeoutException());

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await clock.WaitForSleepAsync(MapFetchInterval).WaitAsync(Deadline);
            clock.Advance(MapFetchInterval);
            await clock.WaitForSleepAsync(MapFetchInterval).WaitAsync(Deadline);
            clock.Advance(MapWaitTimeout);

            await Assert.ThrowsAsync<TimeoutException>(() => open.WaitAsync(Deadline));
            Assert.Equal(3, fetches);
            Assert.Empty(fixture.CreatedBuckets);
            fixture.AssertClusterNodesKept();
            node.Verify(x => x.Dispose(), Times.AtLeastOnce);
            fixture.ConfigHandler.Verify(x => x.Subscribe(It.IsAny<IConfigUpdateEventSink>()), Times.Never);
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_DisposedWhileWaitingForAMap_StopsWaiting()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: false));

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await clock.WaitForSleepAsync(MapFetchInterval).WaitAsync(Deadline);
            fixture.Context.Dispose();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open.WaitAsync(Deadline));
            Assert.Empty(fixture.CreatedBuckets);
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_MemcachedBucket_DoesNotWaitForAMap()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: false, memcached: true),
                httpStreaming: true);

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();

            await AssertCompleted(open);
            Assert.IsType<MemcachedBucket>(await open);
        }

        // KV does not serve the config of a Memcached bucket, so the open fetches it over HTTP on the bucket node.
        [Fact]
        public async Task GetOrCreateBucketAsync_MemcachedBucket_FetchesTheConfigOverHttpOnItsNode()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var httpFetches = 0;
            var node = fixture.AddUnassignedNode("node1", () =>
            {
                httpFetches++;
                return OneNodeBucketConfig("node1", map: false, memcached: true);
            }, httpStreaming: true);

            var bucket = Assert.IsType<MemcachedBucket>(
                await fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline));

            Assert.True(httpFetches > 0);
            Assert.Same(node.Object, Assert.Single(bucket.Nodes));
            Assert.Same(bucket, node.Object.Owner);
            fixture.AssertClusterNodesKept();
        }

        private static readonly TimeSpan FirstRefusedBucketWait = TimeSpan.FromMilliseconds(32);

        [Fact]
        public async Task GetOrCreateBucketAsync_EverySeedRefusesUntilTheLimit_WaitsLongerEachTimeThenThrowsBucketNotFound()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1", "node2");
            fixture.Context.ClusterOptions.KvConnectTimeout = TimeSpan.FromSeconds(20);
            foreach (var host in new[] { "node1", "node2" })
            {
                var node = fixture.AddUnassignedNode(host, () => OneNodeBucketConfig(host, map: true));
                fixture.SetupRefusedBucket(host, node.Object);
            }
            var timers = clock.TimersCreated;

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            // The last wait is what is left of the 20 s.
            await StepThroughWaitsAsync(clock, open, 32, 64, 128, 256, 512, 1024, 2048, 4096, 4096, 4096, 3648);

            var error = await Assert.ThrowsAsync<BucketNotFoundException>(() => open.WaitAsync(Deadline));
            Assert.IsType<DocumentNotFoundException>(error.InnerException);
            Assert.Equal(11, clock.TimersCreated - timers);
            Assert.Empty(fixture.CreatedBuckets);
            fixture.AssertClusterNodesKept();
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_InfiniteKvConnectTimeout_StopsTryingAfterTenSeconds()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            fixture.Context.ClusterOptions.KvConnectTimeout = Timeout.InfiniteTimeSpan;
            var node = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true));
            fixture.SetupRefusedBucket("node1", node.Object);

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await StepThroughWaitsAsync(clock, open, 32, 64, 128, 256, 512, 1024, 2048, 4096, 1840);

            await Assert.ThrowsAsync<BucketNotFoundException>(() => open.WaitAsync(Deadline));
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_SeedAcceptsTheBucketOnALaterWalk_OpensAfterOneWait()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1", "node2");
            var node1 = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true));
            fixture.SetupBucketRefusedAtFirst("node1", node1.Object, refusals: 1);
            var node2 = fixture.AddUnassignedNode("node2", () => OneNodeBucketConfig("node2", map: true));
            fixture.SetupRefusedBucket("node2", node2.Object);

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await StepThroughWaitsAsync(clock, open, 32);

            var bucket = Assert.IsType<CouchbaseBucket>(await open.WaitAsync(Deadline));
            Assert.Same(node1.Object, Assert.Single(bucket.Nodes));
            fixture.AssertClusterNodesKept();
        }

        // The seed that refuses comes first, which means the error of the last seed is not the refusal.
        [Fact]
        public async Task GetOrCreateBucketAsync_OneSeedRefusesAndAnotherFailsToConnect_TriesAgain()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1", "node2");
            var node1 = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true));
            fixture.SetupBucketRefusedAtFirst("node1", node1.Object, refusals: 1);
            fixture.AddUnassignedNode("node2", () => OneNodeBucketConfig("node2", map: true));
            fixture.SetupFailedConnect("node2", () => { });

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await StepThroughWaitsAsync(clock, open, 32);

            var bucket = Assert.IsType<CouchbaseBucket>(await open.WaitAsync(Deadline));
            Assert.Same(node1.Object, Assert.Single(bucket.Nodes));
        }

        // A seed that answers no access ends the open, and the error of the last seed leaves the open.
        [Theory]
        [InlineData(true, true, typeof(AuthenticationFailureException))]
        [InlineData(false, true, typeof(AuthenticationFailureException))]
        [InlineData(true, false, typeof(BucketNotFoundException))]
        public async Task GetOrCreateBucketAsync_ASeedDeniesTheBucket_ThrowsTheErrorOfTheLastSeedWithNoWait(
            bool firstDenies, bool secondDenies, Type expected)
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1", "node2");
            fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true));
            fixture.AddUnassignedNode("node2", () => OneNodeBucketConfig("node2", map: true));
            fixture.SetupFailedConnect("node1", firstDenies
                ? new AuthenticationFailureException("denied")
                : RefusedBucket("default"));
            fixture.SetupFailedConnect("node2", secondDenies
                ? new AuthenticationFailureException("denied")
                : RefusedBucket("default"));
            var timers = clock.TimersCreated;

            var error = await Record.ExceptionAsync(() =>
                fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline));

            Assert.IsType(expected, error);
            Assert.Equal(timers, clock.TimersCreated);
            fixture.AssertClusterNodesKept();
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_DisposedWhileWaitingForARefusedBucket_StopsWaiting()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var node = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true));
            fixture.SetupRefusedBucket("node1", node.Object);

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await clock.WaitForSleepAsync(FirstRefusedBucketWait).WaitAsync(Deadline);
            fixture.Context.Dispose();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open.WaitAsync(Deadline));
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_WhileAnOpenWaitsForARefusedBucket_OpensAnotherBucket()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var node = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true));
            fixture.SetupRefusedBucket("node1", node.Object);
            var otherNode = fixture.SetupBucketNode("node1", "other",
                () => OneNodeBucketConfig("node1", map: true, name: "other"));

            var open = fixture.Context.GetOrCreateBucketAsync("default").AsTask();
            await clock.WaitForSleepAsync(FirstRefusedBucketWait).WaitAsync(Deadline);
            var other = await fixture.Context.GetOrCreateBucketAsync("other").AsTask().WaitAsync(Deadline);

            Assert.Same(otherNode.Object, Assert.Single(((BucketBase)other).Nodes));
            Assert.False(open.IsCompleted);
            fixture.Context.Dispose();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open.WaitAsync(Deadline));
        }

        /// <summary>
        /// Steps the clock through the waits of an open between walks over the seeds, in milliseconds.
        /// </summary>
        private static async Task StepThroughWaitsAsync(SteppableClock clock, Task open, params int[] waits)
        {
            foreach (var milliseconds in waits)
            {
                var wait = TimeSpan.FromMilliseconds(milliseconds);
                await clock.WaitForSleepAsync(wait).WaitAsync(Deadline);
                Assert.False(open.IsCompleted);
                clock.Advance(wait);
            }
        }

        /// <summary>
        /// The error of a bucket node when KV answers the bucket select with KeyNotFound.
        /// </summary>
        private static BucketNotFoundException RefusedBucket(string bucketName) =>
            new(bucketName, new DocumentNotFoundException());

        [Fact]
        public async Task GetOrCreateBucketAsync_ConfigFetchFails_DisposesTheSeedNodeAndKeepsTheClusterNodes()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var node = fixture.AddUnassignedNode("node1", () => throw new InvalidOperationException("fetch failed"));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline));

            node.Verify(x => x.Dispose(), Times.Once);
            Assert.Empty(fixture.CreatedBuckets);
            fixture.AssertClusterNodesKept();
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_SecondBucket_OpensWithNodesOfItsOwn()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var defaultNode = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true));
            var otherNode = fixture.SetupBucketNode("node1", "other",
                () => OneNodeBucketConfig("node1", map: true, name: "other"));

            var first = await fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline);
            var second = await fixture.Context.GetOrCreateBucketAsync("other").AsTask().WaitAsync(Deadline);

            Assert.Same(defaultNode.Object, Assert.Single(((BucketBase)first).Nodes));
            Assert.Same(otherNode.Object, Assert.Single(((BucketBase)second).Nodes));
            Assert.Same(first, defaultNode.Object.Owner);
            Assert.Same(second, otherNode.Object.Owner);
            fixture.AssertClusterNodesKept();
        }

        // A bucket can be named CLUSTER. It opens like any other bucket, and its name reads its own nodes.
        [Fact]
        public async Task GetOrCreateBucketAsync_BucketNamedCluster_OpensWithNodesOfItsOwn()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var node = fixture.AddUnassignedNode("node1",
                () => OneNodeBucketConfig("node1", map: true, name: "CLUSTER"));

            var bucket = (BucketBase)await fixture.Context.GetOrCreateBucketAsync("CLUSTER").AsTask().WaitAsync(Deadline);
            var again = await fixture.Context.GetOrCreateBucketAsync("CLUSTER").AsTask().WaitAsync(Deadline);

            Assert.Equal("CLUSTER", bucket.Name);
            Assert.Same(bucket, again);
            Assert.Same(bucket, Assert.Single(fixture.CreatedBuckets));
            Assert.Same(node.Object, Assert.Single(fixture.Context.GetNodes("CLUSTER")));
            Assert.Same(node.Object, Assert.Single(bucket.Nodes));
            var allNodes = fixture.Context.GetNodes(null).ToList();
            Assert.Equal(2, allNodes.Count);
            Assert.Contains(fixture.ClusterNodes["node1"].Object, allNodes);
            Assert.Contains(node.Object, allNodes);
            fixture.AssertClusterNodesKept();
        }

        [Fact]
        public async Task BucketDispose_OfOneBucket_KeepsTheClusterNodesAndTheOtherBucketNodes()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var defaultNode = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true));
            var otherNode = fixture.SetupBucketNode("node1", "other",
                () => OneNodeBucketConfig("node1", map: true, name: "other"));
            var first = (BucketBase)await fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline);
            var second = (BucketBase)await fixture.Context.GetOrCreateBucketAsync("other").AsTask().WaitAsync(Deadline);

            second.Dispose();

            otherNode.Verify(x => x.Dispose(KvConnectionEnding.BucketClosed), Times.Once);
            Assert.Empty(second.Nodes);
            defaultNode.Verify(x => x.Dispose(), Times.Never);
            defaultNode.Verify(x => x.Dispose(It.IsAny<KvConnectionEnding>()), Times.Never);
            Assert.Same(defaultNode.Object, Assert.Single(first.Nodes));
            fixture.AssertClusterNodesKept();
            Assert.Same(first, Assert.Single(fixture.Context.GetAllNodes(), n => n.Owner is not null).Owner);
        }

        // NCBC-4454. RFC 0087: when the application disposes the cluster, each KV connection closes with that reason.
        [Fact]
        public async Task Dispose_ClosesTheBucketNodesAndTheClusterNodesAsTheClusterDisposed()
        {
            var clock = new SteppableClock();
            var fixture = new BucketOpenFixture(clock, "node1");
            var bucketNode = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true));
            await fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline);
            var clusterNodes = fixture.ClusterNodes.Values.ToList();

            fixture.Dispose();

            bucketNode.Verify(x => x.Dispose(KvConnectionEnding.ClusterDisposed), Times.Once);
            Assert.NotEmpty(clusterNodes);
            Assert.All(clusterNodes, n => n.Verify(x => x.Dispose(KvConnectionEnding.ClusterDisposed), Times.Once));
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_BucketNodeFailsToConnect_OpensOnTheNextNode()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1", "node2");
            fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true));
            var node1Asked = false;
            fixture.SetupFailedConnect("node1", () => node1Asked = true);
            var node2 = fixture.SetupNewNode("node2", () => OneNodeBucketConfig("node2", map: true));

            var bucket = Assert.IsType<CouchbaseBucket>(await fixture.Context.GetOrCreateBucketAsync("default")
                .AsTask().WaitAsync(Deadline));

            Assert.True(node1Asked);
            Assert.Same(node2.Object, Assert.Single(bucket.Nodes));
            Assert.Same(bucket, node2.Object.Owner);
            fixture.AssertClusterNodesKept();
        }

        // The selector picked external, and the config of the first node has no node with an external address.
        [Fact]
        public async Task GetOrCreateBucketAsync_FirstNodeConfigIsIgnored_OpensOnTheNextNode()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1", "node2");
            var selector = fixture.Context.NetworkSelector;
            selector.Select(ExternalOnly(OneNodeBucketConfig("10.9.9.9", map: true), "203.0.113.1"));
            var node1 = fixture.AddUnassignedNode("node1",
                () => selector.Map(OneNodeBucketConfig("node1", map: true)));
            var node2 = fixture.SetupNewNode("node2",
                () => selector.Map(ExternalOnly(OneNodeBucketConfig("node2", map: true), "node2")));

            var bucket = Assert.IsType<CouchbaseBucket>(await fixture.Context.GetOrCreateBucketAsync("default")
                .AsTask().WaitAsync(Deadline));

            Assert.Equal(NetworkResolution.External, selector.Selected);
            node1.Verify(x => x.Dispose(), Times.Once);
            Assert.Same(node2.Object, Assert.Single(bucket.Nodes));
            Assert.Equal(NetworkResolution.External, bucket.CurrentConfig!.NetworkResolution);
            fixture.AssertClusterNodesKept();
        }

        /// <summary>
        /// Gives each node of <paramref name="config"/> an external address on <paramref name="host"/> with KV port 11210.
        /// </summary>
        private static BucketConfig ExternalOnly(BucketConfig config, string host)
        {
            foreach (var nodeExt in config.NodesExt)
            {
                nodeExt.AlternateAddresses = new Dictionary<string, ExternalAddressesConfig>
                {
                    [NetworkResolution.External] = new() { Hostname = host, Ports = new Services { Kv = 11210 } }
                };
            }

            return config;
        }

        // NCBC-4414
        [Fact]
        public async Task GetOrCreateBucketAsync_ManifestFetchFailsOnTheOnlySeed_ThrowsThatError()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var error = new UnambiguousTimeoutException("manifest fetch timed out");
            var node = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true, collections: true));
            node.Setup(x => x.GetManifest()).ThrowsAsync(error);

            var thrown = await Record.ExceptionAsync(() =>
                fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline));

            Assert.Same(error, thrown);
        }

        // NCBC-4414
        [Fact]
        public async Task GetOrCreateBucketAsync_BootstrapFails_StartsNoRefresherAndDisposesTheBucket()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var node = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true, collections: true));
            node.Setup(x => x.GetManifest()).ThrowsAsync(new UnambiguousTimeoutException("manifest fetch timed out"));

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() =>
                fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline));

            AssertFailedBucketsDisposed(node);
            fixture.AssertClusterNodesKept();
            fixture.ConfigHandler.Verify(x => x.Subscribe(It.IsAny<IConfigUpdateEventSink>()), Times.Never);
        }

        // NCBC-4414
        [Fact]
        public async Task GetOrCreateBucketAsync_BootstrapSucceeds_StartsTheRefresher()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true));

            var bucket = Assert.IsType<CouchbaseBucket>(await fixture.Context.GetOrCreateBucketAsync("default")
                .AsTask().WaitAsync(Deadline));

            Assert.True(bucket.ConfigRefresher.IsStarted);
        }

        // NCBC-4414
        [Fact]
        public async Task GetOrCreateBucketAsync_FirstSeedFailsItsBootstrap_OpensOnTheSecond()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1", "node2");
            var node1 = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true, collections: true));
            node1.Setup(x => x.GetManifest()).ThrowsAsync(new UnambiguousTimeoutException("manifest fetch timed out"));
            var node2 = fixture.SetupNewNode("node2", () => OneNodeBucketConfig("node2", map: true));

            var bucket = Assert.IsType<CouchbaseBucket>(await fixture.Context.GetOrCreateBucketAsync("default")
                .AsTask().WaitAsync(Deadline));

            Assert.Same(node2.Object, Assert.Single(bucket.Nodes));
            AssertFailedBucketsDisposed(node1);
            fixture.ConfigHandler.Verify(x => x.Subscribe(It.IsAny<IConfigUpdateEventSink>()), Times.Once);
            fixture.ConfigHandler.Verify(x => x.Subscribe(bucket), Times.Once);
        }

        // NCBC-4414
        [Fact]
        public async Task GetOrCreateBucketAsync_BothSeedsFailTheirBootstrap_ThrowsTheErrorOfTheLastSeed()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1", "node2");
            var first = new UnambiguousTimeoutException("manifest fetch on node1 timed out");
            var last = new UnambiguousTimeoutException("manifest fetch on node2 timed out");
            var node1 = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true, collections: true));
            node1.Setup(x => x.GetManifest()).ThrowsAsync(first);
            var node2 = fixture.SetupNewNode("node2", () => OneNodeBucketConfig("node2", map: true, collections: true));
            node2.Setup(x => x.GetManifest()).ThrowsAsync(last);

            var thrown = await Record.ExceptionAsync(() =>
                fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline));

            Assert.Same(last, thrown);
            AssertFailedBucketsDisposed(node1, node2);
            fixture.AssertClusterNodesKept();
        }

        [Fact]
        public async Task GetOrCreateBucketAsync_ManifestFetchNotSupported_ThrowsNotSupportedException()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var node = fixture.AddUnassignedNode("node1", () => OneNodeBucketConfig("node1", map: true, collections: true));
            node.Setup(x => x.GetManifest()).ThrowsAsync(
                new CouchbaseException(new KeyValueErrorContext { Status = ResponseStatus.NotSupported }));

            await Assert.ThrowsAsync<NotSupportedException>(() =>
                fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline));

            AssertFailedBucketsDisposed(node);
        }

        // NCBC-4469
        [Fact]
        public async Task GetOrCreateBucketAsync_BucketConfigNewerThanTheClusterConfig_TakesItsClusterPart()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            await fixture.Context.Topology.StoreBootstrapConfigAsync(WithClusterPart(ClusterConfigOf("node1"), 5, "old"))
                .WaitAsync(Deadline);
            fixture.AddUnassignedNode("node1",
                () => WithClusterPart(OneNodeBucketConfig("node1", map: true), 10, "new"));

            var bucket = await fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline);

            var applied = ((CouchbaseBucket)bucket).CurrentConfig;
            Assert.Same(applied, fixture.Context.ClusterCapsConfig);
            Assert.True(fixture.Context.Topology.HasClusterCap("n1ql.new"));
            Assert.Equal("new", fixture.Context.ClusterLabels.ClusterName);
            Assert.Equal("uuid-new", fixture.Context.ClusterLabels.ClusterUuid);
        }

        // NCBC-4469
        [Fact]
        public async Task GetOrCreateBucketAsync_BucketConfigOlderThanTheClusterConfig_KeepsTheClusterPart()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var clusterConfig = WithClusterPart(ClusterConfigOf("node1"), 20, "newer");
            await fixture.Context.Topology.StoreBootstrapConfigAsync(clusterConfig).WaitAsync(Deadline);
            var labels = fixture.Context.ClusterLabels;
            fixture.AddUnassignedNode("node1",
                () => WithClusterPart(OneNodeBucketConfig("node1", map: true), 10, "older"));

            await fixture.Context.GetOrCreateBucketAsync("default").AsTask().WaitAsync(Deadline);

            Assert.Same(clusterConfig, fixture.Context.ClusterCapsConfig);
            Assert.Same(labels, fixture.Context.ClusterLabels);
            Assert.Equal("newer", fixture.Context.ClusterLabels.ClusterName);
        }

        // NCBC-4469. The not-my-vbucket path drops a body that is not newer than the applied bucket config before it
        // reaches the config handler. This runs the steps of the config handler on such a config after a real open,
        // and checks that they change nothing.
        [Theory]
        [InlineData(1ul, 10ul, 1ul, 10ul)]
        [InlineData(1ul, 7ul, 1ul, 9ul)]
        [InlineData(1ul, 7ul, 1ul, 10ul)]
        [InlineData(0ul, 50ul, 0ul, 60ul)]
        [InlineData(1ul, 12ul, 1ul, 9ul)]
        public async Task GetOrCreateBucketAsync_ThenAConfigNotNewerThanTheBucket_ChangesNothingOnTheHandlerPath(
            ulong clusterEpoch, ulong clusterRev, ulong bodyEpoch, ulong bodyRev)
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            await fixture.Context.Topology
                .StoreBootstrapConfigAsync(WithClusterPart(ClusterConfigOf("node1"), clusterRev, "cluster", clusterEpoch))
                .WaitAsync(Deadline);
            fixture.AddUnassignedNode("node1",
                () => WithClusterPart(OneNodeBucketConfig("node1", map: true), 10, "bucket", revEpoch: 1));
            var bucket = (CouchbaseBucket)await fixture.Context.GetOrCreateBucketAsync("default").AsTask()
                .WaitAsync(Deadline);
            var body = WithClusterPart(OneNodeBucketConfig("node1", map: true), bodyRev, "renamed", bodyEpoch);
            Assert.False(body.IsNewerThan(bucket.CurrentConfig));

            var applied = bucket.ConfigSnapshot;
            var caps = fixture.Context.ClusterCapsConfig;
            var labels = fixture.Context.ClusterLabels;

            fixture.Context.UpdateAppTelemetryBucketConfig(body);
            fixture.Context.BucketConfigUpdated(body);
            await bucket.ConfigUpdatedAsync(body).WaitAsync(Deadline);

            Assert.Same(applied, bucket.ConfigSnapshot);
            Assert.Same(caps, fixture.Context.ClusterCapsConfig);
            Assert.Same(labels, fixture.Context.ClusterLabels);
        }

        private static ClusterConfig ClusterConfigOf(string host) =>
            new() { NodesExt = [new NodesExt { Hostname = host, Services = new Services { Kv = 11210 } }] };

        /// <summary>
        /// Gives the config the revision, the cluster labels and one cluster capability, all named after
        /// <paramref name="name"/>.
        /// </summary>
        private static TConfig WithClusterPart<TConfig>(TConfig config, ulong rev, string name, ulong revEpoch = 0)
            where TConfig : ConfigBase
        {
            config.Rev = rev;
            config.RevEpoch = revEpoch;
            config.ClusterName = name;
            config.ClusterUuid = $"uuid-{name}";
            config.ClusterCapabilities = new Dictionary<string, IEnumerable<string>> { ["n1ql"] = [name] };
            config.OnDeserialized();
            return config;
        }

        // NCBC-4414. The open waits for its seed only. The other node of the map joins the bucket and connects in the
        // background, so a connect that hangs does not hold the open.
        [Fact]
        public async Task GetOrCreateBucketAsync_OtherNodeStillConnecting_ReturnsTheBootstrappedBucket()
        {
            var clock = new SteppableClock();
            using var fixture = new BucketOpenFixture(clock, "node1");
            var seed = fixture.AddUnassignedNode("node1", () => TwoNodeBucketConfig("node1", "node2"));
            var connects = new AsyncCounter();
            var pool = new Mock<IConnectionPool>();
            pool.SetupGet(x => x.IsAwaitingFirstConnection).Returns(true);
            pool.Setup(x => x.InitializeAsync(It.IsAny<CancellationToken>()))
                .Callback(connects.Increment)
                .Returns(new TaskCompletionSource<bool>().Task);
            fixture.SetupConnectingBucketNode("node2", pool.Object);

            var bucket = Assert.IsType<CouchbaseBucket>(await fixture.Context.GetOrCreateBucketAsync("default")
                .AsTask().WaitAsync(Deadline));

            Assert.Equal(["node1", "node2"], bucket.Nodes.Select(n => n.EndPoint.Host).OrderBy(h => h, StringComparer.Ordinal));
            Assert.Contains(seed.Object, bucket.Nodes);
            var other = bucket.Nodes.Single(n => n.EndPoint.Host == "node2");
            Assert.True(other.IsAwaitingFirstConnection);
            Assert.Same(bucket, other.Owner);
            await connects.WaitForAsync(1).WaitAsync(Deadline);
        }

        private static BucketConfig TwoNodeBucketConfig(string first, string second)
        {
            var config = new BucketConfig
            {
                Name = "default",
                Rev = 1,
                BucketCapabilities = ["cccp"],
                Nodes =
                [
                    new Node { Hostname = $"{first}:8091", Ports = new Ports { Direct = 11210 } },
                    new Node { Hostname = $"{second}:8091", Ports = new Ports { Direct = 11210 } }
                ],
                NodesExt =
                [
                    new NodesExt { Hostname = first, Services = new Services { Kv = 11210 } },
                    new NodesExt { Hostname = second, Services = new Services { Kv = 11210 } }
                ],
                VBucketServerMap = new VBucketServerMapDto
                {
                    HashAlgorithm = "CRC",
                    ServerList = [$"{first}:11210", $"{second}:11210"],
                    VBucketMap = [[0], [1], [0], [1]]
                }
            };
            config.OnDeserialized();
            return config;
        }

        /// <summary>
        /// The config of bucket "default" on one node. A Couchbase bucket has four vBuckets, or an empty map like a
        /// new bucket on a server before 7.6.2 (MB-60405). A Memcached bucket has no vBucket map.
        /// </summary>
        private static BucketConfig OneNodeBucketConfig(string host, bool map, bool memcached = false,
            string name = "default", bool collections = false)
        {
            var config = new BucketConfig
            {
                Name = name,
                Rev = 1,
                BucketCapabilities = memcached ? [] : collections ? ["cccp", BucketCapabilities.COLLECTIONS] : ["cccp"],
                Nodes = [new Node { Hostname = $"{host}:8091", Ports = new Ports { Direct = 11210 } }],
                NodesExt = [new NodesExt { Hostname = host, Services = new Services { Kv = 11210 } }]
            };
            if (!memcached)
            {
                config.VBucketServerMap = new VBucketServerMapDto
                {
                    HashAlgorithm = "CRC",
                    ServerList = [$"{host}:11210"],
                    VBucketMap = map ? [[0], [0], [0], [0]] : []
                };
            }

            config.OnDeserialized();
            return config;
        }

        /// <summary>
        /// Checks that the bucket of each failed seed started no config refresher, and that the bucket and the seed
        /// are disposed.
        /// </summary>
        private static void AssertFailedBucketsDisposed(params Mock<IClusterNode>[] failedSeeds)
        {
            foreach (var seed in failedSeeds)
            {
                var bucket = Assert.IsType<CouchbaseBucket>(seed.Object.Owner);
                Assert.True(bucket.Disposed);
                Assert.False(bucket.ConfigRefresher.IsStarted);
                Assert.Empty(bucket.Nodes);
                seed.Verify(x => x.Dispose(KvConnectionEnding.BucketClosed), Times.Once);
            }
        }

        private sealed class RecordingBucketFactory(IBucketFactory inner, ConcurrentQueue<BucketBase> created)
            : IBucketFactory
        {
            public BucketBase Create(string name, BucketType bucketType, BucketConfig config)
            {
                var bucket = inner.Create(name, bucketType, config);
                created.Enqueue(bucket);
                return bucket;
            }
        }

        /// <summary>
        /// A context that opens real buckets on mock nodes and records each bucket that an open creates.
        /// </summary>
        private sealed class BucketOpenFixture : IDisposable
        {
            private readonly Mock<IClusterNodeFactory> _nodeFactory = new(MockBehavior.Strict);
            private readonly Mock<HttpClusterMapBase> _httpClusterMap = new();

            public BucketOpenFixture(TimeProvider clock, params string[] hosts)
            {
                var httpClusterMapFactory = new Mock<IHttpClusterMapFactory>();
                httpClusterMapFactory.Setup(x => x.Create(It.IsAny<ClusterContext>())).Returns(_httpClusterMap.Object);

                var options = new ClusterOptions()
                    .WithConnectionString($"couchbase://{string.Join(",", hosts)}?random_seed_nodes=false")
                    .WithPasswordAuthentication("username", "password");
                options.EnableDnsSrvResolution = false;
                options.ConfigPollFloorInterval = MapFetchInterval;
                options.KvTimeout = MapWaitTimeout;
                options.AddClusterService<TimeProvider>(clock);
                options.AddClusterService(_nodeFactory.Object);
                options.AddClusterService(ConfigHandler.Object);
                options.AddClusterService<IBucketFactory, RecordingBucketFactory>(provider =>
                    new RecordingBucketFactory(
                        Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance<BucketFactory>(provider),
                        CreatedBuckets));
                options.AddClusterService(httpClusterMapFactory.Object);
                options.AddClusterService(Logger.Object);
                Context = new ClusterContext(new CancellationTokenSource(), options);

                // A bucket config that becomes the view gives each of its hosts a cluster node.
                _nodeFactory.Setup(f => f.CreateClusterNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>()))
                    .Returns((HostEndpointWithPort endPoint, NodeAdapter _) => AddClusterNode(endPoint.Host).Object);
            }

            public ClusterContext Context { get; }

            public Mock<ILogger<BucketOpener>> Logger { get; } = new();

            public Mock<IConfigHandler> ConfigHandler { get; } = new();

            /// <summary>
            /// Each bucket that an open created, in order.
            /// </summary>
            public ConcurrentQueue<BucketBase> CreatedBuckets { get; } = new();

            /// <summary>
            /// Adds a cluster node, as the cluster bootstrap leaves it, and sets up the node factory to create the bucket
            /// node on the same host. Returns the bucket node. Over HTTP streaming, KV does not serve the config.
            /// </summary>
            public Mock<IClusterNode> AddUnassignedNode(string host, Func<BucketConfig> fetch, bool httpStreaming = false)
            {
                Context.Topology.AddNode(AddClusterNode(host).Object);

                var node = BucketNode(host, fetch, httpStreaming);
                SetupSeedOrBucketNode(_nodeFactory, node.Object.EndPoint, (_, _, _) => Task.FromResult(node.Object));
                return node;
            }

            /// <summary>
            /// The cluster node of each host, added by <see cref="AddUnassignedNode"/> or created by a reconcile.
            /// </summary>
            public ConcurrentDictionary<string, Mock<IClusterNode>> ClusterNodes { get; } = new();

            private Mock<IClusterNode> AddClusterNode(string host)
            {
                var clusterNode = new Mock<IClusterNode>();
                clusterNode.SetupAllProperties();
                clusterNode.Setup(x => x.EndPoint).Returns(new HostEndpointWithPort(host, 11210));
                ClusterNodes[host] = clusterNode;
                return clusterNode;
            }

            /// <summary>
            /// Checks that the context holds the cluster node of each host, none disposed.
            /// </summary>
            public void AssertClusterNodesKept()
            {
                Assert.Equal(ClusterNodes.Values.Select(n => n.Object).OrderBy(n => n.EndPoint.ToString()),
                    Context.Nodes.OrderBy(n => n.EndPoint.ToString()));
                foreach (var clusterNode in ClusterNodes.Values)
                {
                    clusterNode.Verify(x => x.Dispose(), Times.Never);
                    clusterNode.Verify(x => x.Dispose(It.IsAny<KvConnectionEnding>()), Times.Never);
                }
            }

            /// <summary>
            /// Sets up the node factory to create and connect a node.
            /// </summary>
            public Mock<IClusterNode> SetupNewNode(string host, Func<BucketConfig> fetch)
            {
                var node = BucketNode(host, fetch, httpStreaming: false);
                SetupSeedOrBucketNode(_nodeFactory, node.Object.EndPoint, (_, _, _) => Task.FromResult(node.Object));
                return node;
            }

            /// <summary>
            /// Sets up the node factory to fail to connect a node after <paramref name="connecting"/> runs.
            /// </summary>
            public void SetupFailedConnect(string host, Action connecting) =>
                SetupSeedOrBucketNode(_nodeFactory, new HostEndpointWithPort(host, 11210), (_, _, _) =>
                {
                    connecting();
                    return Task.FromException<IClusterNode>(new TimeoutException());
                });

            /// <summary>
            /// Sets up the node factory to fail to connect a node with <paramref name="error"/>, as for a bucket that the
            /// node refuses.
            /// </summary>
            public void SetupFailedConnect(string host, Exception error) =>
                SetupSeedOrBucketNode(_nodeFactory, new HostEndpointWithPort(host, 11210),
                    (_, _, _) => Task.FromException<IClusterNode>(error));

            /// <summary>
            /// Sets up the node factory as the real one acts on a host that refuses the bucket. A seed fails to connect,
            /// and a bucket node of a config apply is <paramref name="node"/>, which joins with no connection.
            /// </summary>
            public void SetupRefusedBucket(string host, IClusterNode node)
            {
                var endPoint = new HostEndpointWithPort(host, 11210);
                _nodeFactory.Setup(f => f.CreateAndConnectAsync(endPoint, It.IsAny<NodeAdapter>(), It.IsAny<string>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((HostEndpointWithPort _, NodeAdapter _, string bucketName, CancellationToken _) =>
                        Task.FromException<IClusterNode>(RefusedBucket(bucketName)));
                _nodeFactory.Setup(f => f.CreateBucketNode(endPoint, It.IsAny<NodeAdapter>(), It.IsAny<IBucket>()))
                    .Returns((HostEndpointWithPort _, NodeAdapter _, IBucket owner) => Owned(node, owner));
            }

            /// <summary>
            /// Sets up the node factory to refuse the bucket on a host for the first <paramref name="refusals"/>
            /// connects, and then to return <paramref name="node"/>.
            /// </summary>
            public void SetupBucketRefusedAtFirst(string host, IClusterNode node, int refusals)
            {
                var connects = 0;
                SetupSeedOrBucketNode(_nodeFactory, new HostEndpointWithPort(host, 11210), (_, _, _) =>
                    Interlocked.Increment(ref connects) <= refusals
                        ? Task.FromException<IClusterNode>(RefusedBucket("default"))
                        : Task.FromResult(node));
            }

            /// <summary>
            /// Sets up the node factory to create the node of one bucket on a host.
            /// </summary>
            public Mock<IClusterNode> SetupBucketNode(string host, string bucketName, Func<BucketConfig> fetch)
            {
                var node = BucketNode(host, fetch, httpStreaming: false);
                var endPoint = node.Object.EndPoint;
                _nodeFactory.Setup(f => f.CreateAndConnectAsync(endPoint, It.IsAny<NodeAdapter>(), bucketName,
                        It.IsAny<CancellationToken>()))
                    .ReturnsAsync(node.Object);
                _nodeFactory.Setup(f => f.CreateBucketNode(endPoint, It.IsAny<NodeAdapter>(),
                        It.Is<IBucket>(b => b.Name == bucketName)))
                    .Returns((HostEndpointWithPort _, NodeAdapter _, IBucket owner) => Owned(node.Object, owner));
                return node;
            }

            /// <summary>
            /// Makes the bucket node of a config apply on <paramref name="host"/> a real node on <paramref name="pool"/>,
            /// created by the real factory, so it starts its first connect in the background.
            /// </summary>
            public void SetupConnectingBucketNode(string host, IConnectionPool pool)
            {
                var poolFactory = new Mock<IConnectionPoolFactory>();
                poolFactory.Setup(x => x.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>())).Returns(pool);
                var realFactory = new ClusterNodeFactory(Context, poolFactory.Object, new Mock<ILogger<ClusterNode>>().Object,
                    new Mock<ILogger<KvConnectionInitializer>>().Object,
                    new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                    new Mock<ISaslMechanismFactory>().Object, new Redactor(RedactionLevel.None), NoopRequestTracer.Instance,
                    new Mock<IOperationConfigurator>().Object);
                _nodeFactory.Setup(f => f.CreateBucketNode(new HostEndpointWithPort(host, 11210), It.IsAny<NodeAdapter>(),
                        It.IsAny<IBucket>()))
                    .Returns((HostEndpointWithPort endPoint, NodeAdapter nodeAdapter, IBucket owner) =>
                        realFactory.CreateBucketNode(endPoint, nodeAdapter, owner));
            }

            /// <summary>
            /// Sets up the HTTP streaming config of bucket "default" on a host.
            /// </summary>
            public void SetupHttpConfig(string host, Func<BucketConfig> fetch) =>
                _httpClusterMap.Setup(x => x.GetClusterMapAsync("default",
                        It.Is<HostEndpoint>(e => e.Host == host), It.IsAny<CancellationToken>()))
                    .Returns(() => Task.FromResult(fetch()));

            private Mock<IClusterNode> BucketNode(string host, Func<BucketConfig> fetch, bool httpStreaming)
            {
                var endPoint = new HostEndpointWithPort(host, 11210);
                var node = new Mock<IClusterNode>();
                node.SetupAllProperties();
                node.Setup(x => x.EndPoint).Returns(endPoint);
                node.Setup(x => x.KeyEndPoints).Returns([endPoint]);
                node.Setup(x => x.BucketName).Returns(() => node.Object.Owner?.Name);
                if (httpStreaming)
                {
                    node.Setup(x => x.GetBucketConfig(null, null, It.IsAny<CancellationToken>()))
                        .ThrowsAsync(new DocumentNotFoundException());
                    SetupHttpConfig(host, fetch);
                }
                else
                {
                    node.Setup(x => x.GetBucketConfig(null, null, It.IsAny<CancellationToken>()))
                        .Returns(() => Task.FromResult(fetch()));
                }

                return node;
            }

            public void Dispose() => Context.Dispose();
        }

        #endregion

        /// <summary>
        /// Sets up every node factory call that creates a seed or a bucket node at <paramref name="endPoint"/>, or at
        /// any endpoint when it is null. The adapter is null for a seed.
        /// </summary>
        private static void SetupSeedOrBucketNode(Mock<IClusterNodeFactory> factory, HostEndpointWithPort? endPoint,
            Func<HostEndpointWithPort, NodeAdapter, CancellationToken, Task<IClusterNode>> create)
        {
            factory.Setup(f => f.CreateAndConnectAsync(It.Is<HostEndpointWithPort>(e => endPoint == null || e == endPoint),
                    It.IsAny<CancellationToken>()))
                .Returns((HostEndpointWithPort e, CancellationToken token) => create(e, null, token));
            factory.Setup(f => f.CreateAndConnectAsync(It.Is<HostEndpointWithPort>(e => endPoint == null || e == endPoint),
                    It.IsAny<NodeAdapter>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((HostEndpointWithPort e, NodeAdapter nodeAdapter, string _, CancellationToken token) =>
                    create(e, nodeAdapter, token));
            // A bucket node of a config apply joins at once. The create of a test answers at once.
            factory.Setup(f => f.CreateBucketNode(It.Is<HostEndpointWithPort>(e => endPoint == null || e == endPoint),
                    It.IsAny<NodeAdapter>(), It.IsAny<IBucket>()))
                .Returns((HostEndpointWithPort e, NodeAdapter nodeAdapter, IBucket owner) =>
                    Owned(create(e, nodeAdapter, CancellationToken.None).GetAwaiter().GetResult(), owner));
        }
    }
}
