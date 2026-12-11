using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Bootstrapping;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.KeyValue;
using Couchbase.Management.Buckets;
using Couchbase.Management.Collections;
using Couchbase.Management.Views;
using Couchbase.UnitTests.Helpers;
using Couchbase.Views;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;
using static Couchbase.UnitTests.Core.ClusterContextTestHelpers;

namespace Couchbase.UnitTests.Core.Bootstrapping
{
    [Collection("ClusterContext")]
    public class RebootstrapperTests
    {
        #region Config refresh failure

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
            var first = context.Rebootstrapper.LastRebootstrap;
            await lookups.WaitForAsync(1).WaitAsync(Deadline);

            // Enough time passed, so only the rebootstrap that runs stops a new one.
            clock.Advance(Rebootstrapper.MinTimeBetweenRebootstraps);
            context.SignalConfigRefreshFailed();
            Assert.Same(first, context.Rebootstrapper.LastRebootstrap);

            records.SetResult([]);
            await first.WaitAsync(Deadline);
            Assert.Equal(1, lookups.Count);

            // Once the rebootstrap ends, the next signal runs a new one.
            context.SignalConfigRefreshFailed();
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);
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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);
            clock.Advance(Rebootstrapper.MinTimeBetweenRebootstraps - TimeSpan.FromMilliseconds(1));
            context.SignalConfigRefreshFailed();
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);
            Assert.Equal(1, bootstraps.Count);

            clock.Advance(TimeSpan.FromMilliseconds(1));
            context.SignalConfigRefreshFailed();
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);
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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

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
                context.Topology.AddNode(node.Object);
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

        // The rebootstrap creates a node for the fetch and disposes it after. The bucket apply makes the nodes of the
        // bucket.
        [Fact]
        public async Task Rebootstrapper_FetchesOnANewBucketNode()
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
            await context.Rebootstrapper.ReloadAsync(bucket, hosts).WaitAsync(Deadline);

            Assert.True(Assert.Single(bucket.Configs).IgnoreRev);
            node.Verify(x => x.Dispose(), Times.Once);
            Assert.Empty(bucket.Nodes);
            Assert.Empty(context.Nodes);
        }

        #region DNS SRV rebootstrap

        // A DNS SRV record that no node of the cluster config has.
        private const string DnsOnlyHost = "10.1.0.99";

        // A DNS SRV record that matches no node address but leads to a node, as a load balancer does.
        private const string LoadBalancerHost = "10.1.0.98";

        // NCBC-4415. The first bootstrap picks the network once. The seed matches no node address and the nodes have
        // external addresses, so the pick is external. The config of a rebootstrap has a first node with no alternate
        // address, and the rebootstrap keeps the external network.
        [Fact]
        public async Task DnsSrvRebootstrap_FirstNodeWithNoAlternateAddress_KeepsTheExternalNetwork()
        {
            var clusterConfig = RawDockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true));
            ClusterContext context = null;
            var factory = RebootstrapFactory(() => clusterConfig, (_, _) =>
                Task.FromException<IClusterNode>(new SocketException((int)SocketError.ConnectionRefused)),
                () => context);
            context = DnsSrvContext(factory.Object, LoadBalancerHost);
            using var disposeContext = context;
            await context.BootstrapGlobalAsync().WaitAsync(Deadline);
            Assert.Equal(NetworkResolution.External, context.NetworkSelector.Selected);
            clusterConfig = RawDockerConfig(2, PlainNode(0, kv: true), DockerNode(1, kv: true));

            context.SignalConfigRefreshFailed();
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

            Assert.Equal(2ul, context.GlobalConfig.Rev);
            Assert.Equal(NetworkResolution.External, context.NetworkSelector.Selected);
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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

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
            await context.Rebootstrapper.LastRebootstrap.WaitAsync(Deadline);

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
        /// node connect runs <paramref name="connectBucketNode"/> with the endpoint and the bucket name. With
        /// <paramref name="context"/> the seed maps its config with the network selector of that context.
        /// </summary>
        private static Mock<IClusterNodeFactory> RebootstrapFactory(Func<BucketConfig> clusterConfig,
            Func<HostEndpointWithPort, string, Task<IClusterNode>> connectBucketNode, Func<ClusterContext> context = null)
        {
            var factory = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            factory.Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .Returns((HostEndpointWithPort endPoint, CancellationToken _) => endPoint.Host == DnsOnlyHost
                    ? Task.FromException<IClusterNode>(new SocketException((int)SocketError.ConnectionRefused))
                    : Task.FromResult((context is null
                        ? SeedNode(endPoint, clusterConfig())
                        : SeedNode(endPoint, clusterConfig(), context)).Object));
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
    }
}
