using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Bootstrapping;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Diagnostics.Tracing.ThresholdTracing;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Sharding;
using Couchbase.Diagnostics;
using Couchbase.KeyValue;
using Couchbase.Management.Buckets;
using Couchbase.Management.Collections;
using Couchbase.Management.Views;
using Couchbase.UnitTests.Core.Diagnostics.Tracing.Fakes;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Couchbase.Views;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;
using Xunit.Abstractions;
using TraceListener = Couchbase.Core.Diagnostics.Tracing.TraceListener;
using UnambiguousTimeoutException = Couchbase.Core.Exceptions.UnambiguousTimeoutException;

#pragma warning disable CS8632
namespace Couchbase.UnitTests.Core
{
    public class ClusterContextTests
    {
        private readonly ITestOutputHelper _output;

        public ClusterContextTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Theory]
        [InlineData(@"Documents\Configs\config-localhost-alt-addresses-8093.json", 8093)]
        [InlineData(@"Documents\Configs\config-localhost-alt-addresses-5555.json", 5555)]
        public void Use_Alternate_Address_Query_Port(string configPath, int expectedPort)
        {
            // Arrange

            var config = ResourceHelper.ReadResource(configPath, InternalSerializationContext.Default.BucketConfig);
            var options = new ClusterOptions
            {
                NetworkResolution = NetworkResolution.External
            };
            config.SetEffectiveNetworkResolution(options);

            var nodeAdapter = new NodeAdapter(null, config.NodesExt.First(), config);
            var clusterNode = CreateMockedNode("localhost", 11210, nodeAdapter);

            var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            context.AddNode(clusterNode);

            // Act

            var serviceUriProvider = new ServiceUriProvider(context);
            var uri = serviceUriProvider.GetRandomQueryUri();

            //Assert

            Assert.Equal(expectedPort, uri.Port);
        }

        [Fact]
        public async Task ProcessClusterMap_Removes_Rebalanced_Bucket_Node()
        {
            //Arrange

            var config = ResourceHelper.ReadResource(@"Documents\Configs\config-error.json",
                InternalSerializationContext.Default.BucketConfig);
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService(NodeFactory(new List<IClusterNode>()));
            using var context = new ClusterContext(new CancellationTokenSource(), options);
            using var bucket = new LateBucket(config.Name, context, Task.CompletedTask, new AsyncCounter());

            var hosts = new List<string>{"10.143.194.101", "10.143.194.102", "10.143.194.103", "10.143.194.104"};
            hosts.ForEach(x => bucket.Nodes.Add(CreateMockedNode(x, 11210)));

            //Act

            await AssertCompleted(context.ProcessClusterMapAsync(bucket, config));

            //Assert

            var removed = new HostEndpointWithPort("10.143.194.102", 11210);

            Assert.DoesNotContain(bucket.Nodes, node => node.EndPoint.Equals(removed));
        }

        [Fact]
        public async Task Bootstrap_Uses_Random_Seed_Nodes()
        {
            // set up a mock that records which node was chosen, then immediately faults
            ConcurrentDictionary<string, int> chosenNodes = new();
            var nodeFactoryMock = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            nodeFactoryMock.Setup(f =>
                    f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .Returns((HostEndpointWithPort host, CancellationToken token) =>
                {
                    chosenNodes.AddOrUpdate(host.Host,
                        addValueFactory: s => 0,
                        updateValueFactory: (s, count) => count + 1);
                    throw new CouchbaseException(new KeyValueErrorContext()
                    {
                        Status = ResponseStatus.BucketNotConnected
                    }, "break early");
                    // return Task.FromResult(CreateMockedNode(host.Host, host.Port));
                });
            var options = new ClusterOptions().WithConnectionString("couchbase://node1,node2,node3?random_seed_nodes=true").WithPasswordAuthentication("username", "password");
            options.EnableDnsSrvResolution = false;
            options.AddClusterService<IClusterNodeFactory>(nodeFactoryMock.Object);
            using var cts = new CancellationTokenSource();
            var context = new ClusterContext(cts, options);

            // call bootstrap enough times for random behavior to become apparent.
            for (int i = 0; i < 100; i++)
            {
                try
                {
                    await context.BootstrapGlobalAsync();
                }
                catch
                { }
            }

            foreach (var kvp in chosenNodes)
            {
                _output.WriteLine($"{kvp.Key} = {kvp.Value}");
            }

            // if nodes are being chosen randomly, there should be more than one entry in the "chosenNodes" list.
            // before fixing the issue, only "node1" was chosen.
            Assert.NotEmpty(chosenNodes);
            Assert.InRange(chosenNodes.Count, 2, 3);
        }

        #region Dispose

        /// <summary>
        /// Dispose() used to check-then-set the `_disposed` flag as a plain, unsynchronized bool, so
        /// concurrent callers could all observe "not yet disposed" before any of them recorded that
        /// they had disposed it, and each would run the full disposal body. The window is between the
        /// read and the write of the flag, before anything injectable runs, so this can only assert
        /// that repeated calls are idempotent - not exercise the actual race, which isn't reliably
        /// reproducible in a unit test. That's what the comment on the Interlocked guard is for.
        /// </summary>
        [Fact]
        public void Dispose_CalledMultipleTimes_DisposesConfigHandlerOnce()
        {
            var mockConfigHandler = new Mock<IConfigHandler>();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<IConfigHandler>(mockConfigHandler.Object);

            var context = new ClusterContext(null, new CancellationTokenSource(), options);

            context.Dispose();
            context.Dispose();

            mockConfigHandler.Verify(x => x.Dispose(), Times.Once);
        }

        /// <summary>
        /// _disposed is latched atomically before any teardown runs, so if Cancel() itself throws
        /// (e.g. a callback registered on this token by unrelated code throws), the rest of Dispose()
        /// - configHandler, semaphore, tokenSource, owned objects, buckets, nodes - must still run.
        /// Without a guard around Cancel(), that throw would propagate out of Dispose() and skip
        /// everything after it permanently, since a retried Dispose() call just returns immediately.
        /// </summary>
        [Fact]
        public void Dispose_TokenCancellationCallbackThrows_StillDisposesTheRestOfTeardown()
        {
            var mockConfigHandler = new Mock<IConfigHandler>();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<IConfigHandler>(mockConfigHandler.Object);

            var tokenSource = new CancellationTokenSource();
            tokenSource.Token.Register(() => throw new InvalidOperationException("unrelated callback failure"));

            var context = new ClusterContext(tokenSource, options);

            var ex = Record.Exception(() => context.Dispose());

            Assert.Null(ex);
            mockConfigHandler.Verify(x => x.Dispose(), Times.Once);
        }

        #endregion

        #region Config refresh failure

        // Bounds each wait on a background rebootstrap, so a regression fails instead of hanging.
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        [Fact]
        public async Task SignalConfigRefreshFailed_WhileARebootstrapRuns_DoesNothing()
        {
            var clock = new FakeTimeProvider();
            var lookups = new AsyncCounter();
            var records = new TaskCompletionSource<IEnumerable<HostEndpoint>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dnsResolver = new Mock<IDnsResolver>();
            dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .Callback(() => lookups.Increment())
                .Returns(() => records.Task);
            var nodeFactory = new Mock<IClusterNodeFactory>();
            nodeFactory.Setup(x => x.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("No node in this test."));
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService(dnsResolver.Object);
            options.AddClusterService(nodeFactory.Object);
            options.AddClusterService<TimeProvider>(clock);
            options.ConnectionStringValue = new ConnectionString(ConnectionString.Parse("couchbase://example.com"),
                [new HostEndpoint("node-0", 11210)], isDnsSrv: true, new Uri("couchbase://example.com"));
            using var context = new ClusterContext(new CancellationTokenSource(), options);

            context.SignalConfigRefreshFailed();
            var first = context.LastRebootstrap;
            await lookups.WaitForAsync(1).WaitAsync(Deadline);

            // Enough time passed, so only the rebootstrap that runs stops a new one.
            clock.Advance(ClusterContext.MinTimeBetweenRebootstraps);
            context.SignalConfigRefreshFailed();
            Assert.Same(first, context.LastRebootstrap);

            records.SetResult([]);
            await first.WaitAsync(Deadline);
            Assert.Equal(1, lookups.Count);

            // Once the rebootstrap ends, the next signal runs a new one.
            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);
            Assert.Equal(2, lookups.Count);
        }

        // NCBC-4423. Each cluster node is "a" when it never connected, "c" when it connected once, "d" when it connected
        // once and is dead, or "n" when it has no KV service.
        // With no DNS SRV records, a rebootstrap is the only way to a new config while no cluster node ever connected.
        // A DNS SRV client rebootstraps on every signal, also with a bucket open, because the cluster may have moved.
        [Theory]
        [InlineData(false, false, "a", 1)]
        [InlineData(false, false, "a,a", 1)]
        [InlineData(false, false, "a,c", 0)]
        [InlineData(false, false, "a,d", 1)]
        [InlineData(false, false, "a,n", 1)]
        [InlineData(false, false, "c", 0)]
        [InlineData(false, false, "", 0)]
        [InlineData(false, true, "a", 0)]
        [InlineData(true, false, "c", 1)]
        [InlineData(true, true, "c", 1)]
        [InlineData(true, false, "a", 1)]
        public async Task SignalConfigRefreshFailed_StartsABootstrapFromTheConnectionString(bool dnsSrv, bool bucketOpen,
            string clusterNodes, int expectedBootstraps)
        {
            var bootstraps = new AsyncCounter();
            using var context = RefreshFailureContext(dnsSrv, new FakeTimeProvider(), bootstraps);
            AddClusterKvNodes(context, clusterNodes);
            if (bucketOpen)
            {
                RegisterOpenBucket(context);
            }

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.Equal(expectedBootstraps, bootstraps.Count);
        }

