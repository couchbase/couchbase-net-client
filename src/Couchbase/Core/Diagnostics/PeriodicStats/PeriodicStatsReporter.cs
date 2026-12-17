#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// Collects the periodic stats of one cluster at each sub-window boundary, and logs and delivers them at each
    /// interval boundary (RFC 0087, "Periodic stats"). All its work runs on timer threads, off the request path.
    /// </summary>
    /// <remarks>
    /// Boundaries are aligned to the clock: with the defaults, sub-windows start on whole minutes and intervals on
    /// multiples of 5 minutes, so the first interval is usually partial. A 1-second sampler reads the values that the
    /// SDK does not count on the request path: requests in flight, how late the SDK's own timers run, and the process
    /// and host resources. Dispose emits a final, partial interval.
    /// </remarks>
    internal sealed partial class PeriodicStatsReporter : IDisposable
    {
        private static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(1);
        private static readonly DateTimeOffset Epoch = new(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);

        private readonly object _lock = new();
        private readonly PeriodicStatsCollector _collector;
        private readonly PeriodicStatsOptions _options;
        private readonly string _instance;
        private readonly TimeProvider _clock;
        private readonly ISystemSampler _sampler;
        private readonly Func<long> _kvInFlight;
        private readonly ILogger _logger;
        private readonly BreakdownThresholds _thresholds;
        private readonly long _intervalTicks;
        private readonly int _subWindows;

        private readonly List<SubWindow> _closed = new();
        private ITimer? _boundaryTimer;
        private ITimer? _sampleTimer;
        private DateTimeOffset _nextBoundary;
        private DateTimeOffset _windowStart;
        private NetSysWindow? _netSys;
        // The last sampler run, for its lag.
        private DateTimeOffset _lastSampleAt;
        // The last system values that could be read, or null before the first, and when.
        private SystemSample? _lastSample;
        private DateTimeOffset _lastReadAt;
        private bool _disposed;

        /// <param name="collector">The collector to read.</param>
        /// <param name="options">The options.</param>
        /// <param name="instance">The SDK instance ID, as the startup line gives it.</param>
        /// <param name="clock">The clock and timers.</param>
        /// <param name="sampler">Reads the process and host resources.</param>
        /// <param name="kvInFlight">The KV requests queued or sent and not yet answered.</param>
        /// <param name="logger">The logger for the stats.</param>
        internal PeriodicStatsReporter(PeriodicStatsCollector collector, PeriodicStatsOptions options, string instance,
            TimeProvider clock, ISystemSampler sampler, Func<long> kvInFlight, ILogger logger)
        {
            _collector = collector;
            _options = options;
            _instance = instance;
            _clock = clock;
            _sampler = sampler;
            _kvInFlight = kvInFlight;
            _logger = logger;
            _thresholds = BreakdownThresholds.From(options);
            _intervalTicks = options.Interval.Ticks;
            _subWindows = Math.Max(1, options.SubWindows);
        }

        /// <summary>
        /// Starts the timers. The first sub-window starts now.
        /// </summary>
        internal void Start()
        {
            lock (_lock)
            {
                var now = _clock.GetUtcNow();
                _windowStart = now;
                _lastSample = TryReadSystem();
                _lastReadAt = now;
                _lastSampleAt = now;
                _netSys = new NetSysWindow(now, _lastSample ?? default);
                _nextBoundary = NextBoundary(now);
                // The timers live as long as the cluster, so they must not keep the caller's ExecutionContext.
                _boundaryTimer = TimerFactory.CreateWithFlowSuppressed(_clock, _ => OnBoundary(), null!, _nextBoundary - now,
                    Timeout.InfiniteTimeSpan);
                _sampleTimer = TimerFactory.CreateWithFlowSuppressed(_clock, _ => OnSample(), null!, SampleEvery, SampleEvery);
            }
        }

        /// <summary>
        /// The next sub-window boundary after <paramref name="now"/>. Intervals start on multiples of the interval
        /// since the Unix epoch, and each is split into equal sub-windows.
        /// </summary>
        internal DateTimeOffset NextBoundary(DateTimeOffset now)
        {
            var ticks = (now - Epoch).Ticks;
            var intervalStart = ticks - ticks % _intervalTicks;
            var k = (ticks - intervalStart) * _subWindows / _intervalTicks + 1;
            var next = intervalStart + k * _intervalTicks / _subWindows;
            if (next <= ticks)
            {
                next = intervalStart + (k + 1) * _intervalTicks / _subWindows;
            }

            return Epoch.AddTicks(next);
        }

        private bool IsIntervalEnd(DateTimeOffset boundary) => (boundary - Epoch).Ticks % _intervalTicks == 0;

        private void OnSample()
        {
            // An exception on a timer thread ends the process, and the stats must never do that.
            try
            {
                lock (_lock)
                {
                    if (_disposed || _netSys is null)
                    {
                        return;
                    }

                    var now = _clock.GetUtcNow();
                    var lag = now - _lastSampleAt - SampleEvery;
                    SampleNow(now, lag > TimeSpan.Zero ? lag : TimeSpan.Zero);
                }
            }
            catch (Exception e)
            {
                LogSampleFailed(e);
            }
        }

        // Called under the lock.
        private void SampleNow(DateTimeOffset now, TimeSpan schedLag)
        {
            var read = TryReadSystem();
            if (read is { } first && _lastSample is null)
            {
                // The counters are cumulative, so the first values read can only be a start.
                _netSys = new NetSysWindow(now, first);
                _lastSample = first;
                _lastReadAt = now;
            }

            // Values that could not be read repeat the last ones, so the SDK's own values are still sampled. The time
            // of the last read stays, so that the next CPU value covers all the time since then.
            var previous = _lastSample ?? default;
            var sample = read ?? previous;
            var retryWait = _collector.RetryWaiting;
            var inFlight = SafeKvInFlight() + _collector.HttpInFlight + retryWait;
            _netSys!.Add(now, sample, previous, _lastReadAt, _sampler.ProcessorCount, inFlight, retryWait, schedLag);
            _lastSampleAt = now;
            if (read is not null)
            {
                _lastSample = read;
                _lastReadAt = now;
            }
        }

        private SystemSample? TryReadSystem()
        {
            try
            {
                return _sampler.Sample();
            }
            catch (Exception e)
            {
                LogSampleFailed(e);
                return null;
            }
        }

        private void OnBoundary()
        {
            // An exception on a timer thread ends the process, and the stats must never do that.
            try
            {
                IntervalStats? interval = null;
                lock (_lock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    var boundary = _nextBoundary;
                    try
                    {
                        CloseWindow(boundary);
                        if (IsIntervalEnd(boundary))
                        {
                            interval = TakeInterval(final: false);
                        }
                    }
                    finally
                    {
                        // The timer runs once, so a boundary that fails must still start the next one.
                        var now = _clock.GetUtcNow();
                        _nextBoundary = NextBoundary(now > boundary ? now : boundary);
                        _boundaryTimer?.Change(_nextBoundary - now, Timeout.InfiniteTimeSpan);
                    }
                }

                if (interval is not null)
                {
                    Emit(interval);
                }
            }
            catch (Exception e)
            {
                LogBoundaryFailed(e);
            }
        }

        // Called under the lock.
        private void CloseWindow(DateTimeOffset end)
        {
            // A sample at the boundary, so that the sub-window ends on exact values. Its lag is not measured: the
            // sampler's own lag is.
            if (_clock.GetUtcNow() > _lastSampleAt)
            {
                SampleNow(_clock.GetUtcNow(), TimeSpan.Zero);
            }

            var netSys = _netSys!;
            _closed.Add(new SubWindow(_windowStart, end, _collector.Collect(), netSys));
            _windowStart = end;
            _netSys = new NetSysWindow(end, netSys.EndSample);
        }

        // Called under the lock.
        private IntervalStats? TakeInterval(bool final)
        {
            if (_closed.Count == 0)
            {
                return null;
            }

            var interval = new IntervalStats(_instance, _collector.StartedAt, _collector.SampleEvery,
                _sampler.ProcessorCount, _thresholds, _closed.ToArray(), final);
            _closed.Clear();
            return interval;
        }

        private void Emit(IntervalStats interval)
        {
            try
            {
                var text = PeriodicStatsFormatter.Text(interval);
                if (_options.Mode == PeriodicStatsMode.Log && _logger.IsEnabled(LogLevel.Information))
                {
                    LogStats(text);
                }

                if (_options.OnReport is { } onReport)
                {
                    try
                    {
                        onReport(new PeriodicStatsReport(text, () => PeriodicStatsFormatter.Json(interval)));
                    }
                    catch (Exception e)
                    {
                        LogReportCallbackFailed(e);
                    }
                }
            }
            catch (Exception e)
            {
                // The stats must never fail the SDK.
                LogStatsFailed(e);
            }
        }

        private long SafeKvInFlight()
        {
            try
            {
                return _kvInFlight();
            }
            catch (Exception)
            {
                // A node can be disposed while it is read.
                return 0;
            }
        }

        /// <summary>
        /// Stops the timers and emits the final, partial interval.
        /// </summary>
        public void Dispose()
        {
            IntervalStats? interval;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _boundaryTimer?.Dispose();
                _sampleTimer?.Dispose();
                if (_netSys is null)
                {
                    return;
                }

                var now = _clock.GetUtcNow();
                if (now > _windowStart || _closed.Count > 0)
                {
                    CloseWindow(now > _windowStart ? now : _windowStart);
                }

                interval = TakeInterval(final: true);
            }

            if (interval is not null)
            {
                Emit(interval);
            }
        }

        [LoggerMessage(1, LogLevel.Information, "{Stats}")]
        private partial void LogStats(string stats);

        [LoggerMessage(2, LogLevel.Warning, "The periodic stats callback (PeriodicStatsOptions.OnReport) threw.")]
        private partial void LogReportCallbackFailed(Exception exception);

        [LoggerMessage(3, LogLevel.Warning, "The periodic stats could not be written.")]
        private partial void LogStatsFailed(Exception exception);

        [LoggerMessage(4, LogLevel.Debug, "The periodic stats could not read the system values.")]
        private partial void LogSampleFailed(Exception exception);

        [LoggerMessage(5, LogLevel.Debug, "The periodic stats could not close a window.")]
        private partial void LogBoundaryFailed(Exception exception);
    }
}
