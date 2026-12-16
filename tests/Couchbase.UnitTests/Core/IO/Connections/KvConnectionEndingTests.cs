#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.UnitTests.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Connections
{
    // NCBC-4454. RFC 0087: a KV connection that was ready for operations logs one line when it ends. A close that the
    // SDK planned is INFO; any other end is an unexpected disconnect, at WARN.
    public class KvConnectionEndingTests
    {
        private const string Bucket = "travel-sample";
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan Uptime = new(0, 54, 18);
        private static readonly IPEndPoint Local = new(IPAddress.Parse("10.0.1.5"), 53140);

        private readonly FakeTimeProvider _clock = new();
        private readonly ListLogger<IConnectionPool> _logger = new();
        private readonly FeedStream _stream = new();

        [Fact]
        public async Task ServerClosesTheConnection_LogsAnUnexpectedDisconnect()
        {
            var connection = ReadyConnection();
            _clock.Advance(Uptime);

            _stream.End();
            await _stream.Disposed.WaitAsync(Deadline);

            var entry = Assert.Single(Lines());
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.Equal(
                $"KV connection to localhost:11210 (no TLS) for bucket [{Bucket}], local 10.0.1.5:53140, id {connection.ContextId}, disconnected unexpectedly after 54m18s: closed by server",
                entry.Message);
        }

        [Fact]
        public async Task NetworkResetsTheConnection_GivesTheSocketError()
        {
            ReadyConnection();
            var reset = new SocketException((int)SocketError.ConnectionReset);

            _stream.FailReads(new IOException("Unable to read data from the transport connection.", reset));
            await _stream.Disposed.WaitAsync(Deadline);

            var entry = Assert.Single(Lines());
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.EndsWith("disconnected unexpectedly after 0ms: " + reset.Message, entry.Message);
        }

        [Fact]
        public async Task WriteFails_IsAnUnexpectedDisconnect()
        {
            var connection = ReadyConnection();
            _stream.WriteError = new IOException("Broken pipe");

            await connection.SendAsync(new byte[HeaderOffsets.HeaderLength], new Noop()).AsTask().WaitAsync(Deadline);

            var entry = Assert.Single(Lines());
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.EndsWith(": write failed: Broken pipe", entry.Message);
        }

        // NO_BUCKET after select bucket invalidates the connection, so the SDK closes it in response to an error. The
        // line comes when the connection stops taking requests, not after the requests in flight drain.
        [Fact]
        public async Task NoBucketAfterSelectBucket_IsAnUnexpectedDisconnect_LoggedWhenTheCloseStarts()
        {
            var connection = ReadyConnection();
            var inFlight = new Noop();
            await connection.SendAsync(new byte[HeaderOffsets.HeaderLength], inFlight).AsTask().WaitAsync(Deadline);
            var marker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.OnServerRequest = _ => marker.TrySetResult(true);

            _stream.Feed(Response(OpCode.SelectBucket, ResponseStatus.Success));
            _stream.Feed(Response(OpCode.Get, ResponseStatus.BucketNotConnected));
            _stream.Feed(ServerPush());
            await marker.Task.WaitAsync(Deadline);

            Assert.False(_stream.Disposed.IsCompleted);
            var entry = Assert.Single(Lines());
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.EndsWith(": NO_BUCKET (0x08) after select bucket", entry.Message);
            connection.Dispose();
        }

        // Once the SDK has decided to close the connection, however it then ends counts as closed.
        [Fact]
        public async Task SdkClosesWithAReason_LogsOneClosedLine()
        {
            var connection = ReadyConnection();
            _clock.Advance(new TimeSpan(3, 2, 40));

            connection.SetEnding(KvConnectionEnding.NodeRemoved(new ConfigVersion(1, 4581)));
            connection.SetEnding(KvConnectionEnding.ClosedByServer);
            connection.Dispose();
            _stream.End();
            connection.Dispose();

            var entry = Assert.Single(Lines());
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Equal(
                $"Closed KV connection to localhost:11210 (no TLS) for bucket [{Bucket}], local 10.0.1.5:53140, id {connection.ContextId}, after 3h02m: node removed in revision 1.4581",
                entry.Message);
        }

        // A graceful close logs when the connection stops taking requests, not after the requests in flight drain.
        [Fact]
        public async Task GracefulClose_LogsWhenTheCloseStarts()
        {
            var connection = ReadyConnection();
            await connection.SendAsync(new byte[HeaderOffsets.HeaderLength], new Noop()).AsTask().WaitAsync(Deadline);

            connection.SetEnding(KvConnectionEnding.PoolShrunk);
            var close = connection.CloseAsync(TimeSpan.FromMinutes(1)).AsTask();

            Assert.False(close.IsCompleted);
            var entry = Assert.Single(Lines());
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.EndsWith(": the pool is reducing its connections", entry.Message);
            connection.Dispose();
            await close.WaitAsync(Deadline);
            Assert.Single(Lines());
        }

        // A connection to the cluster (GCCCP) has no bucket. A close with no reason recorded is a close by the SDK.
        [Fact]
        public void NoBucketAndNoReason_IsClosedByTheSdk()
        {
            var connection = ReadyConnection(bucket: null);

            connection.Dispose();

            var entry = Assert.Single(Lines());
            Assert.Equal(
                $"Closed KV connection to localhost:11210 (no TLS), local 10.0.1.5:53140, id {connection.ContextId}, after 0ms: closed by the SDK",
                entry.Message);
        }

        // A connection that never became ready has a connect failed line instead, from the pool. Here the pool made
        // the connection, and select bucket failed, so the pool closed it: there must be no end line.
        [Fact]
        public async Task NeverReady_LogsNoEnd()
        {
            var factory = new Moq.Mock<IConnectionFactory>();
            factory
                .Setup(m => m.CreateAndConnectAsync(Moq.It.IsAny<HostEndpointWithPort>(),
                    Moq.It.IsAny<KvConnectAttempt>(), Moq.It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => CreateConnection());
            var initializer = new Moq.Mock<IConnectionInitializer>();
            initializer.SetupGet(m => m.EndPoint).Returns(new HostEndpointWithPort("localhost", 11210));
            initializer
                .Setup(m => m.InitializeConnectionAsync(Moq.It.IsAny<IConnection>(), Moq.It.IsAny<KvConnectAttempt>(),
                    Moq.It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            initializer
                .Setup(m => m.SelectBucketAsync(Moq.It.IsAny<IConnection>(), Moq.It.IsAny<string>(),
                    Moq.It.IsAny<CancellationToken>()))
                .Returns(Task.FromException(
                    new Couchbase.AuthenticationFailureException("NO_ACCESS")));
            using var pool = new SingleConnectionPool(initializer.Object, factory.Object, _logger, Bucket)
            {
                ConnectClock = _clock
            };

            var initialize = ClusterContextTestHelpers.AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAsync<Couchbase.AuthenticationFailureException>(() => initialize);
            // The pool disposed the connection, which closes it at once.
            await _stream.Disposed.WaitAsync(Deadline);

            var entry = Assert.Single(Lines());
            Assert.StartsWith("Failed to connect to KV ", entry.Message);
        }

        [Fact]
        public void Redaction_TagsTheAddressesAndTheBucket()
        {
            var connection = ReadyConnection(redactor: new Redactor(RedactionLevel.Full));

            connection.Dispose();

            Assert.StartsWith(
                $"Closed KV connection to <sd>localhost:11210</sd> (no TLS) for bucket [<md>{Bucket}</md>], local <sd>10.0.1.5:53140</sd>, ",
                Assert.Single(Lines()).Message);
        }

        // Logging a connection event must never affect the connection.
        [Fact]
        public async Task LoggerThrows_TheConnectionStillCloses()
        {
            var connection = CreateConnection();
            connection.OnReady(new KvReadyConnection(new ThrowingLogger(), null, new HostEndpointWithPort("localhost", 11210),
                Bucket, _clock));

            connection.Dispose();

            await _stream.Disposed.WaitAsync(Deadline);
            Assert.True(connection.IsDead);
        }

        [Theory]
        [InlineData(850, "850ms")]
        [InlineData(2_190, "2.1s")]
        [InlineData(59_990, "59.9s")]
        [InlineData(60_000, "1m00s")]
        [InlineData(3_258_000, "54m18s")]
        [InlineData(10_960_000, "3h02m")]
        [InlineData(93_600_000, "26h00m")]
        public void FormatUptime_IsShort(long milliseconds, string expected)
        {
            Assert.Equal(expected, KvConnectLog.FormatUptime(TimeSpan.FromMilliseconds(milliseconds)));
        }

        [Fact]
        public void Error_UsesTheSocketErrorTextAndTheContext()
        {
            var reset = new SocketException((int)SocketError.ConnectionReset);

            var fromSocket = KvConnectionEnding.Error(new IOException("outer", reset));
            var withContext = KvConnectionEnding.Error(new InvalidOperationException("bad frame"), "write failed");

            Assert.True(fromSocket.IsUnexpected);
            Assert.Equal(reset.Message, fromSocket.Reason);
            Assert.Equal("write failed: bad frame", withContext.Reason);
        }

        private (LogLevel Level, string Message)[] Lines() =>
            _logger.Entries.Where(e => e.Level >= LogLevel.Information).ToArray();

        // A connection that dies between select bucket and OnReady was logged as connected, so it must log its end.
        [Fact]
        public async Task DiesBeforeOnReady_StillLogsTheEnd()
        {
            var connection = CreateConnection();
            _stream.End();
            await _stream.Disposed.WaitAsync(Deadline);

            connection.OnReady(new KvReadyConnection(_logger, null, new HostEndpointWithPort("localhost", 11210),
                Bucket, _clock));

            var entry = Assert.Single(Lines());
            Assert.EndsWith(": closed by server", entry.Message);
        }

        // RFC 0087: a failed reauthentication is reported on the disconnect line, which then says whether TLS is used.
        [Fact]
        public void TlsConnection_TheLineSaysTls()
        {
            var connection = new Moq.Mock<IConnection>();
            connection.SetupGet(c => c.IsSecure).Returns(true);
            connection.SetupGet(c => c.LocalEndPoint).Returns(Local);
            connection.SetupGet(c => c.ContextId).Returns("ctx");
            var ready = new KvReadyConnection(_logger, null, new HostEndpointWithPort("localhost", 11207), Bucket,
                _clock);

            KvConnectLog.Ended(ready, connection.Object,
                KvConnectionEnding.Unexpected("reauthentication failed for JWT using OAUTHBEARER: AUTH_ERROR (0x20)"));

            var entry = Assert.Single(Lines());
            Assert.StartsWith($"KV connection to localhost:11207 (TLS) for bucket [{Bucket}], ", entry.Message);
        }

        private MultiplexingConnection ReadyConnection(string? bucket = Bucket, Redactor? redactor = null)
        {
            var connection = CreateConnection();
            connection.OnReady(new KvReadyConnection(_logger, redactor, new HostEndpointWithPort("localhost", 11210),
                bucket, _clock));
            return connection;
        }

        private MultiplexingConnection CreateConnection() =>
            // The fake clock also times the wait for operations in flight, so a close never ends by that timeout.
            new(_stream, 8, Local, new IPEndPoint(IPAddress.Loopback, 11210), NullLogger<MultiplexingConnection>.Instance,
                timeProvider: _clock);

        private static byte[] Response(OpCode opCode, ResponseStatus status)
        {
            var packet = new byte[HeaderOffsets.HeaderLength];
            packet[HeaderOffsets.Magic] = (byte) Magic.ClientResponse;
            packet[HeaderOffsets.Opcode] = (byte) opCode;
            packet[HeaderOffsets.Status] = (byte) ((ushort) status >> 8);
            packet[HeaderOffsets.Status + 1] = (byte) status;
            packet[HeaderOffsets.Opaque + 3] = 42;
            return packet;
        }

        private static byte[] ServerPush()
        {
            var packet = new byte[HeaderOffsets.HeaderLength];
            packet[HeaderOffsets.Magic] = (byte) Magic.ServerRequest;
            packet[HeaderOffsets.Opcode] = 0x01;
            return packet;
        }

        private sealed class ThrowingLogger : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => throw new IOException("log sink failed");
        }
    }
}