        // NCBC-4423
        [Fact]
        public async Task SignalConfigRefreshFailed_WithNoDnsSrvAndNoClusterNodeThatConnected_StartsAtMostOneBootstrapEveryTenSeconds()
        {
            var clock = new FakeTimeProvider();
            var bootstraps = new AsyncCounter();
            using var context = RefreshFailureContext(dnsSrv: false, clock, bootstraps);
            AddClusterKvNodes(context, "a,a");

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);
            clock.Advance(ClusterContext.MinTimeBetweenRebootstraps - TimeSpan.FromMilliseconds(1));
            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);
            Assert.Equal(1, bootstraps.Count);

            clock.Advance(TimeSpan.FromMilliseconds(1));
            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);
            Assert.Equal(2, bootstraps.Count);
        }

        // NCBC-4423. With no DNS SRV the rebootstrap starts only while no bucket is open, and it bootstraps the cluster
        // only. A bucket that the app opens while it runs is not rebuilt, so a failed rebuild cannot close it.
        [Fact]
        public async Task SignalConfigRefreshFailed_WithNoDnsSrv_LeavesABucketOpenedDuringTheBootstrap()
        {
            var config = DockerConfig(1, PlainNode(0, kv: true));
            var seed = SeedNode(new HostEndpointWithPort(PlainHost(0), 11210), config);
            var seedGate = new TaskCompletionSource<IClusterNode>(TaskCreationOptions.RunContinuationsAsynchronously);
            var seedConnects = new AsyncCounter();
            var factory = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            factory.Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .Callback(() => seedConnects.Increment())
                .Returns(() => seedGate.Task);
            var options = PlainOptions(factory.Object);
            options.EnableDnsSrvResolution = false;
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);
            AddClusterKvNodes(context, "a");

            context.SignalConfigRefreshFailed();
            await seedConnects.WaitForAsync(1).WaitAsync(Deadline);
            RegisterOpenBucket(context);
            seedGate.SetResult(seed.Object);
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.True(context.HasOpenBuckets);
            Assert.Contains(context.Nodes, node => ReferenceEquals(node, seed.Object));
            factory.Verify(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// A context whose bootstrap counts each seed connect in <paramref name="bootstraps"/> and then fails.
        /// </summary>
        private static ClusterContext RefreshFailureContext(bool dnsSrv, TimeProvider clock, AsyncCounter bootstraps)
        {
            var nodeFactory = new Mock<IClusterNodeFactory>();
            nodeFactory.Setup(x => x.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .Callback(() => bootstraps.Increment())
                .ThrowsAsync(new InvalidOperationException("No node in this test."));
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService(nodeFactory.Object);
            options.AddClusterService(clock);
            if (dnsSrv)
            {
                var dnsResolver = new Mock<IDnsResolver>();
                dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new HostEndpoint("node-0", 11210)]);
                options.AddClusterService(dnsResolver.Object);
                options.ConnectionStringValue = new ConnectionString(ConnectionString.Parse("couchbase://example.com"),
                    [new HostEndpoint("node-0", 11210)], isDnsSrv: true, new Uri("couchbase://example.com"));
            }
            else
            {
                options.WithConnectionString("couchbase://node-0");
                options.EnableDnsSrvResolution = false;
            }

            return new ClusterContext(new CancellationTokenSource(), options);
        }

        /// <summary>
        /// Adds one cluster node per entry of the comma separated <paramref name="states"/>. "a" is a KV node that never
        /// connected and whose connect failed, "c" a KV node that connected once, "d" a dead KV node that connected
        /// once, and "n" a node with no KV service.
        /// </summary>
        private static void AddClusterKvNodes(ClusterContext context, string states)
        {
            var host = 0;
            foreach (var state in states.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var node = new Mock<IClusterNode>();
                node.SetupGet(n => n.EndPoint).Returns(new HostEndpointWithPort($"host{host++}", 11210));
                node.SetupGet(n => n.KeyEndPoints).Returns([]);
                node.SetupGet(n => n.HasKv).Returns(state != "n");
                node.SetupGet(n => n.IsDead).Returns(state == "d");
                node.SetupGet(n => n.IsAwaitingFirstConnection).Returns(state == "a");
                node.SetupGet(n => n.HasFailedFirstConnect).Returns(state == "a");
                context.AddNode(node.Object);
            }
        }

        private static void RegisterOpenBucket(ClusterContext context)
        {
            var bucket = new Mock<BucketBase> { CallBase = true };
            bucket.SetupGet(x => x.Name).Returns("default");
            bucket.Setup(x => x.Dispose());
            context.RegisterBucket(bucket.Object);
        }

        #endregion

        #region Dispose vs. in-flight bucket open

        /// <summary>
        /// GetOrCreateBucketLockedAsync holds _semaphore for the duration of the bootstrap attempt.
        /// If Dispose() runs concurrently and disposes the semaphore before this call gets back to
        /// releasing it, the bare _semaphore.Release() in its finally block used to throw
        /// ObjectDisposedException - discarding whatever the bootstrap attempt actually produced and
        /// replacing it with an unrelated, confusing exception.
        /// </summary>
        [Fact]
        public async Task GetOrCreateBucketLockedAsync_DisposedWhileInFlight_ThrowsCancellationInsteadOfObjectDisposedException()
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

            // Starts GetOrCreateBucketLockedAsync, which acquires _semaphore and blocks inside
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
        /// CreateAndBootStrapBucketAsync (the node connect, GetClusterMap, BootstrapAsync) don't
        /// observe the token Dispose() cancels. So a bootstrap can still complete successfully after
        /// Dispose() has already drained Buckets - without a guard, GetOrCreateBucketLockedAsync would
        /// hand back a "successfully bootstrapped" bucket owned by an already-disposed context, and
        /// nothing would ever dispose it.
        /// </summary>
        [Fact]
        public async Task GetOrCreateBucketLockedAsync_BootstrapCompletesAfterDispose_DisposesLateBucketInsteadOfReturningIt()
        {
            // config-error.json has a matching Nodes + NodesExt entry for 10.143.194.101, and already
            // carries "cccp" in bucketCapabilities and a non-null vBucketServerMap.
            var config = ResourceHelper.ReadResource(@"Documents\Configs\config-error.json",
                InternalSerializationContext.Default.BucketConfig);

            var endpoint = new HostEndpointWithPort("10.143.194.101", 11210);

            var mockNode = new Mock<IClusterNode>();
            mockNode.SetupGet(n => n.EndPoint).Returns(endpoint);
            mockNode.SetupGet(n => n.KeyEndPoints).Returns([endpoint]);
            mockNode.Setup(n => n.GetClusterMap(null, null, It.IsAny<CancellationToken>()))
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
        public async Task GetOrCreateBucketLockedAsync_FirstBootstrapFailsAfterDispose_ThrowsItsErrorAndDisposesBucketWithoutRetryingSecondEndpoint()
        {
            var config = ResourceHelper.ReadResource(@"Documents\Configs\config-error.json",
                InternalSerializationContext.Default.BucketConfig);

            var endpoint1 = new HostEndpointWithPort("10.143.194.101", 11210);

            var mockNode1 = new Mock<IClusterNode>();
            mockNode1.SetupGet(n => n.EndPoint).Returns(endpoint1);
            mockNode1.SetupGet(n => n.KeyEndPoints).Returns([endpoint1]);
            mockNode1.Setup(n => n.GetClusterMap(null, null, It.IsAny<CancellationToken>()))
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
        public async Task GetOrCreateBucketLockedAsync_DisposedDuringFirstEndpoint_DoesNotRetrySecondEndpoint()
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
        public async Task GetOrCreateBucketLockedAsync_UnrelatedObjectDisposedExceptionOnFirstEndpoint_StillTriesSecondEndpoint()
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

        /// <summary>
        /// Minimal <see cref="BucketBase"/> whose BootstrapAsync completes only when told to, so a
        /// test can control when a bootstrap succeeds or fails relative to Dispose().
        /// </summary>
        private class LateBucket : BucketBase
        {
            private readonly Task _bootstrapGate;
            private readonly AsyncCounter _reachedBootstrap;
            private readonly bool _bootstrapSucceeds;

            public bool DisposeCalled { get; private set; }

            public LateBucket(string name, ClusterContext context, Task bootstrapGate, AsyncCounter reachedBootstrap, bool bootstrapSucceeds = true,
                BucketType bucketType = BucketType.Couchbase)
                : base(name, context,
                    new Mock<IScopeFactory>().Object,
                    new Mock<IRetryOrchestrator>().Object,
                    new Mock<ILogger>().Object,
                    new Redactor(RedactionLevel.None),
                    new Mock<IBootstrapperFactory>().Object,
                    NoopRequestTracer.Instance,
                    new Mock<IOperationConfigurator>().Object,
                    new BestEffortRetryStrategy(),
                    new Mock<BucketConfig>().Object)
            {
                _bootstrapGate = bootstrapGate;
                _reachedBootstrap = reachedBootstrap;
                _bootstrapSucceeds = bootstrapSucceeds;
                BucketType = bucketType;
            }

            [Obsolete("The View service has been deprecated; overridden only to satisfy the base type.")]
            public override IViewIndexManager ViewIndexes => throw new NotImplementedException();

            public override ICouchbaseCollectionManager Collections => throw new NotImplementedException();

            public override IScope Scope(string scopeName) => throw new NotImplementedException();

            [Obsolete("The View service has been deprecated; overridden only to satisfy the base type.")]
            public override Task<IViewResult<TKey, TValue>> ViewQueryAsync<TKey, TValue>(string designDocument, string viewName, ViewOptions options = null) =>
                throw new NotImplementedException();

            public override Task ForceConfigUpdateAsync() => throw new NotImplementedException();

            internal override Task<ResponseStatus> SendAsync(IOperation op, CancellationTokenPair token = default) =>
                throw new NotImplementedException();

            public static readonly Exception BootstrapError = new InvalidOperationException("simulated bootstrap failure");

            internal override async Task BootstrapAsync(IClusterNode bootstrapNode)
            {
                _reachedBootstrap.Increment();
                await _bootstrapGate.ConfigureAwait(false);
                if (!_bootstrapSucceeds)
                {
                    throw BootstrapError;
                }
            }

            /// <summary>
            /// The configs the bucket got, in order.
            /// </summary>
            public ConcurrentQueue<BucketConfig> Configs { get; } = new();

            public override Task ConfigUpdatedAsync(BucketConfig newConfig)
            {
                Configs.Enqueue(newConfig);
                return Task.CompletedTask;
            }

            public override void Dispose()
            {
                DisposeCalled = true;
                base.Dispose();
            }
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
            var globalConfig = OneNodeBucketConfig("node1", map: false);
            globalConfig.Name = BucketConfig.GlobalBucketName;
            fixture.Context.GlobalConfig = globalConfig;
            var view = OneNodeBucketConfig("node2", map: true);
            view.Rev = 5;
            view.OnDeserialized();
            fixture.Context.UpdateClusterNodesConfig(view);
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

            otherNode.Verify(x => x.Dispose(), Times.Once);
            Assert.Empty(second.Nodes);
            defaultNode.Verify(x => x.Dispose(), Times.Never);
            Assert.Same(defaultNode.Object, Assert.Single(first.Nodes));
            fixture.AssertClusterNodesKept();
            Assert.Same(first, Assert.Single(fixture.Context.GetAllNodes(), n => n.Owner is not null).Owner);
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
                Assert.False(bucket.ConfigRefresher.IsStarted);
                Assert.Empty(bucket.Nodes);
                seed.Verify(x => x.Dispose(), Times.Once);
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

            public Mock<ILogger<ClusterContext>> Logger { get; } = new();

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
                Context.AddNode(AddClusterNode(host).Object);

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
                poolFactory.Setup(x => x.Create(It.IsAny<ClusterNode>())).Returns(pool);
                var realFactory = new ClusterNodeFactory(Context, poolFactory.Object, new Mock<ILogger<ClusterNode>>().Object,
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
                    node.Setup(x => x.GetClusterMap(null, null, It.IsAny<CancellationToken>()))
                        .ThrowsAsync(new DocumentNotFoundException());
                    SetupHttpConfig(host, fetch);
                }
                else
                {
                    node.Setup(x => x.GetClusterMap(null, null, It.IsAny<CancellationToken>()))
                        .Returns(() => Task.FromResult(fetch()));
                }

                return node;
            }

            public void Dispose() => Context.Dispose();
        }

        #endregion

        #region Cluster-wide feature support

        /// <summary>
        /// SupportsPreserveTtl and SupportsBinaryXattr describe the cluster, but they used to be
        /// assigned from whichever node initialized last, at eight separate sites each overwriting
        /// the one before - so in a mixed-version cluster the answer depended on ordering. A feature
        /// is only safe to use if every node offers it.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_Requires_Every_Node()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            //The restrictive node is added first and the permissive one last, deliberately: under
            //the old last-write-wins rule the permissive node would win and this would read true.
            context.AddNode(NodeSupporting("host1", ServerFeatures.PreserveTtl));
            context.AddNode(NodeSupporting("host2", ServerFeatures.PreserveTtl, ServerFeatures.SubdocBinaryXattr));

            Assert.True(context.SupportsPreserveTtl);
            Assert.False(context.SupportsBinaryXattr);
        }

        [Fact]
        public void Cluster_Feature_Support_When_Every_Node_Agrees()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            context.AddNode(NodeSupporting("host1", ServerFeatures.PreserveTtl, ServerFeatures.SubdocBinaryXattr));
            context.AddNode(NodeSupporting("host2", ServerFeatures.PreserveTtl, ServerFeatures.SubdocBinaryXattr));

            Assert.True(context.SupportsPreserveTtl);
            Assert.True(context.SupportsBinaryXattr);
        }

        /// <summary>
        /// Nothing is known before a node has negotiated, so nothing is claimed.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_With_No_Nodes()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            Assert.False(context.SupportsPreserveTtl);
            Assert.False(context.SupportsBinaryXattr);
        }

        /// <summary>
        /// A node that has been added but has not negotiated yet is skipped rather than counted as
        /// unsupporting, so the flags do not flap to false while a node is coming up.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_Ignores_Nodes_That_Have_Not_Negotiated()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            context.AddNode(NodeSupporting("host1", ServerFeatures.PreserveTtl));
            context.AddNode(Mock.Of<IClusterNode>(node =>
                node.ServerFeatures == null &&
                node.EndPoint == new HostEndpointWithPort("host2", 11210)));

            Assert.True(context.SupportsPreserveTtl);
        }

        /// <summary>
        /// And a lagging node leaving restores what the remaining cluster offers.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_Recovers_When_A_Lagging_Node_Leaves()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            //Lagging node first, so the permissive node is the one last-write-wins would have
            //picked - the assertion below only means something with it in this order.
            var lagging = Mock.Of<IClusterNode>(node =>
                node.ServerFeatures == new ServerFeatureSet(Array.Empty<ServerFeatures>()) &&
                node.EndPoint == new HostEndpointWithPort("host1", 11210));
            context.AddNode(lagging);
            context.AddNode(NodeSupporting("host2", ServerFeatures.PreserveTtl));

            Assert.False(context.SupportsPreserveTtl);

            context.RemoveNode(lagging);

            Assert.True(context.SupportsPreserveTtl);
        }

        /// <summary>
        /// Cluster teardown clears the node list in bulk rather than removing nodes one at a time, so
        /// it has to recompute as well - otherwise the flags keep describing a cluster that is gone.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_Is_Cleared_When_All_Nodes_Are_Removed()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            context.AddNode(NodeSupporting("host1", ServerFeatures.PreserveTtl));
            Assert.True(context.SupportsPreserveTtl);

            context.RemoveAllNodes();

            Assert.False(context.SupportsPreserveTtl);
        }

        /// <summary>
        /// Closing a bucket removes its nodes and leaves the cluster nodes, so the flags are recomputed from the
        /// cluster nodes.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_Recomputes_When_A_Bucket_Closes()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));
            context.AddNode(NodeSupporting("host2", ServerFeatures.PreserveTtl));
            var bucket = new LateBucket("restrictive", context, Task.CompletedTask, new AsyncCounter());
            bucket.Nodes.Add(NodeSupporting("host1"));
            context.RegisterBucket(bucket);

            Assert.False(context.SupportsPreserveTtl);

            bucket.Dispose();

            Assert.True(context.SupportsPreserveTtl);
            Assert.Single(context.Nodes);
        }

        private static IClusterNode NodeSupporting(string host, params ServerFeatures[] features) =>
            Mock.Of<IClusterNode>(node =>
                node.ServerFeatures == new ServerFeatureSet(features) &&
                node.EndPoint == new HostEndpointWithPort(host, 11210) &&
                node.KeyEndPoints == new List<HostEndpointWithPort> { new(host, 11210) });

        #endregion

        #region GlobalConfig updates

        private const string GlobalHost1 = "10.112.192.101";
        private const string GlobalHost2 = "10.112.192.102";
        private const string GlobalHost3 = "10.112.192.103";

        [Fact]
        public async Task ConfigUpdatedAsync_NewerConfigWithSameNodes_ReplacesGlobalConfig()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));
            var incoming = CreateGlobalConfig(11, vectorSearch: true, GlobalHost1, GlobalHost2);

            await context.ConfigUpdatedAsync(incoming);

            Assert.Same(incoming, context.GlobalConfig);
            Assert.True(context.GlobalConfig.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        [Fact]
        public async Task ConfigUpdatedAsync_NewerConfigWithRemovedNode_ReplacesGlobalConfig()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));
            var incoming = CreateGlobalConfig(11, vectorSearch: true, GlobalHost1);

            await context.ConfigUpdatedAsync(incoming);

            Assert.Contains(context.Nodes, node => node.EndPoint.Host == GlobalHost1);
            Assert.DoesNotContain(context.Nodes, node => node.EndPoint.Host == GlobalHost2);
            Assert.Same(incoming, context.GlobalConfig);
            Assert.True(context.GlobalConfig.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        [Theory]
        [InlineData(3UL, 5UL, true)]
        [InlineData(1UL, 50UL, false)]
        public async Task ConfigUpdatedAsync_ComparesRevEpochBeforeRev(ulong revEpoch, ulong rev, bool replaces)
        {
            var current = CreateGlobalConfig(revEpoch: 2, rev: 10, vectorSearch: false, GlobalHost1, GlobalHost2);
            using var context = CreateContextWithGlobalConfig(current);
            var incoming = CreateGlobalConfig(revEpoch, rev, vectorSearch: false, GlobalHost1, GlobalHost2);

            await context.ConfigUpdatedAsync(incoming);

            Assert.Same(replaces ? incoming : current, context.GlobalConfig);
        }

        [Fact]
        public async Task ConfigUpdatedAsync_ConfigOlderThanLatest_IsIgnored()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));
            var latest = CreateGlobalConfig(12, vectorSearch: true, GlobalHost1, GlobalHost2);

            await context.ConfigUpdatedAsync(latest);
            await context.ConfigUpdatedAsync(CreateGlobalConfig(11, vectorSearch: false, GlobalHost1, GlobalHost2));

            Assert.Same(latest, context.GlobalConfig);
            Assert.True(context.GlobalConfig.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        [Fact]
        public async Task ConfigUpdatedAsync_IncomingConfigWithoutClusterName_KeepsCurrentName()
        {
            var current = CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2);
            current.ClusterName = "cluster-a";
            using var context = CreateContextWithGlobalConfig(current);
            var incoming = CreateGlobalConfig(11, vectorSearch: false, GlobalHost1, GlobalHost2);

            await context.ConfigUpdatedAsync(incoming);

            Assert.Same(incoming, context.GlobalConfig);
            Assert.Equal("cluster-a", context.GlobalConfig.ClusterName);
        }

        [Theory]
        [InlineData(NetworkResolution.Auto)]
        [InlineData(NetworkResolution.External)]
        public async Task ConfigUpdatedAsync_FirstNodeWithoutAlternateAddress_KeepsExternalNetwork(string networkResolution)
        {
            var current = CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2);
            AddExternalAddress(current, GlobalHost1);
            using var context = CreateContextWithGlobalConfig(current, networkResolution);
            Assert.Equal(NetworkResolution.External, context.ClusterOptions.EffectiveNetworkResolution);

            var incoming = CreateGlobalConfig(11, vectorSearch: false, GlobalHost1, GlobalHost2);
            AddExternalAddress(incoming, GlobalHost1);
            incoming.NodesExt.Reverse();

            await context.ConfigUpdatedAsync(incoming);

            Assert.Same(incoming, context.GlobalConfig);
            Assert.Equal(NetworkResolution.External, context.ClusterOptions.EffectiveNetworkResolution);
        }

        // A new cluster node joins at once and connects in the background, so a connect that fails later cannot hold
        // back the config. The context asks the factory once per new node.
        [Fact]
        public async Task ConfigUpdatedAsync_NewNodes_JoinAtOnceAndTheConfigIsStored()
        {
            var nodeFactory = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            var current = CreateGlobalConfig(10, vectorSearch: false, GlobalHost1);
            using var context = CreateContextWithGlobalConfig(current, nodeFactory: nodeFactory.Object);

            var incoming = CreateGlobalConfig(11, vectorSearch: false, GlobalHost1, GlobalHost2);
            incoming.NodesExt.Add(new NodesExt { Hostname = GlobalHost3, Services = new Services { Kv = 11210 } });

            var endPointA = new HostEndpointWithPort(GlobalHost2, 11210);
            var endPointB = new HostEndpointWithPort(GlobalHost3, 11210);
            nodeFactory.Setup(f => f.CreateClusterNode(endPointA, It.IsAny<NodeAdapter>()))
                .Returns(CreateGlobalNode(GlobalHost2));
            nodeFactory.Setup(f => f.CreateClusterNode(endPointB, It.IsAny<NodeAdapter>()))
                .Returns(CreateGlobalNode(GlobalHost3));

            await AssertCompleted(context.ConfigUpdatedAsync(incoming));
            await AssertCompleted(context.ConfigUpdatedAsync(incoming));

            Assert.Same(incoming, context.GlobalConfig);
            Assert.Equal(new[] { GlobalHost1, GlobalHost2, GlobalHost3 },
                context.Nodes.Select(node => node.EndPoint.Host).OrderBy(host => host));
            nodeFactory.Verify(f => f.CreateClusterNode(endPointA, It.IsAny<NodeAdapter>()), Times.Once);
            nodeFactory.Verify(f => f.CreateClusterNode(endPointB, It.IsAny<NodeAdapter>()), Times.Once);
        }

        private static void AddExternalAddress(BucketConfig config, string host)
        {
            // Same host as the internal address, so the existing node is still found by host name.
            config.NodesExt.Single(nodeExt => nodeExt.Hostname == host).AlternateAddresses =
                new Dictionary<string, ExternalAddressesConfig>
                {
                    [NetworkResolution.External] = new() { Hostname = host, Ports = new Services { Kv = 11210 } }
                };
        }

        private static BucketConfig CreateGlobalConfig(ulong rev, bool vectorSearch, params string[] hosts) =>
            CreateGlobalConfig(revEpoch: 0, rev, vectorSearch, hosts);

        private static BucketConfig CreateGlobalConfig(ulong revEpoch, ulong rev, bool vectorSearch, params string[] hosts)
        {
            var config = ResourceHelper.ReadResource(@"Documents\Configs\cluster-level-config-rev69.json",
                InternalSerializationContext.Default.BucketConfig);

            config.RevEpoch = revEpoch;
            config.Rev = rev;
            config.Name = BucketConfig.GlobalBucketName;
            // Real global configs omit the vBucket map. The fixture sets it to null, which breaks SetEffectiveNetworkResolution.
            config.VBucketServerMap = new VBucketServerMapDto();
            config.NodesExt = config.NodesExt.Where(nodeExt => hosts.Contains(nodeExt.Hostname)).ToList();

            var caps = new Dictionary<string, IEnumerable<string>>
            {
                ["n1ql"] = new[] { "enhancedPreparedStatements" }
            };
            if (vectorSearch)
            {
                caps["search"] = new[] { "vectorSearch", "scopedSearchIndex" };
            }
            config.ClusterCapabilities = caps;
            config.OnDeserialized();

            return config;
        }

        private static ClusterContext CreateContextWithGlobalConfig(BucketConfig globalConfig,
            string networkResolution = NetworkResolution.Auto, IClusterNodeFactory nodeFactory = null)
        {
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.NetworkResolution = networkResolution;
            // Strict by default, so a test that reaches the new node path fails instead of trying to connect.
            options.AddClusterService<IClusterNodeFactory>(nodeFactory ?? new Mock<IClusterNodeFactory>(MockBehavior.Strict).Object);
            var context = new ClusterContext(new CancellationTokenSource(), options);

            globalConfig.SetEffectiveNetworkResolution(options);
            context.GlobalConfig = globalConfig;
            context.UpdateClusterCapsConfig(globalConfig);
            // A node gets its adapter at bootstrap. The prune skips a node with no adapter, as a bootstrap still uses it.
            foreach (var nodeAdapter in globalConfig.GetNodes())
            {
                var node = CreateGlobalNode(nodeAdapter.Hostname);
                node.NodesAdapter = nodeAdapter;
                context.AddNode(node);
            }

            return context;
        }

        private static IClusterNode CreateGlobalNode(string host)
        {
            var endPoint = new HostEndpointWithPort(host, 11210);
            var node = new Mock<IClusterNode>();
            node.Setup(n => n.EndPoint).Returns(endPoint);
            node.Setup(n => n.KeyEndPoints).Returns(new[] { endPoint });
            node.Setup(n => n.Owner).Returns((IBucket)null);
            node.SetupProperty(n => n.NodesAdapter);
            return node.Object;
        }

        #endregion

        #region Cluster capabilities

        [Fact]
        public async Task ConfigUpdatedAsync_NewerBucketConfigWithNewCap_HasClusterCap()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));

            await context.ConfigUpdatedAsync(CreateBucketConfig(0, 11, "vectorSearch"));

            Assert.True(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
            Assert.False(context.GlobalConfig.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        [Fact]
        public async Task ConfigUpdatedAsync_OlderBucketConfigWithFewerCaps_KeepsCap()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: true, GlobalHost1, GlobalHost2));

            await context.ConfigUpdatedAsync(CreateBucketConfig(0, 9));

            Assert.True(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
            context.AssertClusterCap(ClusterCapabilities.VECTOR_SEARCH);
        }

        [Fact]
        public async Task ConfigUpdatedAsync_HigherRevEpoch_WinsOverHigherRev()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));

            await context.ConfigUpdatedAsync(CreateBucketConfig(1, 5, "vectorSearch"));
            await context.ConfigUpdatedAsync(CreateBucketConfig(0, 100));

            Assert.True(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
            Assert.Equal(new ConfigVersion(1, 5), context.ClusterCapsConfig.ConfigVersion);
        }

        [Fact]
        public async Task ConfigUpdatedAsync_NewerConfigWithoutCaps_KeepsCaps()
        {
            var current = CreateGlobalConfig(10, vectorSearch: true, GlobalHost1, GlobalHost2);
            using var context = CreateContextWithGlobalConfig(current);
            var incoming = CreateBucketConfig(0, 11);
            incoming.ClusterCapabilities = null;

            await context.ConfigUpdatedAsync(incoming);

            Assert.Same(current, context.ClusterCapsConfig);
            Assert.True(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        [Fact]
        public async Task UpdateClusterCapsConfig_Replace_StoresOlderVersion()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: true, GlobalHost1, GlobalHost2));
            await context.ConfigUpdatedAsync(CreateBucketConfig(0, 20, "vectorSearch"));
            var notifications = 0;
            context.ClusterCapsChanged += () => notifications++;

            var bootstrap = CreateGlobalConfig(5, vectorSearch: false, GlobalHost1, GlobalHost2);
            context.UpdateClusterCapsConfig(bootstrap, replace: true);

            Assert.Same(bootstrap, context.ClusterCapsConfig);
            Assert.False(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
            Assert.Equal(1, notifications);
        }

        [Fact]
        public void AssertClusterCap_NoCapsKnown_DoesNotThrow()
        {
            using var context = new ClusterContext(new CancellationTokenSource(),
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            context.AssertClusterCap(ClusterCapabilities.VECTOR_SEARCH);

            Assert.Null(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        [Fact]
        public async Task ConfigUpdatedAsync_CapsChange_NotifiesOnce()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));
            var notifications = 0;
            context.ClusterCapsChanged += () => notifications++;

            // An empty search section flattens to the same set as no search section.
            await context.ConfigUpdatedAsync(CreateBucketConfig(0, 11));
            Assert.Equal(0, notifications);

            await context.ConfigUpdatedAsync(CreateBucketConfig(0, 12, "vectorSearch"));
            Assert.Equal(1, notifications);

            await context.ConfigUpdatedAsync(CreateBucketConfig(0, 13, "vectorSearch"));
            await context.ConfigUpdatedAsync(CreateBucketConfig(0, 12, "scoreFusion"));
            Assert.Equal(1, notifications);
        }

        [Fact]
        public async Task UpdateClusterCapsConfig_ConcurrentReadersAndWriters_EndsAtNewestCaps()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));
            const ulong lastRev = 20_000;
            // Two writers apply interleaved rising versions. Only the newest config has scoreFusion.
            var configs = Enumerable.Range(11, (int)lastRev - 10)
                .Select(rev => CreateBucketConfig(0, (ulong)rev,
                    rev == (int)lastRev ? "scoreFusion" : rev % 2 == 0 ? "vectorSearch" : "scopedSearchIndex"))
                .ToArray();
            var done = 0;

            var readers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
            {
                var last = new ConfigVersion(0, 0);
                do
                {
                    context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH);
                    var version = context.ClusterCapsConfig.ConfigVersion;
                    Assert.True(version >= last, $"Version went back from {last} to {version}.");
                    last = version;
                } while (Volatile.Read(ref done) == 0);
            }, TaskCreationOptions.LongRunning)).ToArray();

            var writers = Enumerable.Range(0, 2).Select(writer => Task.Factory.StartNew(() =>
            {
                for (var i = writer; i < configs.Length; i += 2)
                {
                    context.UpdateClusterCapsConfig(configs[i]);
                }
            }, TaskCreationOptions.LongRunning)).ToArray();

            await Task.WhenAll(writers);
            Volatile.Write(ref done, 1);
            await Task.WhenAll(readers);

            Assert.Equal(new ConfigVersion(0, lastRev), context.ClusterCapsConfig.ConfigVersion);
            Assert.True(context.HasClusterCap(ClusterCapabilities.SCORE_FUSION));
            Assert.False(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        private static BucketConfig CreateBucketConfig(ulong revEpoch, ulong rev, params string[] searchCaps)
        {
            var config = new BucketConfig
            {
                Name = "default",
                RevEpoch = revEpoch,
                Rev = rev,
                ClusterCapabilities = new Dictionary<string, IEnumerable<string>>
                {
                    ["n1ql"] = new[] { "enhancedPreparedStatements" },
                    ["search"] = searchCaps
                }
            };
            config.OnDeserialized();
            return config;
        }

        #endregion

        #region Nodes that share a host

        // On a local Docker cluster every node has the external host localhost with its own ports.
        // Nodes with no K/V service then share the endpoint localhost:0.

        [Fact]
        public async Task BootstrapGlobal_Shared_Host_Creates_A_Node_Per_Map_Node()
        {
            var config = DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, query: true), DockerNode(3, search: true));
            var seed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), config);
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created, seed.Object)));

            await AssertCompleted(context.BootstrapGlobalAsync());

            AssertNodePerMapNode(context, config);
            Assert.Contains(context.Nodes, node => ReferenceEquals(node, seed.Object));
            Assert.Equal(DockerHost(0), seed.Object.NodesAdapter.CanonicalHostname);
            Assert.Equal(3, created.Count);
        }

        // On Capella Private Link every node has the external host of the endpoint. The seed port 11207
        // leads to any node, and each node has its own K/V port from 11208.
        [Fact]
        public async Task BootstrapGlobal_Seed_That_Matches_No_Map_Node_Is_Removed()
        {
            const string privateEndpoint = "private-endpoint.ui0cn1dkh45zmrb.cloud.couchbase.com";
            var config = ResourceHelper.ReadResource(@"Documents\Configs\private-link.json",
                InternalSerializationContext.Default.BucketConfig);
            var seed = SeedNode(new HostEndpointWithPort(privateEndpoint, 11207), config);
            var created = new List<IClusterNode>();
            var options = new ClusterOptions().WithConnectionString($"couchbases://{privateEndpoint}")
                .WithPasswordAuthentication("username", "password");
            options.EnableDnsSrvResolution = false;
            options.AddClusterService(NodeFactory(created, seed.Object));
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);

            await AssertCompleted(context.BootstrapGlobalAsync());

            AssertNodePerMapNode(context, config);
            Assert.DoesNotContain(context.Nodes, node => ReferenceEquals(node, seed.Object));
            seed.Verify(node => node.Dispose(), Times.Once);
            Assert.Equal(3, created.Count);
        }

        // The seed is the second map node. The first map node joins with no wait, and no second node is created on the
        // seed's host.
        [Fact]
        public async Task BootstrapGlobal_Seed_Of_A_Later_Map_Node_Is_Kept_And_Gets_No_Second_Node()
        {
            var config = DockerConfig(1, DockerNode(1, kv: true), DockerNode(0, kv: true));
            var seed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), config);
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created, seed.Object)));

            await AssertCompleted(context.BootstrapGlobalAsync());

            AssertNodePerMapNode(context, config);
            Assert.Contains(context.Nodes, node => ReferenceEquals(node, seed.Object));
            seed.Verify(node => node.Dispose(), Times.Never);
            Assert.Equal(DockerKvPort(1), Assert.Single(created).EndPoint.Port);
        }

        // The pool of a seed keeps reconnecting until it is disposed, so a seed whose config fetch fails is disposed
        // before the bootstrap tries the next one. A server before 6.5 keeps its seed, see
        // BootstrapGlobal_With_No_Cluster_Config_Does_Not_Start_The_Cluster_Config_Refresher.
        [Fact]
        public async Task BootstrapGlobal_Seed_Whose_Fetch_Fails_Is_Disposed()
        {
            var seed = new Mock<IClusterNode>();
            seed.SetupAllProperties();
            seed.Setup(node => node.EndPoint).Returns(new HostEndpointWithPort("localhost", DockerKvPort(0)));
            seed.Setup(node => node.GetClusterMap(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new SocketException((int)SocketError.ConnectionReset));
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory([], seed.Object)));

            var error = await Assert.ThrowsAsync<AggregateException>(() => AssertCompleted(context.BootstrapGlobalAsync()));

            Assert.IsType<SocketException>(Assert.Single(error.InnerExceptions));
            seed.Verify(node => node.Dispose(), Times.Once);
            Assert.Empty(context.Nodes);
        }

        // A DNS SRV rebootstrap runs the bootstrap again while the context holds the cluster nodes. A node that the new
        // config lists stays, so it keeps its connection, and the new seed on its host is closed.
        [Fact]
        public async Task BootstrapGlobal_Again_Keeps_The_Nodes_Of_The_Map_And_Closes_The_New_Seed()
        {
            var config = DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, query: true));
            var seed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), config);
            var created = new List<IClusterNode>();
            var factory = NodeFactory(created, seed.Object);
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(factory));
            await AssertCompleted(context.BootstrapGlobalAsync());
            var nodes = context.Nodes.ToList();
            var newer = DockerConfig(2, DockerNode(0, kv: true), DockerNode(1, kv: true));
            var secondSeed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), newer);
            Mock.Get(factory).Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(secondSeed.Object);

            await AssertCompleted(context.BootstrapGlobalAsync());

            AssertNodePerMapNode(context, newer);
            Assert.Contains(context.Nodes, node => ReferenceEquals(node, seed.Object));
            Assert.All(context.Nodes, node => Assert.Contains(node, nodes));
            secondSeed.Verify(node => node.Dispose(), Times.Once);
            seed.Verify(node => node.Dispose(), Times.Never);
            Assert.Equal(2, created.Count);
        }

        // NCBC-4423. A rebootstrap runs while the node at the seed's entry still awaits its first connection. That node
        // has no connection to keep, so the connected seed takes its place.
        [Fact]
        public async Task BootstrapGlobal_Again_Replaces_A_Node_That_Never_Connected_With_The_Seed()
        {
            var config = DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true));
            var seed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), DockerConfig(2,
                DockerNode(0, kv: true), DockerNode(1, kv: true)));
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created, seed.Object)));
            var awaiting = new Mock<IConnectionPool>();
            awaiting.SetupGet(p => p.IsAwaitingFirstConnection).Returns(true);
            awaiting.SetupGet(p => p.HasFailedFirstConnect).Returns(true);
            var nodes = AddGlobalNodes(context, config, endPoint => endPoint.Port == DockerKvPort(0) ? awaiting.Object : null);
            var neverConnected = nodes.Single(node => node.EndPoint.Port == DockerKvPort(0));

            await AssertCompleted(context.BootstrapGlobalAsync());

            Assert.Contains(context.Nodes, node => ReferenceEquals(node, seed.Object));
            Assert.DoesNotContain(context.Nodes, node => ReferenceEquals(node, neverConnected));
            Assert.True(neverConnected.IsDead);
            seed.Verify(node => node.Dispose(), Times.Never);
            Assert.Equal(DockerHost(0), seed.Object.NodesAdapter.CanonicalHostname);
            Assert.Contains(context.Nodes, node => ReferenceEquals(node, nodes.Single(n => n.EndPoint.Port == DockerKvPort(1))));
            Assert.Empty(created);
        }

        // The DNS SRV record gives the external address of node 0, so the seed has the endpoint of its entry. With
        // alternate addresses the bootstrap still closes the seed after the first config and creates every node.
        [Fact]
        public async Task BootstrapGlobal_DnsSrv_With_Alternate_Addresses_Closes_The_Seed_And_Creates_Every_Node()
        {
            var config = DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true));
            var seed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), config);
            var created = new List<IClusterNode>();
            var dnsResolver = new Mock<IDnsResolver>();
            dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new HostEndpoint("localhost", DockerKvPort(0))]);
            var options = new ClusterOptions().WithConnectionString("couchbase://example.com")
                .WithPasswordAuthentication("username", "password");
            options.NetworkResolution = NetworkResolution.External;
            options.AddClusterService(NodeFactory(created, seed.Object));
            options.AddClusterService(dnsResolver.Object);
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);

            await AssertCompleted(context.BootstrapGlobalAsync());

            Assert.True(context.ClusterOptions.ConnectionStringValue.IsDnsSrv);
            Assert.True(context.GlobalConfig.UseAlternateAddresses);
            AssertNodePerMapNode(context, config);
            Assert.DoesNotContain(context.Nodes, node => ReferenceEquals(node, seed.Object));
            seed.Verify(node => node.Dispose(), Times.Once);
            Assert.Equal(2, created.Count);
        }

        [Fact]
        public async Task ConfigUpdated_Shared_Host_Creates_A_Node_For_A_New_Map_Node()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created)));
            var nodes = AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, query: true), DockerNode(3, search: true)));
            var hosts = nodes.Select(node => node.NodesAdapter.CanonicalHostname).ToList();
            var newer = DockerConfig(2, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, query: true), DockerNode(3, search: true), DockerNode(4, search: true));

            await AssertCompleted(context.ConfigUpdatedAsync(newer));

            AssertNodePerMapNode(context, newer);
            Assert.Single(created);
            Assert.All(nodes, node => Assert.Contains(context.Nodes, x => ReferenceEquals(x, node)));
            Assert.Equal(hosts, nodes.Select(node => node.NodesAdapter.CanonicalHostname));
        }

        [Fact]
        public async Task ConfigUpdated_Shared_Host_Removes_Only_The_Node_That_Left()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created)));
            var nodes = AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, query: true), DockerNode(3, search: true)));
            var leaving = nodes.Single(node => node.HasQuery);
            var staying = nodes.Where(node => node != leaving).ToList();
            var hosts = staying.Select(node => node.NodesAdapter.CanonicalHostname).ToList();
            var newer = DockerConfig(2, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(3, search: true));

            await AssertCompleted(context.ConfigUpdatedAsync(newer));

            AssertNodePerMapNode(context, newer);
            Assert.Empty(created);
            Assert.DoesNotContain(context.Nodes, node => ReferenceEquals(node, leaving));
            Assert.All(staying, node => Assert.Contains(context.Nodes, x => ReferenceEquals(x, node)));
            Assert.Equal(hosts, staying.Select(node => node.NodesAdapter.CanonicalHostname));
        }

        // Nodes with no K/V service are cluster nodes only. A bucket map keeps their adapters and creates no node.
        [Fact]
        public async Task ProcessClusterMap_Shared_Host_Nodes_Keep_Their_Own_Adapters()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created)));
            var nodes = AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, query: true), DockerNode(3, search: true)));
            var hosts = nodes.Select(node => node.NodesAdapter.CanonicalHostname).ToList();
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());

            for (ulong rev = 1; rev <= 2; rev++)
            {
                var bucketConfig = DockerConfig(rev, DockerNode(0, kv: true), DockerNode(1, kv: true),
                    DockerNode(2, query: true), DockerNode(3, search: true));
                bucketConfig.Name = "default";
                await AssertCompleted(context.ProcessClusterMapAsync(bucket, bucketConfig));
            }

            Assert.Empty(created);
            Assert.Equal(4, context.Nodes.Count);
            Assert.Equal(hosts, nodes.Select(node => node.NodesAdapter.CanonicalHostname));
        }

        // On cluster_run every node has the host 127.0.0.1 and no alternate address.
        // Only the management port tells apart the nodes with no K/V service.
        [Fact]
        public async Task ProcessClusterMap_Shared_Default_Host_Nodes_Keep_Their_Own_Adapters()
        {
            var created = new List<IClusterNode>();
            var options = new ClusterOptions().WithConnectionString("couchbase://127.0.0.1:12000")
                .WithPasswordAuthentication("username", "password");
            options.AddClusterService(NodeFactory(created));
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);
            var nodes = AddGlobalNodes(context, ClusterRunConfig(1, BucketConfig.GlobalBucketName));
            Assert.Equal(new[] { 12000, 12002, 0, 0 }, nodes.Select(node => node.EndPoint.Port));
            var query = nodes[2];
            var search = nodes[3];
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());

            for (ulong rev = 1; rev <= 2; rev++)
            {
                await AssertCompleted(context.ProcessClusterMapAsync(bucket, ClusterRunConfig(rev, "default")));
            }

            Assert.Empty(created);
            Assert.Equal(4, context.Nodes.Count);
            Assert.Equal((9002, true, false), (query.NodesAdapter.MgmtApi, query.HasQuery, query.HasSearch));
            Assert.Equal((9003, false, true), (search.NodesAdapter.MgmtApi, search.HasQuery, search.HasSearch));
            var kept = DiagnosticsReportProvider.NewestPerNode(context.Nodes).Select(host => host.Node).ToList();
            Assert.Contains(kept, node => ReferenceEquals(node, query));
            Assert.Contains(kept, node => ReferenceEquals(node, search));
        }

        // NCBC-4414. The new node joins while its first connect fails, and its pool owns the retry. The next apply keeps
        // the same node and creates no other.
        [Fact]
        public async Task ProcessClusterMap_NewBucketNodeWhoseConnectFails_StaysForTheNextApply()
        {
            var failedConnects = new AsyncCounter();
            var pool = new Mock<IConnectionPool>();
            pool.Setup(x => x.InitializeAsync(It.IsAny<CancellationToken>()))
                .Callback(failedConnects.Increment)
                .ThrowsAsync(new SocketException((int)SocketError.ConnectionReset));
            pool.Setup(x => x.GetConnections()).Returns([]);
            using var fixture = new RealBucketNodeFixture(pool.Object);
            var bucket = fixture.Bucket;

            await AssertCompleted(fixture.Context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(1, "default", PlainNode(0, kv: true))));
            await failedConnects.WaitForAsync(1).WaitAsync(Deadline);
            var node = Assert.Single(bucket.Nodes);
            await AssertCompleted(fixture.Context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(2, "default", PlainNode(0, kv: true))));

            Assert.Same(node, Assert.Single(bucket.Nodes));
            Assert.Same(bucket, node.Owner);
            Assert.False(node.IsDead);
            Assert.Equal(new ConfigVersion(0, 2), node.NodesAdapter.ConfigVersion);
            pool.Verify(x => x.Dispose(), Times.Never);
            fixture.Factory.Verify(f => f.CreateBucketNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>(),
                It.IsAny<IBucket>()), Times.Once);
        }

        // NCBC-4414. A failed connect of one new node does not keep the other new nodes out.
        [Fact]
        public async Task ProcessClusterMap_NewBucketNodeFailsWhileAnotherConnects_BothJoin()
        {
            var factory = BucketNodeFactory((endPoint, nodeAdapter, owner) => Owned(CreateGlobalNode(endPoint, nodeAdapter,
                endPoint.Host == PlainHost(2) ? FailingPool(new SocketException((int)SocketError.ConnectionRefused)) : null),
                owner));
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(factory.Object));
            var initial = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(2, kv: true));
            AddGlobalNodes(context, initial);
            context.UpdateClusterNodesConfig(initial);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, PlainBucketConfig(1, "default", PlainNode(0, kv: true))));
            var kept = Assert.Single(bucket.Nodes);

            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(2, "default", PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(2, kv: true))));

            Assert.Equal([PlainHost(0), PlainHost(1), PlainHost(2)],
                bucket.Nodes.Select(n => n.EndPoint.Host).OrderBy(h => h, StringComparer.Ordinal));
            Assert.Contains(kept, bucket.Nodes);
            Assert.All(bucket.Nodes, node => Assert.False(node.IsDead));
            Assert.Equal(3, context.Nodes.Count);
        }

        // NCBC-4414. The apply returns while the connects of the new nodes still run, with every node in the list.
        [Fact]
        public async Task ProcessClusterMap_TwoNewBucketNodes_JoinBeforeTheyConnect()
        {
            var connects = new AsyncCounter();
            var pool = new Mock<IConnectionPool>();
            pool.Setup(x => x.InitializeAsync(It.IsAny<CancellationToken>()))
                .Callback(connects.Increment)
                .Returns(new TaskCompletionSource<bool>().Task);
            using var fixture = new RealBucketNodeFixture(pool.Object, PlainNode(0, kv: true), PlainNode(1, kv: true));
            var bucket = fixture.Bucket;

            await AssertCompleted(fixture.Context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(1, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));

            Assert.Equal([PlainHost(0), PlainHost(1)], bucket.Nodes.Select(n => n.EndPoint.Host).OrderBy(h => h));
            Assert.All(bucket.Nodes, node => Assert.Same(bucket, node.Owner));
            await connects.WaitForAsync(2).WaitAsync(Deadline);
        }

        // The node joins with no connection, and its pool keeps trying until the node accepts the bucket.
        [Fact]
        public async Task ProcessClusterMap_NewBucketNodeRefusesTheBucket_JoinsAndTheApplySucceeds()
        {
            var pool = new Mock<IConnectionPool>();
            pool.Setup(x => x.InitializeAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new BucketNotFoundException("default"));
            pool.Setup(x => x.GetConnections()).Returns([]);
            using var fixture = new RealBucketNodeFixture(pool.Object);
            var bucket = fixture.Bucket;

            await AssertCompleted(fixture.Context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(1, "default", PlainNode(0, kv: true))));

            var node = Assert.Single(bucket.Nodes);
            Assert.Equal(PlainHost(0), node.EndPoint.Host);
            Assert.Same(bucket, node.Owner);
            Assert.False(node.IsDead);
            Assert.Empty(node.ConnectionPool.GetConnections());
        }

        // NCBC-4414. A node that leaves the map during its first connect is disposed, which stops its pool.
        [Fact]
        public async Task ProcessClusterMap_NodeLeavesTheMapDuringItsFirstConnect_IsDisposed()
        {
            var connects = new AsyncCounter();
            var pool = new Mock<IConnectionPool>();
            pool.Setup(x => x.InitializeAsync(It.IsAny<CancellationToken>()))
                .Callback(connects.Increment)
                .Returns(new TaskCompletionSource<bool>().Task);
            using var fixture = new RealBucketNodeFixture(pool.Object, PlainNode(0, kv: true), PlainNode(1, kv: true));
            var bucket = fixture.Bucket;
            await AssertCompleted(fixture.Context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(1, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));
            await connects.WaitForAsync(2).WaitAsync(Deadline);
            var leaving = bucket.Nodes.Single(n => n.EndPoint.Host == PlainHost(1));

            await AssertCompleted(fixture.Context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(2, "default", PlainNode(0, kv: true))));

            Assert.Equal(PlainHost(0), Assert.Single(bucket.Nodes).EndPoint.Host);
            Assert.True(leaving.IsDead);
            pool.Verify(x => x.Dispose(), Times.Once);
        }

        // The context is disposed while a bucket reconcile creates its new node. The bucket stays open, so only the
        // check after the replace can close the node.
        [Fact]
        public async Task ProcessClusterMap_ContextDisposedWhileANewBucketNodeIsCreated_DisposesTheNodeAndAddsNone()
        {
            ClusterContext context = null;
            var created = new List<IClusterNode>();
            var factory = BucketNodeFactory((endPoint, nodeAdapter, owner) =>
            {
                context!.Dispose();
                var node = Owned(CreateGlobalNode(endPoint, nodeAdapter), owner);
                created.Add(node);
                return node;
            });
            context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(factory.Object));
            var initial = DockerConfig(1, PlainNode(0, kv: true));
            AddGlobalNodes(context, initial);
            context.UpdateClusterNodesConfig(initial);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());

            await AssertCompleted(context.ProcessClusterMapAsync(bucket, PlainBucketConfig(1, "default", PlainNode(0, kv: true))));

            Assert.False(bucket.Disposed);
            Assert.Empty(bucket.Nodes);
            Assert.True(Assert.Single(created).IsDead);
        }

        // The bucket closes while the reconcile creates its new node, before the node joins. Dispose does not take the
        // config lock, so only the check after the replace can close the node.
        [Fact]
        public async Task ProcessClusterMap_BucketDisposedWhileANewNodeIsCreated_DisposesTheNodeAndClearsTheBucket()
        {
            LateBucket bucket = null;
            var endPoint = new HostEndpointWithPort(PlainHost(0), 11210);
            var node = new Mock<IClusterNode>();
            node.SetupGet(n => n.EndPoint).Returns(endPoint);
            node.SetupGet(n => n.KeyEndPoints).Returns([endPoint]);
            var factory = BucketNodeFactory((_, _, _) =>
            {
                bucket!.Dispose();
                return node.Object;
            });
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(factory.Object));
            var initial = DockerConfig(1, PlainNode(0, kv: true));
            AddGlobalNodes(context, initial);
            context.UpdateClusterNodesConfig(initial);
            using var lateBucket = bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());

            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(1, "default", PlainNode(0, kv: true))));

            Assert.True(bucket.Disposed);
            Assert.Empty(bucket.Nodes);
            node.Verify(n => n.Dispose(), Times.Once);
        }

        // NCBC-4414. A factory error on a later node disposes the nodes created before it in the same reconcile.
        [Fact]
        public async Task ProcessClusterMap_FactoryThrowsForALaterNode_DisposesTheNodesItCreated()
        {
            var created = new List<IClusterNode>();
            var factory = BucketNodeFactory((endPoint, nodeAdapter, owner) =>
            {
                if (endPoint.Host == PlainHost(1))
                {
                    throw new InvalidOperationException("no pool");
                }

                var node = Owned(CreateGlobalNode(endPoint, nodeAdapter), owner);
                created.Add(node);
                return node;
            });
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(factory.Object));
            var initial = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true));
            AddGlobalNodes(context, initial);
            context.UpdateClusterNodesConfig(initial);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());

            await Assert.ThrowsAsync<InvalidOperationException>(() => AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(1, "default", PlainNode(0, kv: true), PlainNode(1, kv: true)))));

            Assert.Empty(bucket.Nodes);
            Assert.True(Assert.Single(created).IsDead);
        }

        private static IConnectionPool FailingPool(Exception error)
        {
            var pool = new Mock<IConnectionPool>();
            pool.Setup(x => x.InitializeAsync(It.IsAny<CancellationToken>())).ThrowsAsync(error);
            pool.Setup(x => x.GetConnections()).Returns([]);
            return pool.Object;
        }

        /// <summary>
        /// A context with a cluster node per map node and a bucket "default" that has no node yet. Its factory creates
        /// cluster nodes on mock pools and bucket nodes with the real factory on <paramref name="pool"/>, so a bucket
        /// node starts its first connect in the background.
        /// </summary>
        private sealed class RealBucketNodeFixture : IDisposable
        {
            public RealBucketNodeFixture(IConnectionPool pool, params NodesExt[] clusterNodes)
            {
                var poolFactory = new Mock<IConnectionPoolFactory>();
                poolFactory.Setup(x => x.Create(It.IsAny<ClusterNode>())).Returns(pool);
                ClusterNodeFactory nodeFactory = null;
                Factory = BucketNodeFactory((endPoint, nodeAdapter, owner) =>
                    nodeFactory!.CreateBucketNode(endPoint, nodeAdapter, owner));
                Context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                    PlainOptions(Factory.Object));
                nodeFactory = new ClusterNodeFactory(Context, poolFactory.Object, new Mock<ILogger<ClusterNode>>().Object,
                    new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                    new Mock<ISaslMechanismFactory>().Object, new Redactor(RedactionLevel.None), NoopRequestTracer.Instance,
                    new Mock<IOperationConfigurator>().Object);
                var initial = DockerConfig(1, clusterNodes.Length > 0 ? clusterNodes : [PlainNode(0, kv: true)]);
                AddGlobalNodes(Context, initial);
                Context.UpdateClusterNodesConfig(initial);
                Bucket = new LateBucket("default", Context, Task.CompletedTask, new AsyncCounter());
            }

            public Mock<IClusterNodeFactory> Factory { get; }

            public ClusterContext Context { get; }

            public LateBucket Bucket { get; }

            public void Dispose()
            {
                Bucket.Dispose();
                Context.Dispose();
            }
        }

        // Query reads the cluster nodes, so a host counts once whatever the open buckets.
        [Fact]
        public void GetRandomNodeForService_Query_PicksClusterNodesWhateverTheOpenBuckets()
        {
            using var context = new ClusterContext(new CancellationTokenSource(),
                new ClusterOptions().WithPasswordAuthentication("username", "password"));
            var clusterNodes = new[] { QueryNode("host0"), QueryNode("host1") };
            foreach (var node in clusterNodes)
            {
                context.AddNode(node);
            }

            foreach (var name in new[] { "a", "b", "c" })
            {
                var bucket = new LateBucket(name, context, Task.CompletedTask, new AsyncCounter());
                bucket.Nodes.Add(QueryNode("host0"));
                context.RegisterBucket(bucket);
            }

            var picks = Enumerable.Range(0, 1000).Select(_ => context.GetRandomNodeForService(ServiceType.Query)).ToList();

            Assert.All(picks, pick => Assert.Contains(clusterNodes, node => ReferenceEquals(node, pick)));
            Assert.InRange(picks.Count(pick => ReferenceEquals(pick, clusterNodes[0])), 350, 650);
        }

        private static IClusterNode QueryNode(string host)
        {
            var endPoint = new HostEndpointWithPort(host, 11210);
            return Mock.Of<IClusterNode>(node => node.EndPoint == endPoint && node.HasQuery &&
                node.KeyEndPoints == new List<HostEndpointWithPort> { endPoint });
        }

        // The rebootstrap creates a node for the fetch and disposes it after. The bucket apply makes the nodes of the
        // bucket.
        [Fact]
        public async Task BucketRebootstrapper_FetchesOnANewBucketNode()
        {
            var factory = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            var seed = new HostEndpointWithPort(PlainHost(0), 11210);
            var node = new Mock<IClusterNode>();
            node.SetupGet(x => x.EndPoint).Returns(seed);
            node.Setup(x => x.GetClusterMap(null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => PlainBucketConfig(5, "default", PlainNode(0, kv: true)));
            factory.Setup(f => f.CreateAndConnectAsync(seed, null, "default", It.IsAny<CancellationToken>()))
                .ReturnsAsync(node.Object);
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(factory.Object));
            var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            context.RegisterBucket(bucket);

            var hosts = context.ClusterOptions.ConnectionStringValue.GetBootstrapEndpoints(context.ClusterOptions.EnableTls).ToList();
            await new BucketRebootstrapper(context, factory.Object,
                    context.ServiceProvider.GetRequiredService<ILogger<ClusterContext>>(),
                    context.ServiceProvider.GetRequiredService<Redactor>())
                .ReloadAsync(bucket, hosts).WaitAsync(Deadline);

            Assert.True(Assert.Single(bucket.Configs).IgnoreRev);
            node.Verify(x => x.Dispose(), Times.Once);
            Assert.Empty(bucket.Nodes);
            Assert.Empty(context.Nodes);
        }

        #region DNS SRV rebootstrap

        // A DNS SRV record that no node of the cluster config has.
        private const string DnsOnlyHost = "10.1.0.99";

        // NCBC-4415. The first bootstrap picks the network once. The config of a rebootstrap has a first node with no
        // alternate address, and the rebootstrap keeps the external network.
        [Fact]
        public async Task DnsSrvRebootstrap_FirstNodeWithNoAlternateAddress_KeepsTheExternalNetwork()
        {
            var clusterConfig = DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true));
            var factory = RebootstrapFactory(() => clusterConfig, (_, _) =>
                Task.FromException<IClusterNode>(new SocketException((int)SocketError.ConnectionRefused)));
            using var context = DnsSrvContext(factory.Object, DockerHost(0));
            await context.BootstrapGlobalAsync().WaitAsync(Deadline);
            Assert.Equal(NetworkResolution.External, context.ClusterOptions.EffectiveNetworkResolution);
            clusterConfig = DockerConfig(2, PlainNode(0, kv: true), DockerNode(1, kv: true));

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.Equal(2ul, context.GlobalConfig.Rev);
            Assert.Equal(NetworkResolution.External, context.ClusterOptions.EffectiveNetworkResolution);
            Assert.Equal(NetworkResolution.External, context.GlobalConfig.NetworkResolution);
        }

        // NCBC-4415
        [Fact]
        public async Task DnsSrvRebootstrap_NoHostReturnsTheBucketConfig_KeepsTheBucketOpen()
        {
            var fetchNodes = new List<Mock<IClusterNode>>();
            var factory = RebootstrapFactory(RebootstrapClusterConfig, (endPoint, _) =>
                Task.FromResult(FetchNode(endPoint, fetchNodes, new Couchbase.Core.Exceptions.TemporaryFailureException())));
            using var context = DnsSrvContext(factory.Object, PlainHost(0));
            var bucket = new ForcedConfigBucket("default", context, PlainBucketConfig(5, "default"));
            context.RegisterBucket(bucket);

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.False(bucket.DisposeCalled);
            Assert.True(context.HasOpenBuckets);
            Assert.Equal(2, fetchNodes.Count);
            Assert.All(fetchNodes, node => node.Verify(x => x.Dispose(), Times.Once));
        }

        // NCBC-4415
        [Fact]
        public async Task DnsSrvRebootstrap_ConnectToTheFirstHostFails_FetchesTheBucketConfigFromTheNextHost()
        {
            var fetchNodes = new List<Mock<IClusterNode>>();
            var factory = RebootstrapFactory(RebootstrapClusterConfig, (endPoint, _) => endPoint.Host == PlainHost(0)
                ? Task.FromException<IClusterNode>(new SocketException((int)SocketError.ConnectionRefused))
                : Task.FromResult(FetchNode(endPoint, fetchNodes, PlainBucketConfig(6, "default"))));
            using var context = DnsSrvContext(factory.Object, PlainHost(0));
            var bucket = new ForcedConfigBucket("default", context, PlainBucketConfig(5, "default"));
            context.RegisterBucket(bucket);

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.Equal(6ul, bucket.CurrentConfig!.Rev);
            Assert.Equal(PlainHost(1), Assert.Single(fetchNodes).Object.EndPoint.Host);
        }

        // NCBC-4415. The bucket step tries the host that answered the cluster step first, then the other KV nodes of the
        // config it fetched. It skips a DNS SRV record that the config does not list.
        [Fact]
        public async Task DnsSrvRebootstrap_BucketStep_TriesTheAnsweringHostThenTheKvNodesOfTheConfig()
        {
            var connects = new ConcurrentQueue<string>();
            var factory = RebootstrapFactory(RebootstrapClusterConfig, (endPoint, _) =>
            {
                connects.Enqueue(endPoint.Host);
                return Task.FromException<IClusterNode>(new SocketException((int)SocketError.ConnectionRefused));
            });
            using var context = DnsSrvContext(factory.Object, DnsOnlyHost, PlainHost(1));
            context.RegisterBucket(new ForcedConfigBucket("default", context, PlainBucketConfig(5, "default")));

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.Equal([PlainHost(1), PlainHost(0)], connects);
        }

        // NCBC-4415. The node add of the cluster step waits for the config lock with the context token, meaning a
        // cancel of that token makes the add throw after the step stored the config. The bucket step then still uses
        // the KV nodes of that config and not the DNS SRV record, which the config does not list.
        [Fact]
        public async Task DnsSrvRebootstrap_NodeAddFailsAfterTheStore_ReloadsTheBucketFromTheKvNodesOfTheConfig()
        {
            var connects = new ConcurrentQueue<string>();
            using var tokenSource = new CancellationTokenSource();
            var factory = RebootstrapFactory(() =>
            {
                tokenSource.Cancel();
                return RebootstrapClusterConfig();
            }, (endPoint, _) =>
            {
                connects.Enqueue(endPoint.Host);
                return Task.FromException<IClusterNode>(new SocketException((int)SocketError.ConnectionRefused));
            });
            using var context = DnsSrvContext(factory.Object, [PlainHost(2)], null, tokenSource);
            context.RegisterBucket(new ForcedConfigBucket("default", context, PlainBucketConfig(5, "default")));

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.Equal(7ul, context.GlobalConfig.Rev);
            Assert.Equal([PlainHost(0), PlainHost(1)], connects);
        }

        // NCBC-4415. A host is good when the bucket stored the fetched config, or when the fetched config equals the one
        // the bucket holds. The bucket gets no apply of an equal config. A config that the bucket drops, as one with no
        // vBucket map, sends the step to the next host.
        [Theory]
        [InlineData("stored", 1, 6ul, 1)]
        [InlineData("equal", 1, 5ul, 0)]
        [InlineData("dropped", 2, 5ul, 2)]
        public async Task DnsSrvRebootstrap_HostResult_DecidesWhetherTheNextHostIsTried(string result, int expectedHosts,
            ulong expectedRev, int expectedApplies)
        {
            var fetchNodes = new List<Mock<IClusterNode>>();
            var served = result == "equal" ? 5ul : 6ul;
            var factory = RebootstrapFactory(RebootstrapClusterConfig, (endPoint, _) =>
                Task.FromResult(FetchNode(endPoint, fetchNodes, PlainBucketConfig(served, "default"))));
            using var context = DnsSrvContext(factory.Object, PlainHost(0));
            var bucket = new ForcedConfigBucket("default", context, PlainBucketConfig(5, "default"))
            {
                StoresConfigs = result != "dropped"
            };
            context.RegisterBucket(bucket);

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.Equal(expectedHosts, fetchNodes.Count);
            Assert.Equal(expectedRev, bucket.CurrentConfig!.Rev);
            Assert.Equal(expectedApplies, bucket.Applies);
            Assert.False(bucket.DisposeCalled);
        }

        // NCBC-4415
        [Fact]
        public async Task DnsSrvRebootstrap_NoHostReturnsTheConfigOfOneBucket_ReloadsTheOtherBucket()
        {
            var fetchNodes = new List<Mock<IClusterNode>>();
            var factory = RebootstrapFactory(RebootstrapClusterConfig, (endPoint, name) =>
                Task.FromResult(name == "broken"
                    ? FetchNode(endPoint, fetchNodes, new Couchbase.Core.Exceptions.TemporaryFailureException())
                    : FetchNode(endPoint, fetchNodes, PlainBucketConfig(6, name))));
            using var context = DnsSrvContext(factory.Object, PlainHost(0));
            var broken = new ForcedConfigBucket("broken", context, PlainBucketConfig(5, "broken"));
            var other = new ForcedConfigBucket("default", context, PlainBucketConfig(5, "default"));
            context.RegisterBucket(broken);
            context.RegisterBucket(other);

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.Equal(6ul, other.CurrentConfig!.Rev);
            Assert.False(broken.DisposeCalled);
            Assert.Equal(5ul, broken.CurrentConfig!.Rev);
        }

        // NCBC-4415. The bucket step fetches over KV only. KeyNotFound fails the host, and the step does not switch to
        // HTTP, which waits up to the 100 s of the HTTP client while no other rebootstrap can start.
        [Fact]
        public async Task DnsSrvRebootstrap_KeyNotFoundFromAHost_FetchesFromTheNextHostWithNoHttpFetch()
        {
            var fetchNodes = new List<Mock<IClusterNode>>();
            var factory = RebootstrapFactory(RebootstrapClusterConfig, (endPoint, _) =>
                Task.FromResult(endPoint.Host == PlainHost(0)
                    ? FetchNode(endPoint, fetchNodes, new DocumentNotFoundException())
                    : FetchNode(endPoint, fetchNodes, PlainBucketConfig(6, "default"))));
            var httpMap = new Mock<HttpClusterMapBase>();
            using var context = DnsSrvContext(factory.Object, PlainHost(0), httpMap.Object);
            var bucket = new ForcedConfigBucket("default", context, PlainBucketConfig(5, "default"));
            context.RegisterBucket(bucket);

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.Equal(6ul, bucket.CurrentConfig!.Rev);
            httpMap.Verify(x => x.GetClusterMapAsync(It.IsAny<string>(), It.IsAny<HostEndpoint>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        // NCBC-4415. Only a Couchbase bucket is reloaded. A Memcached bucket keeps its config and its nodes.
        [Fact]
        public async Task DnsSrvRebootstrap_MemcachedBucket_IsNotFetched()
        {
            var connects = new ConcurrentQueue<string>();
            var factory = RebootstrapFactory(RebootstrapClusterConfig, (endPoint, name) =>
            {
                connects.Enqueue(name);
                return Task.FromException<IClusterNode>(new SocketException((int)SocketError.ConnectionRefused));
            });
            using var context = DnsSrvContext(factory.Object, PlainHost(0));
            var bucket = new ForcedConfigBucket("memcached", context, PlainBucketConfig(5, "memcached"), BucketType.Memcached);
            context.RegisterBucket(bucket);

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.Empty(connects);
            Assert.False(bucket.DisposeCalled);
        }

        // NCBC-4415. A server before 6.5 has no cluster config. The rebootstrap reloads the bucket from the DNS SRV records.
        [Fact]
        public async Task DnsSrvRebootstrap_NoClusterConfig_ReloadsTheBucketFromTheDnsSrvRecords()
        {
            var seed = new Mock<IClusterNode>();
            seed.SetupAllProperties();
            seed.Setup(node => node.EndPoint).Returns(new HostEndpointWithPort(DnsOnlyHost, 11210));
            seed.Setup(node => node.GetClusterMap(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new CouchbaseException(new KeyValueErrorContext { Status = ResponseStatus.BucketNotConnected }));
            var fetchNodes = new List<Mock<IClusterNode>>();
            var factory = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            factory.Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(seed.Object);
            factory.Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>(),
                    It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((HostEndpointWithPort endPoint, NodeAdapter _, string _, CancellationToken _) =>
                    Task.FromResult(FetchNode(endPoint, fetchNodes, PlainBucketConfig(6, "default"))));
            using var context = DnsSrvContext(factory.Object, DnsOnlyHost);
            var bucket = new ForcedConfigBucket("default", context, PlainBucketConfig(5, "default"));
            context.RegisterBucket(bucket);

            context.SignalConfigRefreshFailed();
            await context.LastRebootstrap.WaitAsync(Deadline);

            Assert.Null(context.GlobalConfig);
            Assert.Equal(6ul, bucket.CurrentConfig!.Rev);
            var fetchNode = Assert.Single(fetchNodes);
            Assert.Equal(new HostEndpointWithPort(DnsOnlyHost, 11210), fetchNode.Object.EndPoint);
            fetchNode.Verify(x => x.Dispose(), Times.Once);
            Assert.False(bucket.DisposeCalled);
        }

        /// <summary>
        /// The cluster config of a rebootstrap, with two KV nodes on the default network.
        /// </summary>
        private static BucketConfig RebootstrapClusterConfig() => DockerConfig(7, PlainNode(0, kv: true), PlainNode(1, kv: true));

        /// <summary>
        /// A context with a DNS SRV connection string, on a clock that does not move. Each DNS SRV lookup returns the
        /// record, or the two records, with the default KV port.
        /// </summary>
        private static ClusterContext DnsSrvContext(IClusterNodeFactory factory, string record, string secondRecord) =>
            DnsSrvContext(factory, [record, secondRecord], null);

        private static ClusterContext DnsSrvContext(IClusterNodeFactory factory, string record,
            HttpClusterMapBase httpMap = null) =>
            DnsSrvContext(factory, [record], httpMap);

        private static ClusterContext DnsSrvContext(IClusterNodeFactory factory, string[] records,
            HttpClusterMapBase httpMap, CancellationTokenSource tokenSource = null)
        {
            var hosts = records.Select(record => new HostEndpoint(record, 11210)).ToList();
            var dnsResolver = new Mock<IDnsResolver>();
            dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(hosts);
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService(dnsResolver.Object);
            options.AddClusterService(factory);
            options.AddClusterService<TimeProvider>(new FakeTimeProvider());
            if (httpMap is not null)
            {
                options.AddClusterService(Mock.Of<IHttpClusterMapFactory>(f => f.Create(It.IsAny<ClusterContext>()) == httpMap));
            }

            options.ConnectionStringValue = new ConnectionString(ConnectionString.Parse("couchbase://example.com"), hosts,
                isDnsSrv: true, new Uri("couchbase://example.com"));
            return new ClusterContext(Mock.Of<ICluster>(), tokenSource ?? new CancellationTokenSource(), options);
        }

        /// <summary>
        /// A strict factory. A cluster connect to <see cref="DnsOnlyHost"/> is refused, and a cluster connect to any
        /// other host returns a seed that serves the config of <paramref name="clusterConfig"/> at that time. A bucket
        /// node connect runs <paramref name="connectBucketNode"/> with the endpoint and the bucket name.
        /// </summary>
        private static Mock<IClusterNodeFactory> RebootstrapFactory(Func<BucketConfig> clusterConfig,
            Func<HostEndpointWithPort, string, Task<IClusterNode>> connectBucketNode)
        {
            var factory = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            factory.Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .Returns((HostEndpointWithPort endPoint, CancellationToken _) => endPoint.Host == DnsOnlyHost
                    ? Task.FromException<IClusterNode>(new SocketException((int)SocketError.ConnectionRefused))
                    : Task.FromResult(SeedNode(endPoint, clusterConfig()).Object));
            factory.Setup(f => f.CreateClusterNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>()))
                .Returns((HostEndpointWithPort endPoint, NodeAdapter nodeAdapter) => CreateGlobalNode(endPoint, nodeAdapter));
            factory.Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>(),
                    It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((HostEndpointWithPort endPoint, NodeAdapter _, string name, CancellationToken _) =>
                    connectBucketNode(endPoint, name));
            return factory;
        }

        /// <summary>
        /// A connected bucket node whose config fetch returns the config or throws the exception.
        /// </summary>
        private static IClusterNode FetchNode(HostEndpointWithPort endPoint, List<Mock<IClusterNode>> created, object fetch)
        {
            var node = new Mock<IClusterNode>();
            node.SetupGet(x => x.EndPoint).Returns(endPoint);
            var setup = node.Setup(x => x.GetClusterMap(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()));
            if (fetch is Exception exception)
            {
                setup.ThrowsAsync(exception);
            }
            else
            {
                setup.ReturnsAsync((BucketConfig)fetch);
            }

            lock (created)
            {
                created.Add(node);
            }

            return node.Object;
        }

        /// <summary>
        /// A bucket whose apply stores a config that differs from the current one, like a Couchbase bucket, or drops
        /// every config, like a Couchbase bucket drops a config with no vBucket map.
        /// </summary>
        private sealed class ForcedConfigBucket : BucketBase
        {
            public ForcedConfigBucket(string name, ClusterContext context, BucketConfig config,
                BucketType bucketType = BucketType.Couchbase)
                : base(name, context,
                    new Mock<IScopeFactory>().Object,
                    new Mock<IRetryOrchestrator>().Object,
                    new Mock<ILogger>().Object,
                    new Redactor(RedactionLevel.None),
                    new Mock<IBootstrapperFactory>().Object,
                    NoopRequestTracer.Instance,
                    new Mock<IOperationConfigurator>().Object,
                    new BestEffortRetryStrategy(),
                    config)
            {
                BucketType = bucketType;
            }

            public bool StoresConfigs { get; set; } = true;

            public bool DisposeCalled { get; private set; }

            public int Applies { get; private set; }

            [Obsolete("The View service has been deprecated; overridden only to satisfy the base type.")]
            public override IViewIndexManager ViewIndexes => throw new NotImplementedException();

            public override ICouchbaseCollectionManager Collections => throw new NotImplementedException();

            public override IScope Scope(string scopeName) => throw new NotImplementedException();

            [Obsolete("The View service has been deprecated; overridden only to satisfy the base type.")]
            public override Task<IViewResult<TKey, TValue>> ViewQueryAsync<TKey, TValue>(string designDocument,
                string viewName, ViewOptions options = null) => throw new NotImplementedException();

            public override Task ForceConfigUpdateAsync() => throw new NotImplementedException();

            internal override Task<ResponseStatus> SendAsync(IOperation op, CancellationTokenPair token = default) =>
                throw new NotImplementedException();

            internal override Task BootstrapAsync(IClusterNode bootstrapNode) => Task.CompletedTask;

            public override Task ConfigUpdatedAsync(BucketConfig newConfig)
            {
                Applies++;
                if (StoresConfigs && newConfig.HasConfigChanges(CurrentConfig, Name))
                {
                    ConfigSnapshot = new ConfigSnapshot(newConfig, null);
                }

                return Task.CompletedTask;
            }

            public override void Dispose()
            {
                DisposeCalled = true;
                base.Dispose();
            }
        }

        #endregion

        /// <summary>
        /// A strict factory that creates cluster nodes at once and bucket nodes with <paramref name="createBucketNode"/>.
        /// </summary>
        private static Mock<IClusterNodeFactory> BucketNodeFactory(
            Func<HostEndpointWithPort, NodeAdapter, IBucket, IClusterNode> createBucketNode)
        {
            var factory = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            factory.Setup(f => f.CreateClusterNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>()))
                .Returns((HostEndpointWithPort endPoint, NodeAdapter nodeAdapter) => CreateGlobalNode(endPoint, nodeAdapter));
            factory.Setup(f => f.CreateBucketNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>(),
                    It.Is<IBucket>(b => b.Name == "default")))
                .Returns(createBucketNode);
            return factory;
        }

        /// <summary>
        /// The node with its owner set, as the factory returns a bucket node.
        /// </summary>
        private static IClusterNode Owned(IClusterNode node, IBucket owner)
        {
            node.Owner = owner;
            return node;
        }

        private static BucketConfig ClusterRunBucketConfig(ulong rev)
        {
            var config = ClusterRunConfig(rev, "default");
            config.VBucketServerMap = new VBucketServerMapDto
            {
                HashAlgorithm = "CRC",
                NumReplicas = 1,
                ServerList = ["127.0.0.1:12000", "127.0.0.1:12002"],
                VBucketMap = [[0, 1], [1, 0]]
            };
            return config;
        }

        private static string DockerHost(int index) => $"172.18.0.{index + 2}";

        private static int DockerKvPort(int index) => 32010 + 100 * index;

        private static NodesExt DockerNode(int index, bool kv = false, bool query = false, bool search = false)
        {
            var portBase = 32000 + 100 * index;
            return new NodesExt
            {
                Hostname = DockerHost(index),
                Services = new Services
                {
                    Mgmt = 8091, Kv = kv ? 11210 : 0, N1Ql = query ? 8093 : 0, Fts = search ? 8094 : 0
                },
                AlternateAddresses = new Dictionary<string, ExternalAddressesConfig>
                {
                    [NetworkResolution.External] = new()
                    {
                        Hostname = "localhost",
                        Ports = new Services
                        {
                            Mgmt = portBase + 91,
                            Kv = kv ? DockerKvPort(index) : 0,
                            N1Ql = query ? portBase + 93 : 0,
                            Fts = search ? portBase + 94 : 0
                        }
                    }
                }
            };
        }

        private static BucketConfig DockerConfig(ulong rev, params NodesExt[] nodes)
        {
            var config = new BucketConfig { Rev = rev, NodesExt = nodes.ToList() };
            config.OnDeserialized();
            return config;
        }

        /// <summary>
        /// Two K/V nodes, a query node and a search node, all on 127.0.0.1 with their own ports.
        /// </summary>
        private static BucketConfig ClusterRunConfig(ulong rev, string name)
        {
            NodesExt[] nodes =
            [
                ClusterRunNode(0, kv: true), ClusterRunNode(1, kv: true),
                ClusterRunNode(2, query: true), ClusterRunNode(3, search: true)
            ];
            var config = DockerConfig(rev, nodes);
            config.Name = name;

            // With no alternate address, a bucket map node keeps its K/V port only if nodes lists it.
            config.Nodes = nodes.Where(node => node.Services.Kv > 0)
                .Select(node => new Node { Hostname = $"{node.Hostname}:{node.Services.Mgmt}" })
                .ToList();
            return config;
        }

        private static NodesExt ClusterRunNode(int index, bool kv = false, bool query = false, bool search = false) =>
            new()
            {
                Hostname = "127.0.0.1",
                Services = new Services
                {
                    Mgmt = 9000 + index,
                    Kv = kv ? 12000 + 2 * index : 0,
                    N1Ql = query ? 9499 - index : 0,
                    Fts = search ? 9200 + index : 0
                }
            };

        private static ClusterOptions DockerOptions(IClusterNodeFactory nodeFactory)
        {
            var options = new ClusterOptions().WithConnectionString($"couchbase://localhost:{DockerKvPort(0)}")
                .WithPasswordAuthentication("username", "password");
            options.NetworkResolution = NetworkResolution.External;
            options.AddClusterService(nodeFactory);
            return options;
        }

        private static Mock<IClusterNode> SeedNode(HostEndpointWithPort endPoint, BucketConfig config)
        {
            var seed = new Mock<IClusterNode>();
            seed.SetupAllProperties();
            seed.Setup(node => node.EndPoint).Returns(endPoint);
            seed.Setup(node => node.GetClusterMap(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(config);
            return seed;
        }

        /// <summary>
        /// A strict factory. A cluster node joins at once, and <paramref name="onClusterNode"/> runs while the reconcile
        /// creates it, so a test can apply another config in the middle of a reconcile.
        /// </summary>
        private static IClusterNodeFactory NodeFactory(List<IClusterNode> created, IClusterNode seed = null,
            Action<HostEndpointWithPort> onClusterNode = null)
        {
            var factory = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            if (seed != null)
            {
                factory.Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(seed);
            }

            Task<IClusterNode> Create(HostEndpointWithPort endPoint, NodeAdapter nodeAdapter, List<IClusterNode> list)
            {
                var node = CreateGlobalNode(endPoint, nodeAdapter);
                list.Add(node);
                return Task.FromResult(node);
            }

            factory.Setup(f => f.CreateClusterNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>()))
                .Returns((HostEndpointWithPort endPoint, NodeAdapter nodeAdapter) =>
                {
                    onClusterNode?.Invoke(endPoint);
                    var node = CreateGlobalNode(endPoint, nodeAdapter);
                    created.Add(node);
                    return node;
                });

            // Bucket nodes do not go in created, which counts the nodes with no bucket.
            var bucketNodes = new List<IClusterNode>();
            factory.Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>(),
                    It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((HostEndpointWithPort endPoint, NodeAdapter nodeAdapter, string _, CancellationToken _) =>
                    Create(endPoint, nodeAdapter, bucketNodes));
            factory.Setup(f => f.CreateBucketNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>(),
                    It.IsAny<IBucket>()))
                .Returns((HostEndpointWithPort endPoint, NodeAdapter nodeAdapter, IBucket owner) =>
                    Owned(Create(endPoint, nodeAdapter, bucketNodes).Result, owner));
            return factory.Object;
        }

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

        private static async Task<IClusterNode> CreateAfterAsync(Task gate, HostEndpointWithPort endPoint,
            NodeAdapter nodeAdapter, List<IClusterNode> created)
        {
            await gate.ConfigureAwait(false);
            var node = CreateGlobalNode(endPoint, nodeAdapter);
            created.Add(node);
            return node;
        }

        private static List<IClusterNode> AddGlobalNodes(ClusterContext context, BucketConfig config,
            Func<HostEndpointWithPort, IConnectionPool> connectionPools = null)
        {
            context.GlobalConfig = config;
            var nodes = config.GetNodes()
                .Select(nodeAdapter =>
                {
                    var endPoint = HostEndpointWithPort.Create(nodeAdapter, context.ClusterOptions);
                    return CreateGlobalNode(endPoint, nodeAdapter, connectionPools?.Invoke(endPoint));
                })
                .ToList();
            nodes.ForEach(context.AddNode);
            return nodes;
        }

        /// <summary>
        /// Asserts one node per map node, at the endpoint of that map node and with its adapter.
        /// </summary>
        private static void AssertNodePerMapNode(ClusterContext context, BucketConfig config)
        {
            var expected = config.GetNodes()
                .Select(nodeAdapter => (Host: nodeAdapter.CanonicalHostname,
                    EndPoint: HostEndpointWithPort.Create(nodeAdapter, context.ClusterOptions)))
                .OrderBy(node => node.Host, StringComparer.Ordinal)
                .ToList();
            var actual = context.Nodes
                .Select(node => (Host: node.NodesAdapter?.CanonicalHostname, node.EndPoint))
                .OrderBy(node => node.Host, StringComparer.Ordinal)
                .ToList();
            Assert.Equal(expected, actual);
        }

        /// <summary>
        /// Every dependency is a mock that completes at once, so the call must be complete when it returns.
        /// This bounds the await with no clock.
        /// </summary>
        private static Task AssertCompleted(Task task)
        {
            Assert.True(task.IsCompleted, "The call waits on something that no mock completes.");
            return task;
        }

        #endregion

        #region Nodes added during Dispose (NCBC-4423)

        // Dispose does not take the config lock, so it can run in the middle of a reconcile. The node created in that
        // window is disposed, and no node is created after it.
        [Fact]
        public async Task Reconcile_ContextDisposedWhileItCreatesANode_LeavesNoLiveNode()
        {
            var created = new List<IClusterNode>();
            ClusterContext context = null;
            var options = PlainOptions(NodeFactory(created, onClusterNode: _ => context.Dispose()));
            using var ownedContext = context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(1, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(2, kv: true))));

            Assert.Empty(context.Nodes);
            var node = Assert.Single(created);
            Assert.True(node.IsDead);
        }

        // A config apply that waited for the config lock while the context was disposed creates no node.
        [Fact]
        public async Task Reconcile_AfterDispose_CreatesNoNode()
        {
            var created = new List<IClusterNode>();
            var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            context.Dispose();

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true))));

            Assert.Empty(context.Nodes);
            Assert.Empty(created);
        }

        // The bootstrap can reach the config lock after Dispose. The seed then stays out of the list and is closed.
        [Fact]
        public async Task AddBootstrapNodes_AfterDispose_ClosesTheSeedAndAddsNoNode()
        {
            var config = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true));
            var seed = SeedNode(new HostEndpointWithPort(PlainHost(0), 11210), config);
            var created = new List<IClusterNode>();
            var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            context.UpdateClusterNodesConfig(config);
            context.Dispose();

            await AssertCompleted(context.AddBootstrapNodesAsync(seed.Object, CancellationToken.None));

            Assert.Empty(context.Nodes);
            Assert.Empty(created);
            seed.Verify(node => node.Dispose(), Times.Once);
        }

        // The add reads the endpoint of the node for its log line, so the dispose here lands after the check that comes
        // before the add and before the add itself. The check after the add finds the node.
        [Fact]
        public async Task Reconcile_ContextDisposedDuringTheAdd_DisposesTheNode()
        {
            ClusterContext context = null;
            var nodes = new List<Mock<IClusterNode>>();
            var factory = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            factory.Setup(f => f.CreateClusterNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>()))
                .Returns((HostEndpointWithPort endPoint, NodeAdapter nodeAdapter) =>
                {
                    var node = NodeThatDisposesOnAdd(endPoint, () => context.Dispose(), armedAtOnce: true, out _);
                    node.SetupGet(n => n.NodesAdapter).Returns(nodeAdapter);
                    nodes.Add(node);
                    return node.Object;
                });
            using var ownedContext = context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(factory.Object));

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true))));

            Assert.Empty(context.Nodes);
            var node = Assert.Single(nodes);
            node.Verify(n => n.Dispose(), Times.Once);
        }

        [Fact]
        public async Task AddBootstrapNodes_ContextDisposedDuringTheSeedAdd_DisposesTheSeedOnce()
        {
            var config = DockerConfig(1, PlainNode(0, kv: true));
            ClusterContext context = null;
            var seed = NodeThatDisposesOnAdd(new HostEndpointWithPort(PlainHost(0), 11210), () => context.Dispose(),
                armedAtOnce: false, out var arm);
            seed.SetupSet(n => n.NodesAdapter = It.IsAny<NodeAdapter>()).Callback(arm);
            context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory([])));
            context.UpdateClusterNodesConfig(config);

            await AssertCompleted(context.AddBootstrapNodesAsync(seed.Object, CancellationToken.None));

            Assert.Empty(context.Nodes);
            seed.Verify(node => node.Dispose(), Times.Once);
        }

        /// <summary>
        /// A node that runs <paramref name="dispose"/> at the first read of its endpoint once it is armed. A seed is
        /// read before its add, so <paramref name="arm"/> arms it when its adapter is set.
        /// </summary>
        private static Mock<IClusterNode> NodeThatDisposesOnAdd(HostEndpointWithPort endPoint, Action dispose,
            bool armedAtOnce, out Action arm)
        {
            var armed = armedAtOnce;
            var fired = false;
            var node = new Mock<IClusterNode>();
            node.SetupGet(n => n.KeyEndPoints).Returns([]);
            node.SetupGet(n => n.HasKv).Returns(true);
            node.SetupGet(n => n.EndPoint).Returns(() =>
            {
                if (armed && !fired)
                {
                    fired = true;
                    dispose();
                }

                return endPoint;
            });
            arm = () => armed = true;
            return node;
        }

        // Dispose can run while the seed fetches the config. The seed is connected, so the bootstrap closes it.
        [Fact]
        public async Task BootstrapGlobal_ContextDisposedDuringTheSeedFetch_ClosesTheSeed()
        {
            var config = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true));
            ClusterContext context = null;
            var seed = new Mock<IClusterNode>();
            seed.SetupAllProperties();
            seed.Setup(node => node.EndPoint).Returns(new HostEndpointWithPort(PlainHost(0), 11210));
            seed.Setup(node => node.GetClusterMap(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    context.Dispose();
                    return Task.FromResult(config);
                });
            var created = new List<IClusterNode>();
            var options = PlainOptions(NodeFactory(created, seed.Object));
            options.EnableDnsSrvResolution = false;
            context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);

            await AssertCompleted(context.BootstrapGlobalAsync());

            seed.Verify(node => node.Dispose(), Times.Once);
            Assert.Empty(context.Nodes);
            Assert.Empty(created);
        }

        #endregion

        #region One cluster reconcile (NCBC-4423)

        // The cluster config apply, the bucket config apply and a reconcile that a newer view overtakes all end at the
        // node list of the newest config.
        [Theory]
        [InlineData("cluster")]
        [InlineData("bucket")]
        [InlineData("overtaken")]
        public async Task Reconcile_EveryCallSite_GivesTheNodesOfTheView(string callSite)
        {
            var created = new List<IClusterNode>();
            LateBucket bucket = null;
            Task bucketUpdate = null;
            var waitedForTheLock = false;
            ClusterContext context = null;
            using var ownedContext = context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created, onClusterNode: endPoint =>
                {
                    // The newer bucket config becomes the view while the reconcile creates node 4, as from another
                    // thread. The reconcile then starts over against it.
                    if (endPoint.Host == PlainHost(4) && bucketUpdate is null)
                    {
                        bucketUpdate = context.ProcessClusterMapAsync(bucket, PlainBucketConfig(3, "default",
                            PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(3, query: true)));
                        waitedForTheLock = !bucketUpdate.IsCompleted;
                    }
                })));
            var initial = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(2, query: true));
            AddGlobalNodes(context, initial);
            context.UpdateClusterNodesConfig(initial);
            using var lateBucket = bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());

            switch (callSite)
            {
                case "cluster":
                    await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(2, PlainNode(0, kv: true),
                        PlainNode(1, kv: true), PlainNode(3, query: true))));
                    break;
                case "bucket":
                    await AssertCompleted(context.ProcessClusterMapAsync(bucket, PlainBucketConfig(2, "default",
                        PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(3, query: true))));
                    break;
                default:
                    await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(2, PlainNode(0, kv: true),
                        PlainNode(1, kv: true), PlainNode(2, query: true), PlainNode(4, query: true))));
                    await bucketUpdate.WaitAsync(Deadline);
                    Assert.True(waitedForTheLock);
                    break;
            }

            Assert.Equal([PlainHost(0), PlainHost(1), PlainHost(3)],
                context.Nodes.Select(node => node.EndPoint.Host).OrderBy(host => host, StringComparer.Ordinal));
            var query = Assert.Single(created, node => node.EndPoint.Host == PlainHost(3));
            Assert.Null(query.Owner);
        }

        // A cluster node joins at once whatever its connect does, so the reconcile of the view at rev 2 is done after
        // one apply. A copy of that bucket config fetched again, or a cluster config at rev 2, creates no node.
        [Theory]
        [InlineData("bucket")]
        [InlineData("cluster")]
        public async Task Reconcile_ConfigAtTheRevisionOfAReconciledView_CreatesNoNodeAgain(string retry)
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            var initial = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true));
            AddGlobalNodes(context, initial);
            context.UpdateClusterNodesConfig(initial);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            NodesExt[] WithQuery() => [PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(3, query: true)];

            await AssertCompleted(context.ProcessClusterMapAsync(bucket, PlainBucketConfig(2, "default", WithQuery())));
            var query = Assert.Single(context.Nodes, node => node.EndPoint.Host == PlainHost(3));

            await AssertCompleted(retry == "bucket"
                ? context.ProcessClusterMapAsync(bucket, PlainBucketConfig(2, "default", WithQuery()))
                : context.ConfigUpdatedAsync(DockerConfig(2, WithQuery())));

            Assert.Same(query, Assert.Single(context.Nodes, node => node.EndPoint.Host == PlainHost(3)));
            Assert.Single(created);
        }

        // The view at rev 2 is reconciled. While a cluster config at rev 3 removes its query node and creates another,
        // the same rev 2 config applies again. The reconciled view needs no node match, so it does not wait for the lock.
        [Fact]
        public async Task ProcessClusterMap_SameConfigAsAReconciledView_DoesNotWaitForTheLock()
        {
            var created = new List<IClusterNode>();
            LateBucket bucket = null;
            BucketConfig reconciled = null;
            Task again = null;
            var completedAtOnce = false;
            ClusterContext context = null;
            using var ownedContext = context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created, onClusterNode: endPoint =>
                {
                    if (endPoint.Host == PlainHost(4) && again is null)
                    {
                        again = context.ProcessClusterMapAsync(bucket, reconciled);
                        completedAtOnce = again.IsCompleted;
                    }
                })));
            var initial = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true));
            AddGlobalNodes(context, initial);
            context.UpdateClusterNodesConfig(initial);
            using var lateBucket = bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            reconciled = PlainBucketConfig(2, "default", PlainNode(0, kv: true), PlainNode(1, kv: true),
                PlainNode(3, query: true));
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, reconciled));

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(3, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(4, query: true))));
            await again.WaitAsync(Deadline);

            Assert.True(completedAtOnce);
        }

        // NCBC-2422. A bucket config lists a joining KV node in nodesExt before its nodes list holds it. The bucket
        // map drops that entry, but the host already runs KV for the cluster.
        [Fact]
        public async Task ProcessClusterMap_KvNodeMissingFromNodes_GetsAClusterKvNodeWithNoOwner()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            var initial = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true));
            AddGlobalNodes(context, initial);
            context.UpdateClusterNodesConfig(initial);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            var joining = PlainBucketConfig(2, "default", PlainNode(0, kv: true), PlainNode(1, kv: true),
                PlainNode(2, kv: true));
            joining.Nodes.RemoveAt(2);

            await AssertCompleted(context.ProcessClusterMapAsync(bucket, joining));

            Assert.DoesNotContain(joining.GetNodes(), nodeAdapter => nodeAdapter.Hostname == PlainHost(2));
            var node = Assert.Single(created);
            Assert.Equal(new HostEndpointWithPort(PlainHost(2), 11210), node.EndPoint);
            Assert.True(node.HasKv);
            Assert.Null(node.Owner);
            Assert.Single(context.Nodes, clusterNode => clusterNode.EndPoint.Host == PlainHost(2));
            Assert.Equal(11210, joining.NodesExt[2].Services.Kv);
        }

        // During a rebalance configs arrive many times per second. A cluster config at or below the view returns
        // before it builds a node list, so the empty config here does not throw.
        [Theory]
        [InlineData(6UL)]
        [InlineData(7UL)]
        public async Task ConfigUpdated_ClusterConfigAtOrBelowTheView_BuildsNoNodeListAndChangesNoNode(ulong rev)
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            var initial = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true));
            AddGlobalNodes(context, initial);
            context.UpdateClusterNodesConfig(initial);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(7, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));
            var nodes = context.Nodes.ToList();

            var stale = DockerConfig(rev);
            Assert.Throws<ServiceMissingException>(() => stale.GetClusterNodes());
            await AssertCompleted(context.ConfigUpdatedAsync(stale));

            Assert.Same(stale, context.GlobalConfig);
            Assert.Equal(nodes, context.Nodes);
            Assert.Empty(created);
        }

        // A bucket config at or below the view runs no cluster reconcile, so it takes no lock and creates no node with
        // no owner, also when it lists a node that the view lacks.
        [Theory]
        [InlineData(4UL)]
        [InlineData(5UL)]
        public async Task ProcessClusterMap_BucketConfigAtOrBelowTheView_TakesNoLockAndChangesNoNodeWithNoOwner(ulong rev)
        {
            var created = new List<IClusterNode>();
            LateBucket bucket = null;
            Task lagging = null;
            (bool Completed, bool HasNode3, int NodeCount, int Created) seen = default;
            ClusterContext context = null;
            using var ownedContext = context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created, onClusterNode: endPoint =>
                {
                    // The cluster config holds the config lock while the reconcile creates node 4.
                    if (endPoint.Host == PlainHost(4) && lagging is null)
                    {
                        lagging = context.ProcessClusterMapAsync(bucket, PlainBucketConfig(rev, "default",
                            PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(3, query: true)));
                        seen = (lagging.IsCompleted, context.Nodes.Any(node => node.EndPoint.Host == PlainHost(3)),
                            context.Nodes.Count, created.Count);
                    }
                })));
            var initial = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true));
            AddGlobalNodes(context, initial);
            context.UpdateClusterNodesConfig(initial);
            using var lateBucket = bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(5, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));
            var nodeCount = context.Nodes.Count;

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(9, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(4, query: true))));

            Assert.NotNull(lagging);
            await AssertCompleted(lagging);
            Assert.Equal((true, false, nodeCount, 0), seen);
        }

        #endregion

        #region Nodes with no owner (NCBC-4423)

        // No bucket owns a node with no K/V service. Once buckets own every K/V node no cluster config arrives, so the
        // bucket configs must remove it.
        [Fact]
        public async Task ProcessClusterMap_Node_With_No_Kv_Left_The_Map_Is_Removed()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created)));
            var nodes = AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, query: true)));
            var query = nodes.Single(node => node.HasQuery);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                BucketDockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, query: true))));

            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                BucketDockerConfig(2, DockerNode(0, kv: true), DockerNode(1, kv: true))));

            Assert.DoesNotContain(context.Nodes, node => ReferenceEquals(node, query));
            Assert.Throws<ServiceNotAvailableException>(() => context.GetRandomNodeForService(ServiceType.Query));
            Assert.Empty(created);
        }

        // The second bucket lags, so its older config still lists the query node that a newer config removed.
        [Fact]
        public async Task ProcessClusterMap_Lagging_Bucket_Creates_No_Node_With_No_Kv_And_Takes_No_Lock()
        {
            var created = new List<IClusterNode>();
            LateBucket lagging = null;
            Task laggingUpdate = null;
            (bool Completed, bool HasQuery, int NodeCount, int Created) seen = default;
            NodesExt[] WithQuery() => [DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, query: true)];
            ClusterContext context = null;
            using var ownedContext = context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created, onClusterNode: _ =>
                {
                    // The cluster config holds the config lock while the reconcile creates the new search node, the
                    // only node it creates.
                    if (laggingUpdate is null && lagging is not null)
                    {
                        laggingUpdate = context.ProcessClusterMapAsync(lagging,
                            BucketDockerConfig(2, WithQuery(), "lagging"));
                        seen = (laggingUpdate.IsCompleted, context.Nodes.Any(node => node.HasQuery), context.Nodes.Count,
                            created.Count);
                    }
                })));
            AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, query: true)));
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            using var laggingBucket = lagging = new LateBucket("lagging", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, BucketDockerConfig(1, WithQuery())));
            await AssertCompleted(context.ProcessClusterMapAsync(lagging, BucketDockerConfig(1, WithQuery(), "lagging")));
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                BucketDockerConfig(3, DockerNode(0, kv: true), DockerNode(1, kv: true))));
            Assert.DoesNotContain(context.Nodes, node => node.HasQuery);
            var nodeCount = context.Nodes.Count;
            var createdCount = created.Count;

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(4, DockerNode(0, kv: true),
                DockerNode(1, kv: true), DockerNode(3, search: true))));

            Assert.NotNull(laggingUpdate);
            await AssertCompleted(laggingUpdate);
            Assert.Equal((true, false, nodeCount, createdCount), seen);
        }

        [Fact]
        public async Task ProcessClusterMap_Bucket_Config_Older_Than_Cluster_Config_Keeps_Its_New_Node()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created)));
            AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true)));
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                BucketDockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true))));

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(5, DockerNode(0, kv: true),
                DockerNode(1, kv: true), DockerNode(2, query: true))));
            var query = Assert.Single(created);
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                BucketDockerConfig(4, DockerNode(0, kv: true), DockerNode(1, kv: true))));

            Assert.Contains(context.Nodes, node => ReferenceEquals(node, query));
            Assert.Same(query, context.GetRandomNodeForService(ServiceType.Query));
        }

        // The cluster config trails the bucket config by a few revisions. It is still the newest cluster config.
        [Fact]
        public async Task ConfigUpdated_Cluster_Config_Older_Than_A_Bucket_Config_Becomes_GlobalConfig_And_Changes_No_Node()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created)));
            AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, query: true)));
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            var bucketConfig = BucketDockerConfig(5, DockerNode(0, kv: true), DockerNode(1, kv: true));
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, bucketConfig));
            Assert.DoesNotContain(context.Nodes, node => node.HasQuery);
            var nodes = context.Nodes.ToList();

            var older = DockerConfig(4, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, query: true),
                DockerNode(3, search: true));
            await AssertCompleted(context.ConfigUpdatedAsync(older));

            Assert.Same(older, context.GlobalConfig);
            Assert.Same(bucketConfig, context.ClusterNodesConfig);
            Assert.Equal(nodes, context.Nodes.ToList());
            Assert.Empty(created);

            var equal = DockerConfig(5, DockerNode(0, kv: true), DockerNode(1, kv: true));
            await AssertCompleted(context.ConfigUpdatedAsync(equal));

            Assert.Same(equal, context.GlobalConfig);
        }

        [Theory]
        [InlineData(3UL)]
        [InlineData(4UL)]
        public async Task ConfigUpdated_Cluster_Config_Not_Newer_Than_GlobalConfig_Changes_Nothing(ulong rev)
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created)));
            AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true)));
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            var bucketConfig = BucketDockerConfig(5, DockerNode(0, kv: true), DockerNode(1, kv: true));
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, bucketConfig));
            var current = DockerConfig(4, DockerNode(0, kv: true), DockerNode(1, kv: true));
            await AssertCompleted(context.ConfigUpdatedAsync(current));
            var nodes = context.Nodes.ToList();

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(rev, DockerNode(0, kv: true),
                DockerNode(1, kv: true), DockerNode(2, query: true))));

            Assert.Same(current, context.GlobalConfig);
            Assert.Same(bucketConfig, context.ClusterNodesConfig);
            Assert.Equal(nodes, context.Nodes.ToList());
            Assert.Empty(created);
        }

        [Fact]
        public async Task BootstrapGlobal_Starts_The_Cluster_Config_Refresher()
        {
            var config = DockerConfig(1, DockerNode(0, kv: true));
            var seed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), config);
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(new List<IClusterNode>(), seed.Object)));
            context.Start();
            Assert.False(context.GlobalConfigRefresher.IsStarted);

            await AssertCompleted(context.BootstrapGlobalAsync());

            Assert.True(context.GlobalConfigRefresher.IsStarted);
        }

        // A server before 6.5 has no cluster config.
        [Fact]
        public async Task BootstrapGlobal_With_No_Cluster_Config_Does_Not_Start_The_Cluster_Config_Refresher()
        {
            var seed = new Mock<IClusterNode>();
            seed.SetupAllProperties();
            seed.Setup(node => node.EndPoint).Returns(new HostEndpointWithPort("localhost", DockerKvPort(0)));
            seed.Setup(node => node.GetClusterMap(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new CouchbaseException(new KeyValueErrorContext { Status = ResponseStatus.BucketNotConnected }));
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(new List<IClusterNode>(), seed.Object)));
            context.Start();

            await AssertCompleted(context.BootstrapGlobalAsync());

            Assert.Null(context.GlobalConfig);
            Assert.Contains(seed.Object, context.Nodes);
            Assert.False(context.GlobalConfigRefresher.IsStarted);
        }

        // A DNS SRV move can reach a cluster with lower revisions. The bootstrap replaces the cluster view.
        [Fact]
        public async Task BootstrapGlobal_To_Lower_Revisions_Lets_Bucket_Configs_Remove_Nodes_Again()
        {
            var clusterConfig = DockerConfig(100, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, query: true));
            var seed = new Mock<IClusterNode>();
            seed.SetupAllProperties();
            seed.Setup(node => node.EndPoint).Returns(new HostEndpointWithPort("localhost", DockerKvPort(0)));
            seed.Setup(node => node.GetClusterMap(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => clusterConfig);
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created, seed.Object)));
            await AssertCompleted(context.BootstrapGlobalAsync());
            context.RemoveAllNodes();

            clusterConfig = DockerConfig(2, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, query: true));
            await AssertCompleted(context.BootstrapGlobalAsync());
            var query = Assert.Single(context.Nodes, node => node.HasQuery);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());

            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                BucketDockerConfig(3, DockerNode(0, kv: true), DockerNode(1, kv: true))));

            Assert.DoesNotContain(context.Nodes, node => ReferenceEquals(node, query));
        }

        // The config drops the query node and adds a search node. The new node joins whatever its connect does, so the
        // apply ends with the node of each entry.
        [Fact]
        public async Task ProcessClusterMap_New_Node_Joins_And_The_Node_That_Left_Is_Removed()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created)));
            var nodes = AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, query: true)));
            var query = nodes.Single(node => node.HasQuery);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                BucketDockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, query: true))));

            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                BucketDockerConfig(2, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(3, search: true))));

            Assert.DoesNotContain(context.Nodes, node => ReferenceEquals(node, query));
            var search = Assert.Single(created);
            Assert.Contains(context.Nodes, node => ReferenceEquals(node, search));
            Assert.True(search.HasSearch);
        }

        // The bucket's nodes list lacks node 2, as for a K/V node that joined and serves no vBucket yet. The bucket map
        // then leaves it out, but nodesExt still lists it.
        [Fact]
        public async Task ProcessClusterMap_Node_Listed_Only_In_NodesExt_Is_Kept()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created)));
            var nodes = AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, kv: true), DockerNode(3, query: true), DockerNode(4, search: true)));
            var joining = nodes[2];
            var query = nodes[3];
            var search = nodes[4];
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, ServedByTwoNodes(BucketDockerConfig(1,
                DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, kv: true), DockerNode(3, query: true),
                DockerNode(4, search: true)))));

            var incoming = ServedByTwoNodes(BucketDockerConfig(2, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, kv: true), DockerNode(3, query: true)));
            Assert.DoesNotContain(incoming.GetNodes(), nodeAdapter => nodeAdapter.CanonicalHostname == DockerHost(2));
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, incoming));

            Assert.Contains(context.Nodes, node => ReferenceEquals(node, joining));
            Assert.Contains(context.Nodes, node => ReferenceEquals(node, query));
            Assert.DoesNotContain(context.Nodes, node => ReferenceEquals(node, search));
            Assert.Empty(created);
        }

        // The seed of a server before 6.5 matches no map entry, as that server has no cluster config. The config adds a
        // query node, so the cluster reconcile runs under the lock and checks the seed for removal.
        [Fact]
        public async Task ProcessClusterMap_Node_With_No_Owner_And_No_Adapter_Is_Kept()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created)));
            AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true)));
            var seed = CreateGlobalNode(new HostEndpointWithPort("10.0.0.9", 11210), nodeAdapter: null);
            context.AddNode(seed);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());

            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                BucketDockerConfig(2, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, query: true))));

            Assert.Contains(context.Nodes, node => ReferenceEquals(node, seed));
            Assert.False(seed.IsDead);
            Assert.True(Assert.Single(created).HasQuery);
        }

        // The cluster config creates a new query node. A newer bucket config without that node applies on the lock free
        // path while the reconcile runs, as from another thread.
        [Fact]
        public async Task ConfigUpdated_New_Node_That_A_Newer_Config_Dropped_During_The_Reconcile_Is_Removed()
        {
            var created = new List<IClusterNode>();
            LateBucket bucket = null;
            Task newer = null;
            ClusterContext context = null;
            using var ownedContext = context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created, onClusterNode: endPoint =>
                {
                    if (endPoint.Host == PlainHost(2) && newer is null)
                    {
                        newer = context.ProcessClusterMapAsync(bucket,
                            PlainBucketConfig(13, "default", PlainNode(0, kv: true), PlainNode(1, kv: true)));
                    }
                })));
            AddGlobalNodes(context, DockerConfig(10, PlainNode(0, kv: true), PlainNode(1, kv: true)));
            using var lateBucket = bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(10, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(12, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(2, query: true))));

            await AssertCompleted(newer);
            Assert.DoesNotContain(context.Nodes, node => node.EndPoint.Host == PlainHost(2));
        }

        // As above, but the newer bucket config lists the node. It waits for the config lock, as the node is missing.
        [Fact]
        public async Task ConfigUpdated_New_Node_That_A_Newer_Config_Lists_During_The_Reconcile_Is_Kept_Once()
        {
            var created = new List<IClusterNode>();
            LateBucket bucket = null;
            Task bucketUpdate = null;
            var waitedForTheLock = false;
            ClusterContext context = null;
            using var ownedContext = context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created, onClusterNode: endPoint =>
                {
                    if (endPoint.Host == PlainHost(2) && bucketUpdate is null)
                    {
                        bucketUpdate = context.ProcessClusterMapAsync(bucket, PlainBucketConfig(13, "default",
                            PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(2, query: true)));
                        waitedForTheLock = !bucketUpdate.IsCompleted;
                    }
                })));
            AddGlobalNodes(context, DockerConfig(10, PlainNode(0, kv: true), PlainNode(1, kv: true)));
            using var lateBucket = bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(10, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(12, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(2, query: true))));
            await bucketUpdate.WaitAsync(Deadline);

            Assert.True(waitedForTheLock);

            Assert.Single(context.Nodes, node => node.EndPoint.Host == PlainHost(2));
            Assert.Single(created, node => node.EndPoint.Host == PlainHost(2));
        }

        // The cluster config removes two query nodes. While it disposes the first, a newer bucket config that lists the
        // second applies on the lock free path and finds the second still there. The reconcile then removes the second
        // and creates it again for the newer view.
        [Fact]
        public async Task ConfigUpdated_Node_That_A_Newer_Config_Lists_During_The_Removal_Is_Added_Back()
        {
            var created = new List<IClusterNode>();
            LateBucket bucket = null;
            Task newer = null;
            string keptHost = null;
            ClusterContext context = null;
            using var ownedContext = context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));

            IConnectionPool Pool(HostEndpointWithPort endPoint)
            {
                var pool = new Mock<IConnectionPool>();
                pool.Setup(p => p.Dispose()).Callback(() =>
                {
                    if (newer is not null || endPoint.Host == PlainHost(0))
                    {
                        return;
                    }

                    var other = endPoint.Host == PlainHost(1) ? 2 : 1;
                    keptHost = PlainHost(other);
                    newer = context.ProcessClusterMapAsync(bucket, PlainBucketConfig(13, "default",
                        PlainNode(0, kv: true), PlainNode(other, query: true)));
                });
                return pool.Object;
            }

            AddGlobalNodes(context, DockerConfig(10, PlainNode(0, kv: true), PlainNode(1, query: true),
                PlainNode(2, query: true)), Pool);
            using var lateBucket = bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, PlainBucketConfig(10, "default",
                PlainNode(0, kv: true), PlainNode(1, query: true), PlainNode(2, query: true))));
            Assert.Equal(3, context.Nodes.Count);

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(12, PlainNode(0, kv: true))));

            Assert.NotNull(newer);
            Assert.True(newer.Status == TaskStatus.RanToCompletion, "The newer config did not take the lock free path.");
            Assert.Equal(13UL, context.ClusterNodesConfig.Rev);
            Assert.Contains(context.ClusterNodesConfig.GetClusterNodes(), entry => entry.Hostname == keptHost);
            var addedBack = Assert.Single(context.Nodes, node => node.EndPoint.Host == keptHost);
            Assert.Same(Assert.Single(created), addedBack);
        }

        // A bucket config creates a new query node. A newer config of another bucket without that node applies on the
        // lock free path while the reconcile runs, as from another thread.
        [Fact]
        public async Task ProcessClusterMap_New_Node_That_A_Newer_Config_Dropped_During_The_Reconcile_Is_Removed()
        {
            var created = new List<IClusterNode>();
            LateBucket other = null;
            Task newer = null;
            ClusterContext context = null;
            using var ownedContext = context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created, onClusterNode: endPoint =>
                {
                    if (endPoint.Host == PlainHost(2) && newer is null)
                    {
                        newer = context.ProcessClusterMapAsync(other,
                            PlainBucketConfig(12, "other", PlainNode(0, kv: true), PlainNode(1, kv: true)));
                    }
                })));
            AddGlobalNodes(context, DockerConfig(10, PlainNode(0, kv: true), PlainNode(1, kv: true)));
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            using var otherBucket = other = new LateBucket("other", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(10, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));
            await AssertCompleted(context.ProcessClusterMapAsync(other,
                PlainBucketConfig(10, "other", PlainNode(0, kv: true), PlainNode(1, kv: true))));

            await AssertCompleted(context.ProcessClusterMapAsync(bucket, PlainBucketConfig(11, "default",
                PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(2, query: true))));

            await AssertCompleted(newer);

            Assert.DoesNotContain(context.Nodes, node => node.EndPoint.Host == PlainHost(2));
        }

        [Fact]
        public async Task ProcessClusterMap_Memcached_Config_Neither_Removes_Nor_Moves_The_View()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            AddGlobalNodes(context, DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true),
                PlainNode(2, query: true)));
            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(5, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(2, query: true))));
            using var memcached = new LateBucket("cache", context, Task.CompletedTask, new AsyncCounter(),
                bucketType: BucketType.Memcached);

            await AssertCompleted(context.ProcessClusterMapAsync(memcached,
                PlainBucketConfig(9, "cache", PlainNode(0, kv: true), PlainNode(1, kv: true))));

            Assert.Contains(context.Nodes, node => node.EndPoint.Host == PlainHost(2));

            // The view stayed at rev 5, so a cluster config at rev 7 still applies.
            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(7, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(2, query: true), PlainNode(3, query: true))));

            Assert.Contains(context.Nodes, node => node.EndPoint.Host == PlainHost(3));
        }

        // The bucket config needs the lock for a new K/V node. A newer cluster config takes the lock first.
        [Fact]
        public async Task ProcessClusterMap_Config_That_Became_Older_While_Waiting_Keeps_The_Cluster_Nodes()
        {
            var created = new List<IClusterNode>();
            LateBucket bucket = null;
            Task bucketUpdate = null;
            var waitedForTheLock = false;
            ClusterContext context = null;
            using var ownedContext = context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created, onClusterNode: endPoint =>
                {
                    if (endPoint.Host == PlainHost(2) && bucketUpdate is null)
                    {
                        bucketUpdate = context.ProcessClusterMapAsync(bucket, PlainBucketConfig(11, "default",
                            PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(3, kv: true)));
                        waitedForTheLock = !bucketUpdate.IsCompleted;
                    }
                })));
            AddGlobalNodes(context, DockerConfig(10, PlainNode(0, kv: true), PlainNode(1, kv: true)));
            using var lateBucket = bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(10, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));

            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(12, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(2, query: true))));
            await bucketUpdate.WaitAsync(Deadline);

            Assert.True(waitedForTheLock);

            Assert.Single(context.Nodes, node => node.EndPoint.Host == PlainHost(2));
            Assert.DoesNotContain(context.Nodes, node => node.EndPoint.Host == PlainHost(3));
            Assert.Same(bucket, Assert.Single(bucket.Nodes, node => node.EndPoint.Host == PlainHost(3)).Owner);
        }

        [Fact]
        public async Task ProcessClusterMap_Forced_Config_At_A_Lower_Revision_Removes_And_Becomes_The_View()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            AddGlobalNodes(context, DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true),
                PlainNode(2, query: true), PlainNode(3, query: true)));
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(20, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(2, query: true), PlainNode(3, query: true))));

            var forced = PlainBucketConfig(5, "default", PlainNode(0, kv: true), PlainNode(1, kv: true),
                PlainNode(3, query: true));
            forced.IgnoreRev = true;
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, forced));

            Assert.DoesNotContain(context.Nodes, node => node.EndPoint.Host == PlainHost(2));

            // The view is now rev 5, so a config at rev 6 removes a node it does not list.
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(6, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));

            Assert.DoesNotContain(context.Nodes, node => node.EndPoint.Host == PlainHost(3));
            Assert.Empty(created);
        }

        [Fact]
        public async Task ProcessClusterMap_Older_Config_Creates_A_Bucket_Node_And_No_Cluster_Node()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            AddGlobalNodes(context, DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true)));
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(20, PlainNode(0, kv: true),
                PlainNode(1, kv: true))));

            await AssertCompleted(context.ProcessClusterMapAsync(bucket, PlainBucketConfig(10, "default",
                PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(2, kv: true))));

            var node = Assert.Single(bucket.Nodes, node => node.EndPoint.Host == PlainHost(2));
            Assert.Same(bucket, node.Owner);
            Assert.DoesNotContain(context.Nodes, clusterNode => clusterNode.EndPoint.Host == PlainHost(2));
            Assert.Empty(created);
        }

        // The query node moved to a new external host. The map entry has its node id at the new endpoint.
        [Fact]
        public async Task ProcessClusterMap_Node_With_No_Owner_That_Moved_Is_Replaced()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created)));
            var nodes = AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, query: true)));
            var query = nodes.Single(node => node.HasQuery);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                BucketDockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, query: true))));

            var moved = BucketDockerConfig(2, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, query: true));
            moved.NodesExt[2].AlternateAddresses[NetworkResolution.External].Hostname = "query-2.example.com";
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, moved));

            Assert.DoesNotContain(context.Nodes, node => ReferenceEquals(node, query));
            Assert.Single(context.Nodes, node => node.EndPoint.Host == "query-2.example.com");
        }

        // The bucket map comes from the nodes list when nodesExt is shorter, so its entries have no node id.
        [Fact]
        public async Task ProcessClusterMap_Node_Listed_In_A_Shorter_NodesExt_Is_Kept()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            AddGlobalNodes(context, DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true),
                PlainNode(2, query: true)));
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, PlainBucketConfig(1, "default",
                PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(2, query: true))));

            var incoming = PlainBucketConfig(2, "default", PlainNode(0, kv: true), PlainNode(1, kv: true),
                PlainNode(2, query: true));
            incoming.Nodes.Add(new Node { Hostname = $"{PlainHost(5)}:8091" });
            incoming.Nodes.Add(new Node { Hostname = $"{PlainHost(6)}:8091" });
            Assert.True(incoming.NodesExt.Count < incoming.Nodes.Count);
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, incoming));

            Assert.Contains(context.Nodes, node => node.EndPoint.Host == PlainHost(2));
        }

        [Fact]
        public async Task ConfigUpdated_Cluster_Config_Older_Than_A_Lock_Free_Bucket_Config_Is_Skipped()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            AddGlobalNodes(context, DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true)));
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(1, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));

            // Every node of this config has its node already, so it takes the path with no lock.
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(8, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));
            await AssertCompleted(context.ConfigUpdatedAsync(DockerConfig(6, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(2, query: true))));

            Assert.DoesNotContain(context.Nodes, node => node.EndPoint.Host == PlainHost(2));
            Assert.Empty(created);
        }

        private static string PlainHost(int index) => $"10.1.0.{index + 2}";

        /// <summary>
        /// A node on the default network, with no alternate address.
        /// </summary>
        private static NodesExt PlainNode(int index, bool kv = false, bool query = false) =>
            new()
            {
                Hostname = PlainHost(index),
                Services = new Services { Mgmt = 8091, Kv = kv ? 11210 : 0, N1Ql = query ? 8093 : 0 }
            };

        /// <summary>
        /// A bucket config whose nodes list has the K/V nodes, as the server sends it.
        /// </summary>
        private static BucketConfig PlainBucketConfig(ulong rev, string name, params NodesExt[] nodes)
        {
            var config = BucketDockerConfig(rev, nodes, name);
            config.Nodes = nodes.Where(node => node.Services.Kv > 0)
                .Select(node => new Node { Hostname = $"{node.Hostname}:8091" })
                .ToList();
            return config;
        }

        private static ClusterOptions PlainOptions(IClusterNodeFactory nodeFactory)
        {
            var options = new ClusterOptions().WithConnectionString($"couchbase://{PlainHost(0)}")
                .WithPasswordAuthentication("username", "password");
            options.AddClusterService(nodeFactory);
            return options;
        }

        /// <summary>
        /// Lists only nodes 0 and 1 in the bucket's nodes list.
        /// </summary>
        private static BucketConfig ServedByTwoNodes(BucketConfig config)
        {
            config.Nodes = [new Node { Hostname = $"{DockerHost(0)}:8091" }, new Node { Hostname = $"{DockerHost(1)}:8091" }];
            return config;
        }

        private static BucketConfig BucketDockerConfig(ulong rev, params NodesExt[] nodes) =>
            BucketDockerConfig(rev, nodes, "default");

        private static BucketConfig BucketDockerConfig(ulong rev, NodesExt[] nodes, string name)
        {
            var config = DockerConfig(rev, nodes);
            config.Name = name;
            return config;
        }

        #endregion

        private static IClusterNode CreateGlobalNode(HostEndpointWithPort endPoint, NodeAdapter nodeAdapter,
            IConnectionPool connectionPool = null)
        {
            var mockConnectionPoolFactory = new Mock<IConnectionPoolFactory>();
            mockConnectionPoolFactory
                .Setup(m => m.Create(It.IsAny<ClusterNode>()))
                .Returns(connectionPool ?? new Mock<IConnectionPool>().Object);

            return new ClusterNode(new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), mockConnectionPoolFactory.Object,
                new Mock<ILogger<ClusterNode>>().Object,
                new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                new Mock<ICircuitBreaker>().Object,
                new Mock<ISaslMechanismFactory>().Object,
                new Redactor(RedactionLevel.None),
                endPoint,
                nodeAdapter,
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object
            );
        }

        private IClusterNode CreateMockedNode(string hostname, int port, NodeAdapter nodeAdapter = null)
        {
            nodeAdapter ??= new NodeAdapter
            {
                Hostname = hostname,
                KeyValue = port
            };

            return CreateGlobalNode(new HostEndpointWithPort(hostname, port), nodeAdapter);
        }

        #region Tracing

        [Fact]
        public void When_Tracing_Disabled_Custom_To_CustomTraceListener()
        {
            using var listener = new CustomTraceListener();

            var options = new ClusterOptions { TracingOptions = { Enabled = false } };
            options.WithThresholdTracing(new ThresholdOptions
            {
                Enabled = false,
                ThresholdListener = listener
            }).WithOrphanTracing(options => options.Enabled = false);

            var services = options.BuildServiceProvider();
            var noopRequestTracer = services.GetService(typeof(IRequestTracer));

            Assert.IsAssignableFrom<NoopRequestTracer>(noopRequestTracer);
        }

        [Fact]
        public async Task BootstrapGlobal_Should_Not_Swallow_AuthenticationFailure()
        {
            var options = new ClusterOptions().WithConnectionString("couchbases://localhost1,localhost2").WithPasswordAuthentication("username", "password");
            var mockNodeFactory = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            mockNodeFactory.Setup(cnf => cnf.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .Throws(new AuthenticationFailureException());
            options.AddClusterService(mockNodeFactory.Object);
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);
            var ex = await Assert.ThrowsAsync<AuthenticationFailureException>(() => context.BootstrapGlobalAsync());
        }


        [Fact]
        public async Task BootstrapGlobal_Should_Continue_After_AuthenticationFailureException()
        {
            var options = new ClusterOptions().WithConnectionString("couchbase://localhost1,localhost2?random_seed_nodes=false").WithPasswordAuthentication("username", "password");

            var mockNodeFactory = new Mock<IClusterNodeFactory>(MockBehavior.Loose);

            mockNodeFactory.Setup(cnf => cnf.CreateAndConnectAsync(new HostEndpointWithPort("localhost1", 11210), It.IsAny<CancellationToken>()))
                .Throws(new AuthenticationFailureException());

            var config = ResourceHelper.ReadResource(@"Documents\Configs\cluster-level-config-rev69.json",
                InternalSerializationContext.Default.BucketConfig);

            config.VBucketServerMap = new Couchbase.Core.Sharding.VBucketServerMapDto();

            var mockClusterNode = new Mock<IClusterNode>();
            mockClusterNode.Setup(cn => cn.GetClusterMap(null, null, It.IsAny<CancellationToken>())).Returns(Task.FromResult(config));

            mockNodeFactory.Setup(cnf => cnf.CreateAndConnectAsync(new HostEndpointWithPort("localhost2", 11210), It.IsAny<CancellationToken>()))
               .Returns(Task.FromResult(mockClusterNode.Object));

            options.AddClusterService(mockNodeFactory.Object);
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);
            await context.BootstrapGlobalAsync();
        }

        [Fact]
        public void When_Tracing_Enabled_Custom_To_CustomTraceListener()
        {
            using var listener = new CustomTraceListener();

            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.WithThresholdTracing(new ThresholdOptions
            {
                Enabled = true,
                ThresholdListener = listener
            });

            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);
            context.Start();

            var tracer = context.ServiceProvider.GetRequiredService<IRequestTracer>();
            var span = tracer.RequestSpan("works");
            span.Dispose();

            var activities = listener.GetActivities().Where(x => x.OperationName == "works").ToArray();

            foreach (var activity in activities)
            {
                _output.WriteLine($"The name of the activity is '{activity.DisplayName}'");
            }
            Assert.Single(activities);
        }

        [Fact]
        public void When_Tracing_Enabled_Custom_To_CustomTraceListener_Not_Disposed()
        {
            using var listener = new CustomTraceListener();

            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.WithThresholdTracing(new ThresholdOptions
            {
                Enabled = true,
                ThresholdListener = listener
            });

            using (var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options))
            {
                context.Start();

                var tracer = context.ServiceProvider.GetRequiredService<IRequestTracer>();
                var span = tracer.RequestSpan("works");
                span.Dispose();
            }

            Assert.False(listener.Disposed);
        }

        public class CustomTraceListener : TraceListener
        {
            public bool Disposed { get; private set; }

            public CustomTraceListener()
            {
                Start();
            }

            // Due to thread sync issues, a listener may receive the same activity more than once.
            // We use a hash set to avoid tracking it multiple times and breaking tests.
            private HashSet<Activity> _activities = new();

            public sealed override void Start()
            {
                Listener.ActivityStopped = activity =>
                {
                    // We may be receiving activities from other tests, so lock
                    lock (_activities)
                    {
                        _activities.Add(activity);
                    }
                };
                Listener.SampleUsingParentId = (ref ActivityCreationOptions<string> activityOptions) =>
                    ActivitySamplingResult.AllData;
                Listener.Sample = (ref ActivityCreationOptions<ActivityContext> activityOptions) =>
                    ActivitySamplingResult.AllData;
                Listener.ShouldListenTo = s => true;
            }

            public Activity[] GetActivities()
            {
                lock (_activities)
                {
                    return _activities.ToArray();
                }
            }

            public override void Dispose()
            {
                base.Dispose();
                Disposed = true;
            }
        }

        public class CustomRequestTracer : IRequestTracer
        {
            public void Dispose()
            {
                throw new NotImplementedException();
            }

            public IRequestSpan RequestSpan(string name, IRequestSpan parentSpan = null)
            {
                return new CustomRequestSpan();
            }

            public IRequestTracer Start(TraceListener listener)
            {
                return new CustomRequestTracer();
            }
        }

        public class CustomRequestSpan : IRequestSpan
        {
            public void Dispose()
            {
                throw new NotImplementedException();
            }

            public IRequestSpan SetAttribute(string key, bool value)
            {
                throw new NotImplementedException();
            }

            public IRequestSpan SetAttribute(string key, string value)
            {
                throw new NotImplementedException();
            }

            public IRequestSpan SetAttribute(string key, uint value)
            {
                throw new NotImplementedException();
            }

            public IRequestSpan AddEvent(string name, DateTimeOffset? timestamp = null)
            {
                throw new NotImplementedException();
            }

            public void End()
            {
                throw new NotImplementedException();
            }

            public IRequestSpan? Parent { get; set; }
            public IRequestSpan ChildSpan(string name)
            {
                throw new NotImplementedException();
            }

            public bool CanWrite { get; }
            public string? Id { get; }
            public uint? Duration { get; }

            public IRequestSpan SetStatus(RequestSpanStatusCode code)
            {
                throw new NotImplementedException();
            }
        }

        #endregion
    }
}
