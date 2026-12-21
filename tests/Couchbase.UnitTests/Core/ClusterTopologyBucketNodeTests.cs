using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Management.Buckets;
using Couchbase.Test.Common.Utils;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Moq;
using Xunit;
using static Couchbase.UnitTests.Core.ClusterContextTestHelpers;

namespace Couchbase.UnitTests.Core
{
    [Collection("ClusterContext")]
    public class ClusterTopologyBucketNodeTests
    {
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
            pool.Verify(x => x.Dispose(It.IsAny<KvConnectionEnding>()), Times.Never);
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
            context.Topology.UpdateClusterNodesConfig(initial);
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
            pool.Verify(x => x.Dispose(It.Is<KvConnectionEnding>(e => !e.IsUnexpected && e.Reason.StartsWith("node removed in revision "))), Times.Once);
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
            context.Topology.UpdateClusterNodesConfig(initial);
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
            context.Topology.UpdateClusterNodesConfig(initial);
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
            context.Topology.UpdateClusterNodesConfig(initial);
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
                poolFactory.Setup(x => x.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>())).Returns(pool);
                ClusterNodeFactory nodeFactory = null;
                Factory = BucketNodeFactory((endPoint, nodeAdapter, owner) =>
                    nodeFactory!.CreateBucketNode(endPoint, nodeAdapter, owner));
                Context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(),
                    PlainOptions(Factory.Object));
                nodeFactory = new ClusterNodeFactory(Context, poolFactory.Object, new Mock<ILogger<ClusterNode>>().Object,
                    new Mock<ILogger<KvConnectionInitializer>>().Object,
                    new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                    new Mock<ISaslMechanismFactory>().Object, new Redactor(RedactionLevel.None), NoopRequestTracer.Instance,
                    new Mock<IOperationConfigurator>().Object);
                var initial = DockerConfig(1, clusterNodes.Length > 0 ? clusterNodes : [PlainNode(0, kv: true)]);
                AddGlobalNodes(Context, initial);
                Context.Topology.UpdateClusterNodesConfig(initial);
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
    }
}
