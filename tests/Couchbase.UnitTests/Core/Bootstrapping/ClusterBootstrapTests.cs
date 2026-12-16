using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using Xunit.Abstractions;
using static Couchbase.UnitTests.Core.ClusterContextTestHelpers;

namespace Couchbase.UnitTests.Core.Bootstrapping
{
    [Collection("ClusterContext")]
    public class ClusterBootstrapTests
    {
        private readonly ITestOutputHelper _output;

        public ClusterBootstrapTests(ITestOutputHelper output)
        {
            _output = output;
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

        [Fact]
        public async Task BootstrapGlobal_Shared_Host_Creates_A_Node_Per_Map_Node()
        {
            var config = RawDockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true),
                DockerNode(2, query: true), DockerNode(3, search: true));
            ClusterContext context = null;
            var seed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), config, () => context);
            var created = new List<IClusterNode>();
            context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created, seed.Object)));
            using var disposeContext = context;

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
            ClusterContext context = null;
            var seed = SeedNode(new HostEndpointWithPort(privateEndpoint, 11207), config, () => context);
            var created = new List<IClusterNode>();
            var options = new ClusterOptions().WithConnectionString($"couchbases://{privateEndpoint}")
                .WithPasswordAuthentication("username", "password");
            options.EnableDnsSrvResolution = false;
            options.AddClusterService(NodeFactory(created, seed.Object));
            context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);
            using var disposeContext = context;

            await AssertCompleted(context.BootstrapGlobalAsync());

            // With auto, the seed host and the TLS manager port match the external address of the nodes.
            Assert.Equal(NetworkResolution.External, context.NetworkSelector.Selected);
            Assert.Equal(NetworkResolution.External, context.GlobalConfig.NetworkResolution);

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
            var config = RawDockerConfig(1, DockerNode(1, kv: true), DockerNode(0, kv: true));
            ClusterContext context = null;
            var seed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), config, () => context);
            var created = new List<IClusterNode>();
            context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created, seed.Object)));
            using var disposeContext = context;

            await AssertCompleted(context.BootstrapGlobalAsync());

            AssertNodePerMapNode(context, config);
            Assert.Contains(context.Nodes, node => ReferenceEquals(node, seed.Object));
            seed.Verify(node => node.Dispose(), Times.Never);
            seed.Verify(node => node.Dispose(It.IsAny<KvConnectionEnding>()), Times.Never);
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
            var config = RawDockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true), DockerNode(2, query: true));
            ClusterContext context = null;
            var seed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), config, () => context);
            var created = new List<IClusterNode>();
            var factory = NodeFactory(created, seed.Object);
            context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(factory));
            using var disposeContext = context;
            await AssertCompleted(context.BootstrapGlobalAsync());
            var nodes = context.Nodes.ToList();
            var newer = RawDockerConfig(2, DockerNode(0, kv: true), DockerNode(1, kv: true));
            var secondSeed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), newer, () => context);
            Mock.Get(factory).Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(secondSeed.Object);

            await AssertCompleted(context.BootstrapGlobalAsync());

            AssertNodePerMapNode(context, newer);
            Assert.Contains(context.Nodes, node => ReferenceEquals(node, seed.Object));
            Assert.All(context.Nodes, node => Assert.Contains(node, nodes));
            secondSeed.Verify(node => node.Dispose(), Times.Once);
            seed.Verify(node => node.Dispose(), Times.Never);
            seed.Verify(node => node.Dispose(It.IsAny<KvConnectionEnding>()), Times.Never);
            Assert.Equal(2, created.Count);
        }

        // NCBC-4423. A rebootstrap runs while the node at the seed's entry still awaits its first connection. That node
        // has no connection to keep, so the connected seed takes its place.
        [Fact]
        public async Task BootstrapGlobal_Again_Replaces_A_Node_That_Never_Connected_With_The_Seed()
        {
            var config = RawDockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true));
            ClusterContext context = null;
            var seed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), RawDockerConfig(2,
                DockerNode(0, kv: true), DockerNode(1, kv: true)), () => context);
            var created = new List<IClusterNode>();
            context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(created, seed.Object)));
            using var disposeContext = context;
            context.NetworkSelector.Map(config);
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
            seed.Verify(node => node.Dispose(It.IsAny<KvConnectionEnding>()), Times.Never);
            Assert.Equal(DockerHost(0), seed.Object.NodesAdapter.CanonicalHostname);
            Assert.Contains(context.Nodes, node => ReferenceEquals(node, nodes.Single(n => n.EndPoint.Port == DockerKvPort(1))));
            Assert.Empty(created);
        }

        // The DNS SRV record gives the external address of node 0, so the seed has the endpoint of its entry. With
        // alternate addresses the bootstrap still closes the seed after the first config and creates every node.
        [Fact]
        public async Task BootstrapGlobal_DnsSrv_With_Alternate_Addresses_Closes_The_Seed_And_Creates_Every_Node()
        {
            var config = RawDockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true));
            ClusterContext context = null;
            var seed = SeedNode(new HostEndpointWithPort("localhost", DockerKvPort(0)), config, () => context);
            var created = new List<IClusterNode>();
            var dnsResolver = new Mock<IDnsResolver>();
            dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new HostEndpoint("localhost", DockerKvPort(0))]);
            var options = new ClusterOptions().WithConnectionString("couchbase://example.com")
                .WithPasswordAuthentication("username", "password");
            options.NetworkResolution = NetworkResolution.External;
            options.AddClusterService(NodeFactory(created, seed.Object));
            options.AddClusterService(dnsResolver.Object);
            context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);
            using var disposeContext = context;

            await AssertCompleted(context.BootstrapGlobalAsync());

            Assert.True(context.ClusterOptions.ConnectionStringValue.IsDnsSrv);
            Assert.Equal(NetworkResolution.External, context.GlobalConfig.NetworkResolution);
            AssertNodePerMapNode(context, config);
            Assert.DoesNotContain(context.Nodes, node => ReferenceEquals(node, seed.Object));
            seed.Verify(node => node.Dispose(It.Is<KvConnectionEnding>(e => !e.IsUnexpected && e.Reason == "reconnecting to the alternate address")), Times.Once);
            Assert.Equal(2, created.Count);
        }

        // NCBC-4460. RFC 0087 "DNS SRV": the first lookup is logged as a lookup, the next ones as re-resolutions. A
        // re-resolution after records were found keeps those seeds, and logs at WARN when it finds none.
        [Fact]
        public async Task Bootstrap_DnsSrv_LogsEachLookupAndKnowsAReResolution()
        {
            var loggerFactory = new CapturingLoggerFactory();
            var lookups = 0;
            var dnsResolver = new Mock<IDnsResolver>();
            dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .Returns(() => ++lookups == 1
                    ? Task.FromResult<IEnumerable<HostEndpoint>>([new HostEndpoint("node1.example.com", 11210)])
                    : Task.FromException<IEnumerable<HostEndpoint>>(new InvalidOperationException("SERVFAIL")));
            var nodeFactory = new Mock<IClusterNodeFactory>();
            nodeFactory.Setup(x => x.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("No node in this test."));
            var options = new ClusterOptions().WithConnectionString("couchbase://cb.example.com")
                .WithPasswordAuthentication("username", "password")
                .WithLogging(loggerFactory);
            options.AddClusterService(dnsResolver.Object);
            options.AddClusterService(nodeFactory.Object);
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);

            await Record.ExceptionAsync(() => AssertCompleted(context.BootstrapGlobalAsync()));
            await Record.ExceptionAsync(() => AssertCompleted(context.BootstrapGlobalAsync()));

            var lines = loggerFactory.Entries.Where(e => e.Message.StartsWith("DNS SRV")).ToList();
            Assert.Collection(lines,
                e => Assert.Equal((LogLevel.Information, true), (e.Level, e.Message.StartsWith("DNS SRV lookup for cb.example.com (_couchbase._tcp.cb.example.com) found 1 records in "))),
                e => Assert.Equal((LogLevel.Warning, true), (e.Level, e.Message.StartsWith("DNS SRV re-resolution for cb.example.com (_couchbase._tcp.cb.example.com): ERROR (InvalidOperationException: SERVFAIL) after "))));
            Assert.EndsWith("keeping the current seed nodes. An earlier lookup found records, so DNS SRV is in use.", lines[1].Message);
            Assert.True(context.ClusterOptions.ConnectionStringValue.IsDnsSrv);
        }

        // NCBC-4460. The lookup ends because the cluster closed, so there is no problem to report.
        [Fact]
        public async Task Bootstrap_ClusterClosesDuringTheDnsSrvLookup_LogsNoWarning()
        {
            var loggerFactory = new CapturingLoggerFactory();
            using var lifetime = new CancellationTokenSource();
            var dnsResolver = new Mock<IDnsResolver>();
            dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .Returns((Uri _, CancellationToken token) =>
                {
                    lifetime.Cancel();
                    return Task.FromCanceled<IEnumerable<HostEndpoint>>(token);
                });
            var options = new ClusterOptions().WithConnectionString("couchbase://cb.example.com")
                .WithPasswordAuthentication("username", "password")
                .WithLogging(loggerFactory);
            options.AddClusterService(dnsResolver.Object);
            options.AddClusterService(Mock.Of<IClusterNodeFactory>());
            using var context = new ClusterContext(Mock.Of<ICluster>(), lifetime, options);

            await Record.ExceptionAsync(() => AssertCompleted(context.BootstrapGlobalAsync()));

            dnsResolver.Verify(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.DoesNotContain(loggerFactory.Entries, e => e.Message.Contains("DNS SRV"));
        }

        // NCBC-4460. The TLS setting decides, not the scheme. A re-resolution does not repeat the warning.
        [Theory]
        [InlineData("couchbases://_couchbase._tcp.cb.example.com", null, 1)]
        [InlineData("couchbase://_couchbases._tcp.cb.example.com", null, 1)]
        [InlineData("couchbase://_couchbases._tcp.cb.example.com", true, 0)]
        public async Task Bootstrap_RecordNameOfTheOtherService_WarnsOnce(string connectionString, bool? enableTls, int warnings)
        {
            var loggerFactory = new CapturingLoggerFactory();
            var dnsResolver = new Mock<IDnsResolver>();
            dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new HostEndpoint("node1.example.com", 11210)]);
            var nodeFactory = new Mock<IClusterNodeFactory>();
            nodeFactory.Setup(x => x.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("No node in this test."));
            var options = new ClusterOptions().WithConnectionString(connectionString)
                .WithPasswordAuthentication("username", "password")
                .WithLogging(loggerFactory);
            options.EnableTls = enableTls;
            options.AddClusterService(dnsResolver.Object);
            options.AddClusterService(nodeFactory.Object);
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);

            await Record.ExceptionAsync(() => AssertCompleted(context.BootstrapGlobalAsync()));
            await Record.ExceptionAsync(() => AssertCompleted(context.BootstrapGlobalAsync()));

            Assert.Equal(warnings, loggerFactory.Entries.Count(e => e.Message.StartsWith("TLS is ")));
        }

        // NCBC-4460. The first lookup finds no record, so the first lookup that finds records gives the warning.
        [Fact]
        public async Task Bootstrap_RecordNameOfTheOtherService_WarnsWhenALaterLookupFindsRecords()
        {
            var loggerFactory = new CapturingLoggerFactory();
            var lookups = 0;
            var dnsResolver = new Mock<IDnsResolver>();
            dnsResolver.Setup(x => x.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => ++lookups == 1 ? [] : [new HostEndpoint("node1.example.com", 11210)]);
            var nodeFactory = new Mock<IClusterNodeFactory>();
            nodeFactory.Setup(x => x.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("No node in this test."));
            var options = new ClusterOptions().WithConnectionString("couchbases://_couchbase._tcp.cb.example.com")
                .WithPasswordAuthentication("username", "password")
                .WithLogging(loggerFactory);
            options.AddClusterService(dnsResolver.Object);
            options.AddClusterService(nodeFactory.Object);
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);

            await Record.ExceptionAsync(() => AssertCompleted(context.BootstrapGlobalAsync()));
            Assert.DoesNotContain(loggerFactory.Entries, e => e.Message.StartsWith("TLS is "));

            await Record.ExceptionAsync(() => AssertCompleted(context.BootstrapGlobalAsync()));
            await Record.ExceptionAsync(() => AssertCompleted(context.BootstrapGlobalAsync()));

            Assert.Equal(3, lookups);
            Assert.Single(loggerFactory.Entries, e => e.Message.StartsWith("TLS is "));
        }

        // The selector picked external before this bootstrap, and the config of the first seed has no node with an
        // external address. The bootstrap fails that seed and goes on to the next one.
        [Fact]
        public async Task BootstrapGlobal_SeedWhoseConfigIsIgnored_FailsAndTheNextSeedIsTried()
        {
            var ignoredSeed = new HostEndpointWithPort("10.9.0.1", 11210);
            var goodSeed = new HostEndpointWithPort("10.9.0.2", 11210);
            ClusterContext context = null;
            var first = SeedNode(ignoredSeed, DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true)),
                () => context);
            var config = RawDockerConfig(2, DockerNode(0, kv: true), DockerNode(1, kv: true));
            var second = SeedNode(goodSeed, config, () => context);
            var factory = NodeFactory([]);
            Mock.Get(factory).Setup(f => f.CreateAndConnectAsync(ignoredSeed, It.IsAny<CancellationToken>()))
                .ReturnsAsync(first.Object);
            Mock.Get(factory).Setup(f => f.CreateAndConnectAsync(goodSeed, It.IsAny<CancellationToken>()))
                .ReturnsAsync(second.Object);
            context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), ExternalOptions(factory));
            using var disposeContext = context;
            PickExternal(context);

            await AssertCompleted(context.BootstrapGlobalAsync());

            Assert.Same(config, context.GlobalConfig);
            Assert.Equal(NetworkResolution.External, context.GlobalConfig.NetworkResolution);
            first.Verify(node => node.Dispose(), Times.Once);
            second.Verify(node => node.GetClusterMap(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task BootstrapGlobal_EverySeedConfigIsIgnored_ThrowsAnErrorThatNamesTheNetwork()
        {
            var ignoredSeed = new HostEndpointWithPort("10.9.0.1", 11210);
            ClusterContext context = null;
            var seed = SeedNode(ignoredSeed, DockerConfig(1, PlainNode(0, kv: true)), () => context);
            context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                ExternalOptions(NodeFactory([], seed.Object), "couchbase://10.9.0.1"));
            using var disposeContext = context;
            PickExternal(context);

            var error = await Assert.ThrowsAsync<AggregateException>(() => AssertCompleted(context.BootstrapGlobalAsync()));

            var inner = Assert.IsType<CouchbaseException>(Assert.Single(error.InnerExceptions));
            Assert.Contains("network external", inner.Message);
            seed.Verify(node => node.Dispose(), Times.Once);
            Assert.Null(context.GlobalConfig);
        }

        private static ClusterOptions ExternalOptions(IClusterNodeFactory factory,
            string connectionString = "couchbase://10.9.0.1,10.9.0.2")
        {
            var options = new ClusterOptions().WithConnectionString(connectionString)
                .WithPasswordAuthentication("username", "password");
            options.NetworkResolution = NetworkResolution.External;
            options.EnableDnsSrvResolution = false;
            options.AddClusterService(factory);
            return options;
        }

        private static void PickExternal(ClusterContext context) =>
            context.NetworkSelector.Select(DockerConfig(1, DockerNode(0, kv: true)));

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
    }
}
