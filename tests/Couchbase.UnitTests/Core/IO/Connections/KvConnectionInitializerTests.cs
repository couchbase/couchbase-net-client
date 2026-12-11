using System;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Connections.Channels;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;
using Xunit.Abstractions;
using BucketNotFoundException = Couchbase.Management.Buckets.BucketNotFoundException;

namespace Couchbase.UnitTests.Core.IO.Connections
{
    [Collection("ClusterNode")]
    public class KvConnectionInitializerTests : ClusterNodeTestBase
    {
        public KvConnectionInitializerTests(ITestOutputHelper outputHelper) : base(outputHelper) { }

        /// <summary>
        /// A failed HELO used to be swallowed: the status was discarded, GetValue() returned null,
        /// and the caller quietly assigned ServerFeatureSet.Empty - leaving a connection in the pool
        /// with no negotiated features while operations were still framed as though it had them,
        /// which is how a rejected HELO produces corrupted document keys (NCBC-4146, NCBC-4287).
        /// </summary>
        [Fact]
        public async Task Failed_Hello_Fails_The_Connection()
        {
            using var clusterNode = MockClusterNode("default");

            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ConnectionId).Returns(1UL);
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(),
                    It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) =>
                {
                    //Anything but Success. Not TransportFailure, which already had its own
                    //ConnectException path, so this exercises the new check rather than the old one.
                    op.HandleOperationCompleted(
                        AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.InternalError));
                    return default;
                });

            var exception = await Assert.ThrowsAsync<ConnectException>(() =>
                clusterNode.ConnectionInitializer.InitializeConnectionAsync(connection.Object, default));

            Assert.Contains("HELO failed", exception.Message);
        }

        // The server can push a config as soon as HELLO grants it, before the handshake ends.
        [Fact]
        public async Task InitializeConnection_SetsTheServerRequestHandlerBeforeHelloIsSent()
        {
            // Arrange

            using var clusterNode = MockClusterNode("default");
            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ConnectionId).Returns(1UL);
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            connection.SetupProperty(c => c.OnServerRequest);
            Action<ReadOnlyMemory<byte>> handlerAtHello = null;
            var sends = 0;
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(),
                    It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) =>
                {
                    if (sends++ == 0)
                    {
                        Assert.IsType<Hello>(op);
                        handlerAtHello = connection.Object.OnServerRequest;
                    }

                    // Ends the handshake at HELLO.
                    op.HandleOperationCompleted(
                        AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.InternalError));
                    return default;
                });

            // Act

            await Assert.ThrowsAsync<ConnectException>(() =>
                clusterNode.ConnectionInitializer.InitializeConnectionAsync(connection.Object, default)
                    .WaitAsync(Deadline));

            // Assert

            Assert.NotNull(handlerAtHello);
            Assert.Equal(nameof(ClusterNode.HandleServerRequest), handlerAtHello.Method.Name);
            Assert.Same(clusterNode, handlerAtHello.Target);
        }

        [Fact]
        public async Task Hello_PushConfigOn_AsksForTheBriefPushAndNotTheFullPush()
        {
            var requested = await CaptureHelloFeaturesAsync(enablePushConfig: true);

            Assert.Contains(ServerFeatures.Duplex, requested);
            Assert.Contains(ServerFeatures.ClustermapChangeNotificationBrief, requested);
            Assert.Contains(ServerFeatures.GetClusterConfigWithKnownVersion, requested);
            Assert.Contains(ServerFeatures.DedupeNotMyVbucketClustermap, requested);
            Assert.DoesNotContain(ServerFeatures.ClustermapChangeNotification, requested);
        }

        [Fact]
        public async Task Hello_PushConfigOff_AsksForTheConfigFeaturesButNoPush()
        {
            var requested = await CaptureHelloFeaturesAsync(enablePushConfig: false);

            Assert.Contains(ServerFeatures.Duplex, requested);
            Assert.Contains(ServerFeatures.GetClusterConfigWithKnownVersion, requested);
            Assert.Contains(ServerFeatures.DedupeNotMyVbucketClustermap, requested);
            Assert.DoesNotContain(ServerFeatures.ClustermapChangeNotificationBrief, requested);
            Assert.DoesNotContain(ServerFeatures.ClustermapChangeNotification, requested);
        }

        private async Task<ServerFeatures[]> CaptureHelloFeaturesAsync(bool enablePushConfig)
        {
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.Experiments.EnablePushConfig = enablePushConfig;
            using var context = new ClusterContext(null, options);
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object);

            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ConnectionId).Returns(1UL);
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            ServerFeatures[] requested = null;
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(),
                    It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) =>
                {
                    requested ??= Assert.IsType<Hello>(op).Content;

                    // Ends the handshake at HELLO.
                    op.HandleOperationCompleted(
                        AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.InternalError));
                    return default;
                });

            await Assert.ThrowsAsync<ConnectException>(() =>
                clusterNode.ConnectionInitializer.InitializeConnectionAsync(connection.Object, default)
                    .WaitAsync(Deadline));

            Assert.NotNull(requested);
            return requested;
        }

        // A pool can finish a connect after its node is disposed. That connection must not get SELECT_BUCKET
        // without HELLO and authentication.
        [Fact]
        public async Task DisposedNode_NewConnection_GetsNoSelectBucketAndIsDisposed()
        {
            // Arrange

            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object);

            var connection = new Mock<IConnection>();
            var connectionFactory = new Mock<IConnectionFactory>();
            connectionFactory
                .Setup(m => m.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(connection.Object);

            using var pool = new ChannelConnectionPool(clusterNode.ConnectionInitializer, connectionFactory.Object,
                new Mock<IConnectionPoolScaleController>().Object, new Redactor(RedactionLevel.None),
                NullLogger<ChannelConnectionPool>.Instance, new FakeTimeProvider(), 1024, bucketName: "default");

            clusterNode.Dispose();

            // Act

            await Assert.ThrowsAsync<SocketNotAvailableException>(() => pool.ScaleAsync(1).WaitAsync(Deadline));

            // Assert

            connection.Verify(
                c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(), It.IsAny<CancellationToken>()),
                Times.Never);
            connection.Verify(c => c.Dispose(), Times.Once);
        }

        // A refused bucket fails the connect, and the pool that opened the connection retries.
        [Fact]
        public async Task SelectBucketOnAConnection_KeyNotFound_ThrowsBucketNotFoundAndDisposesTheConnection()
        {
            // Arrange

            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object, "travel-sample");

            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.KeyNotFound));
                    return default;
                });

            // Act

            var thrown = await Assert.ThrowsAsync<BucketNotFoundException>(() => clusterNode.ConnectionInitializer
                .SelectBucketAsync(connection.Object, "travel-sample").WaitAsync(Deadline));

            // Assert

            Assert.Contains("travel-sample", thrown.Message);
            var inner = Assert.IsType<DocumentNotFoundException>(thrown.InnerException);
            var kvContext = Assert.IsType<KeyValueErrorContext>(inner.Context);
            Assert.Equal(ResponseStatus.KeyNotFound, kvContext.Status);
            connection.Verify(c => c.Dispose(), Times.Once);
        }
    }
}
