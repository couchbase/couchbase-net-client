#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Connections.Channels;
using Couchbase.Core.IO.Connections.DataFlow;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;
using static Couchbase.UnitTests.Core.ClusterContextTestHelpers;

namespace Couchbase.UnitTests.Core.IO.Connections
{
    // NCBC-4454. RFC 0087 KV connections: one line for each connect attempt, connected (INFO) or failed (WARN, or
    // DEBUG when the node does not host the bucket), with the stage, the category and the attempt number. An attempt
    // the SDK abandons is not logged.
    public class KvConnectLogTests
    {
        private const string Bucket = "travel-sample";
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
        private static readonly IPEndPoint Local = new(IPAddress.Parse("10.0.1.5"), 53170);
        private const ulong ConnectionId = 0xA4FD;

        private readonly HostEndpointWithPort _endPoint = new("localhost", 11210);
        private readonly FakeTimeProvider _clock = new();
        private readonly CapturingLogger _logger = new();
        private readonly Mock<IConnection> _connection = new();

        private static string Id => "00000f0c1a2b3c4d/000000000000a4fd";

        private readonly PeriodicStatsCollector _stats = new(new FakeTimeProvider());

        public KvConnectLogTests()
        {
            _connection.SetupGet(c => c.LocalEndPoint).Returns(Local);
            _connection.SetupGet(c => c.ContextId).Returns(Id);
        }

        [Fact]
        public async Task Connected_LogsOneInfoLineWithTheFacts()
        {
            var pool = Pool(bucket: Bucket);

            await AssertCompleted(pool.InitializeAsync());

            var entry = Assert.Single(_logger.Entries, e => e.Level >= LogLevel.Information);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Equal(
                $"Connected to KV localhost:11210 (no TLS) for bucket [{Bucket}], local 10.0.1.5:53170, id {Id}, attempt 1 in 38ms",
                entry.Message);

            // The connection logs its own end, so it gets what it needs from the pool.
            _connection.Verify(c => c.OnReady(It.Is<KvReadyConnection>(r =>
                r.BucketName == Bucket && r.EndPoint.Equals(_endPoint) && r.Logger == _logger)), Times.Once);
        }

        // RFC 0087 periodic stats: connect successes, and failures by category. An abandoned attempt is neither.
        [Fact]
        public async Task Connected_IsCountedInThePeriodicStats_AndTheConnectionCountsItsEnd()
        {
            var pool = Pool(bucket: Bucket);

            await AssertCompleted(pool.InitializeAsync());

            Assert.Equal(1, _stats.Collect().Services[0].ConnectOk);
            _connection.Verify(c => c.OnReady(It.Is<KvReadyConnection>(r => r.Stats == _stats)), Times.Once);
        }

        [Theory]
        [InlineData(Failure.TcpRefused, (int) KvConnectFailureCategory.ConnectionRefused)]
        [InlineData(Failure.Auth, (int) KvConnectFailureCategory.AuthenticationFailure)]
        public async Task Failed_IsCountedInThePeriodicStatsByCategory(Failure failure, int category)
        {
            var expected = (KvConnectFailureCategory) category;
            var pool = Pool(bucket: Bucket, failure: failure);

            var initialize = AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => initialize);

            var kv = _stats.Collect().Services[0];
            Assert.Equal(0, kv.ConnectOk);
            Assert.Equal(1, Assert.Single(kv.ConnectFailures, f => f.Key == expected).Value);
        }

        // The count has the category of the log line, also when the error that ended the connection gives it.
        [Fact]
        public async Task Failed_ByTheConnectionsOwnError_IsCountedAsLogged()
        {
            _connection.SetupGet(c => c.Ending).Returns(KvConnectionEnding.Error(new IOException("decrypt failed",
                new System.Security.Cryptography.CryptographicException("tlsv1 alert unknown ca"))));
            var pool = Pool(bucket: Bucket, failure: Failure.Hello, onTcpConnected: attempt => attempt.UsesTls = true);

            var initialize = AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => initialize);

