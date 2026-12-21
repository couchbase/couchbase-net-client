#nullable enable
using System;
using System.Net.Http;
using System.Threading;
using Couchbase.Core.Retry;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// The req phases of one HTTP request, across its attempts (RFC 0087, "Breakdowns"). The retry orchestrator makes
    /// it and puts it in <see cref="RequestBase.Phases"/>. The service client puts it on the message of each attempt,
    /// where the <see cref="PeriodicStatsHttpHandler"/> finds it. An attempt can end after the orchestrator returns, at the end of its stream, so the request is recorded
    /// when the orchestrator and every attempt have ended.
    /// </summary>
    internal sealed class HttpRequestPhases
    {
        private const string MessageKey = "Couchbase.PeriodicStats.RequestPhases";
#if NET5_0_OR_GREATER
        private static readonly HttpRequestOptionsKey<HttpRequestPhases> OptionsKey = new(MessageKey);
#endif

        /// <summary>A request that sampling left out: its attempts are counted, not timed.</summary>
        internal static readonly HttpRequestPhases NotTimed = new();

        private readonly TimeProvider? _clock;
        private readonly RequestPhaseRecorder? _recorder;
        private readonly long _start;
        private long _net;
        private long _stream;
        private long _retry;

        // The orchestrator and each attempt in progress hold one. The last to let go records the request.
        private int _holders = 1;

        private HttpRequestPhases()
        {
        }

        internal HttpRequestPhases(TimeProvider clock, RequestPhaseRecorder recorder)
        {
            _clock = clock;
            _recorder = recorder;
            _start = clock.GetTimestamp();
        }

        /// <summary>True when the request is timed.</summary>
        internal bool IsTimed => _recorder is not null;

        internal TimeProvider Clock => _clock!;

        /// <summary>An attempt starts. It must call <see cref="AttemptEnded"/>.</summary>
        internal void AttemptStarted()
        {
            if (IsTimed)
            {
                Interlocked.Increment(ref _holders);
            }
        }

        /// <summary>An attempt ended, with its time up to the response headers and its time from there.</summary>
        internal void AttemptEnded(long netTicks, long streamTicks, long now)
        {
            if (IsTimed)
            {
                Interlocked.Add(ref _net, netTicks);
                Interlocked.Add(ref _stream, streamTicks);
                Release(now);
            }
        }

        /// <summary>The start of a retry backoff, or null when the request is not timed.</summary>
        internal long? RetryWaitStarted() => IsTimed ? _clock!.GetTimestamp() : null;

        /// <summary>The end of a retry backoff that <see cref="RetryWaitStarted"/> started.</summary>
        internal void RetryWaitEnded(long startedAt) =>
            Interlocked.Add(ref _retry, _clock!.GetTimestamp() - startedAt);

        /// <summary>The orchestrator is done with the request.</summary>
        internal void Finish()
        {
            if (IsTimed)
            {
                Release(_clock!.GetTimestamp());
            }
        }

        private void Release(long now)
        {
            if (Interlocked.Decrement(ref _holders) != 0)
            {
                return;
            }

            var toMicros = 1_000_000.0 / _clock!.TimestampFrequency;
            var net = Micros(Volatile.Read(ref _net), toMicros);
            var stream = Micros(Volatile.Read(ref _stream), toMicros);
            var retry = Micros(Volatile.Read(ref _retry), toMicros);
            var sdk = Math.Max(0, Micros(now - _start, toMicros) - net - stream - retry);
            _recorder!.Record(new RequestPhaseValues(sdk, 0, 0, 0, net, null, stream, retry));
        }

        /// <summary>
        /// Puts the phases on the message of one attempt. Null, for a request outside the retry orchestrator, puts
        /// nothing.
        /// </summary>
        internal static void Attach(HttpRequestMessage message, HttpRequestPhases? phases)
        {
            if (phases is null)
            {
                return;
            }

#if NET5_0_OR_GREATER
            message.Options.Set(OptionsKey, phases);
#else
            message.Properties[MessageKey] = phases;
#endif
        }

        /// <summary>The phases that <see cref="Attach"/> put on the message, or null.</summary>
        internal static HttpRequestPhases? Of(HttpRequestMessage message)
        {
#if NET5_0_OR_GREATER
            return message.Options.TryGetValue(OptionsKey, out var phases) ? phases : null;
#else
            return message.Properties.TryGetValue(MessageKey, out var phases) ? phases as HttpRequestPhases : null;
#endif
        }

        private static long Micros(long ticks, double toMicros) => ticks <= 0 ? 0 : (long) (ticks * toMicros);
    }
}
