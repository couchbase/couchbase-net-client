#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Couchbase.UnitTests.Utils
{
    /// <summary>
    /// A logger factory that keeps every message with its category and level, for tests that check a log line.
    /// </summary>
    internal sealed class CapturingLoggerFactory : ILoggerFactory
    {
        private readonly object _lock = new();
        private readonly List<(string Category, LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyList<(string Category, LogLevel Level, string Message, Exception? Exception)> Entries
        {
            get
            {
                lock (_lock)
                {
                    return _entries.ToList();
                }
            }
        }

        /// <summary>
        /// The messages of loggers whose category ends with <paramref name="typeName"/>.
        /// </summary>
        public IReadOnlyList<string> MessagesOf(string typeName) =>
            Entries.Where(e => e.Category.EndsWith(typeName, StringComparison.Ordinal)).Select(e => e.Message).ToList();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLoggerFactory factory, string category) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (factory._lock)
                {
                    factory._entries.Add((category, logLevel, formatter(state, exception), exception));
                }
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
}
