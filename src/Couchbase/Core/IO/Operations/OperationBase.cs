using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Converters;
using Couchbase.Core.IO.Operations.Errors;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Retry;
using Couchbase.Core.Utils;
using Couchbase.KeyValue;
using Couchbase.Utils;
using Microsoft.Extensions.ObjectPool;

#nullable enable

namespace Couchbase.Core.IO.Operations
{
    /// <remarks>
    /// It is important for this object to be disposed. Failure to properly dispose this object may result
    /// in memory not being returned to the ArrayPool, which will increase GC impact across various parts of the framework.
    /// </remarks>
    internal abstract class OperationBase : IOperation, IValueTaskSource<ResponseStatus>
    {
        private SlicedMemoryOwner<byte> _data;
        private IRequestSpan? _span;
        private List<RetryReason>? _retryReasons;
        private IRetryStrategy? _retryStrategy;
        private volatile bool _isSent;
        private IRequestSpan? _dispatchSpan;

        // Timestamps on _dispatchClock for this attempt. Each flag is written after its timestamp, so a reader that
        // sees the flag also sees the timestamp. Any value, zero included, is a valid timestamp. With no clock, the
        // attempt is not timed and reads no clock.
        private TimeProvider? _dispatchClock;
        private long _dispatchedAt;
        private long _respondedAt;
        private volatile bool _dispatched;
        private volatile bool _responded;

        // RFC 0087 req phases of the whole request, across its attempts. Null for a request the periodic stats do not time.
        private RequestPhaseTimer? _phases;

        // An OperationCancelCause. Set once for each attempt, by the first cancel.
        private int _cancelCause;

        // 1 once the latency of a response after a timeout is recorded, so it is recorded once.
        private int _orphanLatencyRecorded;
        private bool _isOrphaned;
        private volatile string? _lastDispatchedFrom;
        private volatile string? _lastDispatchedTo;
        private string? _key;

#if NET8_0_OR_GREATER
        // Starting with .NET 8 the LightweightStopwatch provides high resolution timing
        private readonly LightweightStopwatch _stopwatch;
#else
        private Stopwatch _stopwatch;
#endif

        protected OperationBase()
        {
            Opaque = SequenceGenerator.GetNext();
            Header = new OperationHeader { Status = ResponseStatus.None };
            Key = string.Empty;

#if NET8_0_OR_GREATER
            _stopwatch = LightweightStopwatch.StartNew();
#else
            _stopwatch = Stopwatch.StartNew();
#endif
        }

        #region IOperation Properties

        public bool IsDurable => false;

        public bool PreferReturns { get; internal set; }

        public virtual bool PreserveTtl { get; set; } = false;

        /// <inheritdoc />
        public abstract OpCode OpCode { get; }

        /// <inheritdoc />
        public string? BucketName { get; set; }

        /// <inheritdoc />
        public string? SName { get; set; }

        /// <inheritdoc />
        public string? CName { get; set; }

        /// <inheritdoc />
        public uint? Cid { get; set; }

        /// <summary>
        /// Whether this operation addresses a document, and must therefore carry a leb128 collection
        /// ID when the connection has negotiated collections.
        /// </summary>
        /// <remarks>
        /// True is the default because it is the safe value: an operation added without a thought
        /// about framing then fails loudly instead of silently addressing the wrong collection.
        /// Connection and cluster level operations - HELO, SASL, SELECT_BUCKET, GET_CID and the like
        /// - carry a key that is not a document ID and must override this to false.
        /// </remarks>
        internal virtual bool RequiresCollectionId => true;

        public byte[]? EncodedKey { get; set; }

        /// <inheritdoc />
        public string Key
        {
            get => _key!;
            set
            {
                _key = value;

                try
                {
                    var encoded = Encoding.UTF8.GetBytes(value);
                    if (encoded.Length > 250) throw new InvalidArgumentException($"The Key is too long (Key: {value})");
                    EncodedKey = encoded;
                }
                catch (ArgumentException)
                {
                    throw new InvalidArgumentException($"The Key is invalid. (Key: {value})");
                }
            }
        }

        /// <inheritdoc />
        public uint Opaque { get; set; }

        /// <summary>
        /// The CAS that the caller sent with the request. No reply changes it.
        /// </summary>
        public ulong Cas { get; init; }

