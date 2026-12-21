#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// The process and host values that the <c>sys</c> line of the periodic stats shows (RFC 0087). The counters are
    /// cumulative: the reporter takes the difference of two samples.
    /// </summary>
    /// <param name="ProcessCpu">The CPU time of the process so far.</param>
    /// <param name="HostBusy">The busy CPU time of the host so far, in clock ticks, or null where unknown.</param>
    /// <param name="HostTotal">The total CPU time of the host so far, in clock ticks, or null where unknown.</param>
    /// <param name="HeapBytes">The managed heap in use.</param>
    /// <param name="HeapAfterGcBytes">The managed heap after the last GC, or null where unknown.</param>
    /// <param name="MemoryLimitBytes">The memory the GC can use: the container limit where there is one, or null
    /// where unknown.</param>
    /// <param name="RssBytes">The resident memory of the process.</param>
    /// <param name="GcCount">The number of GCs so far.</param>
    /// <param name="GcPauseTotal">The GC pause time so far, or null where unknown.</param>
    /// <param name="LastGcIndex">The index of the last GC, or null where unknown.</param>
    /// <param name="LastGcPause">The pause of the last GC, or null where unknown.</param>
    internal readonly record struct SystemSample(
        TimeSpan ProcessCpu,
        long? HostBusy,
        long? HostTotal,
        long HeapBytes,
        long? HeapAfterGcBytes,
        long? MemoryLimitBytes,
        long RssBytes,
        long GcCount,
        TimeSpan? GcPauseTotal,
        long? LastGcIndex,
        TimeSpan? LastGcPause);

    /// <summary>
    /// Reads a <see cref="SystemSample"/>. The reporter calls it once a second, off the request path.
    /// </summary>
    internal interface ISystemSampler
    {
        /// <summary>The number of cores, for CPU as a percentage of all of them.</summary>
        int ProcessorCount { get; }

        SystemSample Sample();
    }

    /// <inheritdoc />
    internal sealed class SystemSampler : ISystemSampler
    {
        private const string ProcStat = "/proc/stat";
        private readonly bool _readHostCpu = RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && File.Exists(ProcStat);

#if !NET9_0_OR_GREATER
        private readonly Process _process = Process.GetCurrentProcess();
#endif

        public int ProcessorCount { get; } = Environment.ProcessorCount;

        public SystemSample Sample()
        {
            long? hostBusy = null;
            long? hostTotal = null;
            if (_readHostCpu && TryReadHostCpu(out var busy, out var total))
            {
                hostBusy = busy;
                hostTotal = total;
            }

#if NET9_0_OR_GREATER
            var processCpu = Environment.CpuUsage.TotalTime;
#else
            _process.Refresh();
            var processCpu = _process.TotalProcessorTime;
#endif

            long? afterGc = null;
            long? limit = null;
            long? lastIndex = null;
            TimeSpan? lastPause = null;
            TimeSpan? pauseTotal = null;
#if NET5_0_OR_GREATER
            var info = GC.GetGCMemoryInfo(GCKind.Any);
            if (info.Index > 0)
            {
                afterGc = info.HeapSizeBytes;
                lastIndex = info.Index;
                var pauses = info.PauseDurations;
                lastPause = pauses.Length > 1 ? pauses[0] + pauses[1] : pauses.Length == 1 ? pauses[0] : TimeSpan.Zero;
            }

            limit = info.TotalAvailableMemoryBytes > 0 ? info.TotalAvailableMemoryBytes : null;
#endif
#if NET7_0_OR_GREATER
            pauseTotal = GC.GetTotalPauseDuration();
#endif

            return new SystemSample(
                processCpu,
                hostBusy,
                hostTotal,
                GC.GetTotalMemory(false),
                afterGc,
                limit,
                Environment.WorkingSet,
                GC.CollectionCount(0),
                pauseTotal,
                lastIndex,
                lastPause);
        }

        // The first line of /proc/stat: "cpu  user nice system idle iowait irq softirq steal ...", in clock ticks.
        // Busy is all but idle and iowait.
        internal static bool TryParseHostCpu(string line, out long busy, out long total)
        {
            busy = 0;
            total = 0;
            var fields = line.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 5 || fields[0] != "cpu")
            {
                return false;
            }

            // Only the first eight values: guest time is already in user time.
            for (var i = 1; i < fields.Length && i <= 8; i++)
            {
                if (!long.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                {
                    return false;
                }

                total += value;
                if (i != 4 && i != 5)
                {
                    busy += value;
                }
            }

            return true;
        }

        private static bool TryReadHostCpu(out long busy, out long total)
        {
            try
            {
                using var reader = new StreamReader(ProcStat);
                var line = reader.ReadLine();
                if (line is not null)
                {
                    return TryParseHostCpu(line, out busy, out total);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            busy = 0;
            total = 0;
            return false;
        }
    }
}
