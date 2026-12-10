#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Couchbase.Client.Transactions;
using Couchbase.Client.Transactions.Cleanup.LostTransactions;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Transactions;

public class LostTransactionManagerLogTests
{
    // NCBC-4446. Bucket, scope and collection names are metadata, so the logs tag a configured cleanup
    // collection for redaction.
    [Fact]
    public async Task ConfiguredCollection_LogsTheKeyspaceAsMetadata()
    {
        var loggerFactory = new RecordingLoggerFactory();
        var keyspace = new Keyspace("travel", "inventory", "airline");

        // A disposed cluster makes the client record removal on dispose return at once, instead of retrying
        // with real delays.
        var cluster = new Mock<ICluster>();
        cluster.Setup(c => c.BucketAsync(It.IsAny<string>()))
            .ThrowsAsync(new ObjectDisposedException(nameof(ICluster)));

        var manager = new LostTransactionManager(cluster.Object, loggerFactory, TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(1), collections: [keyspace], timeProvider: new FakeTimeProvider(),
            redactor: new Redactor(RedactionLevel.Full));
        await manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        var tagged = $"<md>{keyspace}</md>";
        Assert.Contains($"Registering configured cleanup collection {tagged}", loggerFactory.Messages);
        Assert.Contains($"New cleaner for {tagged}", loggerFactory.Messages);
        Assert.Contains($"Created PerCollectionCleaner on '{tagged}'", loggerFactory.Messages);
        Assert.Contains($"Shutting down cleaner for '{tagged}'", loggerFactory.Messages);
        Assert.Contains($"Removed cleaner '{tagged}' from collections to clean successfully", loggerFactory.Messages);
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        private readonly object _lock = new();
        private readonly List<string> _messages = new();

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_lock)
                {
                    return _messages.ToList();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }

        private sealed class Logger(RecordingLoggerFactory owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (owner._lock)
                {
                    owner._messages.Add(formatter(state, exception));
                }
            }
        }
    }
}