        /// <summary>
        /// The CAS of the last reply that the operation read, which the server sets only when the operation succeeded.
        /// </summary>
        public ulong ReplyCas => Header.Cas;

        /// <inheritdoc />
        public short? VBucketId { get; set; }

        /// <inheritdoc />
        public short? ReplicaIdx { get; protected set; }

        /// <inheritdoc />
        public GetReplicaStrategy? ReplicaStrategy { get; protected set; }

        /// <inheritdoc />
        public OperationHeader Header { get; set; }

        /// <inheritdoc />
        public IRequestSpan Span
        {
            get => _span ?? NoopRequestSpan.Instance;
            internal set
            {
                _span = value;
                _span.WithOperationId(this);
            }
        }

        /// <inheritdoc />
        [Obsolete("Unused, will be removed in a future version.")]
        public IValueRecorder Recorder
        {
            get => NoopValueRecorder.Instance;
            set { }
        }

        /// <inheritdoc />
        public virtual bool HasDurability => false;

        /// <inheritdoc />
        public virtual bool IsReadOnly => true;

        /// <inheritdoc />
        public void BeginAttempt(TimeProvider? dispatchClock)
        {
            _dispatched = false;
            _responded = false;
            Volatile.Write(ref _cancelCause, (int) OperationCancelCause.None);
            Volatile.Write(ref _orphanLatencyRecorded, 0);
            _dispatchClock = dispatchClock;

            // Not every reply is read, so the server time of the last attempt would count again for this one.
            LastServerDuration = null;
        }

        /// <inheritdoc />
        public void MarkDispatched()
        {
            if (_dispatchClock is not { } clock)
            {
                return;
            }

            _responded = false;
            _dispatchedAt = clock.GetTimestamp();
            _dispatched = true;
            _phases?.Mark(_dispatchedAt, RequestPhase.Net);
        }

        /// <inheritdoc />
        public void MarkResponseReceived()
        {
            // RFC 0084 latency ends at the first response, as in the Java SDK, so the time to handle it is left out.
            if (_dispatched && !_responded)
            {
                _respondedAt = _dispatchClock!.GetTimestamp();
                _responded = true;
                _phases?.Mark(_respondedAt, RequestPhase.IoWait);

                // A response to an attempt that already timed out. Record it here, before the connection handles the
                // status: a terminal range scan status throws before the response reaches HandleOperationCompleted.
                if (_isCompleted == 1)
                {
                    TryRecordOrphanLatency();
                }
            }
            else if (_responded)
            {
                // A later response of a stream, after MarkMoreResponsesExpected.
                MarkPhase(RequestPhase.IoWait);
            }
        }

        /// <summary>
        /// Called by the connection after it handles a response of a stream that has more to come. The wait for the
        /// next response is network and server time, not a wait for a thread.
        /// </summary>
        internal void MarkMoreResponsesExpected() => MarkPhase(RequestPhase.Net);

        // RFC 0084: a response after a timeout still gives the true latency of the attempt. The timeout already
        // counted the request, so only the latency is recorded, and only once.
        private void TryRecordOrphanLatency()
        {
            if (CancelCause == OperationCancelCause.Timeout
                && OrphanLatencyRecorder is { } recorder
                && DispatchLatency is { } latency
                && Interlocked.Exchange(ref _orphanLatencyRecorded, 1) == 0)
            {
                // This can run on the connection's read loop, where a throw would close the connection and fail
                // every operation in flight on it. A telemetry fault must not do that. The recorder logs its own.
                try
                {
                    recorder.RecordOrphanLatency(this, latency);
                }
                catch
                {
                    // Ignored: losing one latency is better than losing the connection.
                }
            }
        }

        /// <inheritdoc />
        public TimeSpan? DispatchLatency =>
            _dispatched && _responded ? _dispatchClock!.GetElapsedTime(_dispatchedAt, _respondedAt) : null;

        /// <inheritdoc />
        public PhaseTiming PhaseTiming { get; private set; }

        /// <inheritdoc />
        public void BeginRequestPhases(TimeProvider clock, RequestPhaseRecorder? recorder)
        {
            PhaseTiming = recorder is null ? PhaseTiming.NotTimed : PhaseTiming.Timed;
            _phases = recorder is null ? null : new RequestPhaseTimer(clock, recorder);
        }

