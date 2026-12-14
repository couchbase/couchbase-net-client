using System;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.RangeScan;
using Couchbase.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Operations
{
    // NCBC-4447. The RFC 0084 latency of a KV attempt: from the write to the first response.
    public class DispatchLatencyTests
    {
        [Fact]
        public void DispatchLatency_FromTheWriteToTheResponse()
        {
            var clock = new FakeTimeProvider();
            using var op = new Get<object> { Key = "key" };

            op.BeginAttempt(clock);
            op.MarkDispatched();
            clock.Advance(TimeSpan.FromMilliseconds(50));
            op.MarkResponseReceived();

            Assert.Equal(TimeSpan.FromMilliseconds(50), op.DispatchLatency);
        }

        // Zero is a valid timestamp, so it must not read as "not dispatched".
        [Fact]
        public void DispatchLatency_WriteAtTimestampZero_IsRecorded()
        {
            var clock = new SteppedClock();
            using var op = new Get<object> { Key = "key" };

            op.BeginAttempt(clock);
            op.MarkDispatched();
            clock.Now = 50 * clock.TimestampFrequency / 1000;
            op.MarkResponseReceived();

            Assert.Equal(TimeSpan.FromMilliseconds(50), op.DispatchLatency);
        }

        // A range scan gets several responses, and the operation is reset between them. The latency ends at the first.
        [Fact]
        public void DispatchLatency_StreamedResponses_EndsAtTheFirstResponse()
        {
            var clock = new FakeTimeProvider();
            using var op = new Get<object> { Key = "key" };

            op.BeginAttempt(clock);
            op.MarkDispatched();
            clock.Advance(TimeSpan.FromMilliseconds(50));
            op.MarkResponseReceived();
            op.Reset();
            clock.Advance(TimeSpan.FromMilliseconds(30));
            op.MarkResponseReceived();

            Assert.Equal(TimeSpan.FromMilliseconds(50), op.DispatchLatency);
        }

        // A retry must not report the latency of the attempt before it.
        [Fact]
        public void DispatchLatency_NewAttemptNotWritten_IsNull()
        {
            var clock = new FakeTimeProvider();
            using var op = new Get<object> { Key = "key" };

            op.BeginAttempt(clock);
            op.MarkDispatched();
            clock.Advance(TimeSpan.FromMilliseconds(50));
            op.MarkResponseReceived();
            op.Reset();
            op.BeginAttempt(clock);

            Assert.Null(op.DispatchLatency);
        }

        [Fact]
        public void DispatchLatency_ResponseWithNoWrite_IsNull()
        {
            using var op = new Get<object> { Key = "key" };

            op.BeginAttempt(new FakeTimeProvider());
            op.MarkResponseReceived();

            Assert.Null(op.DispatchLatency);
        }

        // With no clock, or with no BeginAttempt at all (HELLO, SASL), the attempt is not timed.
        [Fact]
        public void DispatchLatency_AttemptWithNoClock_IsNull()
        {
            using var op = new Get<object> { Key = "key" };
            op.BeginAttempt(new FakeTimeProvider());
            op.MarkDispatched();
            op.MarkResponseReceived();

            op.BeginAttempt(null);
            op.MarkDispatched();
            op.MarkResponseReceived();

            Assert.Null(op.DispatchLatency);
        }

        [Fact]
        public void DispatchLatency_NoBeginAttempt_IsNull()
        {
            using var op = new Get<object> { Key = "key" };

            op.MarkDispatched();
            op.MarkResponseReceived();

            Assert.Null(op.DispatchLatency);
        }

        // A closing connection completes each streamed operation with an empty response. That is not a reply.
        [Fact]
        public void DispatchLatency_StreamClosedByTheConnection_IsNull()
        {
            using var op = new RangeScanContinue();
            op.BeginAttempt(new FakeTimeProvider());
            op.MarkDispatched();
            var state = new AsyncStateStreaming(op, NullLogger<MultiplexingConnection>.Instance);

            // What the state does with the empty response after the mark is not tested here.
            _ = Record.Exception(() => state.Complete(SlicedMemoryOwner<byte>.Empty));

            Assert.Null(op.DispatchLatency);
        }

        private sealed class SteppedClock : TimeProvider
        {
            public long Now { get; set; }

            public override long GetTimestamp() => Now;

            // A fixed frequency, so a step converts to whole ticks on every host: with the host's Stopwatch
            // frequency, 50ms can come back as 49.9999ms.
            public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        }
    }
}
