#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.Retry;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// One sub-window of an interval.
    /// </summary>
    internal sealed record SubWindow(DateTimeOffset Start, DateTimeOffset End, StatsWindow Stats, NetSysWindow NetSys);

    /// <summary>
    /// The thresholds of the breakdown triggers (RFC 0087, "Configuration"). 0 disables a trigger.
    /// </summary>
    internal sealed record BreakdownThresholds(
        int OperationErrors,
        int OperationTimeouts,
        int UnexpectedDisconnects,
        int AvgProcessCpuPercent,
        TimeSpan SdkDelay,
        bool SubWindowLines)
    {
        internal static BreakdownThresholds From(PeriodicStatsOptions options) => new(
            options.BreakdownOnOperationErrors,
            options.BreakdownOnOperationTimeouts,
            options.BreakdownOnUnexpectedDisconnects,
            options.BreakdownOnAvgProcessCpuPercent,
            options.BreakdownOnSdkDelay,
            options.SubWindows > 1);
    }

    /// <summary>
    /// One interval of periodic stats, made of its sub-windows.
    /// </summary>
    /// <param name="Instance">The SDK instance ID, as the startup line gives it.</param>
    /// <param name="CollectorStartedAt">The time from which the collector counts the time of a maximum.</param>
    /// <param name="SampleEvery">1 in how many requests are timed.</param>
    /// <param name="Processors">The number of cores, for the CPU percentages.</param>
    /// <param name="Thresholds">The breakdown triggers.</param>
    /// <param name="SubWindows">The sub-windows, in order. There is at least one.</param>
    /// <param name="Final">True for the last interval, at shutdown.</param>
    internal sealed record IntervalStats(
        string Instance,
        DateTimeOffset CollectorStartedAt,
        int SampleEvery,
        int Processors,
        BreakdownThresholds Thresholds,
        IReadOnlyList<SubWindow> SubWindows,
        bool Final)
    {
        internal DateTimeOffset Start => SubWindows[0].Start;

        internal DateTimeOffset End => SubWindows[SubWindows.Count - 1].End;
    }

    /// <summary>
    /// Writes the periodic stats of an interval as text and as JSON (RFC 0087, "Output" and "Breakdowns").
    /// </summary>
    internal static class PeriodicStatsFormatter
    {
        // U+00B7, which is in Latin-1 and survives most log pipelines.
        internal const string Separator = " · ";
        private const string SubWindowPrefix = " └ ";
        private const string AtLeast = "≥";

        private static readonly ConcurrentDictionary<RetryReason, string> RetryNames = new();

        /// <summary>
        /// The text of the interval, as logged.
        /// </summary>
        internal static string Text(IntervalStats interval)
        {
            var totals = Totals(interval);
            var issues = Issues(interval, totals);
            var breakdown = issues.Count > 0 && interval.Thresholds.SubWindowLines;

            var labels = totals.Services.Select(s => Name(s.Service)).Concat(new[] { "net", "sys" }).ToList();
            var width = Math.Max(5, labels.Max(label => label.Length));

            var text = new StringBuilder();
            text.Append("Periodic stats for instance ").Append(interval.Instance).Append(", ")
                .Append(Clock(interval.Start)).Append(" to ").Append(Clock(interval.End)).Append(" UTC");
            if (interval.Final)
            {
                text.Append(", final");
            }

            if (interval.SampleEvery > 1)
            {
                text.Append(", sample=1/").Append(interval.SampleEvery.ToString(CultureInfo.InvariantCulture));
            }

            if (issues.Count > 0)
            {
                text.Append(Separator).Append("issue detected: ").Append(string.Join(", ", issues));
            }

            foreach (var service in totals.Services)
            {
                text.AppendLine();
                AppendService(text, width, service, interval, withTimes: true);
                if (breakdown)
                {
                    if (service.Requests.HasAny)
                    {
                        text.AppendLine().Append(' ', width + 1);
                        AppendRequests(text, service, interval);
                    }

                    foreach (var sub in interval.SubWindows)
                    {
                        text.AppendLine().Append(SubWindowPrefix).Append(Label(sub.Start)).Append(' ');
                        var window = sub.Stats.Services.FirstOrDefault(s => s.Service == service.Service)
                                     ?? Empty(service.Service);
                        AppendService(text, width, window, interval, withTimes: false);
                        if (window.Requests.HasAny)
                        {
                            text.AppendLine().Append(SubWindowPrefix).Append(Label(sub.Start)).Append(' ')
                                .Append(Name(service.Service).PadRight(width)).Append(' ');
                            AppendRequests(text, window, interval);
                        }
                    }
                }
            }

            text.AppendLine();
            AppendNet(text, width, totals.Retries, totals.NetSys);
            if (breakdown)
            {
                foreach (var sub in interval.SubWindows)
                {
                    text.AppendLine().Append(SubWindowPrefix).Append(Label(sub.Start)).Append(' ');
                    AppendNet(text, width, sub.Stats.Retries, NetSysSummary.Of(new[] { sub.NetSys }, interval.Processors));
                }
            }

            text.AppendLine();
            AppendSys(text, width, totals.NetSys, withLimits: true);
            if (breakdown)
            {
                foreach (var sub in interval.SubWindows)
                {
                    text.AppendLine().Append(SubWindowPrefix).Append(Label(sub.Start)).Append(' ');
                    AppendSys(text, width, NetSysSummary.Of(new[] { sub.NetSys }, interval.Processors),
                        withLimits: false);
                }
            }

            return text.ToString();
        }

        /// <summary>
        /// The interval as JSON. The format is undefined and can change in any release.
        /// </summary>
        internal static string Json(IntervalStats interval)
        {
            var totals = Totals(interval);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("instance", interval.Instance);
                writer.WriteString("start", interval.Start);
                writer.WriteString("end", interval.End);
                writer.WriteBoolean("final", interval.Final);
                writer.WriteNumber("sampleEvery", interval.SampleEvery);
                writer.WriteStartArray("issues");
                foreach (var issue in Issues(interval, totals))
                {
                    writer.WriteStringValue(issue);
                }

                writer.WriteEndArray();
                WriteWindow(writer, interval, totals.Services, totals.Retries, totals.NetSys);
                writer.WriteStartArray("subWindows");
                foreach (var sub in interval.SubWindows)
                {
                    writer.WriteStartObject();
                    writer.WriteString("start", sub.Start);
                    writer.WriteString("end", sub.End);
                    WriteWindow(writer, interval, sub.Stats.Services.Where(s => s.HasActivity).ToList(),
                        sub.Stats.Retries, NetSysSummary.Of(new[] { sub.NetSys }, interval.Processors));
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        #region Totals and triggers

        internal sealed record IntervalTotals(
            IReadOnlyList<ServiceWindow> Services,
            IReadOnlyDictionary<RetryReason, long> Retries,
            NetSysSummary NetSys);

        internal static IntervalTotals Totals(IntervalStats interval)
        {
            var services = new SortedDictionary<StatsService, ServiceWindow>();
            var retries = new SortedDictionary<RetryReason, long>();
            foreach (var sub in interval.SubWindows)
            {
                foreach (var service in sub.Stats.Services)
                {
                    services[service.Service] = services.TryGetValue(service.Service, out var sum)
                        ? sum.Add(service)
                        : service;
                }

                foreach (var retry in sub.Stats.Retries)
                {
                    retries.TryGetValue(retry.Key, out var count);
                    retries[retry.Key] = count + retry.Value;
                }
            }

            return new IntervalTotals(
                services.Values.Where(s => s.HasActivity).ToList(),
                retries,
                NetSysSummary.Of(interval.SubWindows.Select(s => s.NetSys).ToList(), interval.Processors));
        }

        // RFC 0087: thresholds are evaluated over the whole interval, and are met when the value is >= the threshold.
        internal static List<string> Issues(IntervalStats interval, IntervalTotals totals)
        {
            var thresholds = interval.Thresholds;
            var issues = new List<string>();
            foreach (var service in totals.Services)
            {
                long timeouts = 0;
                long errors = 0;
                foreach (var error in service.Errors)
                {
                    if (IsTimeout(error.Key))
                    {
                        timeouts += error.Value;
                    }
                    else
                    {
                        errors += error.Value;
                    }
                }

                var name = Name(service.Service);
                Check(issues, name + " op_errors", errors, thresholds.OperationErrors);
                Check(issues, name + " op_timeouts", timeouts, thresholds.OperationTimeouts);
                Check(issues, name + " disconnects", service.DisconnectUnexpected, thresholds.UnexpectedDisconnects);
                CheckSdkDelay(issues, name, service.Requests, thresholds.SdkDelay);
            }

            if (thresholds.AvgProcessCpuPercent > 0 && totals.NetSys.ProcessCpuAvg is { } cpu
                && Math.Round(cpu) >= thresholds.AvgProcessCpuPercent)
            {
                issues.Add($"cpu avg={Percent(cpu)}{AtLeast}{thresholds.AvgProcessCpuPercent}%");
            }

            return issues;
        }

        private static void Check(List<string> issues, string what, long value, int threshold)
        {
            if (threshold > 0 && value >= threshold)
            {
                issues.Add(what + "=" + value.ToString(CultureInfo.InvariantCulture) + AtLeast
                           + threshold.ToString(CultureInfo.InvariantCulture));
            }
        }

        // The largest of the phases that point to the SDK being slow, starved or blocked. The queue phase is not one of
        // them, as a slow server fills the queue too.
        private static void CheckSdkDelay(List<string> issues, string service, RequestPhaseSnapshot requests,
            TimeSpan threshold)
        {
            if (threshold <= TimeSpan.Zero)
            {
                return;
            }

            RequestPhase? worst = null;
            long worstMicros = -1;
            foreach (var phase in SdkDelayPhases)
            {
                if (requests[phase] is { } micros && micros > worstMicros)
                {
                    worst = phase;
                    worstMicros = micros;
                }
            }

            if (worst is { } found && worstMicros >= threshold.Ticks / 10)
            {
                issues.Add(service + " sdk_delay " + PhaseName(found) + "=" +
                           Duration(TimeSpan.FromTicks(worstMicros * 10)) + AtLeast + Duration(threshold));
            }
        }

        private static readonly RequestPhase[] SdkDelayPhases =
            { RequestPhase.Sdk, RequestPhase.IoWait, RequestPhase.User };

        private static bool IsTimeout(string error) => error is "UnambiguousTimeout" or "AmbiguousTimeout";

        #endregion

        #region Lines

        private static void AppendService(StringBuilder text, int width, ServiceWindow window, IntervalStats interval,
            bool withTimes)
        {
            var attempts = window.Attempts;
            text.Append(Name(window.Service).PadRight(width)).Append(" n=").Append(Count(attempts.Count));

            var errorCount = window.Errors.Values.Sum();
            text.Append(" err=").Append(Count(errorCount));
            if (errorCount > 0)
            {
                text.Append('(').Append(string.Join(" ", window.Errors
                    .OrderByDescending(e => e.Value).ThenBy(e => e.Key, StringComparer.Ordinal)
                    .Select(e => e.Key + "=" + Count(e.Value)))).Append(')');
            }

            var max = interval.SampleEvery > 1 ? "samp_max" : "max";
            if (window.ServerDuration is { } server)
            {
                text.Append(" srv/app ms p50=").Append(Ms(server, 0.5)).Append('/').Append(Ms(attempts, 0.5))
                    .Append(" p99=").Append(Ms(server, 0.99)).Append('/').Append(Ms(attempts, 0.99))
                    .Append(' ').Append(max).Append('=').Append(MaxMs(server)).Append('/').Append(MaxMs(attempts));
            }
            else
            {
                text.Append(" ms p50=").Append(Ms(attempts, 0.5)).Append(" p99=").Append(Ms(attempts, 0.99))
                    .Append(' ').Append(max).Append('=').Append(MaxMs(attempts));
            }

            if (withTimes && attempts.Recorded > 0)
            {
                text.Append('@').Append(Clock(interval.CollectorStartedAt.AddSeconds(attempts.MaxSeconds)));
            }

            // Only KV connections are counted: the platform HTTP client does not report its own (RFC 0087 allows
            // this), so the HTTP service lines leave these fields out.
            if (window.Service != StatsService.Kv)
            {
                return;
            }

            var failures = window.ConnectFailures.Values.Sum();
            text.Append(Separator).Append("connect ok=").Append(Count(window.ConnectOk))
                .Append(" fail=").Append(Count(failures));
            if (failures > 0)
            {
                text.Append('(').Append(string.Join(" ", window.ConnectFailures
                    .OrderByDescending(e => e.Value).ThenBy(e => e.Key)
                    .Select(e => e.Key + "=" + Count(e.Value)))).Append(')');
            }

            text.Append(Separator).Append("disconnect unexpected=").Append(Count(window.DisconnectUnexpected))
                .Append(" closed=").Append(Count(window.DisconnectClosed));
            if (window.DisconnectIdle > 0)
            {
                text.Append("(idle=").Append(Count(window.DisconnectIdle)).Append(')');
            }
        }

        // The phases each service has, in the order of the RFC.
        private static readonly RequestPhase[] KvPhases =
        {
            RequestPhase.Encode, RequestPhase.Sdk, RequestPhase.Queue, RequestPhase.IoWait, RequestPhase.Net,
            RequestPhase.Srv, RequestPhase.Retry, RequestPhase.User,
        };

        private static readonly RequestPhase[] HttpPhases =
            { RequestPhase.Sdk, RequestPhase.Net, RequestPhase.Retry, RequestPhase.Stream };

        internal static IReadOnlyList<RequestPhase> PhasesOf(StatsService service) =>
            service == StatsService.Kv ? KvPhases : HttpPhases;

        internal static string PhaseName(RequestPhase phase) => phase switch
        {
            RequestPhase.Sdk => "sdk",
            RequestPhase.Encode => "encode",
            RequestPhase.Queue => "queue",
            RequestPhase.IoWait => "io_wait",
            RequestPhase.Net => "net",
            RequestPhase.Srv => "srv",
            RequestPhase.Stream => "stream",
            RequestPhase.Retry => "retry",
            RequestPhase.User => "user",
            _ => phase.ToString(),
        };

        // "req max ms encode=0.8 sdk=0.4 ...": the largest time of each phase, over the requests that finished in the
        // window, each taken on its own.
        private static void AppendRequests(StringBuilder text, ServiceWindow window, IntervalStats interval)
        {
            text.Append("req ").Append(interval.SampleEvery > 1 ? "samp_max" : "max").Append(" ms");
            foreach (var phase in PhasesOf(window.Service))
            {
                text.Append(' ').Append(PhaseName(phase)).Append('=')
                    .Append(window.Requests[phase] is { } micros ? Milliseconds(micros) : "-");
            }
        }

        private static void AppendNet(StringBuilder text, int width, IReadOnlyDictionary<RetryReason, long> retries,
            NetSysSummary net)
        {
            text.Append("net".PadRight(width)).Append(' ');
            if (retries.Count > 0)
            {
                text.Append("retry ").Append(string.Join(" ", retries
                    .OrderByDescending(r => r.Value).ThenBy(r => RetryName(r.Key), StringComparer.Ordinal)
                    .Select(r => RetryName(r.Key) + "=" + Count(r.Value)))).Append(Separator);
            }

            text.Append("inflight max=").Append(Count(net.InFlightMax))
                .Append("(retry_wait=").Append(Count(net.RetryWaitMax)).Append(')')
                .Append(Separator).Append("sched_lag max=").Append(Duration(net.SchedLagMax));
        }

        private static void AppendSys(StringBuilder text, int width, NetSysSummary sys, bool withLimits)
        {
            text.Append("sys".PadRight(width)).Append(" cpu proc avg=").Append(Percent(sys.ProcessCpuAvg))
                .Append(" max=").Append(Percent(sys.ProcessCpuMax));
            if (sys.HostCpuAvg is not null || sys.HostCpuMax is not null)
            {
                text.Append(" host avg=").Append(Percent(sys.HostCpuAvg)).Append(" max=").Append(Percent(sys.HostCpuMax));
            }

            text.Append(Separator).Append("heap avg=").Append(sys.HeapAvg is { } avg ? Bytes(avg) : "-")
                .Append(" max=").Append(Bytes(sys.HeapMax));
            if (withLimits && sys.MemoryLimit is { } limit)
            {
                text.Append('/').Append(Bytes(limit));
            }

            if (sys.HeapAfterGc is { } afterGc)
            {
                text.Append(" after_gc=").Append(Bytes(afterGc));
            }

            text.Append(Separator).Append("rss max=").Append(Bytes(sys.RssMax))
                .Append(Separator).Append("gc n=").Append(Count(sys.GcCount));
            if (sys.GcPauseTotal is { } total)
            {
                text.Append(" total=").Append(Duration(total));
            }

            if (sys.GcPauseMax is { } pause)
            {
                text.Append(" max=").Append(Duration(pause));
                if (withLimits)
                {
                    text.Append('@').Append(Clock(sys.GcPauseMaxAt));
                }
            }
        }

        #endregion

        #region JSON

        private static void WriteWindow(Utf8JsonWriter writer, IntervalStats interval,
            IReadOnlyList<ServiceWindow> services, IReadOnlyDictionary<RetryReason, long> retries, NetSysSummary net)
        {
            writer.WriteStartArray("services");
            foreach (var service in services)
            {
                writer.WriteStartObject();
                writer.WriteString("service", Name(service.Service));
                writer.WriteNumber("attempts", service.Attempts.Count);
                writer.WriteNumber("timed", service.Attempts.Recorded);
                writer.WriteStartObject("errors");
                foreach (var error in service.Errors)
                {
                    writer.WriteNumber(error.Key, error.Value);
                }

                writer.WriteEndObject();
                WriteLatency(writer, "latencyUs", service.Attempts, interval.CollectorStartedAt);
                if (service.ServerDuration is { } server)
                {
                    WriteLatency(writer, "serverUs", server, interval.CollectorStartedAt);
                }

                if (service.Requests.HasAny)
                {
                    writer.WriteStartObject("requestMaxUs");
                    foreach (var phase in PhasesOf(service.Service))
                    {
                        if (service.Requests[phase] is { } micros)
                        {
                            writer.WriteNumber(PhaseName(phase), micros);
                        }
                    }

                    writer.WriteEndObject();
                }

                if (service.Service == StatsService.Kv)
                {
                    writer.WriteNumber("connectOk", service.ConnectOk);
                    writer.WriteStartObject("connectFailed");
                    foreach (var failure in service.ConnectFailures)
                    {
                        writer.WriteNumber(failure.Key.ToString(), failure.Value);
                    }

                    writer.WriteEndObject();
                    writer.WriteNumber("disconnectUnexpected", service.DisconnectUnexpected);
                    writer.WriteNumber("disconnectClosed", service.DisconnectClosed);
                    writer.WriteNumber("disconnectIdle", service.DisconnectIdle);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartObject("net");
            writer.WriteStartObject("retries");
            foreach (var retry in retries)
            {
                writer.WriteNumber(RetryName(retry.Key), retry.Value);
            }

            writer.WriteEndObject();
            writer.WriteNumber("inFlightMax", net.InFlightMax);
            writer.WriteNumber("retryWaitMax", net.RetryWaitMax);
            writer.WriteNumber("schedLagMaxMs", net.SchedLagMax.TotalMilliseconds);
            writer.WriteEndObject();

            writer.WriteStartObject("sys");
            WriteNumber(writer, "processCpuAvgPercent", net.ProcessCpuAvg);
            writer.WriteNumber("processCpuMaxPercent", net.ProcessCpuMax);
            WriteNumber(writer, "hostCpuAvgPercent", net.HostCpuAvg);
            WriteNumber(writer, "hostCpuMaxPercent", net.HostCpuMax);
            WriteNumber(writer, "heapAvgBytes", net.HeapAvg);
            writer.WriteNumber("heapMaxBytes", net.HeapMax);
            WriteNumber(writer, "heapAfterGcBytes", net.HeapAfterGc);
            WriteNumber(writer, "memoryLimitBytes", net.MemoryLimit);
            writer.WriteNumber("rssMaxBytes", net.RssMax);
            writer.WriteNumber("gcCount", net.GcCount);
            WriteNumber(writer, "gcPauseTotalMs", net.GcPauseTotal?.TotalMilliseconds);
            WriteNumber(writer, "gcPauseMaxMs", net.GcPauseMax?.TotalMilliseconds);
            writer.WriteEndObject();
        }

        private static void WriteLatency(Utf8JsonWriter writer, string name, LatencySnapshot snapshot,
            DateTimeOffset startedAt)
        {
            writer.WriteStartObject(name);
            if (snapshot.Recorded > 0)
            {
                writer.WriteNumber("p50", snapshot.Percentile(0.5));
                writer.WriteNumber("p99", snapshot.Percentile(0.99));
                writer.WriteNumber("max", snapshot.Max);
                writer.WriteString("maxAt", startedAt.AddSeconds(snapshot.MaxSeconds));
            }

            writer.WriteEndObject();
        }

        private static void WriteNumber(Utf8JsonWriter writer, string name, double? value)
        {
            if (value is { } number)
            {
                writer.WriteNumber(name, Math.Round(number, 3));
            }
        }

        private static void WriteNumber(Utf8JsonWriter writer, string name, long? value)
        {
            if (value is { } number)
            {
                writer.WriteNumber(name, number);
            }
        }

        #endregion

        #region Names and numbers

        /// <summary>The RFC 0067 service identifier.</summary>
        internal static string Name(StatsService service) => service switch
        {
            StatsService.Kv => "kv",
            StatsService.Query => "query",
            StatsService.Search => "search",
            StatsService.Analytics => "analytics",
            StatsService.Views => "views",
            StatsService.Management => "management",
            StatsService.Eventing => "eventing",
            _ => service.ToString().ToLowerInvariant(),
        };

        /// <summary>
        /// The RFC 0049 name of a retry reason, e.g. <c>KV_NOT_MY_VBUCKET</c>. A reason that the RFC does not name
        /// gets the same form of its own name.
        /// </summary>
        internal static string RetryName(RetryReason reason) => RetryNames.GetOrAdd(reason, static r =>
        {
            var name = r.ToString().Replace("VBucket", "Vbucket");
            var snake = new StringBuilder(name.Length + 8);
            for (var i = 0; i < name.Length; i++)
            {
                if (i > 0 && char.IsUpper(name[i]))
                {
                    snake.Append('_');
                }

                snake.Append(char.ToUpperInvariant(name[i]));
            }

            return snake.ToString();
        });

        private static ServiceWindow Empty(StatsService service) => new(
            service,
            LatencySnapshot.Empty,
            service == StatsService.Kv ? LatencySnapshot.Empty : null,
            new Dictionary<string, long>(),
            0,
            new Dictionary<KvConnectFailureCategory, long>(),
            0,
            0,
            0,
            RequestPhaseSnapshot.Empty);

        /// <summary>A count: 950, 8.1k, 240k, 1.2M.</summary>
        internal static string Count(long value)
        {
            if (value < 1000)
            {
                return value.ToString(CultureInfo.InvariantCulture);
            }

            var (scaled, suffix) = value < 1_000_000 ? (value / 1e3, "k")
                : value < 1_000_000_000 ? (value / 1e6, "M")
                : (value / 1e9, "G");
            return Scaled(scaled) + suffix;
        }

        /// <summary>Microseconds as milliseconds: 0.04, 0.4, 2.1, 31, 2500.</summary>
        internal static string Milliseconds(long micros)
        {
            var ms = micros / 1000.0;
            return ms < 1 ? ms.ToString("0.##", CultureInfo.InvariantCulture) : Scaled(ms);
        }

        /// <summary>Bytes: 512B, 48KB, 1.2MB, 1.1GB.</summary>
        internal static string Bytes(long value)
        {
            if (value < 1024)
            {
                return value.ToString(CultureInfo.InvariantCulture) + "B";
            }

            var (scaled, suffix) = value < 1L << 20 ? (value / 1024.0, "KB")
                : value < 1L << 30 ? (value / (double) (1L << 20), "MB")
                : (value / (double) (1L << 30), "GB");
            return Scaled(scaled) + suffix;
        }

        /// <summary>A duration: 0ms, 38ms, 1.4s, 12s.</summary>
        internal static string Duration(TimeSpan value) =>
            value < TimeSpan.FromSeconds(1)
                ? ((long) value.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) + "ms"
                : Scaled(value.TotalSeconds) + "s";

        private static string Percent(double? value) =>
            value is { } percent ? Math.Round(percent).ToString(CultureInfo.InvariantCulture) + "%" : "-";

        // One decimal below 10, none from 10: 1.2, 8.1, 12, 240.
        private static string Scaled(double value) =>
            value < 9.95
                ? value.ToString("0.#", CultureInfo.InvariantCulture)
                : Math.Round(value).ToString(CultureInfo.InvariantCulture);

        private static string Ms(LatencySnapshot snapshot, double percentile) =>
            snapshot.Recorded > 0 ? Milliseconds(snapshot.Percentile(percentile)) : "-";

        private static string MaxMs(LatencySnapshot snapshot) =>
            snapshot.Recorded > 0 ? Milliseconds(snapshot.Max) : "-";

        private static string Clock(DateTimeOffset time) =>
            time.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        // A sub-window by its start: 14:00 on a whole minute, otherwise 14:02:30.
        private static string Label(DateTimeOffset start)
        {
            var utc = start.UtcDateTime;
            return utc.Second == 0 && utc.Millisecond == 0
                ? utc.ToString("HH:mm", CultureInfo.InvariantCulture)
                : utc.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        #endregion
    }
}
