using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions.KeyValue;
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
using Xunit.Abstractions;

namespace Couchbase.UnitTests.Core
{
    // MetricTracker.AppTelemetry holds one static collector, so these tests must not run in parallel with tests that
    // register another one.
    [Collection(NonParallelDefinition.Name)]
    public class ClusterNodeAppTelemetryTests : ClusterNodeTestBase, IDisposable
    {
        public ClusterNodeAppTelemetryTests(ITestOutputHelper outputHelper) : base(outputHelper)
        {
        }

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
            using var clusterNode = CreateClusterNode(context, pool.Object, host: TestNode);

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

                Assert.Equal(responseStatus, await send.WaitAsync(Deadline));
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
            using var clusterNode = CreateClusterNode(context, pool.Object, host: TestNode);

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

                Assert.Equal(ResponseStatus.TransportFailure, await send.WaitAsync(Deadline));
            }
            finally
            {
                MetricTracker.AppTelemetry.Unregister(collector.Object);
            }

            Assert.Null(Assert.Single(recorded));
        }

        // NCBC-4449. RFC 0084: when the SDK's timeout ends an attempt and the response arrives later, its true latency
        // (50 ms from the write) goes in the histogram. The timeout already counted the request.
        [Fact]
        public async Task SendAsync_ResponseAfterATimeout_RecordsItsLatency()
        {
            var (latencies, op, send, tokenPairSource, clock) = await StartAttemptAsync(CancellationToken.None);
            using (tokenPairSource)
            using (op)
            {
                clock.Advance(TimeSpan.FromMilliseconds(20));
                tokenPairSource.Cancel();
                await Assert.ThrowsAnyAsync<Couchbase.Core.Exceptions.TimeoutException>(() => send.WaitAsync(Deadline));

                clock.Advance(TimeSpan.FromMilliseconds(30));
                DeliverLateResponse(op);
            }

            Assert.Equal(TimeSpan.FromMilliseconds(50), Assert.Single(latencies));
        }

        // The RFC records the late latency only when the operation was not canceled by the caller.
        [Fact]
        public async Task SendAsync_ResponseAfterACallerCancel_RecordsNoLatency()
        {
            using var callerCts = new CancellationTokenSource();
            var (latencies, op, send, tokenPairSource, clock) = await StartAttemptAsync(callerCts.Token);
            using (tokenPairSource)
            using (op)
            {
                callerCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(Deadline));

                clock.Advance(TimeSpan.FromMilliseconds(50));
                DeliverLateResponse(op);
            }

            Assert.Empty(latencies);
        }

        // The timeout and a caller cancel land together. The cause the timeout latched first decides, even though the
        // token pair then reports an external cancel: the caller gets a timeout, and the late latency is recorded, so
        // the counter and the histogram agree.
        [Fact]
        public async Task SendAsync_TimeoutLatchedBeforeACallerCancel_TimesOutAndRecordsTheLatency()
        {
            using var callerCts = new CancellationTokenSource();
            var (latencies, op, send, tokenPairSource, clock) = await StartAttemptAsync(callerCts.Token);
            using (tokenPairSource)
            using (op)
            {
                clock.Advance(TimeSpan.FromMilliseconds(20));
                Assert.Equal(OperationCancelCause.Timeout, op.LatchCancelCause(OperationCancelCause.Timeout));
                callerCts.Cancel();
                Assert.True(tokenPairSource.TokenPair.IsExternalCancellation);
                await Assert.ThrowsAnyAsync<Couchbase.Core.Exceptions.TimeoutException>(() => send.WaitAsync(Deadline));

                clock.Advance(TimeSpan.FromMilliseconds(30));
                DeliverLateResponse(op);
            }

            Assert.Equal(TimeSpan.FromMilliseconds(50), Assert.Single(latencies));
        }

        // Starts an attempt, registers a collector that keeps each histogram-only latency, and returns once the
        // operation is written.
        private async Task<(ConcurrentQueue<TimeSpan> Latencies, Get<object> Op, Task<ResponseStatus> Send,
            CancellationTokenPairSource TokenPairSource, FakeTimeProvider Clock)> StartAttemptAsync(CancellationToken callerToken)
        {
            var clock = new FakeTimeProvider();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<TimeProvider>(clock);
            var context = new ClusterContext(null, options);

            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            MarkDispatchedOnWrite(connection);
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken ct) => op.SendAsync(connection.Object, ct));
            var clusterNode = CreateClusterNode(context, pool.Object, host: TestNode);

            var latencies = new ConcurrentQueue<TimeSpan>();
            var collector = new Mock<IAppTelemetryCollector>();
            collector.Setup(c => c.RecordLatency(It.IsAny<TimeSpan>(), TestNode, It.IsAny<string>(),
                    It.IsAny<string>(), AppTelemetryRequestType.KvRetrieval, It.IsAny<string>()))
                .Callback((TimeSpan latency, string _, string _, string _, AppTelemetryRequestType _, string _) =>
                    latencies.Enqueue(latency));
            MetricTracker.AppTelemetry.Register(collector.Object);
            _cleanup = () =>
            {
                MetricTracker.AppTelemetry.Unregister(collector.Object);
                clusterNode.Dispose();
                context.Dispose();
            };

            var op = new Get<object>
            {
                Key = "key",
                OperationBuilderPool = new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy())
            };
            var tokenPairSource = new CancellationTokenPairSource(callerToken);
            var send = clusterNode.SendAsync(op, tokenPairSource.TokenPair);
            Assert.True(op.IsSent);

            await Task.Yield();
            return (latencies, op, send, tokenPairSource, clock);
        }

        // What the connection does with a response whose operation already completed: stamp it, then hand it over.
        private static void DeliverLateResponse(IOperation op)
        {
            op.MarkResponseReceived();
            op.HandleOperationCompleted(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.Success));
        }

        private Action _cleanup;

        public void Dispose() => _cleanup?.Invoke();

        // An operation that App Telemetry does not record, such as a NOOP, is not timed when the periodic stats are
        // disabled, so it reads no clock.
        [Fact]
        public async Task SendAsync_OperationAppTelemetryDoesNotRecord_IsNotTimed()
        {
            var clock = new FakeTimeProvider();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.PeriodicStats.Mode = PeriodicStatsMode.Disabled;
            options.AddClusterService<TimeProvider>(clock);
            using var context = new ClusterContext(null, options);

            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            MarkDispatchedOnWrite(connection);
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken ct) => op.SendAsync(connection.Object, ct));
            using var clusterNode = CreateClusterNode(context, pool.Object, host: TestNode);

            using var op = new Noop
            {
                OperationBuilderPool = new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy())
            };
            var send = clusterNode.SendAsync(op);

            clock.Advance(TimeSpan.FromMilliseconds(50));
            new AsyncState(op).Complete(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.Success));

            Assert.Equal(ResponseStatus.Success, await send.WaitAsync(Deadline));
            Assert.Null(op.DispatchLatency);
        }

        // RFC 0087 periodic stats: every attempt is timed and counted, except connection and config housekeeping.
        [Fact]
        public async Task SendAsync_WithPeriodicStats_TimesAndCountsANoop()
        {
            var (context, clock) = CreateStatsContext();
            using var _ = context;
            var collector = context.PeriodicStats;
            collector.Collect();

            var op = await SendAndCompleteAsync(context, clock, new Noop());

            Assert.Equal(TimeSpan.FromMilliseconds(50), op.DispatchLatency);
            var kv = collector.Collect().Services.Single(s => s.Service == StatsService.Kv);
            Assert.Equal(1, kv.Attempts.Count);
            Assert.Equal(50_000, kv.Attempts.Max);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SendAsync_WithPeriodicStats_DoesNotCountAConfigFetch(bool bucketConfig)
        {
            var (context, clock) = CreateStatsContext();
            using var _ = context;
            var collector = context.PeriodicStats;
            collector.Collect();

            await SendAndCompleteAsync(context, clock,
                bucketConfig ? (OperationBase)new BucketConfigOperation() : new ClusterConfigOperation());

            Assert.Equal(0, collector.Collect().Services.Single(s => s.Service == StatsService.Kv).Attempts.Count);
        }

        [Fact]
        public async Task SendAsync_WithPeriodicStatsSampling_CountsButDoesNotTimeTheOthers()
        {
            var (context, clock) = CreateStatsContext(sampleEvery: 1000);
            using var _ = context;
            var collector = context.PeriodicStats;
            collector.Collect();

            // The sample count is per thread, so the first of two may be timed, but not both. A get is timed for App
            // Telemetry, so it has a latency, but the stats leave it out when they do not sample it.
            await SendAndCompleteAsync(context, clock, new Get<object> { Key = "a" });
            await SendAndCompleteAsync(context, clock, new Get<object> { Key = "b" });

            var kv = collector.Collect().Services.Single(s => s.Service == StatsService.Kv);
            Assert.Equal(2, kv.Attempts.Count);
            Assert.InRange(kv.Attempts.Recorded, 0, 1);
        }

        // A request the retry orchestrator sampled is timed on every attempt, and one it did not is never timed,
        // whatever the node's own sampling would decide.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SendAsync_RequestSampledByTheOrchestrator_FollowsItsDecision(bool sampled)
        {
            var (context, clock) = CreateStatsContext(sampleEvery: sampled ? 1000 : 1);
            using var _ = context;
            var collector = context.PeriodicStats;
            collector.Collect();

            for (var i = 0; i < 2; i++)
            {
                var op = new Get<object> { Key = "k" + i };
                op.BeginRequestPhases(clock, sampled ? collector.Kv.Requests : null);
                await SendAndCompleteAsync(context, clock, op);
            }

            var kv = collector.Collect().Services.Single(s => s.Service == StatsService.Kv);
            Assert.Equal(2, kv.Attempts.Count);
            Assert.Equal(sampled ? 2 : 0, kv.Attempts.Recorded);
        }

        // A send that fails ends the wait for the connection, so the backoff after it counts only as a retry.
        [Fact]
        public async Task SendAsync_SendThrows_TheBackoffIsNotInTheQueuePhase()
        {
            var (context, clock) = CreateStatsContext();
            using var _ = context;
            var requests = context.PeriodicStats.Kv.Requests;
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    clock.Advance(TimeSpan.FromMilliseconds(3));
                    return Task.FromException(new SendQueueFullException());
                });
            using var clusterNode = CreateClusterNode(context, pool.Object, host: TestNode);
            using var op = new Get<object> { Key = "k" };

            op.BeginRequestPhases(clock, requests);
            await Assert.ThrowsAsync<SendQueueFullException>(() => clusterNode.SendAsync(op));
            var started = op.RetryWaitStarted();
            clock.Advance(TimeSpan.FromSeconds(1));
            op.RetryWaitEnded(started.Value);
            op.FinishRequestPhases();

            var phases = requests.Collect();
            Assert.Equal(3_000, phases[RequestPhase.Queue]);
            Assert.Equal(1_000_000, phases[RequestPhase.Retry]);
            Assert.Equal(0, phases[RequestPhase.Sdk]);
        }

        private static (ClusterContext Context, FakeTimeProvider Clock) CreateStatsContext(int sampleEvery = 1)
        {
            var clock = new FakeTimeProvider();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.PeriodicStats.SampleEvery = sampleEvery;
            options.AddClusterService<TimeProvider>(clock);
            return (new ClusterContext(null, options), clock);
        }

        private async Task<T> SendAndCompleteAsync<T>(ClusterContext context, FakeTimeProvider clock, T op)
            where T : OperationBase
        {
            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            MarkDispatchedOnWrite(connection);
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation o, CancellationToken ct) => o.SendAsync(connection.Object, ct));
            using var clusterNode = CreateClusterNode(context, pool.Object, host: TestNode);

            op.OperationBuilderPool = new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy());
            var send = clusterNode.SendAsync(op);

            clock.Advance(TimeSpan.FromMilliseconds(50));
            new AsyncState(op).Complete(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.Success));

            Assert.Equal(ResponseStatus.Success, await send.WaitAsync(Deadline));
            return op;
        }

        // As MultiplexingConnection does, after any wait for capacity and immediately before the write.
        private static void MarkDispatchedOnWrite(Mock<IConnection> connection) =>
            connection.Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(),
                    It.IsAny<CancellationToken>()))
                .Callback((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) => op.MarkDispatched())
                .Returns(default(ValueTask));
    }
}
