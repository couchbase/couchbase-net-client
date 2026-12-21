#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Couchbase.UnitTests.Helpers
{
    /// <summary>
    /// One line that a <see cref="ListLogger{T}"/> or a <see cref="ListLoggerFactory"/> kept.
    /// </summary>
    internal readonly record struct LogEntry(string Category, LogLevel Level, EventId EventId, string Message,
        Exception? Exception);

    /// <summary>
    /// The lines that one or more list loggers keep, with the level from which they log.
    /// </summary>
    internal sealed class LogEntries
    {
        private readonly object _lock = new();
        private readonly List<LogEntry> _entries = new();

        public LogEntries(LogLevel minimumLevel)
        {
            MinimumLevel = minimumLevel;
        }

        /// <summary>
        /// The lowest level that is enabled. It can change during a test.
        /// </summary>
        public LogLevel MinimumLevel { get; set; }

        /// <summary>
        /// True to make every log call throw, for a test of code that must not fail when the logger does.
        /// </summary>
        public bool Throws { get; set; }

        public IReadOnlyList<LogEntry> All
        {
            get
            {
                lock (_lock)
                {
                    return _entries.ToList();
                }
            }
        }

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= MinimumLevel;

        public void Clear()
        {
            lock (_lock)
            {
                _entries.Clear();
            }
        }

        public void Add(string category, LogLevel logLevel, EventId eventId, string message, Exception? exception)
        {
            if (Throws)
            {
                throw new InvalidOperationException("The logger failed.");
            }

            lock (_lock)
            {
                _entries.Add(new LogEntry(category, logLevel, eventId, message, exception));
            }
        }
    }

    /// <summary>
    /// A logger that keeps every formatted message at or above a minimum level, for tests that assert on log output.
    /// </summary>
    internal class ListLogger : ILogger
    {
        private readonly string _category;

        public ListLogger(LogEntries entries, string category)
        {
            Log = entries;
            _category = category;
        }

        /// <summary>
        /// The lines this logger keeps, which can be shared with other loggers of a <see cref="ListLoggerFactory"/>.
        /// </summary>
        public LogEntries Log { get; }

        /// <inheritdoc cref="LogEntries.MinimumLevel"/>
        public LogLevel MinimumLevel
        {
            get => Log.MinimumLevel;
            set => Log.MinimumLevel = value;
        }

        /// <inheritdoc cref="LogEntries.Throws"/>
        public bool Throws
        {
            get => Log.Throws;
            set => Log.Throws = value;
        }

        public IReadOnlyList<LogEntry> Entries => Log.All;

        public IReadOnlyList<string> Messages => Log.All.Select(e => e.Message).ToList();

        public void Clear() => Log.Clear();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => Log.IsEnabled(logLevel);

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Log.Add(_category, logLevel, eventId, formatter(state, exception), exception);
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    /// <summary>
    /// A <see cref="ListLogger"/> for the category of <typeparamref name="T"/>.
    /// </summary>
    internal sealed class ListLogger<T> : ListLogger, ILogger<T>
    {
        public ListLogger(LogLevel minimumLevel = LogLevel.Trace)
            : this(new LogEntries(minimumLevel))
        {
        }

        public ListLogger(LogEntries entries)
            : base(entries, typeof(T).FullName!)
        {
        }
    }

    /// <summary>
    /// A logger factory whose loggers all keep their lines in one list, for tests that check a log line of a type
    /// that the code under test creates its logger for.
    /// </summary>
    internal sealed class ListLoggerFactory : ILoggerFactory
    {
        public ListLoggerFactory(LogLevel minimumLevel = LogLevel.Trace)
        {
            Log = new LogEntries(minimumLevel);
        }

        public LogEntries Log { get; }

        public IReadOnlyList<LogEntry> Entries => Log.All;

        /// <summary>
        /// The messages of loggers whose category ends with <paramref name="typeName"/>.
        /// </summary>
        public IReadOnlyList<string> MessagesOf(string typeName) =>
            Log.All.Where(e => e.Category.EndsWith(typeName, StringComparison.Ordinal)).Select(e => e.Message).ToList();

        public ILogger CreateLogger(string categoryName) => new ListLogger(Log, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}