        /// <inheritdoc />
        public void MarkQueued()
        {
            if (_phases is { } phases)
            {
                phases.Start(phases.Clock.GetTimestamp(), RequestPhase.Queue);
            }
        }

        /// <inheritdoc />
        public void EndAttemptPhases() => EndPhase();

        /// <inheritdoc />
        public long? RetryWaitStarted() => _phases?.Clock.GetTimestamp();

        /// <inheritdoc />
        public void RetryWaitEnded(long startedAt)
        {
            if (_phases is { } phases)
            {
                var now = phases.Clock.GetTimestamp();
                phases.AddRetry(now - startedAt, now);
            }
        }

        /// <inheritdoc />
        public void FinishRequestPhases()
        {
            if (_phases is not { } phases)
            {
                return;
            }

            // The request ends where its last attempt or backoff ended. What follows, in the caller, is the
            // application's time.
            _phases = null;
            var end = phases.InPhase ? phases.Clock.GetTimestamp() : phases.LastEnd;
            phases.Recorder.Record(phases.Finish(end));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkPhase(RequestPhase next)
        {
            if (_phases is { InPhase: true } phases)
            {
                phases.Mark(phases.Clock.GetTimestamp(), next);
            }
        }

        private void EndPhase()
        {
            if (_phases is { InPhase: true } phases)
            {
                phases.End(phases.Clock.GetTimestamp());
            }
        }

        // Completes a timed attempt. The completion can run the caller's continuation on this thread, the
        // application's code included, and that time is the user phase.
        private void CompleteTimed(RequestPhaseTimer phases, ResponseStatus status)
        {
            var clock = phases.Clock;
            var completing = clock.GetTimestamp();
            phases.End(completing);
            if (LastServerDuration is { } server)
            {
                phases.AddServer(server);
            }

            _valueTaskSource.SetResult(status);
            phases.Recorder.Record(RequestPhase.User,
                (long) ((clock.GetTimestamp() - completing) * 1_000_000.0 / clock.TimestampFrequency));
        }

        /// <inheritdoc />
        public IOrphanLatencyRecorder? OrphanLatencyRecorder { get; set; }

        /// <inheritdoc />
        public OperationCancelCause LatchCancelCause(OperationCancelCause cause)
        {
            var previous = Interlocked.CompareExchange(ref _cancelCause, (int) cause, (int) OperationCancelCause.None);
            return previous == (int) OperationCancelCause.None ? cause : (OperationCancelCause) previous;
        }

        /// <inheritdoc />
        public OperationCancelCause CancelCause => (OperationCancelCause) Volatile.Read(ref _cancelCause);

        /// <inheritdoc />
        public bool IsSent
        {
            get => _isSent;
            internal set => _isSent = value; // For unit tests
        }

        /// <inheritdoc />
        public ValueTask<ResponseStatus> Completed => new(this, _valueTaskSource.Version);

        /// <inheritdoc />
        public virtual bool RequiresVBucketId => true;

        #endregion

        #region IRequest Properties (RetryAsync SDK-3)

        public uint Attempts { get; set; }
        bool IRequest.Idempotent => IsReadOnly;

        public List<RetryReason> RetryReasons
        {
            get => _retryReasons ??= new List<RetryReason>();
            set => _retryReasons = value;
        }

        public IRetryStrategy RetryStrategy
        {
            get => _retryStrategy ??= new BestEffortRetryStrategy(new ControlledBackoff());
            set => _retryStrategy = value;
        }

        public TimeSpan Timeout { get; set; }

        public CancellationTokenPair TokenPair { get; set; }

        public CancellationToken Token
        {
            get => TokenPair;
            set => throw new NotImplementedException();
        }

        // Not necessary for operations, just throw NotImplementedException and avoid an unnecessary backing field
        public string? ClientContextId
        {
            get => null;
            set => throw new NotImplementedException();
        }

        // Not necessary for operations, just throw NotImplementedException and avoid an unnecessary backing field
        public string? Statement
        {
            get => null;
            set => throw new NotImplementedException();
        }

        #endregion

        #region Public Properties

        /// <summary>
        /// Expiration to send with the request.
        /// </summary>
        public uint Expires { get; set; }

        /// <summary>
        /// Flags returned in the operation response.
        /// </summary>
        public Flags Flags { get; protected set; }

        /// <summary>
        /// Mutation token returned by mutation operations, if any.
        /// </summary>
        public MutationToken? MutationToken { get; set; }

        /// <summary>
        /// Transcoder used for reading and writing the body of the operation.
        /// </summary>
        public ITypeTranscoder Transcoder { get; set; } = null!; // Assumes we always initialize with OperationConfigurator

        /// <summary>
        /// Service for compressing and decompressing operation bodies. Typically set by the <see cref="IOperationConfigurator"/>.
        /// </summary>
        public IOperationCompressor OperationCompressor { get; set; } = null!; // Assumes we always initialize with OperationConfigurator

        /// <summary>
        /// Service which providers <see cref="OperationBuilder"/> instances as needed.
        /// </summary>
        public ObjectPool<OperationBuilder> OperationBuilderPool { get; set; } = null!;  // Assumes we always initialize with OperationConfigurator

#if NET8_0_OR_GREATER
        // When using a LightweightStopwatch, it can't be stopped, so we store the elapsed time here.
        // A value of null indicates that it has not yet been stopped.
        private TimeSpan? _elapsed;

        public TimeSpan Elapsed => _elapsed ?? _stopwatch.Elapsed;
#else
        // When using a Stopwatch, we can stop it so simply return the elapsed time.
        public TimeSpan Elapsed => _stopwatch.Elapsed;
#endif

        /// <summary>
        /// Exception encountered when parsing data, if any.
        /// </summary>
        public ExceptionDispatchInfo? Exception { get; protected set; }

        #endregion

        #region Protected Properties

        /// <summary>
        /// Response data.
        /// </summary>
        protected ReadOnlyMemory<byte> Data => _data.Memory;

        /// <summary>
        /// Overriden in derived operation classes that support request body compression. If true is returned,
        /// and if compression has been negotiated with the server, the body will be compressed after the call
        /// to <see cref="WriteBody"/>.
        /// </summary>
        protected virtual bool SupportsRequestCompression => false;

        /// <summary>
        /// Overriden in derived operation classes that support JSON datatype. If true is returned and JSON has
        /// been negotiated with the server, then the JSON datatype will be used after the call to <see cref="WriteBody"/>.
        /// </summary>
        protected virtual bool SupportsJsonDataType => false;

        #endregion

        #region Async Completion

        /// <summary>
        /// Allows us to add TryXXX completions on top of ManualResetValueTaskSourceCore by using Interlocked.Exchange
        /// on this value. 1 = completed (in any form), 0 = not completed.
        /// </summary>
        private volatile int _isCompleted = 0;

        private ManualResetValueTaskSourceCore<ResponseStatus> _valueTaskSource;

        /// <inheritdoc />
        public ResponseStatus GetResult(short token) => _valueTaskSource.GetResult(token);

        /// <inheritdoc />
        public ValueTaskSourceStatus GetStatus(short token) => _valueTaskSource.GetStatus(token);

        /// <inheritdoc />
        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            _valueTaskSource.OnCompleted(continuation, state, token, flags);

        /// <inheritdoc />
        public virtual void Reset()
        {
            Reset(ResponseStatus.None);
        }

        protected void ResetAllButValueTask()
        {
            _data.Dispose();
            _data = SlicedMemoryOwner<byte>.Empty;
            Opaque = SequenceGenerator.GetNext();

            Header = new OperationHeader
            {
                Magic = Header.Magic,
                OpCode = OpCode,
                Cas = Header.Cas,
                BodyLength = Header.BodyLength,
                Status = ResponseStatus.None,
                Opaque = Opaque
            };

            _isSent = false;
            _isCompleted = 0;
        }

        private void Reset(ResponseStatus status)
        {
            _data.Dispose();
            _data = SlicedMemoryOwner<byte>.Empty;
            Opaque = SequenceGenerator.GetNext();

            Header = new OperationHeader
            {
                Magic = Header.Magic,
                OpCode = OpCode,
                Cas = Header.Cas,
                BodyLength = Header.BodyLength,
                Status = status,
                Opaque = Opaque
            };

            _isSent = false;
            _valueTaskSource.Reset();
            _isCompleted = 0;
        }

        #endregion

        #region Read

        public void Read(in SlicedMemoryOwner<byte> buffer)
        {
            EnsureNotDisposed();

            var span = buffer.Memory.Span;
            Header = OperationHeader.Read(span);
            _data = buffer;

            if (Header.Status == ResponseStatus.VBucketBelongsToAnotherServer)
            {
                // The body of this reply holds a config or nothing, meaning there are no extras to read.
                TryReadServerDuration(span);
                return;
            }

            ReadExtras(span);
        }

        protected virtual void ReadExtras(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > Header.ExtrasOffset)
            {
                Flags = Flags.Read(buffer.Slice(Header.ExtrasOffset));

                TryReadServerDuration(buffer);
            }
        }

