using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Connections.Channels;
using Couchbase.Core.IO.Connections.DataFlow;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Test.Common.Utils;
using Couchbase.UnitTests.Helpers;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core
{
    /// <summary>
    /// A cluster node, a node with no bucket, joins at once and connects in the background with a pool of one
    /// connection (NCBC-4423). A bucket node of a config apply does the same with its own pool (NCBC-4414).
    /// </summary>
    public class ClusterNodeBackgroundConnectTests
    {
        // Bounds each wait, so a regression fails instead of hanging.
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        private static readonly HostEndpointWithPort EndPoint = new("localhost", 11210);

        #region Pool of a cluster node

        // RFC 48 keeps one KV connection with no bucket per node. SingleConnectionPool does not retry a failed first
        // connect, so a cluster node never gets it, also when the configured size is 1.
        [Theory]
        [InlineData(true, 1, 1)]
        [InlineData(true, 2, 5)]
        [InlineData(false, 1, 1)]
        [InlineData(false, 2, 5)]
        public void PoolFactory_ClusterNode_GetsARetryingPoolOfOneConnection(bool channelPools, int numKv, int maxKv)
        {
            using var context = CreateContext(options =>
            {
                options.NumKvConnections = numKv;
                options.MaxKvConnections = maxKv;
            });

            using var node = CreateNode(context, PoolFactory(context, channelPools), bucketName: null);

            var pool = node.ConnectionPool;
            Assert.IsType(channelPools ? typeof(ChannelConnectionPool) : typeof(DataFlowConnectionPool), pool);
            Assert.Equal((1, 1), (pool.MinimumSize, pool.MaximumSize));
        }

        // A bucket node with sizes of 1 gets the pool of one connection that a cluster node gets, because
        // SingleConnectionPool does not retry a failed first connect.
        [Theory]
        [InlineData(1, 1, 1, 1)]
        [InlineData(2, 5, 2, 5)]
        public void ChannelPoolFactory_BucketNode_GetsAChannelPool(int numKv, int maxKv, int minimum, int maximum)
        {
            using var context = CreateContext(options =>
            {
                options.NumKvConnections = numKv;
                options.MaxKvConnections = maxKv;
            });

            using var node = CreateNode(context, PoolFactory(context, channelPools: true), bucketName: "default");

            var pool = node.ConnectionPool;
            Assert.IsType<ChannelConnectionPool>(pool);
            Assert.Equal((minimum, maximum), (pool.MinimumSize, pool.MaximumSize));
        }

        [Theory]
        [InlineData(1, 1, typeof(SingleConnectionPool))]
        [InlineData(2, 5, typeof(DataFlowConnectionPool))]
        public void DataFlowPoolFactory_BucketNode_KeepsTheConfiguredPool(int numKv, int maxKv, Type poolType)
        {
            using var context = CreateContext(options =>
            {
                options.NumKvConnections = numKv;
                options.MaxKvConnections = maxKv;
            });

            using var node = CreateNode(context, PoolFactory(context, channelPools: false), bucketName: "default");

            var pool = node.ConnectionPool;
            Assert.IsType(poolType, pool);
            if (pool is not SingleConnectionPool)
            {
                Assert.Equal((numKv, maxKv), (pool.MinimumSize, pool.MaximumSize));
            }
        }

        [Theory]
        [InlineData(1, 1)]
        [InlineData(2, 5)]
        public async Task PoolFactory_BucketNode_NewConnectionSelectsTheBucketOfTheNode(int numKv, int maxKv)
        {
            using var context = CreateContext(options =>
            {
                options.NumKvConnections = numKv;
                options.MaxKvConnections = maxKv;
                options.Authenticator = NoKvAuthentication();
            });
            var selected = new ConcurrentQueue<string>();
            var connections = new Mock<IConnectionFactory>();
            connections
                .Setup(f => f.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => HandshakeConnection(selected));
            var poolFactory = new ChannelConnectionPoolFactory(connections.Object, context.ClusterOptions,
                ScaleControllers(), new Redactor(RedactionLevel.None), NullLogger<ChannelConnectionPool>.Instance,
                new SteppableClock());

            using var node = CreateNode(context, poolFactory, bucketName: "travel-sample");
            await node.ConnectionPool.InitializeAsync().WaitAsync(Deadline);

            Assert.IsType<ChannelConnectionPool>(node.ConnectionPool);
            Assert.NotEmpty(selected);
            Assert.All(selected, bucket => Assert.Equal("travel-sample", bucket));
        }

        #endregion

        #region Background start

        // The node returns before its connect ends and stays whatever the result. The error is logged, not thrown into
        // an unobserved task, and the pool keeps trying on the SDK clock until the node is disposed.
        [Fact]
        public async Task CreateClusterNode_FirstConnectFails_KeepsTheNodeAndItsPoolRetriesUntilDisposed()
        {
            var clock = new SteppableClock();
            using var context = CreateContext();
            var logger = new CapturingLogger();
            var connections = new ConnectionFactory { Error = new SocketException((int)SocketError.ConnectionRefused) };
            var factory = CreateFactory(context, new ChannelConnectionPoolFactory(connections, context.ClusterOptions,
                ScaleControllers(), new Redactor(RedactionLevel.None), NullLogger<ChannelConnectionPool>.Instance, clock),
                logger);

            var node = factory.CreateClusterNode(EndPoint, KvAdapter());

            // The pool logs each failed attempt at WARN (RFC 0087). The node logs its failed first connect once, at
            // DEBUG, so the failure is not logged twice.
            await logger.WaitForAsync(LogLevel.Debug, "first connect").WaitAsync(Deadline);
            Assert.False(node.IsDead);
            Assert.True(node.IsAwaitingFirstConnection);
            var failure = Assert.Single(logger.Entries, e => e.Message.Contains("first connect"));
            Assert.IsType<SocketException>(failure.Exception);
            Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);

            await clock.WaitForSleepAsync(ChannelConnectionPool.MinRefillDelay).WaitAsync(Deadline);
            clock.Advance(ChannelConnectionPool.MinRefillDelay);
            await connections.WaitForAttemptsAsync(2).WaitAsync(Deadline);
            await clock.WaitForSleepAsync(TimeSpan.FromTicks(ChannelConnectionPool.MinRefillDelay.Ticks * 2)).WaitAsync(Deadline);

            node.Dispose();

            // The dispose cancelled the sleep before these steps, so no step can start another attempt.
            clock.Advance(ChannelConnectionPool.MaxRefillDelay);
            clock.Advance(ChannelConnectionPool.MaxRefillDelay);

            Assert.Equal(2, connections.Attempts);
            Assert.Single(logger.Entries, e => e.Message.Contains("first connect"));
        }

        // A dispose during the first attempt cancels it. The stopped attempt is not logged as a failure.
        [Fact]
        public async Task CreateClusterNode_DisposedDuringTheFirstConnect_StopsItAndLogsNoFailure()
        {
            using var context = CreateContext();
            var logger = new CapturingLogger();
            var connections = new ConnectionFactory { Hang = true };
            var factory = CreateFactory(context, PoolFactory(context, channelPools: true, connections), logger);

            var node = factory.CreateClusterNode(EndPoint, KvAdapter());
            await connections.WaitForAttemptsAsync(1).WaitAsync(Deadline);
            node.Dispose();

            await connections.WaitForCancelledAsync(1).WaitAsync(Deadline);
            await logger.WaitForAsync(LogLevel.Debug, "stopped").WaitAsync(Deadline);
            Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
            Assert.Equal(1, connections.Attempts);
        }

        // A reconcile can create a node while the cluster is disposed. Its connect then stops at once, and that is no
        // failure, because nothing keeps trying.
        [Fact]
        public async Task CreateClusterNode_ClusterDisposed_StopsTheConnectAndLogsNoFailure()
        {
            var context = CreateContext();
            var logger = new CapturingLogger();
            var connections = new ConnectionFactory();
            var factory = CreateFactory(context, PoolFactory(context, channelPools: true, connections), logger);
            context.Dispose();

            using var node = factory.CreateClusterNode(EndPoint, KvAdapter());

            await logger.WaitForAsync(LogLevel.Debug, "stopped").WaitAsync(Deadline);
            Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
            Assert.Equal(0, connections.Attempts);
        }

        [Fact]
        public async Task CreateClusterNode_FirstConnectFails_HasFailedFirstConnect()
        {
            using var context = CreateContext();
            var logger = new CapturingLogger();
            var connections = new ConnectionFactory { Error = new SocketException((int)SocketError.ConnectionRefused) };
            var factory = CreateFactory(context, PoolFactory(context, channelPools: true, connections), logger);
            using var node = factory.CreateClusterNode(EndPoint, KvAdapter());

            await logger.WaitForAsync(LogLevel.Debug, "first connect").WaitAsync(Deadline);

            Assert.True(node.IsAwaitingFirstConnection);
            Assert.True(node.HasFailedFirstConnect);
        }

        // A cancelled connect can end with a socket error. A dispose is still no failure.
        [Fact]
        public async Task CreateClusterNode_DisposedDuringTheFirstConnect_HasNoFailedFirstConnect()
        {
            using var context = CreateContext();
            var logger = new CapturingLogger();
            var connections = new ConnectionFactory { Hang = true, CancelError = new SocketException((int)SocketError.TimedOut) };
            var factory = CreateFactory(context, PoolFactory(context, channelPools: true, connections), logger);

            var node = factory.CreateClusterNode(EndPoint, KvAdapter());
            await connections.WaitForAttemptsAsync(1).WaitAsync(Deadline);
            node.Dispose();
            await connections.WaitForCancelledAsync(1).WaitAsync(Deadline);
            await logger.WaitForAsync(LogLevel.Debug, "stopped").WaitAsync(Deadline);

            Assert.False(node.ConnectionPool.HasFailedFirstConnect);
        }

        // SingleConnectionPool does not cancel a connect on dispose, so the connect ends with an error of its own.
        [Fact]
        public async Task SingleConnectionPool_DisposedDuringTheFirstConnect_HasNoFailedFirstConnect()
        {
            var connections = new ConnectionFactory { Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
            var initializer = new Mock<IConnectionInitializer>();
            initializer.SetupGet(i => i.EndPoint).Returns(EndPoint);
            var pool = new SingleConnectionPool(initializer.Object, connections, NullLogger<IConnectionPool>.Instance);
            var connect = pool.InitializeAsync();
            await connections.WaitForAttemptsAsync(1).WaitAsync(Deadline);

            pool.Dispose();
            connections.Gate.SetException(new ObjectDisposedException("socket"));

            await Assert.ThrowsAsync<ObjectDisposedException>(() => connect.WaitAsync(Deadline));
            Assert.False(pool.HasFailedFirstConnect);
        }

        [Fact]
        public async Task SingleConnectionPool_FirstConnectCancelledByTheCaller_HasNoFailedFirstConnect()
        {
            var connections = new ConnectionFactory { Hang = true };
            var initializer = new Mock<IConnectionInitializer>();
            initializer.SetupGet(i => i.EndPoint).Returns(EndPoint);
            using var pool = new SingleConnectionPool(initializer.Object, connections, NullLogger<IConnectionPool>.Instance);
            using var cts = new CancellationTokenSource();
            var connect = pool.InitializeAsync(cts.Token);
            await connections.WaitForAttemptsAsync(1).WaitAsync(Deadline);

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Deadline));
            Assert.False(pool.HasFailedFirstConnect);
        }

        [Fact]
        public void CreateClusterNode_WithNoKv_StartsNoConnect()
        {
            using var context = CreateContext();
            var pool = new Mock<IConnectionPool>();
            var poolFactory = new Mock<IConnectionPoolFactory>();
            poolFactory.Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>())).Returns(pool.Object);
            var factory = CreateFactory(context, poolFactory.Object, new CapturingLogger());

            using var node = factory.CreateClusterNode(new HostEndpointWithPort("query", 0),
                Adapter("query", new Services { N1Ql = 8093 }));

            Assert.True(node.HasQuery);
            pool.Verify(p => p.InitializeAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        // The connect outlives the caller, so it must not keep the caller's trace or other async locals alive.
        [Fact]
        public async Task CreateClusterNode_FirstConnect_DoesNotCarryTheCallersExecutionContext()
        {
            using var context = CreateContext();
            var callerValue = new AsyncLocal<string>();
            var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.InitializeAsync(It.IsAny<CancellationToken>()))
                .Returns(() => Task.Run(() => seen.TrySetResult(callerValue.Value)));
            var poolFactory = new Mock<IConnectionPoolFactory>();
            poolFactory.Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>())).Returns(pool.Object);
            var factory = CreateFactory(context, poolFactory.Object, new CapturingLogger());

            callerValue.Value = "caller";
            using var node = factory.CreateClusterNode(EndPoint, KvAdapter());

            Assert.Null(await seen.Task.WaitAsync(Deadline));
            Assert.Equal("caller", callerValue.Value);
        }

        #endregion

        #region Bucket node

        // NCBC-4414. A bucket node of a config apply connects in the background like a cluster node. Its first failure
        // is a warning that names the bucket, and its pool connects on the SDK clock.
        [Fact]
        public async Task CreateBucketNode_FirstConnectFails_WarnsWithTheBucketAndConnectsOnTheSdkClock()
        {
            var clock = new SteppableClock();
            // One connection, so the first attempt is the whole first round.
            using var context = CreateContext(options =>
            {
                options.Authenticator = NoKvAuthentication();
                options.NumKvConnections = 1;
                options.MaxKvConnections = 1;
            });
            var logger = new CapturingLogger();
            var selected = new ConcurrentQueue<string>();
            var connections = new ConnectionFactory
            {
                Error = new SocketException((int)SocketError.ConnectionRefused),
                FailFirst = 1,
                Connection = () => HandshakeConnection(selected)
            };
            var factory = CreateFactory(context, new ChannelConnectionPoolFactory(connections, context.ClusterOptions,
                ScaleControllers(), new Redactor(RedactionLevel.None), logger, clock), logger);

            using var node = factory.CreateBucketNode(EndPoint, KvAdapter(), Mock.Of<IBucket>(b => b.Name == "travel-sample"));

            // One WARN line for the failed attempt, from the pool (RFC 0087), and the node's line at DEBUG.
            await logger.WaitForAsync(LogLevel.Debug, "first connect").WaitAsync(Deadline);
            Assert.False(node.IsDead);
            Assert.True(node.IsAwaitingFirstConnection);
            var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
            Assert.StartsWith("Failed to connect to KV localhost:11210 (no TLS) for bucket [travel-sample], attempt 1 after ",
                warning.Message);
            Assert.Contains(", at stage tcp: ConnectionRefused (", warning.Message);
            var failure = Assert.Single(logger.Entries, e => e.Message.Contains("first connect"));
            Assert.IsType<SocketException>(failure.Exception);
            Assert.Contains("travel-sample", failure.Message);

            await clock.WaitForSleepAsync(ChannelConnectionPool.MinRefillDelay).WaitAsync(Deadline);
            clock.Advance(ChannelConnectionPool.MinRefillDelay);
            await logger.WaitForAsync(LogLevel.Information, "opened its connections").WaitAsync(Deadline);

            Assert.False(node.IsAwaitingFirstConnection);
            Assert.All(selected, bucket => Assert.Equal("travel-sample", bucket));
            Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        }

        // NCBC-4414. A node that leaves the map during its first connect is disposed. A connect that ends after that
        // is closed, so the node keeps no live connection.
        [Fact]
        public async Task CreateBucketNode_DisposedDuringTheFirstConnect_ClosesTheLateConnection()
        {
            using var context = CreateContext(options =>
            {
                options.NumKvConnections = 1;
                options.MaxKvConnections = 1;
            });
            var logger = new CapturingLogger();
            var connections = new ConnectionFactory { Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
            var factory = CreateFactory(context, PoolFactory(context, channelPools: true, connections), logger);

            var node = factory.CreateBucketNode(EndPoint, KvAdapter(), Mock.Of<IBucket>(b => b.Name == "travel-sample"));
            await connections.WaitForAttemptsAsync(1).WaitAsync(Deadline);
            node.Dispose();
            connections.Gate.SetResult(true);
            await logger.WaitForAsync(LogLevel.Debug, "stopped").WaitAsync(Deadline);

            var late = Assert.Single(connections.Created);
            late.Verify(c => c.Dispose(), Times.Once);
            Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        }

        #endregion

        #region Late HELLO

        // A cluster node joins before its HELLO, so the cluster feature flags must follow the HELLO that lands later.
        [Fact]
        public async Task Hello_OfANodeAlreadyInTheContext_RecomputesTheClusterFeatures()
        {
            using var context = CreateContext();
            var poolFactory = new Mock<IConnectionPoolFactory>();
            poolFactory.Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>())).Returns(new Mock<IConnectionPool>().Object);
            using var node = CreateNode(context, poolFactory.Object, bucketName: null);
            context.Topology.AddNode(node);
            Assert.False(context.SupportsPreserveTtl);

            var connection = new Mock<IConnection>();
            connection.SetupProperty(c => c.ServerFeatures, ServerFeatureSet.Empty);
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) =>
                {
                    // HELLO succeeds. The setup that follows fails, which does not undo the features.
                    op.HandleOperationCompleted(op.OpCode == OpCode.Helo
                        ? HelloResponse(op.Opaque, ServerFeatures.PreserveTtl, ServerFeatures.SubdocBinaryXattr,
                            ServerFeatures.XError, ServerFeatures.Collections)
                        : AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.InternalError));
                    return default;
                });

            await Assert.ThrowsAnyAsync<Exception>(() =>
                node.ConnectionInitializer.InitializeConnectionAsync(connection.Object, null, default)
                    .WaitAsync(Deadline));

            Assert.True(context.SupportsPreserveTtl);
            Assert.True(context.SupportsBinaryXattr);
        }

        private static SlicedMemoryOwner<byte> HelloResponse(uint opaque, params ServerFeatures[] features)
        {
            var body = new byte[2 * features.Length];
            for (var i = 0; i < features.Length; i++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(2 * i), (ushort)features[i]);
            }

            return Response(OpCode.Helo, opaque, body);
        }

        private static SlicedMemoryOwner<byte> Response(OpCode opCode, uint opaque, byte[] body,
            DataType dataType = DataType.None)
        {
            var packet = new byte[OperationHeader.Length + body.Length];
            packet[0] = (byte)Magic.ClientResponse;
            packet[1] = (byte)opCode;
            packet[5] = (byte)dataType;
            BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8), body.Length);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), opaque);
            body.CopyTo(packet.AsSpan(OperationHeader.Length));

            return new SlicedMemoryOwner<byte>(new FakeMemoryOwner<byte>(new Memory<byte>(packet)));
        }

        /// <summary>
        /// A TLS connection that answers each setup step of a node with success, and records the bucket that each
        /// SelectBucket names.
        /// </summary>
        private static IConnection HandshakeConnection(ConcurrentQueue<string> selected)
        {
            var errorMap = System.Text.Encoding.UTF8.GetBytes("{\"version\":2,\"revision\":1,\"errors\":{}}");
            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.IsSecure).Returns(true);
            connection.SetupProperty(c => c.ServerFeatures, ServerFeatureSet.Empty);
            connection.SetupGet(c => c.EndPoint).Returns(new IPEndPoint(IPAddress.Loopback, 11210));
            connection.Setup(c => c.CloseAsync(It.IsAny<TimeSpan>())).Returns(default(ValueTask));
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) =>
                {
                    if (op.OpCode == OpCode.SelectBucket)
                    {
                        selected.Enqueue(op.Key);
                    }

                    op.HandleOperationCompleted(op.OpCode == OpCode.GetErrorMap
                        ? Response(op.OpCode, op.Opaque, errorMap, DataType.Json)
                        : Response(op.OpCode, op.Opaque, []));
                    return default;
                });
            return connection.Object;
        }

        /// <summary>
        /// An authenticator that does not authenticate KV connections, so the node needs no SASL exchange.
        /// </summary>
        private static IAuthenticator NoKvAuthentication()
        {
            var authenticator = new Mock<IAuthenticator>();
            authenticator.SetupGet(a => a.SupportsTls).Returns(true);
            authenticator.SetupGet(a => a.SupportsNonTls).Returns(true);
            return authenticator.Object;
        }

        #endregion

        #region JWT re-authentication

        // Re-authentication refills the pool to its minimum under the pool lock. During the first connect of a cluster
        // node it must wait for that connect and leave the pool at one connection.
        [Fact]
        public async Task Reauthenticate_DuringTheFirstConnect_LeavesTheClusterPoolAtOneConnection()
        {
            using var context = CreateContext(options => options.Authenticator = new JwtAuthenticator("token"));
            var connections = new ConnectionFactory { Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
            var initializer = new Mock<IConnectionInitializer>();
            initializer.SetupGet(i => i.EndPoint).Returns(EndPoint);
            var pool = new ChannelConnectionPool(initializer.Object, connections, new Mock<IConnectionPoolScaleController>().Object,
                new Redactor(RedactionLevel.None), NullLogger<ChannelConnectionPool>.Instance, new SteppableClock(), 1024);
            pool.MinimumSize = 1;
            pool.MaximumSize = 1;
            var poolFactory = new Mock<IConnectionPoolFactory>();
            poolFactory.Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>())).Returns(pool);
            var factory = CreateFactory(context, poolFactory.Object, new CapturingLogger());

            using var node = factory.CreateClusterNode(EndPoint, KvAdapter());
            await connections.WaitForAttemptsAsync(1).WaitAsync(Deadline);
            var reauth = node.ReauthenticateKvConnectionsAsync();
            connections.Gate.SetResult(true);
            await reauth.WaitAsync(Deadline);

            Assert.False(node.IsAwaitingFirstConnection);
            Assert.Equal(1, pool.Size);
            Assert.Equal(1, connections.Attempts);
        }

        #endregion

        #region Helpers

        private static NodeAdapter KvAdapter() => Adapter("localhost", new Services { Kv = 11210 });

        private static NodeAdapter Adapter(string host, Services services)
        {
            var config = new BucketConfig
            {
                Name = BucketConfig.GlobalBucketName,
                NodesExt = [new NodesExt { Hostname = host, Services = services }]
            };
            config.OnDeserialized();
            return config.GetClusterNodes()[0];
        }

        private static ClusterContext CreateContext(Action<ClusterOptions> configure = null)
        {
            var options = new ClusterOptions().WithConnectionString("couchbases://localhost")
                .WithPasswordAuthentication("username", "password");
            configure?.Invoke(options);
            return new ClusterContext(new CancellationTokenSource(), options);
        }

        private static IConnectionPoolScaleControllerFactory ScaleControllers()
        {
            var factory = new Mock<IConnectionPoolScaleControllerFactory>();
            factory.Setup(f => f.Create()).Returns(() => new Mock<IConnectionPoolScaleController>().Object);
            return factory.Object;
        }

        // NCBC-4448. Every pool gets the KvConnectTimeout deadline, on the cluster's clock as TCP and TLS use. A pool
        // without it would never time out a connect step, as the connection factory has no deadline of its own.
        [Theory]
        [InlineData(true, null, 1)]
        [InlineData(true, "default", 1)]
        [InlineData(false, null, 1)]
        [InlineData(false, "default", 1)]
        [InlineData(false, "default", 2)]
        public void PoolFactory_ConnectDeadline_UsesTheClusterClock(bool channelPools, string bucketName, int numKv)
        {
            var connectTimeout = TimeSpan.FromSeconds(7);
            using var context = CreateContext(options =>
            {
                options.NumKvConnections = numKv;
                options.MaxKvConnections = numKv;
                options.KvConnectTimeout = connectTimeout;
            });
            var clock = new SteppableClock();
            var redactor = new Redactor(RedactionLevel.Full);

            using var node = CreateNode(context, PoolFactory(context, channelPools, clock: clock, redactor: redactor),
                bucketName);

            var pool = (ConnectionPoolBase) node.ConnectionPool;
            Assert.Same(clock, pool.ConnectClock);
            Assert.Equal(connectTimeout, pool.ConnectTimeout);
            // The connect lines tag the endpoint with this redactor.
            Assert.Same(redactor, pool.ConnectRedactor);
        }

        private static IConnectionPoolFactory PoolFactory(ClusterContext context, bool channelPools,
            IConnectionFactory connections = null, TimeProvider clock = null, Redactor redactor = null)
        {
            connections ??= new ConnectionFactory();
            clock ??= new SteppableClock();
            redactor ??= new Redactor(RedactionLevel.None);
            return channelPools
                ? new ChannelConnectionPoolFactory(connections, context.ClusterOptions, ScaleControllers(),
                    redactor, NullLogger<ChannelConnectionPool>.Instance, clock)
                : new ConnectionPoolFactory(connections, context.ClusterOptions, ScaleControllers(),
                    redactor, NullLogger<DataFlowConnectionPool>.Instance, clock);
        }

        private static ClusterNode CreateNode(ClusterContext context, IConnectionPoolFactory poolFactory, string bucketName) =>
            new(context, poolFactory, NullLogger<ClusterNode>.Instance,
                new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                new CircuitBreaker(TimeProvider.System, new CircuitBreakerConfiguration { Enabled = false }),
                new Mock<ISaslMechanismFactory>().Object, new Redactor(RedactionLevel.None), EndPoint, KvAdapter(),
                NoopRequestTracer.Instance, new Mock<IOperationConfigurator>().Object,
                NullLogger<KvConnectionInitializer>.Instance, bucketName);

        private static ClusterNodeFactory CreateFactory(ClusterContext context, IConnectionPoolFactory poolFactory,
            CapturingLogger logger) =>
            new(context, poolFactory, logger, logger, new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                new Mock<ISaslMechanismFactory>().Object, new Redactor(RedactionLevel.None), NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object);

        /// <summary>
        /// Opens mock connections. It can fail each attempt, hang it until it is cancelled, or hold it until
        /// <see cref="Gate"/> completes.
        /// </summary>
        private sealed class ConnectionFactory : IConnectionFactory
        {
            private int _attempts;
            private int _cancelled;
            private readonly ConcurrentQueue<(Func<bool> Done, TaskCompletionSource<bool> Signal)> _waiters = new();

            public Exception Error { get; init; }

            public bool Hang { get; init; }

            /// <summary>
            /// Thrown in place of the cancel of a hung attempt, as the real factory throws a socket timeout.
            /// </summary>
            public Exception CancelError { get; init; }

            public TaskCompletionSource<bool> Gate { get; init; }

            /// <summary>
            /// When above zero, only the first attempts up to this count throw <see cref="Error"/>.
            /// </summary>
            public int FailFirst { get; init; }

            /// <summary>
            /// Builds the connection of an attempt that does not fail. A plain mock when null.
            /// </summary>
            public Func<IConnection> Connection { get; init; }

            /// <summary>
            /// The mock connections the factory returned, in order.
            /// </summary>
            public ConcurrentQueue<Mock<IConnection>> Created { get; } = new();

            public int Attempts => Volatile.Read(ref _attempts);

            public async Task<IConnection> CreateAndConnectAsync(HostEndpointWithPort hostEndpoint,
                KvConnectAttempt connectAttempt, CancellationToken cancellationToken = default)
            {
                var attempt = Interlocked.Increment(ref _attempts);
                Signal();
                if (Error is not null && (FailFirst == 0 || attempt <= FailFirst))
                {
                    throw Error;
                }

                try
                {
                    if (Hang)
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                    }

                    if (Gate is not null)
                    {
                        await Gate.Task.ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref _cancelled);
                    Signal();
                    if (CancelError is not null)
                    {
                        throw CancelError;
                    }

                    throw;
                }

                if (Connection is not null)
                {
                    return Connection();
                }

                var connection = new Mock<IConnection>();
                connection.SetupGet(c => c.ConnectionId).Returns((ulong)Attempts);
                connection.SetupGet(c => c.EndPoint).Returns(new IPEndPoint(IPAddress.Loopback, 11210));
                connection.Setup(c => c.CloseAsync(It.IsAny<TimeSpan>())).Returns(default(ValueTask));
                Created.Enqueue(connection);
                return connection.Object;
            }

            public Task WaitForAttemptsAsync(int count) => WaitFor(() => Attempts >= count);

            public Task WaitForCancelledAsync(int count) => WaitFor(() => Volatile.Read(ref _cancelled) >= count);

            private Task WaitFor(Func<bool> done)
            {
                var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue((done, signal));
                Signal();
                return signal.Task;
            }

            private void Signal()
            {
                foreach (var (done, signal) in _waiters)
                {
                    if (done())
                    {
                        signal.TrySetResult(true);
                    }
                }
            }
        }

        /// <summary>
        /// Captures the logs of a node and of its connection initializer, and of its channel pool when a test passes it there too.
        /// </summary>
        private sealed class CapturingLogger : ILogger<ClusterNode>, ILogger<KvConnectionInitializer>, ILogger<ChannelConnectionPool>
        {
            private readonly ConcurrentQueue<(LogLevel Level, string Message, TaskCompletionSource<bool> Signal)> _waiters = new();

            public ConcurrentQueue<(LogLevel Level, string Message, Exception Exception)> Entries { get; } = new();

            public IDisposable BeginScope<TState>(TState state) => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
            {
                var message = formatter(state, exception);
                Entries.Enqueue((logLevel, message, exception));
                foreach (var waiter in _waiters)
                {
                    if (waiter.Level == logLevel && message.Contains(waiter.Message))
                    {
                        waiter.Signal.TrySetResult(true);
                    }
                }
            }

            public Task WaitForAsync(LogLevel level, string text = "")
            {
                var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue((level, text, signal));
                if (Entries.Any(e => e.Level == level && e.Message.Contains(text)))
                {
                    signal.TrySetResult(true);
                }

                return signal.Task;
            }
        }

        #endregion
    }
}
