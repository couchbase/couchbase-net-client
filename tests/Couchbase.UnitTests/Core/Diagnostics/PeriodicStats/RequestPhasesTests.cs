#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Converters;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.RangeScan;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Couchbase.UnitTests.Helpers;
using Couchbase.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.Diagnostics.PeriodicStats;

// RFC 0087 "Breakdowns": the req phases of a request, from the start of the request to its end, across its attempts.
public class RequestPhasesTests
{
    // At timestamp 0, with one tick a microsecond.
    private static RequestPhaseTimer Timer() => new(new MicrosecondClock(), new RequestPhaseRecorder(1));

    private sealed class MicrosecondClock : TimeProvider
    {
        public override long TimestampFrequency => 1_000_000;

        public override long GetTimestamp() => 0;
    }

    [Fact]
    public void Timer_EachMarkEndsOnePhaseAndStartsTheNext()
    {
        var timer = Timer();
        timer.Start(10, RequestPhase.Queue);
        timer.Mark(30, RequestPhase.Encode);
        timer.Mark(35, RequestPhase.Queue);
        timer.Mark(40, RequestPhase.Net);
        timer.Mark(100, RequestPhase.IoWait);
        timer.End(110);
        timer.AddServer(20);

        var values = timer.Finish(120);

        Assert.Equal(20 + 5, values.Queue);
        Assert.Equal(10, values.IoWait);
        Assert.Equal(5, values.Encode);
        Assert.Equal(60 - 20, values.Net);
        Assert.Equal(20, values.Srv);
        // Before the first phase (10) and after the last (10).
        Assert.Equal(20, values.Sdk);
    }

    [Fact]
    public void Timer_MarkWithNoPhaseInProgress_AddsNothing()
    {
        var timer = Timer();
        timer.Mark(50, RequestPhase.Net);
        timer.Start(60, RequestPhase.IoWait);
        timer.End(70);
        timer.End(500);
        timer.Mark(600, RequestPhase.IoWait);

        var values = timer.Finish(1000);

        Assert.Equal(10, values.IoWait);
        Assert.Equal(0, values.Net);
        Assert.Null(values.Srv);
        Assert.Equal(990, values.Sdk);
    }

    [Fact]
    public void Timer_RetryIsNotSdk()
    {
        var timer = Timer();
        timer.AddRetry(300, 900);

        var values = timer.Finish(1000);

        Assert.Equal(300, values.Retry);
        Assert.Equal(700, values.Sdk);
    }

    [Fact]
    public void Recorder_KeepsTheLargestOfEachPhaseOnItsOwn()
    {
        var recorder = new RequestPhaseRecorder(4);
        recorder.Record(new RequestPhaseValues(Sdk: 5, Encode: 1, Queue: 8, IoWait: 90, Net: 10, Srv: null, Stream: 0, Retry: 0));
        recorder.Record(new RequestPhaseValues(Sdk: 7, Encode: 0, Queue: 60, IoWait: 2, Net: 40, Srv: 3, Stream: 0, Retry: 0));
        recorder.Record(RequestPhase.User, 1234);

        var snapshot = recorder.Collect();

        Assert.Equal(7, snapshot[RequestPhase.Sdk]);
        Assert.Equal(1, snapshot[RequestPhase.Encode]);
        Assert.Equal(60, snapshot[RequestPhase.Queue]);
        Assert.Equal(90, snapshot[RequestPhase.IoWait]);
        Assert.Equal(40, snapshot[RequestPhase.Net]);
        Assert.Equal(3, snapshot[RequestPhase.Srv]);
        Assert.Equal(1234, snapshot[RequestPhase.User]);
        Assert.False(recorder.Collect().HasAny);
    }

    [Fact]
    public void Recorder_PhaseWithNothingRecorded_IsNull()
    {
        var recorder = new RequestPhaseRecorder(1);
        recorder.Record(RequestPhase.User, 0);

        var snapshot = recorder.Collect();

        Assert.True(snapshot.HasAny);
        Assert.Equal(0, snapshot[RequestPhase.User]);
        Assert.Null(snapshot[RequestPhase.Sdk]);
        Assert.Null(snapshot[RequestPhase.Srv]);
    }