        protected void TryReadServerDuration(ReadOnlySpan<byte> buffer)
        {
            //Fetch the time taken on the server
            LastServerDuration = Header.GetServerDuration(buffer);
        }

        protected void TryReadMutationToken(ReadOnlySpan<byte> buffer)
        {
            var extrasOffset = Header.ExtrasOffset;
            var extrasLength = Header.ExtrasLength;
            var bufferMinLength = extrasOffset + extrasLength;
            if (buffer.Length >= bufferMinLength
                && VBucketId.HasValue
                && extrasLength >= (sizeof(Int64)*2))
            {
                var uuid = ByteConverter.ToInt64(buffer.Slice(extrasOffset));
                var seqno = ByteConverter.ToInt64(buffer.Slice(extrasOffset + sizeof(Int64)));
                MutationToken = new MutationToken(BucketName, VBucketId.Value, uuid, seqno);
            }
        }

        /// <inheritdoc />
        public BucketConfig? ReadConfig(ITypeTranscoder transcoder, string originHost, NetworkSelector selector,
            ConfigReceiptLog receiptLog, ConfigSource source, ConfigVersion? knownVersion,
            out ConfigVersion? droppedVersion)
        {
            droppedVersion = null;
            if (GetResponseStatus() != ResponseStatus.VBucketBelongsToAnotherServer)
            {
                return null;
            }

            var offset = Header.BodyOffset;
            var length = Header.TotalLength - offset;
            return length > 0
                ? ConfigParser.ParseBucketConfig(Data.Slice(offset, length), Header.DataType, originHost, transcoder,
                    OperationCompressor, Span, selector, receiptLog, source, BucketName, knownVersion,
                    out droppedVersion)
                : null;
        }