            Assert.Contains("TlsFailure", Assert.Single(_logger.Entries, e => e.Level == LogLevel.Warning).Message);
            Assert.Equal(KvConnectFailureCategory.TlsFailure,
                Assert.Single(_stats.Collect().Services[0].ConnectFailures).Key);
        }

        [Fact]
        public async Task CallerCancels_IsNotCountedInThePeriodicStats()
        {
            using var cts = new CancellationTokenSource();
            var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pool = Pool(bucket: Bucket, initialize: (_, token) =>
            {
                reached.TrySetResult(true);
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            });

            var connect = pool.InitializeAsync(cts.Token);
            await reached.Task.WaitAsync(Deadline);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Deadline));

            Assert.False(_stats.Collect().Services[0].HasActivity);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Ended_IsCountedInThePeriodicStats(bool unexpected)
        {
            var ready = new KvReadyConnection(_logger, null, _endPoint, Bucket, _clock, _stats);

            KvConnectLog.Ended(ready, _connection.Object,
                unexpected ? KvConnectionEnding.ClosedByServer : KvConnectionEnding.BucketClosed);

            var kv = _stats.Collect().Services[0];
            Assert.Equal(unexpected ? 1 : 0, kv.DisconnectUnexpected);
            Assert.Equal(unexpected ? 0 : 1, kv.DisconnectClosed);
        }

        // RFC 0087: with TLS, the line has the protocol version and the cipher suite, where the TLS library gives them.
        [Theory]
        [InlineData("TLSv1.3, TLS_AES_256_GCM_SHA384", "(TLSv1.3, TLS_AES_256_GCM_SHA384)")]
        [InlineData(null, "(TLS)")]
        public async Task Connected_Tls_GivesTheProtocolAndTheCipherSuite(string? detail, string expected)
        {
            _connection.SetupGet(c => c.IsSecure).Returns(true);
            var pool = Pool(bucket: Bucket, onTcpConnected: attempt =>
            {
                attempt.UsesTls = true;
                attempt.TlsDetail = detail;
            });

            await AssertCompleted(pool.InitializeAsync());

            var entry = Assert.Single(_logger.Entries, e => e.Level >= LogLevel.Information);
            Assert.StartsWith($"Connected to KV localhost:11210 {expected} for bucket [{Bucket}], ", entry.Message);
        }

        // A connection to the cluster (GCCCP) selects no bucket, so the line names none.
        [Fact]
        public async Task Connected_NoBucket_NamesNone()
        {
            var pool = Pool(bucket: null);

            await AssertCompleted(pool.InitializeAsync());

            var entry = Assert.Single(_logger.Entries, e => e.Level >= LogLevel.Information);
            Assert.Equal($"Connected to KV localhost:11210 (no TLS), local 10.0.1.5:53170, id {Id}, attempt 1 in 38ms",
                entry.Message);
        }

        public enum Failure
        {
            TcpRefused,
            TlsHandshake,
            Hello,
            Auth,
            BucketNoAccess
        }

        [Theory]
        [InlineData(Failure.TcpRefused, "at stage tcp: ConnectionRefused (")]
        [InlineData(Failure.TlsHandshake, "at stage tls: TlsFailure (handshake failed)")]
        [InlineData(Failure.Hello, "at stage hello: Other (HELLO failed)")]
        [InlineData(Failure.Auth, "at stage auth: AuthenticationFailure (AUTH_ERROR)")]
        [InlineData(Failure.BucketNoAccess, "at stage select_bucket: BucketNotAccessible (NO_ACCESS)")]
        public async Task Failed_LogsOneWarningWithTheStageAndTheCategory(Failure failure, string expected)
        {
            var pool = Pool(bucket: Bucket, failure: failure);

            var initialize = AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => initialize);

            var entry = Assert.Single(_logger.Entries, e => e.Level >= LogLevel.Information);
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.StartsWith($"Failed to connect to KV localhost:11210 (no TLS) for bucket [{Bucket}], ", entry.Message);
            Assert.Contains("attempt 1 after 38ms, " + expected, entry.Message);

            // After TCP connected, the line has the local address and the ID, to match the server's logs.
            var connected = failure != Failure.TcpRefused;
            Assert.Equal(connected, entry.Message.Contains($"local 10.0.1.5:53170, id {Id}, "));

            // A connection that never became ready has no end line.
            _connection.Verify(c => c.OnReady(It.IsAny<KvReadyConnection>()), Times.Never);
        }

        // RFC 0087: an authentication failure gives the identity, the mechanism, the status and the server's ref,
        // with the username redacted as user data.
        [Fact]
        public async Task Failed_ServerRejectsTheCredentials_GivesTheAuthenticationFacts()
        {
            var pool = Pool(bucket: Bucket, redactor: new Redactor(RedactionLevel.Full), initialize: (attempt, _) =>
            {
                attempt.Stage = KvConnectStage.Auth;
                return Task.FromException(new Couchbase.Core.IO.Authentication.SaslAuthenticationFailedException(
                    "Cannot authenticate the user.", "app-user", "PLAIN", Couchbase.Core.IO.Operations.ResponseStatus.AuthenticationError,
                    "{\"error\":{\"ref\":\"3b1f8e2a\"}}"));
            });

            var initialize = AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAnyAsync<AuthenticationFailureException>(() => initialize);

            var entry = Assert.Single(_logger.Entries, e => e.Level >= LogLevel.Information);
            Assert.EndsWith(
                "at stage auth: AuthenticationFailure (user [<ud>app-user</ud>] using PLAIN: AUTH_ERROR (0x20), server ref 3b1f8e2a)",
                entry.Message);
        }

        // Select bucket NOT_FOUND: the node does not host the bucket. Expected at bootstrap, so DEBUG.
        [Fact]
        public async Task Failed_BucketNotOnNode_LogsAtDebug()
        {
            var pool = Pool(bucket: Bucket, selectBucketError: new Couchbase.Management.Buckets.BucketNotFoundException(Bucket));

            var initialize = AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => initialize);

            Assert.DoesNotContain(_logger.Entries, e => e.Level >= LogLevel.Information);
            var entry = Assert.Single(_logger.Entries, e => e.Message.StartsWith("Failed to connect"));
            Assert.Equal(LogLevel.Debug, entry.Level);
            Assert.Contains("at stage select_bucket: BucketNotOnNode (", entry.Message);
        }

        // Every stage that times out is ConnectTimeout. The stage says where.
        [Fact]
        public async Task Failed_DeadlineInHello_IsAConnectTimeoutAtStageHello()
        {
            var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pool = Pool(bucket: Bucket, initialize: (_, token) =>
            {
                reached.TrySetResult(true);
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            });

            var connect = pool.InitializeAsync();
            await reached.Task.WaitAsync(Deadline);
            _clock.Advance(ConnectTimeout);

            var error = await Assert.ThrowsAsync<SocketException>(() => connect.WaitAsync(Deadline));
            Assert.Equal(SocketError.TimedOut, error.SocketErrorCode);
            var entry = Assert.Single(_logger.Entries, e => e.Level >= LogLevel.Information);
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.EndsWith("at stage hello: ConnectTimeout (connect timed out after 10000ms)", entry.Message);
        }

        // An attempt that the SDK abandons, for example at shutdown, is neither connected nor failed.
        [Fact]
        public async Task CallerCancels_LogsNoFailure()
        {
            using var cts = new CancellationTokenSource();
            var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pool = Pool(bucket: Bucket, initialize: (_, token) =>
            {
                reached.TrySetResult(true);
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            });

            var connect = pool.InitializeAsync(cts.Token);
            await reached.Task.WaitAsync(Deadline);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Deadline));
            Assert.DoesNotContain(_logger.Entries, e => e.Level >= LogLevel.Information);
        }

        // A pool opens its first connections together, so they are one round and each is attempt 1.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ParallelConnects_ShareTheAttemptNumber(bool channel)
        {
            var initializer = new Mock<IConnectionInitializer>();
            initializer.SetupGet(m => m.EndPoint).Returns(_endPoint);
            initializer
                .Setup(m => m.InitializeConnectionAsync(It.IsAny<IConnection>(), It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var factory = new Mock<IConnectionFactory>();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = 0;
            factory
                .Setup(m => m.CreateAndConnectAsync(_endPoint, It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    // No connect ends before both have started.
                    if (Interlocked.Increment(ref starts) == 2)
                    {
                        release.TrySetResult(true);
                    }

                    await release.Task.ConfigureAwait(false);
                    return new Mock<IConnection>().Object;
                });
            var scaleController = new Mock<IConnectionPoolScaleController>();
            var redactor = new Redactor(RedactionLevel.None);
            var bothConnected = new CountdownEvent(2);
            var lines = new ConcurrentQueue<string>();
            void OnLine(string message)
            {
                if (message.StartsWith("Connected to KV"))
                {
                    lines.Enqueue(message);
                    bothConnected.Signal();
                }
            }

            using IConnectionPool pool = channel
                ? new ChannelConnectionPool(initializer.Object, factory.Object, scaleController.Object, redactor,
                    new CallbackLogger<ChannelConnectionPool>(OnLine), _clock, 1024, Bucket) { MinimumSize = 2, MaximumSize = 2 }
                : new DataFlowConnectionPool(initializer.Object, factory.Object, scaleController.Object, redactor,
                    new CallbackLogger<DataFlowConnectionPool>(OnLine), 1024, Bucket) { MinimumSize = 2, MaximumSize = 2 };

            await pool.InitializeAsync().WaitAsync(Deadline);
            // The channel pool is ready at its first connection, so the second can still be on its way.
            Assert.True(bothConnected.Wait(Deadline));

            Assert.All(lines, line => Assert.Contains("attempt 1 in", line));
        }

        // The attempt number counts the failed rounds since the pool last connected.
        [Fact]
        public async Task AttemptNumber_CountsTheFailuresSinceTheLastConnect()
        {
            var failures = 2;
            var pool = Pool(bucket: Bucket, initialize: (_, _) =>
                Interlocked.Decrement(ref failures) >= 0
                    ? Task.FromException(new InvalidOperationException("HELLO failed"))
                    : Task.CompletedTask);

            var first = AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => first);
            var second = AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => second);
            await AssertCompleted(pool.InitializeAsync());

            var lines = _logger.Entries.Where(e => e.Level >= LogLevel.Information).Select(e => e.Message).ToList();
            Assert.Equal(3, lines.Count);
            Assert.Contains("attempt 1 after", lines[0]);
            Assert.Contains("attempt 2 after", lines[1]);
            Assert.Contains("attempt 3 in", lines[2]);
        }

        // Addresses are system data and the bucket is metadata, so redaction tags them.
        [Fact]
        public async Task Redaction_TagsTheAddressesAndTheBucket()
        {
            var pool = Pool(bucket: Bucket, redactor: new Redactor(RedactionLevel.Full));

            await AssertCompleted(pool.InitializeAsync());

            var entry = Assert.Single(_logger.Entries, e => e.Level >= LogLevel.Information);
            Assert.StartsWith(
                $"Connected to KV <sd>localhost:11210</sd> (no TLS) for bucket [<md>{Bucket}</md>], local <sd>10.0.1.5:53170</sd>, ",
                entry.Message);
        }

        // RFC 0087: a rejected server certificate gives the reason, which the TLS library's error does not.
        [Fact]
        public async Task Failed_CertificateRejected_GivesTheReason()
        {
            var pool = Pool(bucket: Bucket, failure: Failure.TlsHandshake,
                onTcpConnected: attempt => attempt.TlsRejectReason = "the server certificate does not match the target host");

            var initialize = AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => initialize);

            var entry = Assert.Single(_logger.Entries, e => e.Level >= LogLevel.Information);
            Assert.EndsWith("at stage tls: TlsFailure (the server certificate does not match the target host)",
                entry.Message);
        }

        // RFC 0087: a TLS 1.3 client certificate rejected at the HELLO read is tested with a real connection and the
        // real HELLO path in KvConnectionInitializerTests, as only the closed connection's error has the alert.

        // In TLS 1.2 the same rejection fails the handshake. The line gives the alert, not "see inner exception".
        [Fact]
        public async Task Failed_TlsHandshake_GivesTheInnermostReason()
        {
            var pool = Pool(bucket: Bucket, onTcpConnected: attempt => attempt.UsesTls = true,
                initialize: (attempt, _) =>
                {
                    attempt.Stage = KvConnectStage.Tls;
                    return Task.FromException(new AuthenticationException("Authentication failed, see inner exception.",
                        new Exception("SSL Handshake failed with OpenSSL error - SSL_ERROR_SSL.",
                            new System.Security.Cryptography.CryptographicException(
                                "error:0A000418:SSL routines::tlsv1 alert unknown ca"))));
                });

            var initialize = AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => initialize);

            var entry = Assert.Single(_logger.Entries, e => e.Level >= LogLevel.Information);
            Assert.EndsWith("at stage tls: TlsFailure (error:0A000418:SSL routines::tlsv1 alert unknown ca)",
                entry.Message);
        }

        // The SDK's own error messages can name the host, so the error text redacts it as system data.
        [Fact]
        public async Task Redaction_TagsTheHostInTheErrorText()
        {
            var pool = Pool(bucket: Bucket, redactor: new Redactor(RedactionLevel.Full), initialize: (_, _) =>
                Task.FromException(new AuthenticationException(
                    "The SSL/TLS connection could not be authenticated on [localhost].")));

            var initialize = AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => initialize);

            var entry = Assert.Single(_logger.Entries, e => e.Level >= LogLevel.Information);
            Assert.EndsWith("(The SSL/TLS connection could not be authenticated on [<sd>localhost</sd>].)",
                entry.Message);
        }

        // Logging must never affect the connection: a logger that throws must not stop the dispose of a connection
        // that failed, nor hide the error.
        [Fact]
        public async Task LoggerThrows_AFailedConnectStillDisposesTheConnection()
        {
            _logger.ThrowsAtAnyLevel = true;
            var pool = Pool(bucket: Bucket, failure: Failure.Hello);

            var initialize = AssertCompleted(pool.InitializeAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => initialize);

            _connection.Verify(c => c.Dispose(), Times.Once);
        }

        // RFC 0087: disposing the pool gives the reason for each close, recorded before the connection closes.
        [Fact]
        public async Task Dispose_RecordsTheReasonBeforeTheClose()
        {
            var calls = new System.Collections.Generic.List<string>();
            _connection.Setup(c => c.SetEnding(It.IsAny<KvConnectionEnding>()))
                .Callback((KvConnectionEnding e) => calls.Add(e.Reason));
            _connection.Setup(c => c.Dispose()).Callback(() => calls.Add("dispose"));
            var pool = Pool(bucket: Bucket);
            await AssertCompleted(pool.InitializeAsync());

            pool.Dispose(KvConnectionEnding.BucketClosed);

            Assert.Equal(new[] { "the bucket was closed", "dispose" }, calls);
        }

        // Logging a connection event must never affect the connection.
        [Fact]
        public async Task LoggerThrows_TheConnectStillSucceeds()
        {
            _logger.Throws = true;
            var pool = Pool(bucket: Bucket);

            await AssertCompleted(pool.InitializeAsync());

            Assert.Equal(1, pool.Size);
        }

        private SingleConnectionPool Pool(string? bucket, Failure? failure = null,
            Func<KvConnectAttempt, CancellationToken, Task>? initialize = null, Exception? selectBucketError = null,
            Redactor? redactor = null, Action<KvConnectAttempt>? onTcpConnected = null)
        {
            var factory = new Mock<IConnectionFactory>();
            factory
                .Setup(m => m.CreateAndConnectAsync(_endPoint, It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
                .Returns((HostEndpointWithPort _, KvConnectAttempt attempt, CancellationToken _) =>
                {
                    _clock.Advance(TimeSpan.FromMilliseconds(38));
                    if (failure == Failure.TcpRefused)
                    {
                        return Task.FromException<IConnection>(new SocketException((int)SocketError.ConnectionRefused));
                    }

                    attempt.TcpConnected(Local, ConnectionId, Id);
                    onTcpConnected?.Invoke(attempt);
                    if (failure == Failure.TlsHandshake)
                    {
                        attempt.Stage = KvConnectStage.Tls;
                        return Task.FromException<IConnection>(new AuthenticationException("handshake failed"));
                    }

                    return Task.FromResult(_connection.Object);
                });

            var initializer = new Mock<IConnectionInitializer>();
            initializer.SetupGet(m => m.EndPoint).Returns(_endPoint);
            initializer
                .Setup(m => m.InitializeConnectionAsync(It.IsAny<IConnection>(), It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
                .Returns((IConnection _, KvConnectAttempt attempt, CancellationToken token) =>
                {
                    if (initialize is not null)
                    {
                        return initialize(attempt, token);
                    }

                    switch (failure)
                    {
                        case Failure.Hello:
                            return Task.FromException(new InvalidOperationException("HELLO failed"));
                        case Failure.Auth:
                            attempt.Stage = KvConnectStage.Auth;
                            return Task.FromException(new AuthenticationFailureException("AUTH_ERROR"));
                        default:
                            return Task.CompletedTask;
                    }
                });
            initializer
                .Setup(m => m.SelectBucketAsync(It.IsAny<IConnection>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(() => selectBucketError is not null ? Task.FromException(selectBucketError)
                    : failure == Failure.BucketNoAccess ? Task.FromException(new AuthenticationFailureException("NO_ACCESS"))
                    : Task.CompletedTask);

            return new SingleConnectionPool(initializer.Object, factory.Object, _logger, bucket)
            {
                ConnectTimeout = ConnectTimeout,
                ConnectClock = _clock,
                ConnectRedactor = redactor,
                ConnectStats = _stats
            };
        }

        private sealed class CallbackLogger<T>(Action<string> onLine) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => onLine(formatter(state, exception));
        }

        private sealed class CapturingLogger : ILogger<IConnectionPool>
        {
            private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

            public bool Throws { get; set; }

            // Throw at every level, DEBUG too.
            public bool ThrowsAtAnyLevel { get; set; }

            public (LogLevel Level, string Message)[] Entries => _entries.ToArray();

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (ThrowsAtAnyLevel || (Throws && logLevel >= LogLevel.Information))
                {
                    throw new IOException("log sink failed");
                }

                _entries.Enqueue((logLevel, formatter(state, exception)));
            }
        }
    }
}