    [Fact]
    public void Snapshot_AddKeepsTheLargerOfEach()
    {
        var a = new RequestPhaseRecorder(1);
        a.Record(new RequestPhaseValues(9, 1, 1, 1, 1, null, 0, 0));
        var b = new RequestPhaseRecorder(1);
        b.Record(new RequestPhaseValues(1, 5, 1, 1, 1, 4, 0, 0));

        var sum = a.Collect().Add(b.Collect()).Add(RequestPhaseSnapshot.Empty);

        Assert.Equal(9, sum[RequestPhase.Sdk]);
        Assert.Equal(5, sum[RequestPhase.Encode]);
        Assert.Equal(4, sum[RequestPhase.Srv]);
        Assert.Same(RequestPhaseSnapshot.Empty, RequestPhaseSnapshot.Empty.Add(RequestPhaseSnapshot.Empty));
    }

    // One KV attempt, each step moving the clock, so each phase has its own exact time.
    [Fact]
    public async Task KvAttempt_EachPhaseIsTimed()
    {
        var clock = new FakeTimeProvider();
        var recorder = new RequestPhaseRecorder(1);
        using var op = CreateReplace(clock, encodeTime: TimeSpan.FromMilliseconds(2));

        op.BeginRequestPhases(clock, recorder);
        clock.Advance(TimeSpan.FromMilliseconds(1)); // sdk: before the attempt
        op.BeginAttempt(clock);
        op.MarkQueued();
        clock.Advance(TimeSpan.FromMilliseconds(5)); // queue: in the pool's queue

        await op.SendAsync(Connection(op, clock, slotWait: TimeSpan.FromMilliseconds(7)));
        clock.Advance(TimeSpan.FromMilliseconds(50)); // net and srv
        op.MarkResponseReceived();
        clock.Advance(TimeSpan.FromMilliseconds(3)); // io_wait: for a thread to take the response

        var completion = AwaitCompletion(op, clock, userTime: TimeSpan.FromMilliseconds(4));
        op.HandleOperationCompleted(Owner(Reply(ResponseStatus.Success, encodedServerDuration: 20)));
        await completion;
        op.FinishRequestPhases();

        var snapshot = recorder.Collect();
        var server = op.LastServerDuration!.Value;
        Assert.Equal(2_000, snapshot[RequestPhase.Encode]);
        Assert.Equal(5_000 + 7_000, snapshot[RequestPhase.Queue]);
        Assert.Equal(3_000, snapshot[RequestPhase.IoWait]);
        Assert.Equal(server, snapshot[RequestPhase.Srv]);
        Assert.Equal(50_000 - server, snapshot[RequestPhase.Net]);
        Assert.Equal(1_000, snapshot[RequestPhase.Sdk]);
        Assert.Equal(4_000, snapshot[RequestPhase.User]);
        Assert.Equal(0, snapshot[RequestPhase.Retry]);
    }

    // One range scan continue gets many responses. The wait for each is net, so a long scan is not an SDK delay.
    [Theory]
    [InlineData(ResponseStatus.Success)]
    [InlineData(ResponseStatus.VBucketBelongsToAnotherServer)]
    public async Task RangeScanContinue_TheTimeBetweenResponsesIsNet(ResponseStatus intermediate)
    {
        var clock = new FakeTimeProvider();
        var recorder = new RequestPhaseRecorder(1);
        using var op = new RangeScanContinue();
        var state = new AsyncStateStreaming(op, NullLogger<MultiplexingConnection>.Instance);

        op.BeginRequestPhases(clock, recorder);
        op.BeginAttempt(clock);
        op.MarkQueued();
        op.MarkDispatched();
        clock.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(state.Complete(AsyncState.BuildErrorResponse(op.Opaque, intermediate)));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(state.Complete(AsyncState.BuildErrorResponse(op.Opaque, intermediate)));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(state.Complete(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.RangeScanComplete)));
        await op.Completed.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        op.FinishRequestPhases();

