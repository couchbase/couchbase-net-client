#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Connections.Channels;
using Couchbase.Core.IO.Connections.DataFlow;
using Couchbase.Core.Logging;
using Couchbase.UnitTests.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;
using static Couchbase.UnitTests.Core.ClusterContextTestHelpers;

namespace Couchbase.UnitTests.Core.IO.Connections
{
    // NCBC-4454. RFC 0087: once the node has left the topology the SDK expects to stop reaching it. When a config
    // drops the node, the SDK disposes its pool, so a connect still running then was abandoned: if it then fails, it
    // is neither connected nor failed, and is not logged.
    public class KvConnectAbandonedTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
        private static readonly KvConnectionEnding NodeRemoved = KvConnectionEnding.NodeRemoved(new ConfigVersion(1, 4581));

        private readonly HostEndpointWithPort _endPoint = new("localhost", 11210);
        private readonly TaskCompletionSource<bool> _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _fail = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public enum PoolKind
        {
            Single,
            Channel,
            DataFlow
        }

        [Theory]
        [InlineData(PoolKind.Single)]
        [InlineData(PoolKind.Channel)]
        [InlineData(PoolKind.DataFlow)]
        public async Task NodeLeavesDuringAConnect_TheFailureIsNotLogged(PoolKind kind)
        {
            var (pool, entries) = Create(kind);

            var initialize = pool.InitializeAsync();
            await AssertCompleted(_reached.Task);
            pool.Dispose(NodeRemoved);
            _fail.TrySetResult(true);
            // The connect fails, so the call throws that failure. A timeout means it hung.
            var error = await Record.ExceptionAsync(() => initialize.WaitAsync(Deadline));
            Assert.IsNotType<TimeoutException>(error);

            Assert.DoesNotContain(entries(), e => e.Message.StartsWith("Failed to connect"));
        }

        // The control: with the node still in the topology, the same failure is a WARN.
        [Theory]
        [InlineData(PoolKind.Single)]
        [InlineData(PoolKind.Channel)]
        [InlineData(PoolKind.DataFlow)]
        public async Task NodeStays_TheFailureIsAWarning(PoolKind kind)
        {
            var (pool, entries) = Create(kind);

            var initialize = pool.InitializeAsync();
            await AssertCompleted(_reached.Task);
            _fail.TrySetResult(true);
            // The connect fails, so the call throws that failure. A timeout means it hung.
            var error = await Record.ExceptionAsync(() => initialize.WaitAsync(Deadline));
            Assert.IsNotType<TimeoutException>(error);
            pool.Dispose(NodeRemoved);

            var entry = Assert.Single(entries(), e => e.Message.StartsWith("Failed to connect"));
            Assert.Equal(LogLevel.Warning, entry.Level);
        }

        private (IConnectionPool Pool, Func<(LogLevel Level, string Message)[]> Entries) Create(PoolKind kind)
        {
            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.LocalEndPoint).Returns(new IPEndPoint(IPAddress.Loopback, 53170));
            var factory = new Mock<IConnectionFactory>();
            factory
                .Setup(m => m.CreateAndConnectAsync(_endPoint, It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(connection.Object);
            var initializer = new Mock<IConnectionInitializer>();
            initializer.SetupGet(m => m.EndPoint).Returns(_endPoint);
            initializer
                .Setup(m => m.InitializeConnectionAsync(It.IsAny<IConnection>(), It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    // The failure comes after the dispose and ignores the token, as an I/O error can.
                    _reached.TrySetResult(true);
                    await _fail.Task.ConfigureAwait(false);
                    throw new IOException("Connection reset by peer");
                });
            var scaleController = new Mock<IConnectionPoolScaleController>();
            var redactor = new Redactor(RedactionLevel.None);

            switch (kind)
            {
                case PoolKind.Single:
                {
                    var logger = new ListLogger<IConnectionPool>();
                    return (new SingleConnectionPool(initializer.Object, factory.Object, logger, "default"),
                        () => logger.Entries.ToArray());
                }
                case PoolKind.Channel:
                {
                    // After a failure the pool retries after a delay on this clock. The fake clock never advances,
                    // so no retry logs a second failure.
                    var logger = new ListLogger<ChannelConnectionPool>();
                    return (new ChannelConnectionPool(initializer.Object, factory.Object, scaleController.Object, redactor,
                            logger, new FakeTimeProvider(), 1024, "default") { MinimumSize = 1, MaximumSize = 1 },
                        () => logger.Entries.ToArray());
                }
                default:
                {
                    var logger = new ListLogger<DataFlowConnectionPool>();
                    return (new DataFlowConnectionPool(initializer.Object, factory.Object, scaleController.Object, redactor,
                            logger, 1024, "default") { MinimumSize = 1, MaximumSize = 1 },
                        () => logger.Entries.ToArray());
                }
            }
        }
    }
}
