#nullable enable
using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// Log-linear bins for latencies (RFC 0087, "Periodic stats"): 8 bins for each power of two, so a percentile read
    /// from the bins is at most 12.5% above the true value, and about 6% on average.
    /// </summary>
    internal static class LatencyBins
    {
        internal const int SubBits = 3;
        private const int SubCount = 1 << SubBits;

        // Values are capped below 2^40: 18 minutes in nanosecond ticks, or 12 days in microseconds.
        private const int MaxLog2 = 39;
        internal const long MaxValue = (1L << (MaxLog2 + 1)) - 1;

        /// <summary>The number of bins.</summary>
        internal const int Count = (MaxLog2 - SubBits + 2) << SubBits;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Index(long value)
        {
            if (value < SubCount)
            {
                return value < 0 ? 0 : (int) value;
            }

            if (value > MaxValue)
            {
                value = MaxValue;
            }

            var log2 = Log2((ulong) value);
            var sub = (int) (value >> (log2 - SubBits)) & (SubCount - 1);
            return ((log2 - SubBits + 1) << SubBits) + sub;
        }

        /// <summary>
        /// The largest value that falls in bin <paramref name="index"/>.
        /// </summary>
        internal static long UpperBound(int index)
        {
            if (index < SubCount)
            {
                return index;
            }

            var log2 = (index >> SubBits) + SubBits - 1;
            var sub = index & (SubCount - 1);
            return ((((long) SubCount + sub + 1) << (log2 - SubBits))) - 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Log2(ulong value)
        {
#if NETCOREAPP3_0_OR_GREATER
            return System.Numerics.BitOperations.Log2(value);
#else
            var log2 = 0;
            while ((value >>= 1) != 0)
            {
                log2++;
            }

            return log2;
#endif
        }
    }

    /// <summary>
    /// Counts values and keeps their distribution and maximum, for one service. It is on the hot path, so it does not
    /// allocate or lock, and threads on different processors write to different memory.
    /// </summary>
    /// <remarks>
    /// The counts are cumulative and never reset: <see cref="Collect"/> gives the difference since the last call. A
    /// value recorded while a collection runs is not lost, it goes into the next one. Only the maximum is reset at
    /// each collection.
    /// </remarks>
    internal sealed class LatencyRecorder
    {
        // One array per stripe: the bins, then padding, then the count and the maximum on their own cache line, then
        // padding, so that no two stripes share a cache line.
        private const int Padding = 16;
        private const int CountSlot = LatencyBins.Count + Padding;
        private const int MaxSlot = CountSlot + 1;
        private const int StripeLength = MaxSlot + Padding;

        private readonly long[]?[] _stripes;
        private readonly int _mask;
        private long[] _previous = new long[LatencyBins.Count + 1];

        internal LatencyRecorder() : this(Environment.ProcessorCount)
        {
        }

        internal LatencyRecorder(int processors)
        {
            var stripes = 1;
            while (stripes < processors && stripes < 64)
            {
                stripes <<= 1;
            }

            _mask = stripes - 1;
            _stripes = new long[stripes][];
        }

        /// <summary>
        /// Counts one value, with no latency.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Count()
        {
            Interlocked.Increment(ref Stripe()[CountSlot]);
        }

        /// <summary>
        /// Counts one value and records it.
        /// </summary>
        /// <param name="value">The value, in the recorder's unit.</param>
        /// <param name="when">The time the value is recorded, used only when it is the maximum so far.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Record(long value, IMaxTime when)
        {
            var stripe = Stripe();
            Interlocked.Increment(ref stripe[LatencyBins.Index(value)]);
            Interlocked.Increment(ref stripe[CountSlot]);
            if (value > MaxOf(Volatile.Read(ref stripe[MaxSlot])))
            {
                RecordMax(stripe, value, when);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RecordMax(long[] stripe, long value, IMaxTime when)
        {
            var packed = Pack(value, when.SecondsNow());
            var seen = Volatile.Read(ref stripe[MaxSlot]);
            while (value > MaxOf(seen))
            {
                var found = Interlocked.CompareExchange(ref stripe[MaxSlot], packed, seen);
                if (found == seen)
                {
                    return;
                }

                seen = found;
            }
        }

        /// <summary>
        /// Gives what was recorded since the last call, and starts a new maximum. Only one thread calls it at a time.
        /// </summary>
        internal LatencySnapshot Collect()
        {
            var totals = new long[LatencyBins.Count + 1];
            long maxPacked = 0;
            foreach (var stripe in _stripes)
            {
                if (stripe is null)
                {
                    continue;
                }

                for (var i = 0; i < LatencyBins.Count; i++)
                {
                    totals[i] += Volatile.Read(ref stripe[i]);
                }

                totals[LatencyBins.Count] += Volatile.Read(ref stripe[CountSlot]);
                maxPacked = Larger(maxPacked, Interlocked.Exchange(ref stripe[MaxSlot], 0));
            }

            var bins = new long[LatencyBins.Count];
            long recorded = 0;
            for (var i = 0; i < LatencyBins.Count; i++)
            {
                bins[i] = totals[i] - _previous[i];
                recorded += bins[i];
            }

            var count = totals[LatencyBins.Count] - _previous[LatencyBins.Count];
            _previous = totals;
            return new LatencySnapshot(count, recorded, bins, MaxOf(maxPacked), SecondsOf(maxPacked));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long[] Stripe()
        {
            var index = ProcessorId() & _mask;
            return _stripes[index] ?? NewStripe(index);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private long[] NewStripe(int index)
        {
            Interlocked.CompareExchange(ref _stripes[index], new long[StripeLength], null);
            return _stripes[index]!;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ProcessorId()
        {
#if NETCOREAPP3_0_OR_GREATER
            return Thread.GetCurrentProcessorId();
#else
            return Environment.CurrentManagedThreadId;
#endif
        }

        // The maximum and the time it was reached in one long, so that both change together. The value takes the
        // high 40 bits and the time the low 24 bits, stored inverted so that, for the same value, the earlier time is
        // the larger long. The time is in seconds since the collector started, which 24 bits hold for 194 days; it
        // wraps after that, which only makes the time of a tied maximum less exact.
        private const int TimeBits = 24;
        private const long TimeMask = (1L << TimeBits) - 1;

        internal static long Pack(long value, long seconds) =>
            (Math.Min(value, LatencyBins.MaxValue) << TimeBits) | (TimeMask - (seconds & TimeMask));

        internal static long MaxOf(long packed) => packed >> TimeBits;

        internal static long SecondsOf(long packed) => packed == 0 ? 0 : TimeMask - (packed & TimeMask);

        private static long Larger(long a, long b) => a >= b ? a : b;
    }

    /// <summary>
    /// The clock for the time of a maximum.
    /// </summary>
    internal interface IMaxTime
    {
        /// <summary>The whole seconds since the collector started.</summary>
        long SecondsNow();
    }

    /// <summary>
    /// What a <see cref="LatencyRecorder"/> recorded over one period.
    /// </summary>
    /// <param name="Count">The values counted, with or without a latency.</param>
    /// <param name="Recorded">The values with a latency, which are in <paramref name="Bins"/>.</param>
    /// <param name="Bins">The values in each of the <see cref="LatencyBins"/>.</param>
    /// <param name="Max">The largest value, exact.</param>
    /// <param name="MaxSeconds">When <paramref name="Max"/> was first reached, in seconds since the collector
    /// started.</param>
    internal sealed record LatencySnapshot(long Count, long Recorded, long[] Bins, long Max, long MaxSeconds)
    {
        internal static readonly LatencySnapshot Empty =
            new(0, 0, new long[LatencyBins.Count], 0, 0);

        /// <summary>
        /// The value at <paramref name="percentile"/> (0 to 1), as the upper bound of its bin, but never above the
        /// maximum. Zero when nothing was recorded.
        /// </summary>
        internal long Percentile(double percentile)
        {
            if (Recorded == 0)
            {
                return 0;
            }

            var target = Math.Max(1, (long) Math.Ceiling(Recorded * percentile));
            long seen = 0;
            for (var i = 0; i < Bins.Length; i++)
            {
                seen += Bins[i];
                if (seen >= target)
                {
                    return Math.Min(LatencyBins.UpperBound(i), Max);
                }
            }

            return Max;
        }

        /// <summary>
        /// This snapshot and <paramref name="other"/> together, for an interval made of sub-windows. The maximum is
        /// the larger one; for the same value, the earlier one.
        /// </summary>
        internal LatencySnapshot Add(LatencySnapshot other)
        {
            var bins = new long[LatencyBins.Count];
            for (var i = 0; i < bins.Length; i++)
            {
                bins[i] = Bins[i] + other.Bins[i];
            }

            var (max, seconds) = other.Max > Max || (other.Max == Max && other.Recorded > 0 && Recorded == 0)
                ? (other.Max, other.MaxSeconds)
                : (Max, MaxSeconds);
            return new LatencySnapshot(Count + other.Count, Recorded + other.Recorded, bins, max, seconds);
        }
    }
}
