#nullable enable
using System;
using Couchbase.Core.Compatibility;
using Couchbase.Core.Exceptions;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// What the SDK does with its periodic stats.
    /// </summary>
    [InterfaceStability(Level.Volatile)]
    public enum PeriodicStatsMode
    {
        /// <summary>Collect the stats, log them at Information, and give them to the application.</summary>
        Log,

        /// <summary>Collect the stats and give them to the application, but do not log them.</summary>
        CollectOnly,

        /// <summary>Do not collect the stats.</summary>
        Disabled,
    }

    /// <summary>
    /// Options for the periodic stats: a short summary of the SDK's requests, connections and process resources that
    /// the SDK logs once in each interval, to help find the cause of a problem.
    /// </summary>
    [InterfaceStability(Level.Volatile)]
    public sealed class PeriodicStatsOptions
    {
        internal static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(10);

        private TimeSpan _interval = TimeSpan.FromMinutes(5);
        private int _subWindows = 5;
        private int _sampleEvery = 1;
        private int _breakdownOnRequestErrors = 1;
        private int _breakdownOnRequestTimeouts = 10;
        private int _breakdownOnUnexpectedDisconnects = 1;
        private int _breakdownOnAvgProcessCpuPercent = 90;
        private TimeSpan _breakdownOnSdkDelay = TimeSpan.FromSeconds(1);

        /// <summary>
        /// What the SDK does with the stats. The default is <see cref="PeriodicStatsMode.Log"/>.
        /// </summary>
        /// <remarks>Also set by the connection string parameter "periodic_stats_mode" (log, collect_only or
        /// disabled).</remarks>
        public PeriodicStatsMode Mode { get; set; } = PeriodicStatsMode.Log;

        /// <summary>
        /// How often the SDK logs the stats. The default is 5 minutes, and the minimum is 10 seconds.
        /// </summary>
        /// <remarks>Also set by the connection string parameter "periodic_stats_interval".</remarks>
        /// <exception cref="InvalidArgumentException">The value is less than 10 seconds.</exception>
        public TimeSpan Interval
        {
            get => _interval;
            set
            {
                if (value < MinimumInterval)
                {
                    throw new InvalidArgumentException(
                        $"{nameof(PeriodicStatsOptions)}.{nameof(Interval)} must be at least 10 seconds, but is {value}.");
                }

                _interval = value;
            }
        }

        /// <summary>
        /// The number of sub-windows in each interval. When a breakdown is triggered, the SDK logs one line for each
        /// sub-window. The default is 5. 0 or 1 disables the breakdown.
        /// </summary>
        /// <remarks>Also set by the connection string parameter "periodic_stats_sub_windows".</remarks>
        /// <exception cref="InvalidArgumentException">The value is negative.</exception>
        public int SubWindows
        {
            get => _subWindows;
            set => _subWindows = NotNegative(value, nameof(SubWindows));
        }

        /// <summary>
        /// The SDK times 1 request in this many. The default is 1, which times every request. A larger value reduces
        /// the cost on each request. The counts stay exact, but the latencies and their maximum come only from the
        /// requests that are timed.
        /// </summary>
        /// <remarks>Also set by the connection string parameter "periodic_stats_sample_every".</remarks>
        /// <exception cref="InvalidArgumentException">The value is less than 1.</exception>
        public int SampleEvery
        {
            get => _sampleEvery;
            set
            {
                if (value < 1)
                {
                    throw new InvalidArgumentException(
                        $"{nameof(PeriodicStatsOptions)}.{nameof(SampleEvery)} must be at least 1, but is {value}.");
                }

                _sampleEvery = value;
            }
        }

        /// <summary>
        /// Log a breakdown when this many requests fail in an interval, not counting timeouts and the KV errors that
        /// applications use for control flow, such as DocumentNotFound. A call such as
        /// GetAnyReplica sends several requests, and each that fails counts. The default is 1. 0 disables this trigger.
        /// </summary>
        /// <exception cref="InvalidArgumentException">The value is negative.</exception>
        public int BreakdownOnRequestErrors
        {
            get => _breakdownOnRequestErrors;
            set => _breakdownOnRequestErrors = NotNegative(value, nameof(BreakdownOnRequestErrors));
        }

        /// <summary>
        /// Log a breakdown when this many requests time out in an interval. The default is 10. 0 disables this
        /// trigger.
        /// </summary>
        /// <exception cref="InvalidArgumentException">The value is negative.</exception>
        public int BreakdownOnRequestTimeouts
        {
            get => _breakdownOnRequestTimeouts;
            set => _breakdownOnRequestTimeouts = NotNegative(value, nameof(BreakdownOnRequestTimeouts));
        }

        /// <summary>
        /// Log a breakdown when this many connections close unexpectedly in an interval. The default is 1. 0
        /// disables this trigger.
        /// </summary>
        /// <exception cref="InvalidArgumentException">The value is negative.</exception>
        public int BreakdownOnUnexpectedDisconnects
        {
            get => _breakdownOnUnexpectedDisconnects;
            set => _breakdownOnUnexpectedDisconnects = NotNegative(value, nameof(BreakdownOnUnexpectedDisconnects));
        }

        /// <summary>
        /// Log a breakdown when the mean process CPU over an interval is at least this percentage of all the
        /// processors. The default is 90. 0 disables this trigger.
        /// </summary>
        /// <exception cref="InvalidArgumentException">The value is negative.</exception>
        public int BreakdownOnAvgProcessCpuPercent
        {
            get => _breakdownOnAvgProcessCpuPercent;
            set => _breakdownOnAvgProcessCpuPercent = NotNegative(value, nameof(BreakdownOnAvgProcessCpuPercent));
        }

        /// <summary>
        /// Log a breakdown when a request spends this long in the SDK, waiting for an SDK thread, or holding an SDK
        /// thread in application code. The default is 1 second. <see cref="TimeSpan.Zero"/> disables this trigger.
        /// </summary>
        /// <exception cref="InvalidArgumentException">The value is negative.</exception>
        public TimeSpan BreakdownOnSdkDelay
        {
            get => _breakdownOnSdkDelay;
            set
            {
                if (value < TimeSpan.Zero)
                {
                    throw new InvalidArgumentException(
                        $"{nameof(PeriodicStatsOptions)}.{nameof(BreakdownOnSdkDelay)} must not be negative, but is {value}.");
                }

                _breakdownOnSdkDelay = value;
            }
        }

        /// <summary>
        /// Called with the stats of each interval, in the <see cref="PeriodicStatsMode.Log"/> and
        /// <see cref="PeriodicStatsMode.CollectOnly"/> modes, so that the application can store them. Null, the
        /// default, delivers nothing.
        /// </summary>
        /// <remarks>
        /// The SDK calls it on a timer thread, so it must return quickly. An exception it throws is logged and does not
        /// stop the stats.
        /// </remarks>
        public Action<PeriodicStatsReport>? OnReport { get; set; }

        private static int NotNegative(int value, string name)
        {
            if (value < 0)
            {
                throw new InvalidArgumentException(
                    $"{nameof(PeriodicStatsOptions)}.{name} must not be negative, but is {value}.");
            }

            return value;
        }

        internal static PeriodicStatsMode ParseMode(string value) => value.ToLowerInvariant() switch
        {
            "log" => PeriodicStatsMode.Log,
            "collect_only" => PeriodicStatsMode.CollectOnly,
            "disabled" => PeriodicStatsMode.Disabled,
            _ => throw new InvalidArgumentException(
                $"The connection string parameter \"periodic_stats_mode\" must be log, collect_only or disabled, but is \"{value}\"."),
        };
    }
}
