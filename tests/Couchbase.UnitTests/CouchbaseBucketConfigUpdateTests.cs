#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Sharding;
using Couchbase.Test.Common.Utils;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Couchbase.UnitTests
{
    /// <summary>
    /// The logs of an applied bucket config.
    /// </summary>
    public class CouchbaseBucketConfigUpdateTests(ITestOutputHelper outputHelper)
    {
        // Bounds each wait, so a regression fails instead of hanging.
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        [Fact]
        public async Task ConfigUpdatedAsync_DebugOn_LogsEachStepWithTheConfigEvent()
        {
            var logger = new RecordingLogger(LogLevel.Trace);
            using var context = CreateContext();
            using var bucket = CreateBucket(context, logger, new Mock<IVBucketKeyMapperFactory>().Object);

            await bucket.ConfigUpdatedAsync(NodeMap(2)).WaitAsync(Deadline);

            Assert.Equal(new[]
            {
                (LogLevel.Debug, "Updating cluster nodes for rev#1.2 on default"),
                (LogLevel.Debug, "Updating VB key mapper for rev#1.2 on default"),
                (LogLevel.Debug, "Current revision for default is rev#1.2"),
                (LogLevel.Debug, "The last pushed revision for default is rev#1.2"),
            }, logger.Entries.Where(static e => e.EventId == LoggingEvents.ConfigEvent)
                .Select(static e => (e.Level, e.Message)));
        }

        [Fact]
        public async Task ConfigUpdatedAsync_ApplyThrows_LogsAnErrorWithTheConfigEvent()
        {
            var logger = new RecordingLogger(LogLevel.Trace);
            var keyMapperFactory = new Mock<IVBucketKeyMapperFactory>();
            keyMapperFactory.Setup(x => x.Create(It.IsAny<BucketConfig>())).Throws(new InvalidOperationException("boom"));
            using var context = CreateContext();
            using var bucket = CreateBucket(context, logger, keyMapperFactory.Object);

            await bucket.ConfigUpdatedAsync(NodeMap(2)).WaitAsync(Deadline);

            var error = Assert.Single(logger.Entries, static e => e.Level == LogLevel.Error);
            Assert.Equal(LoggingEvents.ConfigEvent, error.EventId);
            Assert.Equal("Error processing cluster map rev#1.2", error.Message);
            Assert.Equal("boom", error.Exception?.Message);
        }

        [Fact]
        public async Task ConfigUpdatedAsync_DebugOff_MakesNoDebugCall()
        {
            var logger = new RecordingLogger(LogLevel.Information);
            using var context = CreateContext();
            using var bucket = CreateBucket(context, logger, new Mock<IVBucketKeyMapperFactory>().Object);

            await bucket.ConfigUpdatedAsync(NodeMap(2)).WaitAsync(Deadline);

            Assert.Equal(new ConfigVersion(1, 2), bucket.CurrentConfig!.ConfigVersion);
            Assert.DoesNotContain(logger.Entries, static e => e.Level < LogLevel.Information);
        }

        // Periodic stats are off, so the context starts no timers that outlive the test.
        private ClusterContext CreateContext()
        {
            var options = new ClusterOptions().WithConnectionString("couchbase://node-0:11210")
                .WithPasswordAuthentication("username", "password")
                .WithLogging(new TestOutputLoggerFactory(outputHelper));
            options.EnableConfigPolling = false;
            options.PeriodicStats.Mode = PeriodicStatsMode.Disabled;
            options.AddClusterService(new Mock<IConfigHandler>().Object);
            return new ClusterContext(new CancellationTokenSource(), options);
        }

        private static CouchbaseBucket CreateBucket(ClusterContext context, ILogger<CouchbaseBucket> logger,
            IVBucketKeyMapperFactory keyMapperFactory)
        {

            var bucket = new CouchbaseBucket("default", context,
                new Mock<IScopeFactory>().Object,
                new Mock<IRetryOrchestrator>().Object,
                keyMapperFactory,
                logger,
                new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                Version(1),
                context.ServiceProvider.GetRequiredService<IConfigRefresherFactory>());
            context.RegisterBucket(bucket);

            var node = new Mock<IClusterNode>();
            node.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort("node-0", 11210));
            node.SetupGet(x => x.HasKv).Returns(true);
            node.SetupGet(x => x.KeyEndPoints).Returns(new List<HostEndpointWithPort> { new("node-0", 11210) });
            node.SetupProperty(x => x.Owner);
            node.SetupProperty(x => x.NodesAdapter);
            bucket.Nodes.Add(node.Object);
            return bucket;
        }

        private static BucketConfig Version(ulong rev)
        {
            var config = new BucketConfig { Name = "default", RevEpoch = 1, Rev = rev };
            config.OnDeserialized();
            return config;
        }

        private static BucketConfig NodeMap(ulong rev)
        {
            var config = Version(rev);
            config.Nodes = [new Node { Hostname = "node-0:8091", Ports = new Ports { Direct = 11210 } }];
            config.NodesExt = [new NodesExt { Hostname = "node-0", Services = new Services { Kv = 11210 } }];
            config.VBucketServerMap = new VBucketServerMapDto { ServerList = ["node-0:11210"], VBucketMap = [[0]] };
            return config;
        }

        private sealed class RecordingLogger(LogLevel minimum) : ILogger<CouchbaseBucket>
        {
            private readonly object _lock = new();
            private readonly List<(LogLevel Level, int EventId, string Message, Exception? Exception)> _entries = new();

            public IReadOnlyList<(LogLevel Level, int EventId, string Message, Exception? Exception)> Entries
            {
                get
                {
                    lock (_lock)
                    {
                        return _entries.ToList();
                    }
                }
            }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

            // Records every call, also for a level that is off, so a test sees a call that skips IsEnabled.
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (_lock)
                {
                    _entries.Add((logLevel, eventId.Id, formatter(state, exception), exception));
                }
            }
        }
    }
}
