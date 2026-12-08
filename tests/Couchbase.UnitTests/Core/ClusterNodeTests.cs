using System;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Test.Common.Utils;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Couchbase.UnitTests.Core
{
    [Collection("ClusterNode")]
    public class ClusterNodeTests : ClusterNodeTestBase
    {
        public ClusterNodeTests(ITestOutputHelper outputHelper) : base(outputHelper) { }

        [Fact]
        public void Test_GetHashCode()
        {
            var pool = new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy());

            var beerSample = new Mock<IBucket>();
                beerSample
                    .Setup(x => x.Name)
                    .Returns("beer-sample");

            var node1 = new ClusterNode(new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), pool, new CircuitBreaker(),
                new Mock<IOperationConfigurator>().Object)
            {
                Owner = beerSample.Object,
                EndPoint = new HostEndpointWithPort("127.0.0.1", 10210)
            };

            var travelSample = new Mock<IBucket>();
            travelSample
                .Setup(x => x.Name)
                .Returns("travel-sample");
            var node2 = new ClusterNode(new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), pool, new CircuitBreaker(),
                new Mock<IOperationConfigurator>().Object)
            {
                Owner = travelSample.Object,
                EndPoint = new HostEndpointWithPort("127.0.0.1", 10210)
            };

            Assert.NotEqual(node1.GetHashCode(), node2.GetHashCode());
        }

        [Fact]
        public async Task External_Cancellation_Is_Not_TimeoutException()
        {
            using var clusterNode = MockClusterNode("default");
            var op = new Get<object>();
            var cancelled = new CancellationToken(canceled: true);
            var cancellationTokenPair = new CancellationTokenPair(new CancellationTokenPairSource(externalToken: cancelled));
            await Assert.ThrowsAsync<OperationCanceledException>(() => clusterNode.SendAsync(op, cancellationTokenPair));
        }

        [Fact]
        public async Task Internal_Cancellation_Is_TimeoutException()
        {
            using var clusterNode = MockClusterNode("default");
            var op = new Get<object>();
            var cts = new CancellationTokenPairSource();
#if NET8_0_OR_GREATER
            await cts.CancelAsync();
#else
            cts.Cancel();
#endif

            var cancellationTokenPair = new CancellationTokenPair(cts);
            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => clusterNode.SendAsync(op, cancellationTokenPair));
        }

        [Fact]
        public void Test_ClusterNodeCollection()
        {
            using var clusterNode1 = MockClusterNode("default1", "localhost1");
            using var clusterNode2 = MockClusterNode("default2", "localhost2");
            using var clusterNode3 = MockClusterNode("default1", "localhost1");
            using var clusterNode4 = MockClusterNode("default2", "localhost2");

            var nodes = new BucketNodeList
            {
                clusterNode3,
                clusterNode1,
                clusterNode2,
                clusterNode4
            };

            nodes.Remove(clusterNode1.EndPoint, "default1", out var node1);
            nodes.Remove(clusterNode2.EndPoint, "default2", out var node2);
            nodes.Remove(clusterNode3.EndPoint, "default1", out var node3);
            nodes.Remove(clusterNode4.EndPoint, "default2", out var node4);

            nodes.Add(clusterNode3);
            nodes.Add(clusterNode1);
            nodes.Add(clusterNode2);
            nodes.Add(clusterNode4);

            nodes.Remove(clusterNode1.EndPoint, "default1", out node1);
            nodes.Remove(clusterNode2.EndPoint, "default2", out node2);
            nodes.Remove(clusterNode3.EndPoint, "default1", out node3);
            nodes.Remove(clusterNode4.EndPoint, "default2", out node4);
        }

        /// <summary>
        /// The error map is fetched after HELO, so it is still null when HELO itself fails. The
        /// "not found in Error Map" warning claims a lookup that never happened, which sends anyone
        /// reading the log after a failed HELO looking at the error map instead of the handshake.
        /// </summary>
        [Fact]
        public async Task Failed_Hello_Does_Not_Blame_The_Error_Map()
        {
            var logger = new Mock<ILogger<ClusterNode>>();
            logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

            using var clusterNode = MockClusterNode("default", logger: logger.Object);

            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ConnectionId).Returns(1UL);
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(),
                    It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(
                        AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.InternalError));
                    return default;
                });

            await Assert.ThrowsAsync<ConnectException>(() =>
                clusterNode.ConnectionInitializer.InitializeConnectionAsync(connection.Object, default));

            logger.Verify(
                l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception, string>>()),
                Times.Never);
        }

        [Fact]
        public async Task NotMyVBucket_WithNoConfig_FetchesNothing()
        {
            // Like the Java SDK, the op retries and the config comes from a push or a poll.
            using var context = CreateContextWithoutPolling();
            using var bucket = new CouchbaseBucket("default", context, new Mock<IScopeFactory>().Object,
                new Mock<IRetryOrchestrator>().Object, new Mock<IVBucketKeyMapperFactory>().Object,
                new Mock<ILogger<CouchbaseBucket>>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object, new BestEffortRetryStrategy(), new BucketConfig(),
                context.ServiceProvider.GetRequiredService<IConfigRefresherFactory>());
            var bucketNode = MockKvNode(owner: bucket, onFetch: () => { });
            bucket.Nodes.Add(bucketNode.Object);
            bucket.ConfigRefresher.Start();

            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(
                        AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.VBucketBelongsToAnotherServer));
                    return Task.CompletedTask;
                });
            using var clusterNode = CreateClusterNode(context, pool.Object);
            clusterNode.Owner = bucket;

            using var op = new Get<object> { Key = "key" };
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer, await clusterNode.SendAsync(op));

            pool.Verify(p => p.TrySendImmediatelyAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()), Times.Never);
            bucketNode.Verify(x => x.GetClusterMap(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task GetClusterMap_WithAFailedStatus_Throws()
        {
            // A null config means the server has nothing newer, so a failure must not return one.
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.TrySendImmediatelyAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.TemporaryFailure));
                    return Task.FromResult(true);
                });
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            using var clusterNode = CreateClusterNode(context, pool.Object);

            await Assert.ThrowsAsync<TemporaryFailureException>(() => clusterNode.GetClusterMap());
        }

        [Fact]
        public async Task GetClusterMap_WithATimeout_TimesOutAfterItAndNotAfterKvTimeout()
        {
            // The node never replies.
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.TrySendImmediatelyAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.KvTimeout = TimeSpan.FromHours(1);
            using var context = new ClusterContext(null, options);
            using var clusterNode = CreateClusterNode(context, pool.Object);

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() =>
                clusterNode.GetClusterMap(timeout: TimeSpan.FromMilliseconds(50)).WaitAsync(Deadline));
        }

        [Fact]
        public async Task CreateAndConnectAsync_FirstConnectFails_DisposesTheNodeAndThrowsTheSameException()
        {
            // Arrange

            using var context = new ClusterContext(new CancellationTokenSource(),
                new ClusterOptions().WithPasswordAuthentication("username", "password"));
            var error = new AuthenticationFailureException("Bad credentials.");

            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.InitializeAsync(It.IsAny<CancellationToken>())).Returns(Task.FromException(error));
            var connectionPoolFactory = new Mock<IConnectionPoolFactory>();
            connectionPoolFactory.Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>())).Returns(pool.Object);

            var loggerFactory = new TestOutputLoggerFactory(outputHelper);
            var factory = new ClusterNodeFactory(context, connectionPoolFactory.Object,
                new Logger<ClusterNode>(loggerFactory),
                new Logger<KvConnectionInitializer>(loggerFactory),
                new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                new Mock<ISaslMechanismFactory>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance, new Mock<IOperationConfigurator>().Object);

            // Act

            var thrown = await Assert.ThrowsAsync<AuthenticationFailureException>(
                () => factory.CreateAndConnectAsync(new HostEndpointWithPort("localhost", 11210)).WaitAsync(Deadline));

            // Assert

            Assert.Same(error, thrown);
            pool.Verify(p => p.Dispose(), Times.Once);
        }

        [Fact]
        public void BucketNode_HasItsBucketNameBeforeThePoolIsCreated()
        {
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            string nameAtPoolCreation = "not read";
            var connectionPoolFactory = new Mock<IConnectionPoolFactory>();
            connectionPoolFactory
                .Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>()))
                .Callback((IConnectionInitializer _, string bucketName) => nameAtPoolCreation = bucketName)
                .Returns(new Mock<IConnectionPool>().Object);

            using var node = CreateClusterNode(context, connectionPoolFactory.Object, "travel-sample");

            Assert.Equal("travel-sample", nameAtPoolCreation);
            Assert.Equal("travel-sample", node.BucketName);
        }

        [Fact]
        public void ClusterNode_HasNoBucketNameWhenThePoolIsCreated()
        {
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            string nameAtPoolCreation = "not read";
            var connectionPoolFactory = new Mock<IConnectionPoolFactory>();
            connectionPoolFactory
                .Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>()))
                .Callback((IConnectionInitializer _, string bucketName) => nameAtPoolCreation = bucketName)
                .Returns(new Mock<IConnectionPool>().Object);

            using var node = CreateClusterNode(context, connectionPoolFactory.Object);

            Assert.Null(nameAtPoolCreation);
        }

        [Fact]
        public void BucketNode_OwnerOfAnotherBucket_IsRejected()
        {
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            using var node = CreateClusterNode(context, new Mock<IConnectionPool>().Object, "travel-sample");
            var other = new Mock<IBucket>();
            other.SetupGet(x => x.Name).Returns("beer-sample");

            Assert.Throws<ArgumentException>(() => node.Owner = other.Object);

            Assert.Null(node.Owner);
            Assert.Equal("travel-sample", node.BucketName);
        }

        [Fact]
        public void BucketNode_OwnerOfItsBucket_IsSet()
        {
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            using var node = CreateClusterNode(context, new Mock<IConnectionPool>().Object, "travel-sample");
            var bucket = new Mock<IBucket>();
            bucket.SetupGet(x => x.Name).Returns("travel-sample");

            node.Owner = bucket.Object;

            Assert.Same(bucket.Object, node.Owner);
        }
    }
}
