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
using static Couchbase.UnitTests.Core.ClusterContextTestHelpers;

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
                clusterNode.ConnectionInitializer.InitializeConnectionAsync(connection.Object, null, default));

            Assert.Contains("HELO failed", exception.Message);
        }

        // NCBC-4454. A HELLO failure leaves the attempt in stage hello. Once HELLO and the error map succeed, the
        // attempt moves to stage auth before the SASL steps, so an authentication failure reports stage auth.
        [Theory]
        [InlineData(ResponseStatus.InternalError, "Hello")]
        [InlineData(ResponseStatus.Success, "Auth")]
        public async Task InitializeConnection_SetsTheStageTheAttemptFailedIn(ResponseStatus status, string expected)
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
                    op.HandleOperationCompleted(op.OpCode == OpCode.GetErrorMap && status == ResponseStatus.Success
                        ? ResponseWithBody(op, Couchbase.UnitTests.Utils.ResourceHelper.ReadResource("kv-error-map.json"))
                        : AsyncState.BuildErrorResponse(op.Opaque, status));
                    return default;
                });
            var attempt = new KvConnectAttempt(1, TimeProvider.System) { Stage = KvConnectStage.Hello };

            // With every reply a bare Success, the mock SASL mechanism factory gives no mechanism, so the
            // authentication fails.
            var initialize = AssertCompleted(
                clusterNode.ConnectionInitializer.InitializeConnectionAsync(connection.Object, attempt, default));
            await Assert.ThrowsAnyAsync<Exception>(() => initialize);

            Assert.Equal(expected, attempt.Stage.ToString());
        }

        // NCBC-4454. RFC 0087: HELLO sends the connection's ID exactly as the SDK logs it, with the SDK instance.
        [Fact]
        public async Task InitializeConnection_HelloSendsTheConnectionIdAsLogged()
        {
            using var clusterNode = MockClusterNode("default");
            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ContextId).Returns("00000f0c1a2b3c4d/000000000000a4f2");
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            string helloKey = null;
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(),
                    It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) =>
                {
                    if (op.OpCode == OpCode.Helo)
                    {
                        helloKey = op.Key;
                    }

                    op.HandleOperationCompleted(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.InternalError));
                    return default;
                });

            var initialize = AssertCompleted(
                clusterNode.ConnectionInitializer.InitializeConnectionAsync(connection.Object, null, default));
            await Assert.ThrowsAnyAsync<Exception>(() => initialize);

            Assert.NotNull(helloKey);
            Assert.Equal("00000f0c1a2b3c4d/000000000000a4f2",
                System.Text.Json.JsonSerializer.Deserialize<Couchbase.Core.IO.Operations.Hello.HelloKey>(helloKey).Identifier);
        }

        // NCBC-4454. RFC 0087: in TLS 1.3 the server checks the client certificate after the client's handshake is
        // done, so a rejection arrives as an alert at the HELLO read. The read loop closes the connection with that
        // alert, and HELLO itself fails with only a general transport failure. The connect failed line must still be
        // a TlsFailure at stage hello that gives the alert. Real connection, real HELLO path, real pool.
        [Fact]
        public async Task Tls13ClientCertificateRejectedAtHello_IsLoggedAsTlsFailureWithTheAlert()
        {
            using var clusterNode = MockClusterNode("default");
            var stream = new Couchbase.UnitTests.Helpers.FeedStream();
            // The server answers HELLO with the alert, which the TLS layer reports at the next read.
            stream.OnWrite = () => stream.FailReads(KvConnectAttemptTests.OpenSslAlert());
            var local = new System.Net.IPEndPoint(System.Net.IPAddress.Parse("10.0.1.5"), 53170);
            var remote = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 11207);
            var factory = new Mock<IConnectionFactory>();
            factory
                .Setup(m => m.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<KvConnectAttempt>(),
                    It.IsAny<CancellationToken>()))
                .Returns((HostEndpointWithPort _, KvConnectAttempt attempt, CancellationToken _) =>
                {
                    // As the connection factory records a TLS connection whose handshake the client saw finish.
                    attempt.UsesTls = true;
                    attempt.TcpConnected(local, 0xA4FD, "00000f0c1a2b3c4d/000000000000a4fd");
                    attempt.Stage = KvConnectStage.Tls;
                    return Task.FromResult<IConnection>(new MultiplexingConnection(stream, 8, local, remote,
                        NullLogger<MultiplexingConnection>.Instance, connectionId: 0xA4FD));
                });
            var logger = new Couchbase.UnitTests.Helpers.ListLogger<IConnectionPool>();
            using var pool = new SingleConnectionPool(clusterNode.ConnectionInitializer, factory.Object, logger,
                "default");

            // The receive loop runs on its own, so this waits on real work: the backstop only stops a hang.
            var error = await Record.ExceptionAsync(() => pool.InitializeAsync().WaitAsync(Deadline));

            Assert.NotNull(error);
            Assert.IsNotType<System.TimeoutException>(error);
            var entry = Assert.Single(logger.Entries, e => e.Message.StartsWith("Failed to connect"));
            Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
            Assert.EndsWith("at stage hello: TlsFailure (error:0A000418:SSL routines::tlsv1 alert unknown ca)",
                entry.Message);
        }

        private static SlicedMemoryOwner<byte> ResponseWithBody(IOperation op, string body)
        {
            var bodyBytes = System.Text.Encoding.UTF8.GetBytes(body);
            var response = System.Buffers.MemoryPool<byte>.Shared.RentAndSlice(HeaderOffsets.HeaderLength + bodyBytes.Length);
            var span = response.Memory.Span;
            span.Clear();
            span[HeaderOffsets.Magic] = (byte) Magic.ClientResponse;
            span[HeaderOffsets.Opcode] = (byte) op.OpCode;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(span.Slice(HeaderOffsets.BodyLength), (uint) bodyBytes.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(span.Slice(HeaderOffsets.Opaque), op.Opaque);
            bodyBytes.CopyTo(span.Slice(HeaderOffsets.HeaderLength));
            return response;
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
                clusterNode.ConnectionInitializer.InitializeConnectionAsync(connection.Object, null, default)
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
                clusterNode.ConnectionInitializer.InitializeConnectionAsync(connection.Object, null, default)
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
                .Setup(m => m.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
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
