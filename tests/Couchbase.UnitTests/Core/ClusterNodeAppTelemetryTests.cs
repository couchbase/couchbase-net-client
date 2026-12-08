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
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        // NCBC-4447. RFC 0084 asks for the latency of each attempt, including the response. The pool only queues the
        // operation, and the response arrives 50 ms later on the fake clock.
        [Theory]
        [InlineData(ResponseStatus.Success)]
        [InlineData(ResponseStatus.KeyNotFound)]
        public async Task SendAsync_RecordsTheLatencyUntilTheResponse(ResponseStatus responseStatus)
        {
            var clock = new FakeTimeProvider();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<TimeProvider>(clock);
            using var context = new ClusterContext(null, options);

            IOperation queued = null;
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken _) =>
                {
                    queued = op;
                    return Task.CompletedTask;
                });
            using var clusterNode = CreateClusterNode(context, pool.Object);

            var recorded = new ConcurrentQueue<TimeSpan?>();
            var collector = new Mock<IAppTelemetryCollector>();
            collector.Setup(c => c.IncrementMetrics(It.IsAny<TimeSpan?>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), AppTelemetryServiceType.KeyValue, AppTelemetryCounterType.Total,
                    It.IsAny<AppTelemetryRequestType?>(), It.IsAny<string>()))
                .Callback((TimeSpan? latency, string _, string _, string _, AppTelemetryServiceType _,
                    AppTelemetryCounterType _, AppTelemetryRequestType? _, string _) => recorded.Enqueue(latency));

            MetricTracker.AppTelemetry.Register(collector.Object);
            try
            {
                using var op = new Get<object> { Key = "key" };
                var send = clusterNode.SendAsync(op);
                Assert.Same(op, queued);

                clock.Advance(TimeSpan.FromMilliseconds(50));
                op.HandleOperationCompleted(AsyncState.BuildErrorResponse(op.Opaque, responseStatus));

                Assert.Equal(responseStatus, await send.WaitAsync(Deadline));
            }
            finally
            {
                MetricTracker.AppTelemetry.Unregister();
            }

            Assert.Equal(TimeSpan.FromMilliseconds(50), Assert.Single(recorded));
        }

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
                endPoint: new HostEndpointWithPort("localhost", 11210),
                nodeAdapter: new NodeAdapter { Hostname = "localhost" },
                tracer: NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object);
        }
    }
}
