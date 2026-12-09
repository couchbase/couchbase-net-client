using System;
using Couchbase.Core.IO.Operations;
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

        private sealed class SteppedClock : TimeProvider
        {
            public long Now { get; set; }

            public override long GetTimestamp() => Now;
        }
    }
}
