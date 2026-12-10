using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Test.Common;
using Couchbase.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core
{
    // MetricTracker.AppTelemetry holds one static collector, so these tests must not run in parallel with tests that
    // register another one.
    [Collection(NonParallelDefinition.Name)]
    public class ClusterNodeAppTelemetryTests
    {
        // The collector is process-wide. The tests count only this node's operations, so work left over from another
        // test cannot add to the count.
        private const string TestNode = "app-telemetry-test-node";


        // NCBC-4447. RFC 0084 asks for the latency of each attempt, including the response. As in the Java SDK, it
        // starts at the write: the 30 ms that the operation waits in the pool is left out, and the 50 ms to the
        // response is kept.
        [Theory]
        [InlineData(ResponseStatus.Success)]
        [InlineData(ResponseStatus.KeyNotFound)]
        public async Task SendAsync_RecordsTheLatencyFromTheWriteToTheResponse(ResponseStatus responseStatus)
        {
            var clock = new FakeTimeProvider();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<TimeProvider>(clock);
            using var context = new ClusterContext(null, options);

            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            MarkDispatchedOnWrite(connection);
            IOperation written = null;
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns(async (IOperation op, CancellationToken ct) =>
                {
                    clock.Advance(TimeSpan.FromMilliseconds(30));
                    await op.SendAsync(connection.Object, ct);
                    written = op;
                });
            using var clusterNode = CreateClusterNode(context, pool.Object);

            var recorded = new ConcurrentQueue<TimeSpan?>();
            var collector = new Mock<IAppTelemetryCollector>();
            collector.Setup(c => c.IncrementMetrics(It.IsAny<TimeSpan?>(), TestNode, It.IsAny<string>(),
                    It.IsAny<string>(), AppTelemetryServiceType.KeyValue, AppTelemetryCounterType.Total,
                    It.IsAny<AppTelemetryRequestType?>(), It.IsAny<string>()))
                .Callback((TimeSpan? latency, string _, string _, string _, AppTelemetryServiceType _,
                    AppTelemetryCounterType _, AppTelemetryRequestType? _, string _) => recorded.Enqueue(latency));

            MetricTracker.AppTelemetry.Register(collector.Object);
            try
            {
                using var op = new Get<object>
                {
                    Key = "key",
                    OperationBuilderPool = new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy())
                };
                var send = clusterNode.SendAsync(op);
                Assert.Same(op, written);

                clock.Advance(TimeSpan.FromMilliseconds(50));
                new AsyncState(op).Complete(AsyncState.BuildErrorResponse(op.Opaque, responseStatus));

                Assert.Equal(responseStatus, await send);
            }
            finally
            {
                MetricTracker.AppTelemetry.Unregister(collector.Object);
            }

            Assert.Equal(TimeSpan.FromMilliseconds(50), Assert.Single(recorded));
        }

        // A connection failure completes the operation with no response from the server, so no latency is recorded.
        [Fact]
        public async Task SendAsync_NoResponse_RecordsNoLatency()
        {
            var clock = new FakeTimeProvider();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<TimeProvider>(clock);
            using var context = new ClusterContext(null, options);

            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            MarkDispatchedOnWrite(connection);
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken ct) => op.SendAsync(connection.Object, ct));
            using var clusterNode = CreateClusterNode(context, pool.Object);

            var recorded = new ConcurrentQueue<TimeSpan?>();
            var collector = new Mock<IAppTelemetryCollector>();
            collector.Setup(c => c.IncrementMetrics(It.IsAny<TimeSpan?>(), TestNode, It.IsAny<string>(),
                    It.IsAny<string>(), AppTelemetryServiceType.KeyValue, AppTelemetryCounterType.Total,
                    It.IsAny<AppTelemetryRequestType?>(), It.IsAny<string>()))
                .Callback((TimeSpan? latency, string _, string _, string _, AppTelemetryServiceType _,
                    AppTelemetryCounterType _, AppTelemetryRequestType? _, string _) => recorded.Enqueue(latency));

            MetricTracker.AppTelemetry.Register(collector.Object);
            try
            {
                using var op = new Get<object>
                {
                    Key = "key",
                    OperationBuilderPool = new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy())
                };
                var send = clusterNode.SendAsync(op);

                clock.Advance(TimeSpan.FromMilliseconds(50));
                new AsyncState(op).Complete(SlicedMemoryOwner<byte>.Empty);

                Assert.Equal(ResponseStatus.TransportFailure, await send);
            }
            finally
            {
                MetricTracker.AppTelemetry.Unregister(collector.Object);
            }

            Assert.Null(Assert.Single(recorded));
        }

        // An operation that App Telemetry does not record, such as a NOOP, is not timed, so it reads no clock.
        [Fact]
        public async Task SendAsync_OperationAppTelemetryDoesNotRecord_IsNotTimed()
        {
            var clock = new FakeTimeProvider();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<TimeProvider>(clock);
            using var context = new ClusterContext(null, options);

            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            MarkDispatchedOnWrite(connection);
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken ct) => op.SendAsync(connection.Object, ct));
            using var clusterNode = CreateClusterNode(context, pool.Object);

            using var op = new Noop
            {
                OperationBuilderPool = new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy())
            };
            var send = clusterNode.SendAsync(op);

            clock.Advance(TimeSpan.FromMilliseconds(50));
            new AsyncState(op).Complete(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.Success));

            Assert.Equal(ResponseStatus.Success, await send);
            Assert.Null(op.DispatchLatency);
        }

        // As MultiplexingConnection does, after any wait for capacity and immediately before the write.
        private static void MarkDispatchedOnWrite(Mock<IConnection> connection) =>
            connection.Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(),
                    It.IsAny<CancellationToken>()))
                .Callback((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) => op.MarkDispatched())
                .Returns(default(ValueTask));

        private static ClusterNode CreateClusterNode(ClusterContext context, IConnectionPool connectionPool)
        {
            var connectionPoolFactory = new Mock<IConnectionPoolFactory>();
            connectionPoolFactory.Setup(m => m.Create(It.IsAny<ClusterNode>())).Returns(connectionPool);

            return new ClusterNode(
                context: context,
                connectionPoolFactory: connectionPoolFactory.Object,
                logger: NullLogger<ClusterNode>.Instance,
                operationBuilderPool: new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                circuitBreaker: new CircuitBreaker(new FakeTimeProvider(),
                    new CircuitBreakerConfiguration { Enabled = false }),
                saslMechanismFactory: new Mock<ISaslMechanismFactory>().Object,
                redactor: new Redactor(RedactionLevel.None),
                endPoint: new HostEndpointWithPort(TestNode, 11210),
                nodeAdapter: new NodeAdapter { Hostname = TestNode },
                tracer: NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object);
        }
    }
}
