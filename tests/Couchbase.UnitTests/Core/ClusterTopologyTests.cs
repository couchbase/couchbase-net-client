using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.Sharding;
using Couchbase.Diagnostics;
using Couchbase.Management.Buckets;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Moq;
using Xunit;
using static Couchbase.UnitTests.Core.ClusterContextTestHelpers;

namespace Couchbase.UnitTests.Core
{
    [Collection("ClusterContext")]
    public class ClusterTopologyTests
    {
        #region GlobalConfig updates

        private const string GlobalHost1 = "10.112.192.101";
        private const string GlobalHost2 = "10.112.192.102";
        private const string GlobalHost3 = "10.112.192.103";

        [Fact]
        public async Task ClusterConfigUpdatedAsync_NewerConfigWithSameNodes_ReplacesGlobalConfig()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));
            var incoming = CreateGlobalConfig(11, vectorSearch: true, GlobalHost1, GlobalHost2);

            await context.ClusterConfigUpdatedAsync(incoming);

            Assert.Same(incoming, context.GlobalConfig);
            Assert.True(context.GlobalConfig.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        [Fact]
        public async Task ClusterConfigUpdatedAsync_NewerConfigWithRemovedNode_ReplacesGlobalConfig()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));
            var incoming = CreateGlobalConfig(11, vectorSearch: true, GlobalHost1);

            await context.ClusterConfigUpdatedAsync(incoming);

            Assert.Contains(context.Nodes, node => node.EndPoint.Host == GlobalHost1);
            Assert.DoesNotContain(context.Nodes, node => node.EndPoint.Host == GlobalHost2);
            Assert.Same(incoming, context.GlobalConfig);
            Assert.True(context.GlobalConfig.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        [Theory]
        [InlineData(3UL, 5UL, true)]
        [InlineData(1UL, 50UL, false)]
        public async Task ClusterConfigUpdatedAsync_ComparesRevEpochBeforeRev(ulong revEpoch, ulong rev, bool replaces)
        {
            var current = CreateGlobalConfig(revEpoch: 2, rev: 10, vectorSearch: false, GlobalHost1, GlobalHost2);
            using var context = CreateContextWithGlobalConfig(current);
            var incoming = CreateGlobalConfig(revEpoch, rev, vectorSearch: false, GlobalHost1, GlobalHost2);

            await context.ClusterConfigUpdatedAsync(incoming);

            Assert.Same(replaces ? incoming : current, context.GlobalConfig);
        }

        [Fact]
        public async Task ClusterConfigUpdatedAsync_ConfigOlderThanLatest_IsIgnored()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));
            var latest = CreateGlobalConfig(12, vectorSearch: true, GlobalHost1, GlobalHost2);

            await context.ClusterConfigUpdatedAsync(latest);
            await context.ClusterConfigUpdatedAsync(CreateGlobalConfig(11, vectorSearch: false, GlobalHost1, GlobalHost2));

            Assert.Same(latest, context.GlobalConfig);
            Assert.True(context.GlobalConfig.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        [Fact]
        public async Task ClusterConfigUpdatedAsync_IncomingConfigWithoutClusterName_KeepsCurrentName()
        {
            var current = CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2);
            current.ClusterName = "cluster-a";
            using var context = CreateContextWithGlobalConfig(current);
            var incoming = CreateGlobalConfig(11, vectorSearch: false, GlobalHost1, GlobalHost2);

            await context.ClusterConfigUpdatedAsync(incoming);

            Assert.Same(incoming, context.GlobalConfig);
            Assert.Equal("cluster-a", context.ClusterLabels.ClusterName);
        }

        [Theory]
        [InlineData(NetworkResolution.Auto)]
        [InlineData(NetworkResolution.External)]
        public async Task ClusterConfigUpdatedAsync_FirstNodeWithoutAlternateAddress_KeepsExternalNetwork(string networkResolution)
        {
            var current = CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2);
            AddExternalAddress(current, GlobalHost1);
            using var context = CreateContextWithGlobalConfig(current, networkResolution);
            Assert.Equal(NetworkResolution.External, context.NetworkSelector.Selected);

            var incoming = CreateGlobalConfig(11, vectorSearch: false, GlobalHost1, GlobalHost2);
            AddExternalAddress(incoming, GlobalHost1);
            incoming.NodesExt.Reverse();
            context.NetworkSelector.Map(incoming);

            await context.ClusterConfigUpdatedAsync(incoming);

            Assert.Same(incoming, context.GlobalConfig);
            Assert.Equal(NetworkResolution.External, context.NetworkSelector.Selected);
            Assert.Equal(NetworkResolution.External, context.GlobalConfig.NetworkResolution);
        }

        // A new cluster node joins at once and connects in the background, so a connect that fails later cannot hold
        // back the config. The context asks the factory once per new node.
        [Fact]
        public async Task ClusterConfigUpdatedAsync_NewNodes_JoinAtOnceAndTheConfigIsStored()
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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(incoming));
            await AssertCompleted(context.ClusterConfigUpdatedAsync(incoming));

            Assert.Same(incoming, context.GlobalConfig);
            Assert.Equal(new[] { GlobalHost1, GlobalHost2, GlobalHost3 },
                context.Nodes.Select(node => node.EndPoint.Host).OrderBy(host => host));
            nodeFactory.Verify(f => f.CreateClusterNode(endPointA, It.IsAny<NodeAdapter>()), Times.Once);
            nodeFactory.Verify(f => f.CreateClusterNode(endPointB, It.IsAny<NodeAdapter>()), Times.Once);
        }

        // NCBC-4421. On the external network a node with no external address gets no cluster node, and the other
        // nodes still join. A later config that gives the node an external address creates its node.
        [Fact]
        public async Task ClusterConfigUpdatedAsync_External_NodeWithNoExternalAddress_GetsANodeOnlyWhenItHasOne()
        {
            var nodeFactory = new Mock<IClusterNodeFactory>(MockBehavior.Strict);
            var current = CreateGlobalConfig(10, vectorSearch: false, GlobalHost1);
            SetExternalAddress(current, GlobalHost1, "ext-1");
            using var context = CreateContextWithGlobalConfig(current, NetworkResolution.External, nodeFactory.Object);

            var withoutAddress = ThreeNodeExternalConfig(11);
            SetupCreateGlobalNode(nodeFactory, "ext-3");

            await AssertCompleted(context.ClusterConfigUpdatedAsync(withoutAddress));

            Assert.Same(withoutAddress, context.GlobalConfig);
            Assert.Equal(new[] { "ext-1", "ext-3" }, context.Nodes.Select(node => node.EndPoint.Host).OrderBy(host => host));

            var withAddress = ThreeNodeExternalConfig(12);
            SetExternalAddress(withAddress, GlobalHost2, "ext-2");
            Assert.Same(withAddress, context.NetworkSelector.Map(withAddress));
            SetupCreateGlobalNode(nodeFactory, "ext-2");

            await AssertCompleted(context.ClusterConfigUpdatedAsync(withAddress));

            Assert.Same(withAddress, context.GlobalConfig);
            Assert.Equal(new[] { "ext-1", "ext-2", "ext-3" },
                context.Nodes.Select(node => node.EndPoint.Host).OrderBy(host => host));
            nodeFactory.Verify(f => f.CreateClusterNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>()),
                Times.Exactly(2));

            // Hosts 1 and 3 have an external address and host 2 has none, mapped on the external network.
            ClusterConfig ThreeNodeExternalConfig(ulong rev)
            {
                var config = CreateGlobalConfig(rev, vectorSearch: false, GlobalHost1, GlobalHost2);
                config.NodesExt.Add(new NodesExt { Hostname = GlobalHost3, Services = new Services { Kv = 11210 } });
                SetExternalAddress(config, GlobalHost1, "ext-1");
                SetExternalAddress(config, GlobalHost3, "ext-3");
                Assert.Same(config, context.NetworkSelector.Map(config));
                return config;
            }
        }

        private static void SetupCreateGlobalNode(Mock<IClusterNodeFactory> nodeFactory, string host) =>
            nodeFactory.Setup(f => f.CreateClusterNode(new HostEndpointWithPort(host, 11210), It.IsAny<NodeAdapter>()))
                .Returns(CreateGlobalNode(host));

        private static void SetExternalAddress(ConfigBase config, string host, string externalHost)
        {
            config.NodesExt.Single(nodeExt => nodeExt.Hostname == host).AlternateAddresses =
                new Dictionary<string, ExternalAddressesConfig>
                {
                    [NetworkResolution.External] = new() { Hostname = externalHost, Ports = new Services { Kv = 11210 } }
                };
        }

        private static void AddExternalAddress(ConfigBase config, string host)
        {
            // Same host as the internal address, so the existing node is still found by host name.
            config.NodesExt.Single(nodeExt => nodeExt.Hostname == host).AlternateAddresses =
                new Dictionary<string, ExternalAddressesConfig>
                {
                    [NetworkResolution.External] = new() { Hostname = host, Ports = new Services { Kv = 11210 } }
                };
        }

        private static ClusterConfig CreateGlobalConfig(ulong rev, bool vectorSearch, params string[] hosts) =>
            CreateGlobalConfig(revEpoch: 0, rev, vectorSearch, hosts);

        private static ClusterConfig CreateGlobalConfig(ulong revEpoch, ulong rev, bool vectorSearch, params string[] hosts)
        {
            var config = ResourceHelper.ReadResource(@"Documents\Configs\cluster-level-config-rev69.json",
                InternalSerializationContext.Default.ClusterConfig);

            config.RevEpoch = revEpoch;
            config.Rev = rev;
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

        private static ClusterContext CreateContextWithGlobalConfig(ClusterConfig globalConfig,
            string networkResolution = NetworkResolution.Auto, IClusterNodeFactory nodeFactory = null)
        {
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.NetworkResolution = networkResolution;
            // Strict by default, so a test that reaches the new node path fails instead of trying to connect.
            options.AddClusterService<IClusterNodeFactory>(nodeFactory ?? new Mock<IClusterNodeFactory>(MockBehavior.Strict).Object);
            var context = new ClusterContext(new CancellationTokenSource(), options);

            context.NetworkSelector.Map(globalConfig);
            context.Topology.GlobalConfig = globalConfig;
            context.Topology.UpdateClusterCapsConfig(globalConfig);
            context.Topology.UpdateClusterLabels(globalConfig);
            // A node gets its adapter at bootstrap. The prune skips a node with no adapter, as a bootstrap still uses it.
            foreach (var nodeAdapter in globalConfig.GetNodes())
            {
                var node = CreateGlobalNode(nodeAdapter.Hostname);
                node.NodesAdapter = nodeAdapter;
                context.Topology.AddNode(node);
            }

            return context;
        }

        #endregion

        #region Cluster capabilities

        [Fact]
        public void BucketConfigUpdated_NewerBucketConfigWithNewCap_HasClusterCap()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));

            context.BucketConfigUpdated(CreateBucketConfig(0, 11, "vectorSearch"));

            Assert.True(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
            Assert.False(context.GlobalConfig.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        [Fact]
        public void BucketConfigUpdated_OlderBucketConfigWithFewerCaps_KeepsCap()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: true, GlobalHost1, GlobalHost2));

            context.BucketConfigUpdated(CreateBucketConfig(0, 9));

            Assert.True(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
            context.AssertClusterCap(ClusterCapabilities.VECTOR_SEARCH);
        }

        [Fact]
        public void BucketConfigUpdated_HigherRevEpoch_WinsOverHigherRev()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));

            context.BucketConfigUpdated(CreateBucketConfig(1, 5, "vectorSearch"));
            context.BucketConfigUpdated(CreateBucketConfig(0, 100));

            Assert.True(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
            Assert.Equal(new ConfigVersion(1, 5), context.ClusterCapsConfig.ConfigVersion);
        }

        [Fact]
        public void BucketConfigUpdated_NewerConfigWithoutCaps_KeepsCaps()
        {
            var current = CreateGlobalConfig(10, vectorSearch: true, GlobalHost1, GlobalHost2);
            using var context = CreateContextWithGlobalConfig(current);
            var incoming = CreateBucketConfig(0, 11);
            incoming.ClusterCapabilities = null;

            context.BucketConfigUpdated(incoming);

            Assert.Same(current, context.ClusterCapsConfig);
            Assert.True(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
        }

        [Fact]
        public void UpdateClusterCapsConfig_Replace_StoresOlderVersion()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: true, GlobalHost1, GlobalHost2));
            context.BucketConfigUpdated(CreateBucketConfig(0, 20, "vectorSearch"));
            var notifications = 0;
            context.ClusterCapsChanged += () => notifications++;

            var bootstrap = CreateGlobalConfig(5, vectorSearch: false, GlobalHost1, GlobalHost2);
            context.Topology.UpdateClusterCapsConfig(bootstrap, replace: true);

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
        public void BucketConfigUpdated_CapsChange_NotifiesOnce()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));
            var notifications = 0;
            context.ClusterCapsChanged += () => notifications++;

            // An empty search section flattens to the same set as no search section.
            context.BucketConfigUpdated(CreateBucketConfig(0, 11));
            Assert.Equal(0, notifications);

            context.BucketConfigUpdated(CreateBucketConfig(0, 12, "vectorSearch"));
            Assert.Equal(1, notifications);

            context.BucketConfigUpdated(CreateBucketConfig(0, 13, "vectorSearch"));
            context.BucketConfigUpdated(CreateBucketConfig(0, 12, "scoreFusion"));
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
                    context.Topology.UpdateClusterCapsConfig(configs[i]);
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

        #region Cluster labels

        // A lagging node sends a config from before the cluster was renamed.
        [Fact]
        public async Task OlderBucketConfig_AfterNewerClusterConfig_SpanKeepsNewLabels()
        {
            using var context = CreateContextWithGlobalConfig(
                WithLabels(CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2), "old-name", "uuid-1"));
            await context.ClusterConfigUpdatedAsync(
                WithLabels(CreateGlobalConfig(12, vectorSearch: false, GlobalHost1, GlobalHost2), "new-name", "uuid-1"))
                .WaitAsync(Deadline);

            context.BucketConfigUpdated(WithLabels(CreateBucketConfig(0, 11), "old-name", "uuid-1"));

            AssertSpanLabels(context, "new-name", "uuid-1");
        }

        [Fact]
        public async Task OlderClusterConfig_AfterNewerBucketConfig_SpanKeepsNewLabels()
        {
            using var context = CreateContextWithGlobalConfig(
                WithLabels(CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2), "old-name", "uuid-1"));
            context.BucketConfigUpdated(WithLabels(CreateBucketConfig(0, 12), "new-name", "uuid-1"));

            await context.ClusterConfigUpdatedAsync(
                WithLabels(CreateGlobalConfig(11, vectorSearch: false, GlobalHost1, GlobalHost2), "old-name", "uuid-1"))
                .WaitAsync(Deadline);

            AssertSpanLabels(context, "new-name", "uuid-1");
        }

        [Theory]
        [InlineData("new-name", "uuid-1", "new-name", "uuid-1")]
        [InlineData(null, "uuid-1", "old-name", "uuid-1")]
        [InlineData("old-name", "uuid-2", "old-name", "uuid-2")]
        [InlineData("new-name", "uuid-2", "new-name", "uuid-2")]
        [InlineData("new-name", null, "new-name", "uuid-1")]
        public void NewerConfig_TakesItsLabelsAndKeepsKnownFieldItLacks(string name, string uuid,
            string expectedName, string expectedUuid)
        {
            using var context = CreateContextWithGlobalConfig(
                WithLabels(CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2), "old-name", "uuid-1"));

            context.BucketConfigUpdated(WithLabels(CreateBucketConfig(0, 11), name, uuid));

            AssertSpanLabels(context, expectedName, expectedUuid);
        }

        [Fact]
        public void NewerConfigWithSameLabels_ReusesLabels()
        {
            using var context = CreateContextWithGlobalConfig(
                WithLabels(CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2), "name", "uuid-1"));
            var labels = context.ClusterLabels;

            context.BucketConfigUpdated(WithLabels(CreateBucketConfig(0, 11), "name", "uuid-1"));
            context.BucketConfigUpdated(WithLabels(CreateBucketConfig(0, 12), null, "uuid-1"));

            Assert.Same(labels, context.ClusterLabels);

            // The version moved with the reused labels, so the older config does not win.
            context.BucketConfigUpdated(WithLabels(CreateBucketConfig(0, 11), "old-name", "uuid-1"));
            Assert.Same(labels, context.ClusterLabels);
        }

        [Fact]
        public void ConfigWithoutLabels_DoesNotBlockConfigOfSameVersionWithLabels()
        {
            using var context = CreateContextWithGlobalConfig(
                WithLabels(CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2), "old-name", "uuid-1"));

            context.BucketConfigUpdated(CreateBucketConfig(0, 11));
            AssertSpanLabels(context, "old-name", "uuid-1");

            context.BucketConfigUpdated(WithLabels(CreateBucketConfig(0, 11), "new-name", "uuid-1"));
            AssertSpanLabels(context, "new-name", "uuid-1");
        }

        [Fact]
        public void NoConfigWithLabels_SpanHasNoLabels()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));

            context.BucketConfigUpdated(CreateBucketConfig(0, 11));

            Assert.Null(context.ClusterLabels);
            AssertSpanLabels(context, null, null);
        }

        // A rebootstrap can move to another cluster behind the same DNS name, which has lower revisions.
        [Fact]
        public async Task StoreBootstrapConfigAsync_OlderConfigOfAnotherCluster_ReplacesLabels()
        {
            using var context = CreateContextWithGlobalConfig(
                WithLabels(CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2), "old-cluster", "uuid-1"));
            context.BucketConfigUpdated(WithLabels(CreateBucketConfig(0, 20), "old-cluster", "uuid-1"));

            await context.Topology.StoreBootstrapConfigAsync(
                WithLabels(CreateGlobalConfig(5, vectorSearch: false, GlobalHost1, GlobalHost2), "new-cluster", null))
                .WaitAsync(Deadline);

            // A replace keeps no field of the old cluster.
            AssertSpanLabels(context, "new-cluster", null);

            context.BucketConfigUpdated(WithLabels(CreateBucketConfig(0, 6), "new-cluster", "uuid-2"));
            AssertSpanLabels(context, "new-cluster", "uuid-2");
        }

        [Fact]
        public async Task StoreBootstrapConfigAsync_OlderConfigWithoutLabels_ClearsLabels()
        {
            using var context = CreateContextWithGlobalConfig(
                WithLabels(CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2), "old-cluster", "uuid-1"));
            context.BucketConfigUpdated(WithLabels(CreateBucketConfig(0, 20), "old-cluster", "uuid-1"));

            await context.Topology.StoreBootstrapConfigAsync(CreateGlobalConfig(5, vectorSearch: false, GlobalHost1, GlobalHost2))
                .WaitAsync(Deadline);
            AssertSpanLabels(context, null, null);

            // Another config of the new cluster has labels, at the revision of the bootstrap config.
            context.BucketConfigUpdated(WithLabels(CreateBucketConfig(0, 5), "new-cluster", "uuid-2"));
            AssertSpanLabels(context, "new-cluster", "uuid-2");
        }

        [Fact]
        public void RequestSpan_GetsLabelsOfTopology()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));
            context.Topology.UpdateClusterLabels(WithLabels(CreateBucketConfig(0, 11), "name", "uuid-1"));

            var span = Assert.IsType<RequestSpanWrapper>(
                new RequestTracerWrapper(new Mock<IRequestTracer> { DefaultValue = DefaultValue.Mock }.Object, context)
                    .RequestSpan("get"));

            Assert.Same(context.Topology.ClusterLabels, span.ClusterLabels);
            Assert.Null(context.GlobalConfig.ClusterName);
        }

        [Fact]
        public async Task UpdateClusterLabels_ConcurrentReadersAndWriters_ReadPairsAndEndAtNewest()
        {
            using var context = CreateContextWithGlobalConfig(
                CreateGlobalConfig(10, vectorSearch: false, GlobalHost1, GlobalHost2));
            const int lastRev = 2_000;
            // The name and the UUID of each config carry its revision, so a reader can check that they belong together.
            var configs = Enumerable.Range(11, lastRev - 10)
                .Select(rev => WithLabels(CreateBucketConfig(0, (ulong)rev), $"name-{rev}", $"uuid-{rev}"))
                .ToArray();
            var done = 0;

            var readers = Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(() =>
            {
                do
                {
                    if (context.ClusterLabels is { } labels)
                    {
                        Assert.Equal(labels.ClusterName.Substring("name-".Length),
                            labels.ClusterUuid.Substring("uuid-".Length));
                    }
                } while (Volatile.Read(ref done) == 0);
            }, TaskCreationOptions.LongRunning)).ToArray();

            var writers = Enumerable.Range(0, 2).Select(writer => Task.Factory.StartNew(() =>
            {
                for (var i = writer; i < configs.Length; i += 2)
                {
                    context.BucketConfigUpdated(configs[i]);
                }
            }, TaskCreationOptions.LongRunning)).ToArray();

            try
            {
                await Task.WhenAll(writers).WaitAsync(Deadline);
            }
            finally
            {
                Volatile.Write(ref done, 1);
            }
            await Task.WhenAll(readers).WaitAsync(Deadline);

            Assert.Equal($"name-{lastRev}", context.ClusterLabels.ClusterName);
            Assert.Equal($"uuid-{lastRev}", context.ClusterLabels.ClusterUuid);
        }

        private static T WithLabels<T>(T config, string clusterName, string clusterUuid) where T : ConfigBase
        {
            config.ClusterName = clusterName;
            config.ClusterUuid = clusterUuid;
            return config;
        }

        /// <summary>
        /// Asserts the labels that a span of a tracer on this context carries and sets on its inner span.
        /// </summary>
        private static void AssertSpanLabels(ClusterContext context, string clusterName, string clusterUuid)
        {
            var attributes = new Dictionary<string, string>();
            var innerSpan = new Mock<IRequestSpan>();
            innerSpan.Setup(s => s.SetAttribute(It.IsAny<string>(), It.IsAny<string>()))
                .Callback<string, string>((key, value) => attributes[key] = value)
                .Returns(innerSpan.Object);
            var innerTracer = new Mock<IRequestTracer>();
            innerTracer.Setup(t => t.RequestSpan(It.IsAny<string>(), It.IsAny<IRequestSpan>())).Returns(innerSpan.Object);

            var span = Assert.IsType<RequestSpanWrapper>(
                new RequestTracerWrapper(innerTracer.Object, context).RequestSpan("get"));

            Assert.Equal(clusterName, span.ClusterLabels?.ClusterName);
            Assert.Equal(clusterUuid, span.ClusterLabels?.ClusterUuid);
            attributes.TryGetValue(OuterRequestSpans.Attributes.ClusterName, out var spanName);
            attributes.TryGetValue(OuterRequestSpans.Attributes.ClusterUuid, out var spanUuid);
            Assert.Equal(clusterName, spanName);
            Assert.Equal(clusterUuid, spanUuid);
        }

        #endregion

        #region Nodes that share a host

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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(newer));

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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(newer));

            AssertNodePerMapNode(context, newer);
            Assert.Empty(created);
            Assert.DoesNotContain(context.Nodes, node => ReferenceEquals(node, leaving));
            Assert.All(staying, node => Assert.Contains(context.Nodes, x => ReferenceEquals(x, node)));
            Assert.Equal(hosts, staying.Select(node => node.NodesAdapter.CanonicalHostname));
        }

        // NCBC-4454. RFC 0087: a cluster node that leaves the config closes its KV connections, giving the revision.
        [Fact]
        public async Task ConfigUpdated_NodeThatLeft_ClosesItsConnectionsWithTheRevision()
        {
            var pools = new Dictionary<string, Mock<IConnectionPool>>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                DockerOptions(NodeFactory(new List<IClusterNode>())));
            AddGlobalNodes(context, DockerConfig(1, DockerNode(0, kv: true), DockerNode(1, kv: true)),
                endPoint => (pools[endPoint.ToString()] = new Mock<IConnectionPool>()).Object);
            var newer = DockerConfig(2, DockerNode(0, kv: true));
            newer.RevEpoch = 3;
            newer.OnDeserialized();

            await AssertCompleted(context.ClusterConfigUpdatedAsync(newer));

            var left = Assert.Single(pools, p => p.Value.Invocations.Any(i => i.Method.Name == "Dispose")).Value;
            left.Verify(p => p.Dispose(It.Is<KvConnectionEnding>(e =>
                !e.IsUnexpected && e.Reason == "node removed in revision 3.2")), Times.Once);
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
                var bucketConfig = BucketDockerConfig(rev, DockerNode(0, kv: true), DockerNode(1, kv: true),
                    DockerNode(2, query: true), DockerNode(3, search: true));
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
            var nodes = AddGlobalNodes(context, DockerConfig(1, ClusterRunNodes()));
            Assert.Equal(new[] { 12000, 12002, 0, 0 }, nodes.Select(node => node.EndPoint.Port));
            var query = nodes[2];
            var search = nodes[3];
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());

            for (ulong rev = 1; rev <= 2; rev++)
            {
                await AssertCompleted(context.ProcessClusterMapAsync(bucket, ClusterRunBucketConfig(rev)));
            }

            Assert.Empty(created);
            Assert.Equal(4, context.Nodes.Count);
            Assert.Equal((9002, true, false), (query.NodesAdapter.MgmtApi, query.HasQuery, query.HasSearch));
            Assert.Equal((9003, false, true), (search.NodesAdapter.MgmtApi, search.HasQuery, search.HasSearch));
            var kept = DiagnosticsReportProvider.NewestPerNode(context.Nodes).Select(host => host.Node).ToList();
            Assert.Contains(kept, node => ReferenceEquals(node, query));
            Assert.Contains(kept, node => ReferenceEquals(node, search));
        }

        /// <summary>
        /// Two K/V nodes, a query node and a search node, all on 127.0.0.1 with their own ports.
        /// </summary>
        private static NodesExt[] ClusterRunNodes() =>
        [
            ClusterRunNode(0, kv: true), ClusterRunNode(1, kv: true),
            ClusterRunNode(2, query: true), ClusterRunNode(3, search: true)
        ];

        /// <summary>
        /// The config of the bucket "default" on the nodes of <see cref="ClusterRunNodes"/>.
        /// </summary>
        private static BucketConfig ClusterRunBucketConfig(ulong rev)
        {
            var nodes = ClusterRunNodes();
            var config = BucketDockerConfig(rev, nodes);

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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(1, PlainNode(0, kv: true),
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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true))));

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
            context.Topology.UpdateClusterNodesConfig(config);
            context.Dispose();

            await AssertCompleted(context.Topology.AddBootstrapNodesAsync(seed.Object, CancellationToken.None));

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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true))));

            Assert.Empty(context.Nodes);
            var node = Assert.Single(nodes);
            node.Verify(n => n.Dispose(KvConnectionEnding.ClusterDisposed), Times.Once);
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
            context.Topology.UpdateClusterNodesConfig(config);

            await AssertCompleted(context.Topology.AddBootstrapNodesAsync(seed.Object, CancellationToken.None));

            Assert.Empty(context.Nodes);
            seed.Verify(node => node.Dispose(KvConnectionEnding.ClusterDisposed), Times.Once);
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
            context.Topology.UpdateClusterNodesConfig(initial);
            using var lateBucket = bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());

            switch (callSite)
            {
                case "cluster":
                    await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(2, PlainNode(0, kv: true),
                        PlainNode(1, kv: true), PlainNode(3, query: true))));
                    break;
                case "bucket":
                    await AssertCompleted(context.ProcessClusterMapAsync(bucket, PlainBucketConfig(2, "default",
                        PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(3, query: true))));
                    break;
                default:
                    await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(2, PlainNode(0, kv: true),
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
            context.Topology.UpdateClusterNodesConfig(initial);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            NodesExt[] WithQuery() => [PlainNode(0, kv: true), PlainNode(1, kv: true), PlainNode(3, query: true)];

            await AssertCompleted(context.ProcessClusterMapAsync(bucket, PlainBucketConfig(2, "default", WithQuery())));
            var query = Assert.Single(context.Nodes, node => node.EndPoint.Host == PlainHost(3));

            await AssertCompleted(retry == "bucket"
                ? context.ProcessClusterMapAsync(bucket, PlainBucketConfig(2, "default", WithQuery()))
                : context.ClusterConfigUpdatedAsync(DockerConfig(2, WithQuery())));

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
            context.Topology.UpdateClusterNodesConfig(initial);
            using var lateBucket = bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            reconciled = PlainBucketConfig(2, "default", PlainNode(0, kv: true), PlainNode(1, kv: true),
                PlainNode(3, query: true));
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, reconciled));

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(3, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(4, query: true))));
            await again.WaitAsync(Deadline);

            Assert.True(completedAtOnce);
        }

        // NCBC-2422. A bucket config lists a joining KV node in nodesExt before its nodes list holds it. The bucket
        // map gives that entry no KV, but the host already runs KV for the cluster.
        [Fact]
        public async Task ProcessClusterMap_KvNodeMissingFromNodes_GetsAClusterKvNodeWithNoOwner()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            var initial = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true));
            AddGlobalNodes(context, initial);
            context.Topology.UpdateClusterNodesConfig(initial);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            var joining = PlainBucketConfig(2, "default", PlainNode(0, kv: true), PlainNode(1, kv: true),
                PlainNode(2, kv: true));
            joining.Nodes.RemoveAt(2);

            await AssertCompleted(context.ProcessClusterMapAsync(bucket, joining));

            Assert.False(joining.GetNodes().Single(nodeAdapter => nodeAdapter.Hostname == PlainHost(2)).IsKvNode);
            var node = Assert.Single(created);
            Assert.Equal(new HostEndpointWithPort(PlainHost(2), 11210), node.EndPoint);
            Assert.True(node.HasKv);
            Assert.Null(node.Owner);
            Assert.Single(context.Nodes, clusterNode => clusterNode.EndPoint.Host == PlainHost(2));
            Assert.Equal(11210, joining.NodesExt[2].Services.Kv);
        }

        // A bucket can be named CLUSTER. Its config leaves the cluster config as it is and gives the bucket its nodes.
        [Fact]
        public async Task ProcessClusterMap_BucketNamedCluster_KeepsTheClusterConfigAndGivesTheBucketItsNodes()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            var initial = DockerConfig(1, PlainNode(0, kv: true), PlainNode(1, kv: true));
            AddGlobalNodes(context, initial);
            context.Topology.UpdateClusterNodesConfig(initial);
            using var bucket = new LateBucket("CLUSTER", context, Task.CompletedTask, new AsyncCounter());
            var config = PlainBucketConfig(2, "CLUSTER", PlainNode(0, kv: true), PlainNode(1, kv: true));

            context.BucketConfigUpdated(config);
            await AssertCompleted(context.ProcessClusterMapAsync(bucket, config));

            Assert.Same(initial, context.GlobalConfig);
            Assert.Equal([PlainHost(0), PlainHost(1)],
                bucket.Nodes.Select(node => node.EndPoint.Host).OrderBy(host => host, StringComparer.Ordinal));
            Assert.All(bucket.Nodes, node => Assert.Same(bucket, node.Owner));
            Assert.Empty(created);
        }

        // NCBC-4444. RFC 48 pairs nodesExt with nodes by index. The host of the entry past the end of the nodes list
        // is a substring of a nodes entry ("10.1.0.1" in "10.1.0.12:8091"), but the bucket does not claim it.
        [Fact]
        public async Task ProcessClusterMap_EntryPastTheEndWithASubstringHost_IsNotABucketNode()
        {
            var created = new List<IClusterNode>();
            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                PlainOptions(NodeFactory(created)));
            var initial = DockerConfig(1, PlainNode(0, kv: true), PlainNode(10, kv: true));
            AddGlobalNodes(context, initial);
            context.Topology.UpdateClusterNodesConfig(initial);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            var other = new NodesExt { Hostname = "10.1.0.1", Services = new Services { Mgmt = 8091, Kv = 11210 } };
            var config = PlainBucketConfig(2, "default", PlainNode(0, kv: true), PlainNode(10, kv: true), other);
            config.Nodes.RemoveAt(2);

            await AssertCompleted(context.ProcessClusterMapAsync(bucket, config));

            Assert.Equal([PlainHost(10), PlainHost(0)],
                bucket.Nodes.Select(node => node.EndPoint.Host).OrderBy(host => host));
            var node = Assert.Single(created);
            Assert.Equal(new HostEndpointWithPort("10.1.0.1", 11210), node.EndPoint);
            Assert.Null(node.Owner);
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
            context.Topology.UpdateClusterNodesConfig(initial);
            using var bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(7, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));
            var nodes = context.Nodes.ToList();

            var stale = DockerConfig(rev);
            Assert.Throws<ServiceMissingException>(() => stale.GetClusterNodes());
            await AssertCompleted(context.ClusterConfigUpdatedAsync(stale));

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
            context.Topology.UpdateClusterNodesConfig(initial);
            using var lateBucket = bucket = new LateBucket("default", context, Task.CompletedTask, new AsyncCounter());
            await AssertCompleted(context.ProcessClusterMapAsync(bucket,
                PlainBucketConfig(5, "default", PlainNode(0, kv: true), PlainNode(1, kv: true))));
            var nodeCount = context.Nodes.Count;

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(9, PlainNode(0, kv: true),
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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(4, DockerNode(0, kv: true),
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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(5, DockerNode(0, kv: true),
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
            await AssertCompleted(context.ClusterConfigUpdatedAsync(older));

            Assert.Same(older, context.GlobalConfig);
            Assert.Same(bucketConfig, context.Topology.ClusterNodesConfig);
            Assert.Equal(nodes, context.Nodes.ToList());
            Assert.Empty(created);

            var equal = DockerConfig(5, DockerNode(0, kv: true), DockerNode(1, kv: true));
            await AssertCompleted(context.ClusterConfigUpdatedAsync(equal));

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
            await AssertCompleted(context.ClusterConfigUpdatedAsync(current));
            var nodes = context.Nodes.ToList();

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(rev, DockerNode(0, kv: true),
                DockerNode(1, kv: true), DockerNode(2, query: true))));

            Assert.Same(current, context.GlobalConfig);
            Assert.Same(bucketConfig, context.Topology.ClusterNodesConfig);
            Assert.Equal(nodes, context.Nodes.ToList());
            Assert.Empty(created);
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
        // then gives it no KV, also on the alternate network, but nodesExt still lists it.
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
            Assert.False(incoming.GetNodes().Single(nodeAdapter => nodeAdapter.CanonicalHostname == DockerHost(2))
                .IsKvNode);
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
            context.Topology.AddNode(seed);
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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(12, PlainNode(0, kv: true),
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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(12, PlainNode(0, kv: true),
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
                pool.Setup(p => p.Dispose(It.IsAny<KvConnectionEnding>())).Callback(() =>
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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(12, PlainNode(0, kv: true))));

            Assert.NotNull(newer);
            Assert.True(newer.Status == TaskStatus.RanToCompletion, "The newer config did not take the lock free path.");
            Assert.Equal(13UL, context.Topology.ClusterNodesConfig.Rev);
            Assert.Contains(context.Topology.ClusterNodesConfig.GetClusterNodes(), entry => entry.Hostname == keptHost);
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
            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(5, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(2, query: true))));
            using var memcached = new LateBucket("cache", context, Task.CompletedTask, new AsyncCounter(),
                bucketType: BucketType.Memcached);

            await AssertCompleted(context.ProcessClusterMapAsync(memcached,
                PlainBucketConfig(9, "cache", PlainNode(0, kv: true), PlainNode(1, kv: true))));

            Assert.Contains(context.Nodes, node => node.EndPoint.Host == PlainHost(2));

            // The view stayed at rev 5, so a cluster config at rev 7 still applies.
            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(7, PlainNode(0, kv: true),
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

            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(12, PlainNode(0, kv: true),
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
            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(20, PlainNode(0, kv: true),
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
            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(20, PlainNode(0, kv: true),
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
            await AssertCompleted(context.ClusterConfigUpdatedAsync(DockerConfig(6, PlainNode(0, kv: true),
                PlainNode(1, kv: true), PlainNode(2, query: true))));

            Assert.DoesNotContain(context.Nodes, node => node.EndPoint.Host == PlainHost(2));
            Assert.Empty(created);
        }

        /// <summary>
        /// Lists only nodes 0 and 1 in the bucket's nodes list.
        /// </summary>
        private static BucketConfig ServedByTwoNodes(BucketConfig config)
        {
            config.Nodes = [new Node { Hostname = $"{DockerHost(0)}:8091" }, new Node { Hostname = $"{DockerHost(1)}:8091" }];
            return config;
        }

        #endregion
    }
}
