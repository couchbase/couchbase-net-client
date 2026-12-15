#nullable enable
using System;
using System.Collections.Generic;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// What the 1-second sampler saw in one sub-window, for the <c>net</c> and <c>sys</c> lines (RFC 0087). Only the
    /// reporter uses it, under its lock.
    /// </summary>
    internal sealed class NetSysWindow
    {
        internal NetSysWindow(DateTimeOffset start, SystemSample startSample)
        {
            Start = start;
            End = start;
            StartSample = startSample;
            EndSample = startSample;
            HeapMax = startSample.HeapBytes;
            RssMax = startSample.RssBytes;
            LastGcIndex = startSample.LastGcIndex;
        }

        internal DateTimeOffset Start { get; }

        internal DateTimeOffset End { get; private set; }

        internal SystemSample StartSample { get; }

        internal SystemSample EndSample { get; private set; }

        internal long InFlightMax { get; private set; }

        internal long RetryWaitMax { get; private set; }

        internal TimeSpan SchedLagMax { get; private set; }

        internal double ProcessCpuMax { get; private set; }

        internal double? HostCpuMax { get; private set; }

        internal long HeapSum { get; private set; }

        internal long HeapCount { get; private set; }

        internal long HeapMax { get; private set; }

        internal long RssMax { get; private set; }

        internal TimeSpan? GcPauseMax { get; private set; }

        internal DateTimeOffset GcPauseMaxAt { get; private set; }

        // The last GC seen, so that each GC's pause is taken once.
        private long? LastGcIndex { get; set; }

        /// <summary>
        /// Adds one sample.
        /// </summary>
        /// <param name="now">The time of the sample.</param>
        /// <param name="sample">The system values.</param>
        /// <param name="previous">The sample before, for the CPU since then.</param>
        /// <param name="previousAt">The time of <paramref name="previous"/>.</param>
        /// <param name="processors">The number of cores.</param>
        /// <param name="inFlight">The requests in flight, those waiting on a retry included.</param>
        /// <param name="retryWait">The requests waiting on a retry backoff.</param>
        /// <param name="schedLag">How late the sampler ran.</param>
        internal void Add(DateTimeOffset now, SystemSample sample, SystemSample previous, DateTimeOffset previousAt,
            int processors, long inFlight, long retryWait, TimeSpan schedLag)
        {
            End = now;
            EndSample = sample;
            InFlightMax = Math.Max(InFlightMax, inFlight);
            RetryWaitMax = Math.Max(RetryWaitMax, retryWait);
            if (schedLag > SchedLagMax)
            {
                SchedLagMax = schedLag;
            }

            if (ProcessCpuPercent(previous, sample, now - previousAt, processors) is { } cpu)
            {
                ProcessCpuMax = Math.Max(ProcessCpuMax, cpu);
            }

            if (HostCpuPercent(previous, sample) is { } host)
            {
                HostCpuMax = Math.Max(HostCpuMax ?? 0, host);
            }

            HeapSum += sample.HeapBytes;
            HeapCount++;
            HeapMax = Math.Max(HeapMax, sample.HeapBytes);
            RssMax = Math.Max(RssMax, sample.RssBytes);

            if (sample.LastGcIndex is { } index && index != LastGcIndex && sample.LastGcPause is { } pause)
            {
                LastGcIndex = index;
                if (GcPauseMax is null || pause > GcPauseMax)
                {
                    GcPauseMax = pause;
                    GcPauseMaxAt = now;
                }
            }
        }

        internal static double? ProcessCpuPercent(SystemSample from, SystemSample to, TimeSpan elapsed,
            int processors)
        {
            if (elapsed <= TimeSpan.Zero || processors <= 0)
            {
                return null;
            }

            var cpu = (to.ProcessCpu - from.ProcessCpu).Ticks;
            return Math.Max(0, 100.0 * cpu / ((double) elapsed.Ticks * processors));
        }

        internal static double? HostCpuPercent(SystemSample from, SystemSample to)
        {
            if (from.HostBusy is not { } busyFrom || from.HostTotal is not { } totalFrom
                || to.HostBusy is not { } busyTo || to.HostTotal is not { } totalTo || totalTo <= totalFrom)
            {
                return null;
            }

            return Math.Max(0, 100.0 * (busyTo - busyFrom) / (totalTo - totalFrom));
        }
    }

    /// <summary>
    /// The <c>net</c> and <c>sys</c> values of a sub-window or an interval, as the lines show them.
    /// </summary>
    internal sealed record NetSysSummary(
        long InFlightMax,
        long RetryWaitMax,
        TimeSpan SchedLagMax,
        double? ProcessCpuAvg,
        double ProcessCpuMax,
        double? HostCpuAvg,
        double? HostCpuMax,
        long? HeapAvg,
        long HeapMax,
        long? HeapAfterGc,
        long? MemoryLimit,
        long RssMax,
        long GcCount,
        TimeSpan? GcPauseTotal,
        TimeSpan? GcPauseMax,
        DateTimeOffset GcPauseMaxAt)
    {
        /// <summary>
        /// The summary of one or more consecutive sub-windows.
        /// </summary>
        internal static NetSysSummary Of(IReadOnlyList<NetSysWindow> windows, int processors)
        {
            var first = windows[0];
            var last = windows[windows.Count - 1];
            long inFlight = 0, retryWait = 0, heapSum = 0, heapCount = 0, heapMax = 0, rssMax = 0;
            var schedLag = TimeSpan.Zero;
            double cpuMax = 0;
            double? hostMax = null;
            TimeSpan? gcMax = null;
            var gcMaxAt = default(DateTimeOffset);
            foreach (var window in windows)
            {
                inFlight = Math.Max(inFlight, window.InFlightMax);
                retryWait = Math.Max(retryWait, window.RetryWaitMax);
                if (window.SchedLagMax > schedLag)
                {
                    schedLag = window.SchedLagMax;
                }

                cpuMax = Math.Max(cpuMax, window.ProcessCpuMax);
                if (window.HostCpuMax is { } host)
                {
                    hostMax = Math.Max(hostMax ?? 0, host);
                }

                heapSum += window.HeapSum;
                heapCount += window.HeapCount;
                heapMax = Math.Max(heapMax, window.HeapMax);
                rssMax = Math.Max(rssMax, window.RssMax);
                if (window.GcPauseMax is { } pause && (gcMax is null || pause > gcMax))
                {
                    gcMax = pause;
                    gcMaxAt = window.GcPauseMaxAt;
                }
            }

            var from = first.StartSample;
            var to = last.EndSample;
            var cpuAvg = NetSysWindow.ProcessCpuPercent(from, to, last.End - first.Start, processors);
            return new NetSysSummary(
                inFlight,
                retryWait,
                schedLag,
                cpuAvg,
                Math.Max(cpuMax, cpuAvg ?? 0),
                NetSysWindow.HostCpuPercent(from, to),
                hostMax,
                heapCount > 0 ? heapSum / heapCount : null,
                heapMax,
                to.HeapAfterGcBytes,
                to.MemoryLimitBytes,
                rssMax,
                Math.Max(0, to.GcCount - from.GcCount),
                to.GcPauseTotal is { } total && from.GcPauseTotal is { } before ? total - before : null,
                gcMax,
                gcMaxAt);
        }
    }
}
