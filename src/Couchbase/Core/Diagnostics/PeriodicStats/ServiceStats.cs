#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Couchbase.Core.IO.Connections;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// The services that get a line in the periodic stats, with the RFC 0067 identifiers as their names.
    /// </summary>
    internal enum StatsService
    {
        Kv,
        Query,
        Search,
        Analytics,
        Views,
        Management,
        Eventing,
    }

    /// <summary>
    /// The stats of one service (RFC 0087, "Periodic stats"): attempts and their latency, errors, connects and
    /// disconnects. Nothing here takes a lock, as many operations can fail at the same time.
    /// </summary>
    internal sealed class ServiceStats
    {
        // By error name. A name stays once used, and there are only as many as the SDK has exception types.
        private readonly ConcurrentDictionary<string, StrongBox<long>> _errors = new(StringComparer.Ordinal);
        private readonly long[] _connectFailures = new long[KvConnectFailureCategoryCount];
        private long _connectOk;
        private long _disconnectUnexpected;
        private long _disconnectClosed;
        private long _disconnectIdle;

        private static readonly int KvConnectFailureCategoryCount =
#if NET5_0_OR_GREATER
            Enum.GetValues<KvConnectFailureCategory>().Length;
#else
            Enum.GetValues(typeof(KvConnectFailureCategory)).Length;
#endif

        internal ServiceStats(StatsService service, bool hasServerDuration)
        {
            Service = service;
            ServerDuration = hasServerDuration ? new LatencyRecorder() : null;
        }

        internal StatsService Service { get; }

        /// <summary>The attempts, with the latency in microseconds of those that got a response.</summary>
        internal LatencyRecorder Attempts { get; } = new();

        /// <summary>The largest phase times of the requests, for the <c>req</c> lines.</summary>
        internal RequestPhaseRecorder Requests { get; } = new();

        /// <summary>The duration the server reported, in microseconds, or null for a service with none.</summary>
        internal LatencyRecorder? ServerDuration { get; }

        /// <summary>
        /// Counts an attempt. <paramref name="latency"/> is null when it was not timed or got no response.
        /// <paramref name="serverMicros"/> is null when the server did not report a duration.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void RecordAttempt(TimeSpan? latency, long? serverMicros, IMaxTime clock)
        {
            if (latency is { } elapsed)
            {
                Attempts.Record(elapsed.Ticks / 10, clock);
                if (serverMicros is { } server && ServerDuration is { } recorder)
                {
                    recorder.Record(server, clock);
                }
            }
            else
            {
                Attempts.Count();
            }
        }

        /// <summary>Counts a failed operation, by its error name.</summary>
        internal void RecordError(string name)
        {
            var count = _errors.GetOrAdd(name, static _ => new StrongBox<long>());
            Interlocked.Increment(ref count.Value);
        }

        internal void RecordConnected() => Interlocked.Increment(ref _connectOk);

        internal void RecordConnectFailed(KvConnectFailureCategory category) =>
            Interlocked.Increment(ref _connectFailures[(int) category]);

        internal void RecordDisconnect(bool unexpected, bool idle = false)
        {
            if (unexpected)
            {
                Interlocked.Increment(ref _disconnectUnexpected);
            }
            else
            {
                Interlocked.Increment(ref _disconnectClosed);
                if (idle)
                {
                    Interlocked.Increment(ref _disconnectIdle);
                }
            }
        }

        /// <summary>
        /// Gives what was recorded since the last call. Only one thread calls it at a time.
        /// </summary>
        internal ServiceWindow Collect()
        {
            var errors = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var pair in _errors)
            {
                var count = Interlocked.Exchange(ref pair.Value.Value, 0);
                if (count > 0)
                {
                    errors[pair.Key] = count;
                }
            }

            var failures = new Dictionary<KvConnectFailureCategory, long>();
            for (var i = 0; i < _connectFailures.Length; i++)
            {
                var count = Interlocked.Exchange(ref _connectFailures[i], 0);
                if (count > 0)
                {
                    failures[(KvConnectFailureCategory) i] = count;
                }
            }

            return new ServiceWindow(
                Service,
                Attempts.Collect(),
                ServerDuration?.Collect(),
                errors,
                Interlocked.Exchange(ref _connectOk, 0),
                failures,
                Interlocked.Exchange(ref _disconnectUnexpected, 0),
                Interlocked.Exchange(ref _disconnectClosed, 0),
                Interlocked.Exchange(ref _disconnectIdle, 0),
                Requests.Collect());
        }
    }

    /// <summary>
    /// What one service did in one sub-window, or, added together, in one interval.
    /// </summary>
    internal sealed record ServiceWindow(
        StatsService Service,
        LatencySnapshot Attempts,
        LatencySnapshot? ServerDuration,
        IReadOnlyDictionary<string, long> Errors,
        long ConnectOk,
        IReadOnlyDictionary<KvConnectFailureCategory, long> ConnectFailures,
        long DisconnectUnexpected,
        long DisconnectClosed,
        long DisconnectIdle,
        RequestPhaseSnapshot Requests)
    {
        /// <summary>True when the service had attempts or connection activity, so it gets a line.</summary>
        internal bool HasActivity =>
            Attempts.Count > 0 || ConnectOk > 0 || ConnectFailures.Count > 0 || DisconnectUnexpected > 0
            || DisconnectClosed > 0 || Errors.Count > 0;

        internal ServiceWindow Add(ServiceWindow other) => new(
            Service,
            Attempts.Add(other.Attempts),
            ServerDuration is null || other.ServerDuration is null
                ? ServerDuration ?? other.ServerDuration
                : ServerDuration.Add(other.ServerDuration),
            Sum(Errors, other.Errors),
            ConnectOk + other.ConnectOk,
            Sum(ConnectFailures, other.ConnectFailures),
            DisconnectUnexpected + other.DisconnectUnexpected,
            DisconnectClosed + other.DisconnectClosed,
            DisconnectIdle + other.DisconnectIdle,
            Requests.Add(other.Requests));

        private static IReadOnlyDictionary<TKey, long> Sum<TKey>(IReadOnlyDictionary<TKey, long> a,
            IReadOnlyDictionary<TKey, long> b) where TKey : notnull
        {
            if (b.Count == 0)
            {
                return a;
            }

            if (a.Count == 0)
            {
                return b;
            }

            var sum = new Dictionary<TKey, long>();
            foreach (var pair in a)
            {
                sum[pair.Key] = pair.Value;
            }

            foreach (var pair in b)
            {
                sum.TryGetValue(pair.Key, out var count);
                sum[pair.Key] = count + pair.Value;
            }

            return sum;
        }
    }
}