        /// <summary>
        /// Set an attribute on the internal Span indicating that he operation
        /// has been orphaned and has no response if the op is in-flight and the
        /// Span is currently writable.
        /// </summary>
        public void LogOrphaned()
        {
            if (IsSent && !_isOrphaned)
            {
                _isOrphaned = true;//only create attribute once
                MetricTracker.KeyValue.TrackOrphaned();

                if (Span.CanWrite)
                {
                    Span.SetAttribute("orphaned", "true");
                }
            }
        }

        /// <inheritdoc />
        public SlicedMemoryOwner<byte> ExtractBody()
        {
            if (Header.BodyOffset >= _data.Memory.Length)
            {
                // Empty body, just free the memory
                _data.Dispose();
                _data = SlicedMemoryOwner<byte>.Empty;

                return SlicedMemoryOwner<byte>.Empty;
            }

            if ((Header.DataType & DataType.Snappy) != DataType.None)
            {
                var result = OperationCompressor.Decompress(_data.Memory.Slice(Header.BodyOffset), Span);

                // We can free the compressed memory now. Don't do this until after decompression in case an exception is thrown.
                _data.Dispose();
                _data = SlicedMemoryOwner<byte>.Empty;

                return new SlicedMemoryOwner<byte>(result);
            }
            else
            {
                var data = _data.Slice(Header.BodyOffset);
                _data = SlicedMemoryOwner<byte>.Empty;
                return data;
            }
        }

        #endregion

        #region Response Handling

        protected virtual void HandleClientError(string message, ResponseStatus responseStatus)
        {
            Reset(responseStatus);
            var msgBytes = Encoding.UTF8.GetBytes(message);

            _data = MemoryPool<byte>.Shared.RentAndSlice(msgBytes.Length);
            msgBytes.AsSpan().CopyTo(_data.Memory.Span);
        }