        var snapshot = recorder.Collect();
        Assert.Equal(5_010_000, snapshot[RequestPhase.Net]);
        Assert.Equal(0, snapshot[RequestPhase.IoWait]);
        Assert.Equal(0, snapshot[RequestPhase.Sdk]);
        Assert.Equal(TimeSpan.FromMilliseconds(10), op.DispatchLatency);
    }

    // A timeout ends the attempt when it fires: the time waiting on the server is net.
    [Fact]
    public async Task KvAttempt_TimedOut_EndsAtTheTimeout()
    {
        var clock = new FakeTimeProvider();
        var recorder = new RequestPhaseRecorder(1);
        using var op = CreateReplace(clock, encodeTime: TimeSpan.Zero);

        op.BeginRequestPhases(clock, recorder);
        op.BeginAttempt(clock);
        op.MarkQueued();
        await op.SendAsync(Connection(op, clock, slotWait: TimeSpan.Zero));
        clock.Advance(TimeSpan.FromMilliseconds(2500));
        op.TrySetCanceled();
        clock.Advance(TimeSpan.FromMilliseconds(10)); // the orchestrator handles the timeout: sdk

        // A response after the timeout does not change the request.
        op.MarkResponseReceived();
        clock.Advance(TimeSpan.FromMilliseconds(40));
        op.FinishRequestPhases();

        var snapshot = recorder.Collect();
        Assert.Equal(2_500_000, snapshot[RequestPhase.Net]);
        Assert.Equal(0, snapshot[RequestPhase.Queue]);
        Assert.Equal(0, snapshot[RequestPhase.IoWait]);
        Assert.Equal(0, snapshot[RequestPhase.Sdk]);
        Assert.Null(snapshot[RequestPhase.Srv]);
    }

    // An attempt stuck in the pool's queue until the request ends.
    [Fact]
    public void KvAttempt_NeverSent_IsQueueUntilTheRequestEnds()
    {
        var clock = new FakeTimeProvider();
        var recorder = new RequestPhaseRecorder(1);
        using var op = CreateReplace(clock, encodeTime: TimeSpan.Zero);

        op.BeginRequestPhases(clock, recorder);
        op.BeginAttempt(clock);
        op.MarkQueued();
        clock.Advance(TimeSpan.FromSeconds(2));
        op.FinishRequestPhases();

        var snapshot = recorder.Collect();
        Assert.Equal(2_000_000, snapshot[RequestPhase.Queue]);
        Assert.Equal(0, snapshot[RequestPhase.IoWait]);
    }

    [Fact]
    public void KvRequest_NotSampled_RecordsNothing()
    {
        var clock = new FakeTimeProvider();
        using var op = CreateReplace(clock, encodeTime: TimeSpan.Zero);

        op.BeginRequestPhases(clock, null);
        op.BeginAttempt(clock);
        op.MarkQueued();
        op.FinishRequestPhases();

        Assert.Equal(PhaseTiming.NotTimed, op.PhaseTiming);
        Assert.Equal(PhaseTiming.Unknown, CreateReplace(clock, TimeSpan.Zero).PhaseTiming);
    }

    [Fact]
    public void KvRequest_RetryWait_IsRetry()
    {
        var clock = new FakeTimeProvider();
        var recorder = new RequestPhaseRecorder(1);
        using var op = CreateReplace(clock, encodeTime: TimeSpan.Zero);

        op.BeginRequestPhases(clock, recorder);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var started = op.RetryWaitStarted();
        clock.Advance(TimeSpan.FromMilliseconds(30));
        op.RetryWaitEnded(started!.Value);
        op.FinishRequestPhases();

        var snapshot = recorder.Collect();
        Assert.Equal(30_000, snapshot[RequestPhase.Retry]);
        Assert.Equal(1_000, snapshot[RequestPhase.Sdk]);
    }

    // Not every reply is read, so a retry must not count the server time of the attempt before it again.
    [Fact]
    public async Task KvRetry_WithoutAServerTime_DoesNotCountTheLastOneAgain()
    {
        var clock = new FakeTimeProvider();
        var recorder = new RequestPhaseRecorder(1);
        using var op = CreateReplace(clock, encodeTime: TimeSpan.Zero);

        op.BeginRequestPhases(clock, recorder);
        await Attempt(Reply(ResponseStatus.VBucketBelongsToAnotherServer, encodedServerDuration: 20));
        var server = op.LastServerDuration!.Value;
        op.Reset();
        await Attempt(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.TemporaryFailure));
        op.FinishRequestPhases();

        var snapshot = recorder.Collect();
        Assert.Null(op.LastServerDuration);
        Assert.True(server > 0);
        Assert.Equal(server, snapshot[RequestPhase.Srv]);
        Assert.Equal(20_000 - server, snapshot[RequestPhase.Net]);

        async Task Attempt(object reply)
        {
            op.BeginAttempt(clock);
            op.MarkQueued();
            await op.SendAsync(Connection(op, clock, slotWait: TimeSpan.Zero));
            clock.Advance(TimeSpan.FromMilliseconds(10));
            op.MarkResponseReceived();
            op.HandleOperationCompleted(reply is byte[] frame ? Owner(frame) : (SlicedMemoryOwner<byte>) reply);
            await op.Completed;
        }
    }

    // The continuation that runs inside the completion, as it does for an application that awaits the result.
    private static async Task AwaitCompletion(OperationBase op, FakeTimeProvider clock, TimeSpan userTime)
    {
        await op.Completed.ConfigureAwait(false);
        clock.Advance(userTime);
    }

    private static Replace<string> CreateReplace(FakeTimeProvider clock, TimeSpan encodeTime) =>
        new("default", "key")
        {
            Content = "value",
            VBucketId = 5,
            Transcoder = new SlowTranscoder(clock, encodeTime),
            OperationBuilderPool = new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
        };

    // A connection that waits for a write slot, then writes.
    private static IConnection Connection(IOperation op, FakeTimeProvider clock, TimeSpan slotWait)
    {
        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
        connection
            .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                clock.Advance(slotWait);
                op.MarkDispatched();
                return default;
            });
        return connection.Object;
    }

    private sealed class SlowTranscoder(FakeTimeProvider clock, TimeSpan encodeTime) : ITypeTranscoder
    {
        private readonly JsonTranscoder _inner = new();

        public Flags GetFormat<T>(T value) => _inner.GetFormat(value);

        public void Encode<T>(System.IO.Stream stream, T value, Flags flags, OpCode opcode)
        {
            clock.Advance(encodeTime);
            _inner.Encode(stream, value, flags, opcode);
        }

        public T? Decode<T>(ReadOnlyMemory<byte> buffer, Flags flags, OpCode opcode) =>
            _inner.Decode<T>(buffer, flags, opcode);

        public ITypeSerializer? Serializer
        {
            get => _inner.Serializer;
            set => _inner.Serializer = value;
        }
    }

    private static byte[] Reply(ResponseStatus status, ushort encodedServerDuration)
    {
        // A mutation reply: the server duration in the framing extras, then a mutation token in the extras.
        const int framingLength = 3;
        const int extrasLength = 16;
        var frame = new byte[OperationHeader.Length + framingLength + extrasLength];
        frame[HeaderOffsets.Magic] = (byte) Magic.AltResponse;
        frame[HeaderOffsets.Opcode] = (byte) OpCode.Replace;
        frame[HeaderOffsets.FramingExtras] = framingLength;
        frame[HeaderOffsets.ExtrasLength] = extrasLength;
        ByteConverter.FromInt16((short) status, frame.AsSpan(HeaderOffsets.Status));
        ByteConverter.FromInt32(framingLength + extrasLength, frame.AsSpan(HeaderOffsets.BodyLength));
        frame[OperationHeader.Length] = 0x02; // server duration, 2 bytes
        ByteConverter.FromUInt16(encodedServerDuration, frame.AsSpan(OperationHeader.Length + 1));
        return frame;
    }

    private static SlicedMemoryOwner<byte> Owner(byte[] frame) => new(new FakeMemoryOwner<byte>(frame));
}
