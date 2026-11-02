using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.KeyValue;
using Couchbase.Management.Buckets;
using Couchbase.Management.Collections;
using Couchbase.Management.Views;
using Couchbase.Test.Common.Utils;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Couchbase.Views;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core
{
    internal static class ClusterContextTestHelpers
    {
        // Bounds each wait on a background rebootstrap, so a regression fails instead of hanging.
        internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Minimal <see cref="BucketBase"/> whose BootstrapAsync completes only when told to, so a
        /// test can control when a bootstrap succeeds or fails relative to Dispose().
        /// </summary>
        internal class LateBucket : BucketBase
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
                    NoopRequestTracer.Instance,
                    new Mock<IOperationConfigurator>().Object,
                    new BestEffortRetryStrategy(),
                    new BucketConfig { Name = name })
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

        internal static IClusterNode CreateGlobalNode(string host)
        {
            var endPoint = new HostEndpointWithPort(host, 11210);
            var node = new Mock<IClusterNode>();
            node.Setup(n => n.EndPoint).Returns(endPoint);
            node.Setup(n => n.KeyEndPoints).Returns(new[] { endPoint });
            node.Setup(n => n.Owner).Returns((IBucket)null);
            node.SetupProperty(n => n.NodesAdapter);
            return node.Object;
        }

        /// <summary>
        /// The node with its owner set, as the factory returns a bucket node.
        /// </summary>
        internal static IClusterNode Owned(IClusterNode node, IBucket owner)
        {
            node.Owner = owner;
            return node;
        }

        // On a local Docker cluster every node has the external host localhost with its own ports.
        // Nodes with no K/V service then share the endpoint localhost:0.
        internal static string DockerHost(int index) => $"172.18.0.{index + 2}";

        internal static int DockerKvPort(int index) => 32010 + 100 * index;

        internal static NodesExt DockerNode(int index, bool kv = false, bool query = false, bool search = false)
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

        /// <summary>
        /// A config as the parser gives it to a client outside the Docker network. With a node that has an external
        /// address it is on the external network, and on the default network if not.
        /// </summary>
        internal static ClusterConfig DockerConfig(ulong rev, params NodesExt[] nodes) =>
            DockerConfig<ClusterConfig>(rev, nodes);

        private static TConfig DockerConfig<TConfig>(ulong rev, NodesExt[] nodes) where TConfig : ConfigBase, new()
        {
            var config = RawDockerConfig<TConfig>(rev, nodes);
            if (nodes.Any(node => node.AlternateAddresses is not null))
            {
                config.ApplyNetwork(NetworkResolution.External);
            }
            return config;
        }

        /// <summary>
        /// A config as the server sends it, with no network, for a seed that maps it with the selector of the context.
        /// </summary>
        internal static ClusterConfig RawDockerConfig(ulong rev, params NodesExt[] nodes) =>
            RawDockerConfig<ClusterConfig>(rev, nodes);

        private static TConfig RawDockerConfig<TConfig>(ulong rev, NodesExt[] nodes) where TConfig : ConfigBase, new()
        {
            var config = new TConfig { Rev = rev, NodesExt = nodes.ToList() };
            config.OnDeserialized();
            return config;
        }

        internal static ClusterOptions DockerOptions(IClusterNodeFactory nodeFactory)
        {
            var options = new ClusterOptions().WithConnectionString($"couchbase://localhost:{DockerKvPort(0)}")
                .WithPasswordAuthentication("username", "password");
            options.NetworkResolution = NetworkResolution.External;
            options.AddClusterService(nodeFactory);
            return options;
        }

        /// <summary>
        /// A seed whose config fetch maps the config with the network selector of the context, as the parser of a real
        /// node does, and gives null when the selector ignores it. The fetch of a DNS SRV rebootstrap picks the network
        /// again. The context is read at fetch time, which means a test can build it after the seed.
        /// </summary>
        internal static Mock<IClusterNode> SeedNode(HostEndpointWithPort endPoint, ClusterConfig config,
            Func<ClusterContext> context)
        {
            var seed = new Mock<IClusterNode>();
            seed.SetupAllProperties();
            seed.Setup(node => node.EndPoint).Returns(endPoint);
            seed.Setup(node => node.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => context().NetworkSelector.Map(config));
            seed.Setup(node => node.GetClusterConfigAndPickNetwork(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => context().NetworkSelector.MapAgain(config));
            return seed;
        }

        internal static Mock<IClusterNode> SeedNode(HostEndpointWithPort endPoint, ClusterConfig config)
        {
            var seed = new Mock<IClusterNode>();
            seed.SetupAllProperties();
            seed.Setup(node => node.EndPoint).Returns(endPoint);
            seed.Setup(node => node.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(config);
            seed.Setup(node => node.GetClusterConfigAndPickNetwork(It.IsAny<CancellationToken>()))
                .ReturnsAsync(config);
            return seed;
        }

        /// <summary>
        /// A strict factory. A cluster node joins at once, and <paramref name="onClusterNode"/> runs while the reconcile
        /// creates it, so a test can apply another config in the middle of a reconcile.
        /// </summary>
        internal static IClusterNodeFactory NodeFactory(List<IClusterNode> created, IClusterNode seed = null,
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

        internal static List<IClusterNode> AddGlobalNodes(ClusterContext context, ClusterConfig config,
            Func<HostEndpointWithPort, IConnectionPool> connectionPools = null)
        {
            context.Topology.GlobalConfig = config;
            var nodes = config.GetNodes()
                .Select(nodeAdapter =>
                {
                    var endPoint = HostEndpointWithPort.Create(nodeAdapter, context.ClusterOptions);
                    return CreateGlobalNode(endPoint, nodeAdapter, connectionPools?.Invoke(endPoint));
                })
                .ToList();
            nodes.ForEach(context.Topology.AddNode);
            return nodes;
        }

        /// <summary>
        /// Asserts one node per map node, at the endpoint of that map node and with its adapter.
        /// </summary>
        internal static void AssertNodePerMapNode(ClusterContext context, ClusterConfig config)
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
        internal static Task AssertCompleted(Task task)
        {
            Assert.True(task.IsCompleted, "The call waits on something that no mock completes.");
            return task;
        }

        internal static string PlainHost(int index) => $"10.1.0.{index + 2}";

        /// <summary>
        /// A node on the default network, with no alternate address.
        /// </summary>
        internal static NodesExt PlainNode(int index, bool kv = false, bool query = false) =>
            new()
            {
                Hostname = PlainHost(index),
                Services = new Services { Mgmt = 8091, Kv = kv ? 11210 : 0, N1Ql = query ? 8093 : 0 }
            };

        /// <summary>
        /// A bucket config whose nodes list has the K/V nodes, as the server sends it.
        /// </summary>
        internal static BucketConfig PlainBucketConfig(ulong rev, string name, params NodesExt[] nodes)
        {
            var config = BucketDockerConfig(rev, nodes, name);
            config.Nodes = nodes.Where(node => node.Services.Kv > 0)
                .Select(node => new Node { Hostname = $"{node.Hostname}:8091" })
                .ToList();
            return config;
        }

        internal static ClusterOptions PlainOptions(IClusterNodeFactory nodeFactory)
        {
            var options = new ClusterOptions().WithConnectionString($"couchbase://{PlainHost(0)}")
                .WithPasswordAuthentication("username", "password");
            options.AddClusterService(nodeFactory);
            return options;
        }

        internal static BucketConfig BucketDockerConfig(ulong rev, params NodesExt[] nodes) =>
            BucketDockerConfig(rev, nodes, "default");

        internal static BucketConfig BucketDockerConfig(ulong rev, NodesExt[] nodes, string name)
        {
            var config = DockerConfig<BucketConfig>(rev, nodes);
            config.Name = name;
            return config;
        }

        internal static IClusterNode CreateGlobalNode(HostEndpointWithPort endPoint, NodeAdapter nodeAdapter,
            IConnectionPool connectionPool = null)
        {
            var mockConnectionPoolFactory = new Mock<IConnectionPoolFactory>();
            mockConnectionPoolFactory
                .Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>()))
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
                new Mock<IOperationConfigurator>().Object,
                new Mock<ILogger<KvConnectionInitializer>>().Object
            );
        }

        internal static IClusterNode CreateMockedNode(string hostname, int port, NodeAdapter nodeAdapter = null)
        {
            nodeAdapter ??= new NodeAdapter
            {
                Hostname = hostname,
                KeyValue = port
            };

            return CreateGlobalNode(new HostEndpointWithPort(hostname, port), nodeAdapter);
        }
    }
}