        public bool GetSuccess()
        {
            return (Header.Status == ResponseStatus.Success || Header.Status == ResponseStatus.AuthenticationContinue) && Exception == null;
        }

        public ResponseStatus GetResponseStatus()
        {
            var status = Header.Status;
            if (Exception != null && status == ResponseStatus.Success)
            {
                //In this case the response was received but parsing the response failed for some reason.
                status = ResponseStatus.ClientFailure;
            }

            //For CB 5.X "LOCKED" is now returned when a key is locked with GetL (surprise, surprise)
            //However, the 2.X SDKs cannot return locked becuase it will not be backwards compatible,
            //so will break the bug that was fixed on the server and set the status back to TEMP_FAIL.
            //This will enable applications that rely on TEMP_FAIL and the special exception to work
            //as they did with pre-5.X servers.
            if (status == ResponseStatus.Locked)
            {
                switch (OpCode)
                {
                    case OpCode.Set:
                    case OpCode.Replace:
                    case OpCode.Delete:
                        status = ResponseStatus.KeyExists;
                        break;
                    default:
                        status = ResponseStatus.TemporaryFailure;
                        break;
                }
            }

            return status;
        }

        #endregion

        #region Writing

        internal OperationRequestHeader CreateHeader(DataType dataType) =>
            new()
            {
                OpCode = OpCode,
                VBucketId = RequiresVBucketId ? VBucketId : null,
                Opaque = Opaque,
                Cas = Cas,
                DataType = dataType
            };

        /// <summary>
        /// Writes the key to an <see cref="OperationBuilder"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        /// <param name="collectionsEnabled">
        /// Whether the connection this operation is being written for negotiated collections in
        /// HELO, and will therefore read a leb128 collection ID from the start of the key.
        /// </param>
        internal virtual void WriteKey(OperationBuilder builder, bool collectionsEnabled)
        {
            var keyLength = collectionsEnabled && RequiresCollectionId ?
                OperationHeader.MaxKeyLength + Leb128.MaxLength :
                OperationHeader.MaxKeyLength;

            var buffer = builder.GetSpan(keyLength);

            var length = WriteKey(buffer, collectionsEnabled);

            builder.Advance(length);
        }

        /// <summary>
        /// Write the <see cref="Key"/> to a buffer, prefixed with the leb128 <see cref="Cid"/> when
        /// the connection has negotiated collections and this operation addresses a document.
        /// </summary>
        /// <param name="buffer">Target buffer.</param>
        /// <param name="collectionsEnabled">
        /// Whether the connection this operation is being written for negotiated collections in
        /// HELO, and will therefore read a leb128 collection ID from the start of the key.
        /// </param>
        /// <returns>Number of bytes written.</returns>
        protected int WriteKey(Span<byte> buffer, bool collectionsEnabled)
        {
            var length = 0;

            //Whether the server parses a leb128 collection ID at offset 0 is fixed by what this
            //connection negotiated in HELO, not by whether we happen to be holding a CID. Deciding
            //it from client-side state is what corrupted document keys in NCBC-4146, in both
            //directions: a prefix the server does not parse becomes part of the document ID, and a
            //missing prefix makes the server read the first byte of the key as the collection.
            if (collectionsEnabled && RequiresCollectionId)
            {
                if (!Cid.HasValue)
                {
                    ThrowHelper.ThrowMissingCollectionIdException(OpCode);
                }

                length += Leb128.Write(buffer, Cid.GetValueOrDefault());
            }

            length += ByteConverter.FromString(Key, buffer.Slice(length));

            if (length > OperationHeader.MaxKeyLength)
            {
                //The key field carries the collection ID as well as the document ID, so the prefix
                //eats into the same 250 byte budget - a 250 byte key does not fit once a CID is
                //prepended. The Key setter only validates the document ID on its own, so this used
                //to surface from OperationHeader.KeyLength as a bare ArgumentOutOfRangeException
                //from inside the write path. Java validates the same way, prefix included.
                ThrowHelper.ThrowKeyTooLongForCollectionIdException(length);
            }

            return length;
        }

        /// <summary>
        /// Writes the extras to an <see cref="OperationBuilder"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        internal virtual void WriteExtras(OperationBuilder builder)
        {
        }

