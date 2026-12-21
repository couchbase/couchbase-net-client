#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Retry;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// Collects the periodic stats of one cluster (RFC 0087, "Periodic stats"). The SDK records into it on the hot
    /// path, so each record is a few interlocked increments on memory that only threads on the same processor share.
    /// </summary>
    internal sealed class PeriodicStatsCollector : IMaxTime
    {
        // Connection and config housekeeping, which the stats do not count (RFC 0087): config fetches, connection
        // setup, and collection ID fetches. A NOOP is a ping, which is counted.
        private static readonly bool[] Housekeeping = HousekeepingOpCodes();

        private static bool[] HousekeepingOpCodes()
        {
            var table = new bool[256];
            foreach (var opCode in new[]
                     {
                         OpCode.Helo, OpCode.SaslList, OpCode.SaslStart, OpCode.SaslStep, OpCode.SelectBucket,
                         OpCode.GetErrorMap, OpCode.GetClusterConfig, OpCode.GetCidByName, OpCode.GetSidByName,
                         OpCode.GetCollectionsManifest,
                     })
            {
                table[(byte) opCode] = true;
            }

            return table;
        }

        /// <summary>True for an op the stats do not count.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsHousekeeping(OpCode opCode) => Housekeeping[(byte) opCode];

        private static readonly int ServiceCount =
#if NET5_0_OR_GREATER
            Enum.GetValues<StatsService>().Length;
#else
            Enum.GetValues(typeof(StatsService)).Length;
#endif

        // RetryReason starts at NoRetry = -1.
        private static readonly int RetryReasonCount =
#if NET5_0_OR_GREATER
            Enum.GetValues<RetryReason>().Length;
#else
            Enum.GetValues(typeof(RetryReason)).Length;
#endif

        private static readonly ConcurrentDictionary<Type, (string Name, bool ExpectedKv)> ErrorNames = new();

        [ThreadStatic] private static int _sampleCount;

        private readonly ServiceStats?[] _services = new ServiceStats?[ServiceCount];
        private readonly long[] _retries = new long[RetryReasonCount];
        private readonly TimeProvider _clock;
        private readonly long _startedAt;
        private readonly int _sampleEvery;

        internal PeriodicStatsCollector(TimeProvider clock, int sampleEvery = 1)
        {
            if (sampleEvery < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(sampleEvery));
            }

            _clock = clock;
            _sampleEvery = sampleEvery;
            _startedAt = clock.GetTimestamp();
            Kv = For(StatsService.Kv);
        }

        /// <summary>The time the collector started, from which <see cref="SecondsNow"/> counts.</summary>
        internal DateTimeOffset StartedAt { get; init; }

        /// <summary>The KV stats, which are on the hottest path, so are not looked up.</summary>
        internal ServiceStats Kv { get; }

        internal TimeProvider Clock => _clock;

        /// <summary>1 in how many requests are timed.</summary>
        internal int SampleEvery => _sampleEvery;

        /// <summary>
        /// True when the next request is to be timed. With <see cref="SampleEvery"/> of 1, always; otherwise for one
        /// request in that many, counted on each thread.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool ShouldTime()
        {
            if (_sampleEvery == 1)
            {
                return true;
            }

            if (++_sampleCount < _sampleEvery)
            {
                return false;
            }

            _sampleCount = 0;
            return true;
        }

        /// <summary>The stats of <paramref name="service"/>, made when first used.</summary>
        internal ServiceStats For(StatsService service)
        {
            var index = (int) service;
            return Volatile.Read(ref _services[index]) ?? Create(index);
        }

        private ServiceStats Create(int index)
        {
            var service = (StatsService) index;
            Interlocked.CompareExchange(ref _services[index],
                new ServiceStats(service, hasServerDuration: service == StatsService.Kv), null);
            return _services[index]!;
        }

        private long _httpInFlight;
        private long _retryWaiting;

        /// <summary>HTTP requests sent and not yet at the end of their response.</summary>
        internal long HttpInFlight => Volatile.Read(ref _httpInFlight);

        /// <summary>Requests waiting on a retry backoff.</summary>
        internal long RetryWaiting => Volatile.Read(ref _retryWaiting);

        // HTTP requests take milliseconds, so one shared counter costs nothing there. KV in-flight is read from the
        // connections instead, to keep the KV path free of shared writes.
        internal void HttpStarted() => Interlocked.Increment(ref _httpInFlight);

        internal void HttpEnded() => Interlocked.Decrement(ref _httpInFlight);

        // Only on the retry path.
        internal void RetryWaitStarted() => Interlocked.Increment(ref _retryWaiting);

        internal void RetryWaitEnded() => Interlocked.Decrement(ref _retryWaiting);

        /// <summary>Counts a retry, by its reason.</summary>
        internal void RecordRetry(RetryReason reason)
        {
            var index = (int) reason + 1;
            if ((uint) index < (uint) _retries.Length)
            {
                Interlocked.Increment(ref _retries[index]);
            }
        }

        /// <summary>
        /// Counts a failed operation against <paramref name="service"/>, unless the error is one that applications
        /// use for control flow.
        /// </summary>
        /// <param name="service">The service.</param>
        /// <param name="errorType">The type of the exception the application gets.</param>
        internal void RecordError(StatsService service, Type errorType)
        {
            if (ErrorName(service, errorType) is { } name)
            {
                For(service).RecordError(name);
            }
        }

        /// <inheritdoc />
        public long SecondsNow() => (long) _clock.GetElapsedTime(_startedAt).TotalSeconds;

        /// <summary>
        /// Gives what was recorded since the last call. Only one thread calls it at a time.
        /// </summary>
        internal StatsWindow Collect()
        {
            var services = new List<ServiceWindow>(ServiceCount);
            foreach (var stats in _services)
            {
                if (stats is not null)
                {
                    services.Add(stats.Collect());
                }
            }

            var retries = new Dictionary<RetryReason, long>();
            for (var i = 0; i < _retries.Length; i++)
            {
                var count = Interlocked.Exchange(ref _retries[i], 0);
                if (count > 0)
                {
                    retries[(RetryReason) (i - 1)] = count;
                }
            }

            return new StatsWindow(services, retries);
        }

        /// <summary>
        /// The name the periodic stats give an error: the RFC 0058 name, which is the .NET class name without
        /// "Exception". A cancel has the RFC name, as .NET has its own exceptions for it. Null for the KV errors that
        /// applications use for control flow, which are not counted as errors.
        /// </summary>
        internal static string? ErrorName(StatsService service, Type errorType)
        {
            var error = ErrorNames.GetOrAdd(errorType, static type =>
            {
                var name = typeof(OperationCanceledException).IsAssignableFrom(type)
                    ? nameof(RequestCanceledException)
                    : type.Name;
                if (name.EndsWith("Exception", StringComparison.Ordinal) && name.Length > "Exception".Length)
                {
                    name = name.Substring(0, name.Length - "Exception".Length);
                }

                return (name, Array.Exists(ExpectedKvErrors, expected => expected.IsAssignableFrom(type)));
            });

            return service == StatsService.Kv && error.ExpectedKv ? null : error.Name;
        }

        // RFC 0087: "Expected KV outcomes that applications can reasonably use as control flow are excluded
        // entirely."
        private static readonly Type[] ExpectedKvErrors =
        {
            typeof(DocumentNotFoundException),
            typeof(DocumentUnretrievableException),
            typeof(DocumentExistsException),
            typeof(CasMismatchException),
            typeof(DocumentLockedException),
            typeof(PathNotFoundException),
            typeof(PathExistsException),
            typeof(PathMismatchException),
        };
    }

    /// <summary>
    /// Holds the cluster's collector, so that services made by dependency injection can find it. The cluster context
    /// sets it once the service provider is built, as the collector needs the provider's clock.
    /// </summary>
    internal sealed class PeriodicStatsSource
    {
        /// <summary>The collector, or null when the periodic stats are disabled.</summary>
        internal PeriodicStatsCollector? Collector { get; set; }
    }

    /// <summary>
    /// What a cluster did in one sub-window, or, added together, in one interval.
    /// </summary>
    internal sealed record StatsWindow(
        IReadOnlyList<ServiceWindow> Services,
        IReadOnlyDictionary<RetryReason, long> Retries);
}
