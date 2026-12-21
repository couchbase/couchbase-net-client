#nullable enable
using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// Where the time of a request went, for the <c>req</c> lines of a breakdown (RFC 0087, "Breakdowns"). The
    /// phases do not overlap. The values are the indexes in a <see cref="RequestPhaseSnapshot"/>.
    /// </summary>
    internal enum RequestPhase
    {
        /// <summary>SDK code: the time of the request that no other phase has.</summary>
        Sdk,

        /// <summary>KV: building the request, serialization and compression included.</summary>
        Encode,

        /// <summary>KV: waiting to be sent: in the connection pool's queue, then for an in-flight slot and the write
        /// lock. A slow server also fills these, so this does not point to the SDK as <see cref="IoWait"/> does.
        /// </summary>
        Queue,

        /// <summary>KV: waiting for a thread to take the response.</summary>
        IoWait,

        /// <summary>From the write to the response, less <see cref="Srv"/>. HTTP: to the response headers. A range
        /// scan has many responses to one request, and the wait for each is in here.</summary>
        Net,

        /// <summary>KV: the duration the server reported.</summary>
        Srv,

        /// <summary>HTTP: from the response headers to the end of the stream.</summary>
        Stream,

        /// <summary>Between two attempts: waiting on retry backoffs and, for KV, on the collection ID or the config that
        /// the next attempt needs.</summary>
        Retry,

        /// <summary>KV: how long the completion of a request held the thread that completed it. This runs the
        /// application's code after its <c>await</c>, unless the application continues on its own context.</summary>
        User,
    }

    /// <summary>
    /// The phase times of one request, KV or HTTP, on a clock's timestamps. Each mark ends the current phase and
    /// starts the next, so one clock read times both. Only a sampled request has one, so other requests stay small.
    /// Only the thread that has the request at the time changes it. It is not pooled: after a timeout the connection
    /// can still mark the request, and that must not change the times of another request.
    /// </summary>
    internal sealed class RequestPhaseTimer
    {
        private readonly long _start;
        private long _at;
        private RequestPhase _current;
        private bool _inPhase;
        private long _encode;
        private long _queue;
        private long _ioWait;
        private long _net;
        private long _stream;
        private long _retry;
        private long _serverMicros;
        private bool _hasServer;

        /// <summary>Starts the request. The time before the first phase is <see cref="RequestPhase.Sdk"/>.</summary>
        internal RequestPhaseTimer(TimeProvider clock, RequestPhaseRecorder recorder)
        {
            Clock = clock;
            Recorder = recorder;
            _start = clock.GetTimestamp();
            _at = _start;
        }

        internal TimeProvider Clock { get; }

        /// <summary>Where the phases go when the request ends.</summary>
        internal RequestPhaseRecorder Recorder { get; }

        /// <summary>
        /// Starts <paramref name="phase"/> at <paramref name="now"/>, without ending a phase: the time since the
        /// last phase ended is <see cref="RequestPhase.Sdk"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Start(long now, RequestPhase phase)
        {
            _at = now;
            _current = phase;
            _inPhase = true;
        }

        /// <summary>
        /// Ends the current phase at <paramref name="now"/> and starts <paramref name="next"/>. Does nothing when no
        /// phase is in progress, for example for a response that came after the attempt ended.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Mark(long now, RequestPhase next)
        {
            if (_inPhase)
            {
                Add(_current, now - _at);
                _at = now;
                _current = next;
            }
        }

        /// <summary>Ends the current phase at <paramref name="now"/>, if there is one.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void End(long now)
        {
            if (_inPhase)
            {
                Add(_current, now - _at);
                _at = now;
                _inPhase = false;
            }
        }

        /// <summary>The time of the last phase or retry backoff end, or of the start.</summary>
        internal long LastEnd => _at;

        /// <summary>True while a phase is in progress.</summary>
        internal bool InPhase => _inPhase;

        /// <summary>Adds the duration the server reported for an attempt, which is taken out of the network time.</summary>
        internal void AddServer(long micros)
        {
            _serverMicros += micros;
            _hasServer = true;
        }

        /// <summary>Adds a wait between two attempts that ended at <paramref name="now"/>.</summary>
        internal void AddRetry(long ticks, long now)
        {
            _retry += ticks;
            if (!_inPhase)
            {
                _at = now;
            }
        }

        /// <summary>
        /// Ends the request at <paramref name="end"/> and gives its phases in microseconds. The SDK phase is the time
        /// of the request that no other phase has.
        /// </summary>
        internal RequestPhaseValues Finish(long end)
        {
            End(end);
            var toMicros = 1_000_000.0 / Clock.TimestampFrequency;
            var server = _hasServer ? _serverMicros : 0;
            var encode = Micros(_encode, toMicros);
            var queue = Micros(_queue, toMicros);
            var ioWait = Micros(_ioWait, toMicros);
            var net = Math.Max(0, Micros(_net, toMicros) - server);
            var stream = Micros(_stream, toMicros);
            var retry = Micros(_retry, toMicros);
            var total = Micros(end - _start, toMicros);
            var sdk = Math.Max(0, total - encode - queue - ioWait - net - server - stream - retry);
            return new RequestPhaseValues(sdk, encode, queue, ioWait, net, _hasServer ? server : null, stream, retry);
        }

        private static long Micros(long ticks, double toMicros) => ticks <= 0 ? 0 : (long) (ticks * toMicros);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Add(RequestPhase phase, long ticks)
        {
            switch (phase)
            {
                case RequestPhase.Encode:
                    _encode += ticks;
                    break;
                case RequestPhase.Queue:
                    _queue += ticks;
                    break;
                case RequestPhase.IoWait:
                    _ioWait += ticks;
                    break;
                case RequestPhase.Net:
                    _net += ticks;
                    break;
                case RequestPhase.Stream:
                    _stream += ticks;
                    break;
            }
        }
    }

    /// <summary>
    /// The phases of one finished request, in microseconds. <paramref name="Srv"/> is null when the server reported no
    /// duration.
    /// </summary>
    internal readonly record struct RequestPhaseValues(
        long Sdk,
        long Encode,
        long Queue,
        long IoWait,
        long Net,
        long? Srv,
        long Stream,
        long Retry);

    /// <summary>
    /// The largest time of each phase over the requests that finished in a sub-window, with no allocation and no lock
    /// on the request path: a maximum on each processor's own cache lines.
    /// </summary>
    internal sealed class RequestPhaseRecorder
    {
        internal const int PhaseCount = (int) RequestPhase.User + 1;

        // Each slot holds the value plus 1, so that 0 means "nothing recorded". Padding on both sides keeps the slots
        // of two stripes off the same cache line.
        private const int Padding = 8;
        private const int StripeLength = Padding + PhaseCount + Padding;

        private readonly long[]?[] _stripes;
        private readonly int _mask;

        internal RequestPhaseRecorder() : this(Environment.ProcessorCount)
        {
        }

        internal RequestPhaseRecorder(int processors)
        {
            var stripes = 1;
            while (stripes < processors && stripes < 64)
            {
                stripes <<= 1;
            }

            _mask = stripes - 1;
            _stripes = new long[stripes][];
        }

        /// <summary>Records the phases of a finished request.</summary>
        internal void Record(in RequestPhaseValues values)
        {
            var stripe = Stripe();
            Max(stripe, RequestPhase.Sdk, values.Sdk);
            Max(stripe, RequestPhase.Encode, values.Encode);
            Max(stripe, RequestPhase.Queue, values.Queue);
            Max(stripe, RequestPhase.IoWait, values.IoWait);
            Max(stripe, RequestPhase.Net, values.Net);
            if (values.Srv is { } srv)
            {
                Max(stripe, RequestPhase.Srv, srv);
            }

            Max(stripe, RequestPhase.Stream, values.Stream);
            Max(stripe, RequestPhase.Retry, values.Retry);
        }

        /// <summary>Records one phase on its own, such as <see cref="RequestPhase.User"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Record(RequestPhase phase, long micros) => Max(Stripe(), phase, micros);

        /// <summary>
        /// Gives the maxima since the last call, and starts new ones. Only one thread calls it at a time.
        /// </summary>
        internal RequestPhaseSnapshot Collect()
        {
            var max = new long[PhaseCount];
            var seen = false;
            foreach (var stripe in _stripes)
            {
                if (stripe is null)
                {
                    continue;
                }

                for (var i = 0; i < PhaseCount; i++)
                {
                    var value = Interlocked.Exchange(ref stripe[Padding + i], 0);
                    if (value > max[i])
                    {
                        max[i] = value;
                        seen = true;
                    }
                }
            }

            if (!seen)
            {
                return RequestPhaseSnapshot.Empty;
            }

            // Back from "value plus 1": -1 is a phase with nothing recorded.
            for (var i = 0; i < PhaseCount; i++)
            {
                max[i]--;
            }

            return new RequestPhaseSnapshot(max);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Max(long[] stripe, RequestPhase phase, long micros)
        {
            ref var slot = ref stripe[Padding + (int) phase];
            var stored = micros + 1;
            var seen = Volatile.Read(ref slot);
            while (stored > seen)
            {
                var found = Interlocked.CompareExchange(ref slot, stored, seen);
                if (found == seen)
                {
                    return;
                }

                seen = found;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long[] Stripe()
        {
#if NETCOREAPP3_0_OR_GREATER
            var index = Thread.GetCurrentProcessorId() & _mask;
#else
            var index = Environment.CurrentManagedThreadId & _mask;
#endif
            return _stripes[index] ?? NewStripe(index);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private long[] NewStripe(int index)
        {
            Interlocked.CompareExchange(ref _stripes[index], new long[StripeLength], null);
            return _stripes[index]!;
        }
    }

    /// <summary>
    /// The largest time of each phase, in microseconds, indexed by <see cref="RequestPhase"/>; -1 for a phase with
    /// nothing recorded.
    /// </summary>
    internal sealed class RequestPhaseSnapshot
    {
        internal static readonly RequestPhaseSnapshot Empty = new(null);

        private readonly long[]? _max;

        internal RequestPhaseSnapshot(long[]? max) => _max = max;

        /// <summary>True when a request or a <see cref="RequestPhase.User"/> time was recorded.</summary>
        internal bool HasAny => _max is not null;

        /// <summary>The largest time of <paramref name="phase"/>, or null when none was recorded.</summary>
        internal long? this[RequestPhase phase] => _max is null || _max[(int) phase] < 0 ? null : _max[(int) phase];

        /// <summary>The larger of each phase.</summary>
        internal RequestPhaseSnapshot Add(RequestPhaseSnapshot other)
        {
            if (_max is null)
            {
                return other;
            }

            if (other._max is null)
            {
                return this;
            }

            var max = new long[RequestPhaseRecorder.PhaseCount];
            for (var i = 0; i < max.Length; i++)
            {
                max[i] = Math.Max(_max[i], other._max[i]);
            }

            return new RequestPhaseSnapshot(max);
        }
    }
}

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// Whether the periodic stats time a request.
    /// </summary>
    internal enum PhaseTiming : byte
    {
        /// <summary>Not decided: the node decides for each attempt.</summary>
        Unknown,

        /// <summary>Sampled: every attempt is timed, and so are the phases of the request.</summary>
        Timed,

        /// <summary>Not sampled: counted only.</summary>
        NotTimed,
    }
}