        /// <summary>
        /// Writes the framing extras to an <see cref="OperationBuilder"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        protected virtual void WriteFramingExtras(OperationBuilder builder)
        {
        }

        /// <summary>
        /// Writes the body to an <see cref="OperationBuilder"/>.
        /// </summary>
        /// <param name="builder">The builder.</param>
        internal virtual void WriteBody(OperationBuilder builder)
        {
        }

        #endregion

        #region Send

        /// <summary>
        /// Prepares the operation to be sent.
        /// </summary>
        protected virtual void BeginSend()
        {
        }

        /// <inheritdoc />
        public virtual async Task SendAsync(IConnection connection, CancellationToken cancellationToken = default)
        {
            // These tags should only be set on the Dispatch span (see below).
            // To not break user workflows relying on these, we're keeping them
            // on the Operation's span until further notice.
            connection.AddTags(Span);

            //useful for debugging
            _lastDispatchedFrom = connection.LocalHost;
            _lastDispatchedTo = connection.RemoteHost;

            using var encodingSpan = Span.EncodingSpan();
            MarkPhase(RequestPhase.Encode);
            BeginSend();

            var builder = OperationBuilderPool.Get();
            try
            {
                WriteFramingExtras(builder);

                builder.AdvanceToSegment(OperationSegment.Extras);
                WriteExtras(builder);

                builder.AdvanceToSegment(OperationSegment.Key);
                WriteKey(builder, connection.ServerFeatures.Collections);

                builder.AdvanceToSegment(OperationSegment.Body);
                WriteBody(builder);

                var dataType = DataType.None;
                if(SupportsJsonDataType && connection.ServerFeatures.Json)
                {
                    //override None
                    dataType = DataType.Json;
                }
                if (SupportsRequestCompression && connection.ServerFeatures.SnappyCompression)
                {
                    if (builder.AttemptBodyCompression(OperationCompressor, encodingSpan))
                    {
                        dataType |= DataType.Snappy;
                    }
                }

                builder.WriteHeader(CreateHeader(dataType));

                var buffer = builder.GetBuffer();

                encodingSpan.Dispose();
                _dispatchSpan = Span.DispatchSpan(this);

                connection.AddTags(_dispatchSpan);

                // The wait for a write slot and the write lock, up to MarkDispatched.
                MarkPhase(RequestPhase.Queue);
                await connection.SendAsync(buffer, this, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                _isSent = true;

                if (!IsReadOnly)
                {
                    // Once the operation is sent, don't allow it to be cancelled externally if it is a mutation.
                    // This avoids ambiguity on mutation operations.
                    TokenPair.PreventExternalCancellation();
                }
            }
            finally
            {
                OperationBuilderPool.Return(builder);
            }
        }

        #endregion

        #region Receive

        /// <inheritdoc />
        public bool TrySetCanceled(CancellationToken cancellationToken = default) =>
            TrySetException(new OperationCanceledException(cancellationToken));

        /// <inheritdoc />
        public bool TrySetException(Exception ex) =>
            TrySetException(ex, false);

        private bool TrySetException(Exception ex, bool ignoreIsCompleted)
        {
            if (!ignoreIsCompleted)
            {
                var prevCompleted = Interlocked.Exchange(ref _isCompleted, 1);
                if (prevCompleted == 1)
                {
                    return false;
                }
            }

            EndPhase();
            _valueTaskSource.SetException(ex);
            return true;
        }

        /// <inheritdoc />
        public void HandleOperationCompleted(in SlicedMemoryOwner<byte> data)
        {
            _dispatchSpan?.Dispose();
            var prevCompleted = Interlocked.Exchange(ref _isCompleted, 1);
            if (prevCompleted == 1)
            {
                data.Dispose();

                // The timeout can land after the connection read the response and before it handed it over here.
                TryRecordOrphanLatency();

                return;
            }

            try
            {
                // Inside the try: _isCompleted is already set, so if this read throws (for example on a buffer
                // that was freed), only the catch below can still fail the operation.
                var status = (ResponseStatus) ByteConverter.ToInt16(data.Memory.Span.Slice(HeaderOffsets.Status));

                if (status == ResponseStatus.Success
                    || status == ResponseStatus.VBucketBelongsToAnotherServer
                    || status == ResponseStatus.AuthenticationContinue
                    || status == ResponseStatus.AuthenticationError
                    || status == ResponseStatus.SubDocMultiPathFailure
                    || status == ResponseStatus.SubdocMultiPathFailureDeleted
                    || status == ResponseStatus.SubDocSuccessDeletedDocument
                    || status == ResponseStatus.RangeScanMore
                    || status == ResponseStatus.RangeScanComplete)
                {
                    Read(in data);
                }
                else
                {
                    data.Dispose();
                }

                //Fetch the time taken on the server
                if (Span.CanWrite)
                {
                    if (LastServerDuration.HasValue)
                    {
                        Span.SetAttribute(InnerRequestSpans.DispatchSpan.Attributes.ServerDuration,
                            LastServerDuration.Value.ToStringInvariant());
                    }

                    //Write the timeout_ms span attribute
                    Span.SetAttribute(InnerRequestSpans.DispatchSpan.Attributes.TimeoutMilliseconds,
                        Timeout.TotalMilliseconds.ToStringInvariant()!);
                }

                if (_phases is { InPhase: true } phases)
                {
                    CompleteTimed(phases, status);
                }
                else
                {
                    _valueTaskSource.SetResult(status);
                }
            }
            catch (Exception ex)
            {
                TrySetException(ex, true);
                data.Dispose();
            }
        }

        public long? LastServerDuration { get; protected set; }

        public string? LastDispatchedFrom => _lastDispatchedFrom;

        public string? LastDispatchedTo => _lastDispatchedTo;

        public string? LastErrorMessage { get; set; }

        public virtual bool CanStream => false;

        public bool IsCompleted => _isCompleted == 1;

        public ErrorCode? LastErrorCode { get; set; }

        public bool RetryNow()
        {
            return LastErrorCode != null && LastErrorCode.Attrs.Contains("retry-now");
        }

        public ConfigVersion? ConfigVersion { get; set; }

        /// <inheritdoc />
        public ConfigVersion? NotMyVBucketConfigVersion { get; set; }

        #endregion

        #region Tracing and Metrics

        /// <inheritdoc />
        public virtual void StopRecording() => StopRecording(null);

        /// <inheritdoc />
        public virtual void StopRecording(Type? errorType)
        {
            // Just in case, make sure we don't record the same operation twice
#if NET8_0_OR_GREATER
            // For LightweightStopwatch a value stored in _elapsed indicates that it has not yet been stopped.
            if (_elapsed.HasValue)
            {
                return;
            }

            var elapsed = _stopwatch.Elapsed;
            _elapsed = elapsed;
#else
            if (!_stopwatch.IsRunning)
            {
                return;
            }

            _stopwatch.Stop();
            var elapsed = _stopwatch.Elapsed;
#endif

            // Set span status and retry count per RFC 67
            Span.SetStatus(errorType == null
                ? RequestSpanStatusCode.Ok
                : RequestSpanStatusCode.Error);
            Span.SetAttribute(OuterRequestSpans.Attributes.Retries, Attempts);

            MetricTracker.KeyValue.TrackOperation(this, elapsed, errorType);
        }
        #endregion

        #region Finalization and Dispose

        private bool _disposed;

        /// <inheritdoc />
        /// <remarks>
        /// It is important for this object to be disposed. Failure to properly dispose this object may result
        /// in memory not being returned to the ArrayPool, which will increase GC impact across various parts of the framework.
        /// </remarks>
        public void Dispose()
        {
            _disposed = true;
            _data.Dispose();
            _data = SlicedMemoryOwner<byte>.Empty;
        }

        protected void EnsureNotDisposed()
        {
            if (_disposed)
            {
                ThrowHelper.ThrowObjectDisposedException(GetType().FullName!);
            }
        }

        #endregion
    }
}

#region [ License information          ]

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2017 Couchbase, Inc.
 *
 *    Licensed under the Apache License, Version 2.0 (the "License");
 *    you may not use this file except in compliance with the License.
 *    You may obtain a copy of the License at
 *
 *        http://www.apache.org/licenses/LICENSE-2.0
 *
 *    Unless required by applicable law or agreed to in writing, software
 *    distributed under the License is distributed on an "AS IS" BASIS,
 *    WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 *    See the License for the specific language governing permissions and
 *    limitations under the License.
 *
 * ************************************************************/

#endregion
