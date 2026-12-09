using System;
using System.Collections.Generic;
using System.Threading;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Operations;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Operations
{
    // NCBC-4449. RFC 0084: a response to an attempt that timed out still records its latency, once; a response to an
    // attempt the caller canceled records none. These tests cancel through OperationCancellationRegistration, as the
    // SDK does, with no ClusterNode.
    public class OrphanLatencyTests
    {
        private sealed class Recorder : IOrphanLatencyRecorder
        {
            public List<TimeSpan> Latencies { get; } = new();

            public void RecordOrphanLatency(IOperation operation, TimeSpan latency) => Latencies.Add(latency);
        }

        private static (Get<object> Op, Recorder Recorder, FakeTimeProvider Clock) Dispatched()
        {
            var clock = new FakeTimeProvider();
            var recorder = new Recorder();
            var op = new Get<object> { Key = "key", OrphanLatencyRecorder = recorder };
            op.BeginAttempt(clock);
            op.MarkDispatched();
            return (op, recorder, clock);
        }

        private static void Cancel(IOperation op, CancellationTokenPairSource source, Action cancel)
        {
            using (new OperationCancellationRegistration(op, source.TokenPair))
            {
                cancel();
            }
        }

        // A terminal range scan status throws in the connection before HandleOperationCompleted, so the latency is
        // recorded when the response is read.
        [Fact]
        public void ResponseReadAfterATimeout_RecordsItsLatencyOnce()
        {
            var (op, recorder, clock) = Dispatched();
            using var source = new CancellationTokenPairSource();

            Cancel(op, source, source.Cancel);
            clock.Advance(TimeSpan.FromMilliseconds(80));
            op.MarkResponseReceived();

            Assert.Equal(OperationCancelCause.Timeout, op.CancelCause);
            Assert.Equal([TimeSpan.FromMilliseconds(80)], recorder.Latencies);

            op.HandleOperationCompleted(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.Success));

            Assert.Equal([TimeSpan.FromMilliseconds(80)], recorder.Latencies);
        }

        // The recording runs on the connection's read loop, so a recorder that throws must not reach the connection.
        [Fact]
        public void RecorderThrows_TheReadDoesNotThrow()
        {
            var clock = new FakeTimeProvider();
            var op = new Get<object> { Key = "key", OrphanLatencyRecorder = new ThrowingRecorder() };
            op.BeginAttempt(clock);
            op.MarkDispatched();
            using var source = new CancellationTokenPairSource();
            Cancel(op, source, source.Cancel);

            op.MarkResponseReceived();
            op.HandleOperationCompleted(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.Success));
        }

        private sealed class ThrowingRecorder : IOrphanLatencyRecorder
        {
            public void RecordOrphanLatency(IOperation operation, TimeSpan latency) =>
                throw new InvalidOperationException("telemetry fault");
        }

        // The timeout lands after the connection read the response and before it handed the response over.
        [Fact]
        public void TimeoutBetweenTheReadAndTheHandOver_RecordsItsLatency()
        {
            var (op, recorder, clock) = Dispatched();
            using var source = new CancellationTokenPairSource();

            clock.Advance(TimeSpan.FromMilliseconds(30));
            op.MarkResponseReceived();
            Cancel(op, source, source.Cancel);
            op.HandleOperationCompleted(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.Success));

            Assert.Equal([TimeSpan.FromMilliseconds(30)], recorder.Latencies);
        }

        [Fact]
        public void ResponseAfterACallerCancel_RecordsNoLatency()
        {
            var (op, recorder, _) = Dispatched();
            using var caller = new CancellationTokenSource();
            using var source = new CancellationTokenPairSource(caller.Token);

            Cancel(op, source, caller.Cancel);
            op.MarkResponseReceived();
            op.HandleOperationCompleted(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.Success));

            Assert.Equal(OperationCancelCause.Caller, op.CancelCause);
            Assert.Empty(recorder.Latencies);
        }

        // The first cause is kept, so the timeout counter and the late latency agree.
        [Fact]
        public void CallerCancelAfterATimeout_KeepsTheTimeout()
        {
            var (op, recorder, _) = Dispatched();

            Assert.Equal(OperationCancelCause.Timeout, op.LatchCancelCause(OperationCancelCause.Timeout));
            Assert.Equal(OperationCancelCause.Timeout, op.LatchCancelCause(OperationCancelCause.Caller));
            Assert.Equal(OperationCancelCause.Timeout, op.CancelCause);
        }

        [Fact]
        public void NewAttempt_ClearsTheCause()
        {
            var (op, _, clock) = Dispatched();
            op.LatchCancelCause(OperationCancelCause.Timeout);

            op.BeginAttempt(clock);

            Assert.Equal(OperationCancelCause.None, op.CancelCause);
        }
    }
}
