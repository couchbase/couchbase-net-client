#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.Logging;
using Couchbase.Test.Common.Utils;
using Couchbase.UnitTests.Helpers;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Connections
{
    public class ConnectionFactoryTests : IDisposable
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan Interval = ConnectionFactory.ConnectAttemptInterval;
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

        private readonly SteppableClock _clock = new();
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ListLogger<MultiplexingConnection> _logger = new();
        private readonly ListLogger<SslConnection> _sslLogger = new();
        private readonly ClusterOptions _options = new() { KvConnectTimeout = ConnectTimeout, EnableTls = false };
        private CancellationToken? _tlsToken;

        public ConnectionFactoryTests()
        {
            _listener.Start();
        }

        public void Dispose() => _listener.Stop();

        private HostEndpointWithPort EndPoint => new("localhost", ((IPEndPoint)_listener.LocalEndpoint).Port);

        // The pool owns the connect deadline and passes it to the factory as a token. This plays that part on the
        // test clock.
        private PoolDeadlineToken PoolDeadline(TimeSpan timeout) => new(_clock, timeout);

        private sealed class PoolDeadlineToken : IDisposable
        {
            private readonly CancellationTokenSource _cts = new();
            private readonly ITimer _timer;

            public PoolDeadlineToken(TimeProvider clock, TimeSpan timeout) =>
                _timer = clock.CreateTimer(static s => Cancel((CancellationTokenSource)s!), _cts, timeout,
                    Timeout.InfiniteTimeSpan);

            // As the pool's deadline does: a callback that throws, such as a failed socket close, is swallowed.
            private static void Cancel(CancellationTokenSource cts)
            {
                try
                {
                    cts.Cancel();
                }
                catch
                {
                }
            }

            public CancellationToken Token => _cts.Token;

            public void Dispose()
            {
                _timer.Dispose();
                _cts.Dispose();
            }
        }

        [Fact]
        public void MaxKvConnectAttempts_DefaultsToFive()
        {
            Assert.Equal(5, new ClusterOptions().Experiments.MaxKvConnectAttempts);
        }

        // NCBC-4454. Once TCP connects, the factory records the local address and the ID that the connection sends
        // in HELLO, so a later failure in the attempt can name them.
        [Fact]
        public async Task HealthyNode_RecordsTheLocalAddressAndTheHelloId()
        {
            var factory = Factory();
            var attempt = new KvConnectAttempt(1, _clock);

            using var connection = await factory.CreateAndConnectAsync(EndPoint, attempt).WaitAsync(Deadline);
            using var accepted = await _listener.AcceptSocketAsync().WaitAsync(Deadline);

            Assert.Equal(KvConnectStage.Tcp, attempt.Stage);
            Assert.False(attempt.UsesTls);
            Assert.Equal(connection.LocalEndPoint, attempt.LocalEndPoint);
            Assert.Equal(connection.ConnectionId, attempt.ConnectionId);

            // The ID carries the SDK instance that made the connection, as HELLO sends it.
            Assert.Equal(_instanceId.FormatConnectionId(connection.ConnectionId), connection.ContextId);
            Assert.Equal(connection.ContextId, attempt.ContextId);
        }

        [Fact]
        public async Task HealthyNode_MakesOneTcpConnectionAndLeavesNoTimer()
        {
            var factory = Factory();

            using var connection = await factory.CreateAndConnectAsync(EndPoint, null).WaitAsync(Deadline);
            using var accepted = await _listener.AcceptSocketAsync().WaitAsync(Deadline);

            Assert.IsType<MultiplexingConnection>(connection);
            // NCBC-4454. The connection runs its in-flight cleanup loop on the factory's clock, so close it first: the
            // connect itself must leave no timer.
            Assert.Equal(1, _clock.LiveTimers);
            connection.Dispose();
            Assert.Equal(0, _clock.LiveTimers);
            _clock.Advance(ConnectTimeout);
            Assert.False(_listener.Pending());
            Assert.DoesNotContain(_logger.Messages, m => m.Contains("attempt"));
        }

        [Fact]
        public async Task SilentNode_StartsFiveAttemptsThenStopsAtTheDeadline()
        {
            using var deadline = PoolDeadline(ConnectTimeout);
            var factory = new ScriptedFactory(this);
            var connect = factory.CreateAndConnectAsync(EndPoint, null, deadline.Token);
            for (var attempt = 2; attempt <= 5; attempt++)
            {
                await StepToAttempt(factory, attempt);
            }

            _clock.Advance(ConnectTimeout - TimeSpan.FromTicks(Interval.Ticks * 4));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Deadline));
            deadline.Dispose();
            Assert.Equal(5, factory.Tokens.Count);
            Assert.All(factory.Tokens, token => Assert.True(token.IsCancellationRequested));
            // The pool's deadline and four stagger sleeps.
            Assert.Equal(5, _clock.TimersCreated);
            Assert.Equal(0, _clock.LiveTimers);
        }

        [Fact]
        public async Task MaxKvConnectAttempts_LimitsTheAttempts()
        {
            _options.Experiments.MaxKvConnectAttempts = 2;
            using var deadline = PoolDeadline(ConnectTimeout);
            var factory = new ScriptedFactory(this);
            var connect = factory.CreateAndConnectAsync(EndPoint, null, deadline.Token);
            await StepToAttempt(factory, 2);

            _clock.Advance(ConnectTimeout - Interval);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Deadline));
            Assert.Equal(2, factory.Tokens.Count);
            Assert.Equal(2, _clock.TimersCreated);
        }

        [Fact]
        public async Task ConnectTimeoutOfOneSecond_MakesOneAttempt()
        {
            _options.KvConnectTimeout = Interval;
            using var deadline = PoolDeadline(Interval);
            var factory = new ScriptedFactory(this);
            var connect = factory.CreateAndConnectAsync(EndPoint, null, deadline.Token);
            await factory.Started.WaitForAsync(1).WaitAsync(Deadline);

            _clock.Advance(Interval);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Deadline));
            Assert.Single(factory.Tokens);
            Assert.Equal(1, _clock.TimersCreated);
        }

        [Fact]
        public async Task SecondAttemptWins_UsesItAndLogsIt()
        {
            var factory = new ScriptedFactory(this) { Connects = attempt => attempt == 2 };
            var connect = factory.CreateAndConnectAsync(EndPoint, null);
            await StepToAttempt(factory, 2);

            using var connection = await connect.WaitAsync(Deadline);
            using var accepted = await _listener.AcceptSocketAsync().WaitAsync(Deadline);

            Assert.True(factory.Tokens[0].IsCancellationRequested);
            Assert.Contains(_logger.Messages, m => m.StartsWith("Starting KV connect attempt 2 to localhost"));
            Assert.Contains(_logger.Messages, m => m.StartsWith("KV connect attempt 2 to localhost connected first"));
            Assert.Single(_logger.Messages, m => m.StartsWith("Connecting to localhost"));
        }

        [Fact]
        public async Task SocketCloseThrowsAtTheDeadline_TheCallIsCancelled()
        {
            _options.KvConnectTimeout = Interval;
            using var deadline = PoolDeadline(Interval);
            var factory = new ScriptedFactory(this) { CloseThrows = true };
            var connect = factory.CreateAndConnectAsync(EndPoint, null, deadline.Token);
            await factory.Started.WaitForAsync(1).WaitAsync(Deadline);

            _clock.Advance(Interval);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Deadline));
        }

        [Fact]
        public async Task ConnectSocketWithACancelledToken_ThrowsCancel()
        {
            var factory = Factory();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                factory.ConnectSocketAsync((IPEndPoint)_listener.LocalEndpoint, cts.Token).WaitAsync(Deadline));
        }

        [Fact]
        public void ServiceProvider_BuildsTheFactoryWithItsTimeProvider()
        {
            var services = new ClusterOptions().BuildServiceProvider();

            Assert.IsType<ConnectionFactory>(services.GetService(typeof(IConnectionFactory)));
        }

        [Fact]
        public async Task CallerCancelsDuringTcp_ThrowsCancel()
        {
            using var cts = new CancellationTokenSource();
            var factory = new ScriptedFactory(this);
            var connect = factory.CreateAndConnectAsync(EndPoint, null, cts.Token);
            await StepToAttempt(factory, 2);

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Deadline));
            Assert.All(factory.Tokens, token => Assert.True(token.IsCancellationRequested));
            Assert.Equal(0, _clock.LiveTimers);
        }

        [Fact]
        public async Task RefusedConnect_FailsAtOnce()
        {
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _listener.Stop();
            var factory = Factory();

            var error = await Assert.ThrowsAsync<SocketException>(() =>
                factory.CreateAndConnectAsync(new HostEndpointWithPort("localhost", port), null).WaitAsync(Deadline));

            Assert.Equal(SocketError.ConnectionRefused, error.SocketErrorCode);
            Assert.Equal(0, _clock.LiveTimers);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TlsHandshakeHangs_EndsAtTheDeadlineAndClosesTheSocket(bool authenticatorIgnoresToken)
        {
            UseTls(authenticatorIgnoresToken);
            using var deadline = PoolDeadline(ConnectTimeout);
            var factory = Factory();
            var attempt = new KvConnectAttempt(1, _clock);
            var connect = factory.CreateAndConnectAsync(EndPoint, attempt, deadline.Token);
            using var accepted = await AcceptClientHello();

            _clock.Advance(ConnectTimeout);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Deadline));
            deadline.Dispose();
            await AssertClosedByPeer(accepted);
            if (authenticatorIgnoresToken)
            {
                Assert.True(_tlsToken!.Value.IsCancellationRequested);
            }
            Assert.Contains(_sslLogger.Messages, m => m.StartsWith("The TLS handshake with localhost was cancelled"));
            Assert.Equal(0, _clock.LiveTimers);
            // NCBC-4454. The attempt failed in stage tls, after TCP connected, so it has the local address and an ID.
            Assert.Equal(KvConnectStage.Tls, attempt.Stage);
            Assert.True(attempt.UsesTls);
            Assert.NotNull(attempt.LocalEndPoint);
            Assert.NotNull(attempt.ConnectionId);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CallerCancelsDuringTls_ThrowsCancelAndClosesTheSocket(bool authenticatorIgnoresToken)
        {
            UseTls(authenticatorIgnoresToken);
            using var cts = new CancellationTokenSource();
            var factory = Factory();
            var connect = factory.CreateAndConnectAsync(EndPoint, null, cts.Token);
            using var accepted = await AcceptClientHello();

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Deadline));
            await AssertClosedByPeer(accepted);
        }

        [Fact]
        public async Task TlsHandshakeFails_ClosesTheSocket()
        {
            UseTls(authenticatorIgnoresToken: false);
            var factory = Factory();
            var connect = factory.CreateAndConnectAsync(EndPoint, null);
            var accepted = await AcceptClientHello();

            // A peer that closes during the handshake fails it with an error that is not a timeout.
            accepted.Dispose();

            var error = await Record.ExceptionAsync(() => connect.WaitAsync(Deadline));
            Assert.NotNull(error);
            Assert.IsNotType<SocketException>(error);
            Assert.IsNotType<TimeoutException>(error);
            Assert.Equal(0, _clock.LiveTimers);
        }

        [Fact]
        public async Task AuthenticatorFails_ThrowsItsErrorAndClosesTheSocket()
        {
            _options.EnableTls = true;
            var authenticator = new Mock<IAuthenticator>();
            authenticator.Setup(a => a.AuthenticateSslStream(It.IsAny<SslStream>(), It.IsAny<string>(),
                    It.IsAny<ClusterOptions>(), It.IsAny<ICertificateValidationCallbackFactory>(),
                    It.IsAny<CancellationToken>(), It.IsAny<ILogger<object>?>()))
                .ThrowsAsync(new AuthenticationException("rejected"));
            _options.WithAuthenticator(authenticator.Object);
            var factory = Factory();

            await Assert.ThrowsAsync<AuthenticationException>(() =>
                factory.CreateAndConnectAsync(EndPoint, null).WaitAsync(Deadline));

            using var accepted = await _listener.AcceptSocketAsync().WaitAsync(Deadline);
            await AssertClosedByPeer(accepted);
            Assert.Equal(0, _clock.LiveTimers);
        }

        // NCBC-4338 (CBSE-23828). TlsSettings.KvCertificateValidationCallback decides the KV handshake on every target.
        // On the netstandard builds (net48 here) the handshake overload takes no callback, so before the fix the
        // callback was never called and the OS rejected this self-signed certificate.
        [Fact]
        public async Task TlsHandshake_UsesTheConfiguredKvCertificateCallback()
        {
            UseTls(authenticatorIgnoresToken: false);
            var invoked = false;
            _options.TlsSettings.KvCertificateValidationCallback = (_, _, _, _) =>
            {
                invoked = true;
                return true;
            };
            using var certificate = SelfSignedServerCertificate();
            var factory = new ConnectionFactory(_options, new LoopbackEndPoints(), _logger, _sslLogger,
                new Redactor(RedactionLevel.None),
                new CertificateValidationCallbackFactory(_options,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<CertificateValidationCallbackFactory>.Instance,
                    new Redactor(RedactionLevel.None)),
                _clock, _instanceId);

            var connect = factory.CreateAndConnectAsync(EndPoint, null);
            using var accepted = await _listener.AcceptSocketAsync().WaitAsync(Deadline);
            using var server = new SslStream(new NetworkStream(accepted, ownsSocket: false));
            await server.AuthenticateAsServerAsync(certificate, false, _options.TlsSettings.EnabledSslProtocols, false)
                .WaitAsync(Deadline);
            using var connection = await connect.WaitAsync(Deadline);

            Assert.True(connection.IsSecure);
            Assert.True(invoked, "The KV certificate validation callback was not called.");
        }

#if NET7_0_OR_GREATER
        // NCBC-4454. RFC 0087: the connected line has the TLS protocol version and the cipher suite that the
        // handshake negotiated.
        [Fact]
        public async Task TlsHandshake_RecordsTheProtocolAndTheCipherSuite()
        {
            UseTls(authenticatorIgnoresToken: false);
            using var certificate = Couchbase.UnitTests.Core.IO.Authentication.X509.Helpers.TlsTestPki
                .CreateServerLeaf("localhost", "localhost");
            var factory = Factory();
            var attempt = new KvConnectAttempt(1, _clock);

            var connect = factory.CreateAndConnectAsync(EndPoint, attempt);
            using var accepted = await _listener.AcceptSocketAsync().WaitAsync(Deadline);
            using var server = new SslStream(new NetworkStream(accepted, ownsSocket: false));
            await server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }).WaitAsync(Deadline);
            using var connection = await connect.WaitAsync(Deadline);

            Assert.True(connection.IsSecure);
            Assert.Equal($"{KvConnectAttempt.ProtocolName(server.SslProtocol)}, {server.NegotiatedCipherSuite}",
                attempt.TlsDetail);
            Assert.StartsWith("TLSv1.", attempt.TlsDetail);
        }
#endif

        // TlsTestPki is .NET 7+ only; this runs on every target, including net48.
        private static X509Certificate2 SelfSignedServerCertificate()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            // Re-import from PFX so that SChannel (Windows) has a usable private key for the server side.
            var pfx = ephemeral.Export(X509ContentType.Pfx);
#if NET9_0_OR_GREATER
            return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
#else
            return new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.Exportable);
#endif
        }

        private ConnectionFactory Factory() => new(_options, new LoopbackEndPoints(), _logger, _sslLogger,
            new Redactor(RedactionLevel.None), CallbackFactory(), _clock, _instanceId);

        private readonly Couchbase.Core.SdkInstanceId _instanceId = new(0x00000f0c1a2b3c4d);

        private static ICertificateValidationCallbackFactory CallbackFactory()
        {
            var callbacks = new Mock<ICertificateValidationCallbackFactory>();
            callbacks.Setup(f => f.CreateForKv()).Returns((_, _, _, _) => true);
            return callbacks.Object;
        }

        private void UseTls(bool authenticatorIgnoresToken)
        {
            _options.EnableTls = true;
            if (!authenticatorIgnoresToken)
            {
                _options.WithAuthenticator(new PasswordAuthenticator("user", "password"));
                return;
            }

            // The authenticator of netstandard2.0 and net48 ignores the token, so only closing the socket ends it.
            var authenticator = new Mock<IAuthenticator>();
            authenticator.Setup(a => a.AuthenticateSslStream(It.IsAny<SslStream>(), It.IsAny<string>(),
                    It.IsAny<ClusterOptions>(), It.IsAny<ICertificateValidationCallbackFactory>(),
                    It.IsAny<CancellationToken>(), It.IsAny<ILogger<object>?>()))
                .Returns((SslStream stream, string host, ClusterOptions _, ICertificateValidationCallbackFactory _,
                    CancellationToken token, ILogger<object>? _) =>
                {
                    _tlsToken = token;
                    return stream.AuthenticateAsClientAsync(host);
                });
            _options.WithAuthenticator(authenticator.Object);
        }

        /// <summary>
        /// Accepts the client and reads the start of its TLS hello, so the handshake is pending.
        /// </summary>
        private async Task<Socket> AcceptClientHello()
        {
            var accepted = await _listener.AcceptSocketAsync().WaitAsync(Deadline);
            var buffer = new byte[1];
            var read = await accepted.ReceiveAsync(new ArraySegment<byte>(buffer), SocketFlags.None).WaitAsync(Deadline);
            Assert.Equal(1, read);
            Assert.Equal(0x16, buffer[0]);
            return accepted;
        }

        private static async Task AssertClosedByPeer(Socket accepted)
        {
            var buffer = new byte[4096];
            while (true)
            {
                int read;
                try
                {
                    read = await accepted.ReceiveAsync(new ArraySegment<byte>(buffer), SocketFlags.None)
                        .WaitAsync(Deadline);
                }
                catch (SocketException)
                {
                    return;
                }

                if (read == 0)
                {
                    return;
                }
            }
        }

        private async Task StepToAttempt(ScriptedFactory factory, int attempt)
        {
            await _clock.WaitForSleepAsync(Interval).WaitAsync(Deadline);
            Assert.Equal(attempt - 1, factory.Tokens.Count);
            _clock.Advance(Interval);
            await factory.Started.WaitForAsync(attempt).WaitAsync(Deadline);
        }

        /// <summary>
        /// Scripts the TCP stage. An attempt stays silent until its token ends, unless <see cref="Connects"/> says
        /// it makes a real connect.
        /// </summary>
        private sealed class ScriptedFactory : ConnectionFactory
        {
            private readonly object _lock = new();
            private readonly List<CancellationToken> _tokens = new();

            public ScriptedFactory(ConnectionFactoryTests test)
                : base(test._options, new LoopbackEndPoints(), test._logger, test._sslLogger,
                    new Redactor(RedactionLevel.None), CallbackFactory(), test._clock, test._instanceId)
            {
            }

            public Func<int, bool> Connects { get; init; } = static _ => false;
            public bool CloseThrows { get; init; }
            public AsyncCounter Started { get; } = new();

            public IReadOnlyList<CancellationToken> Tokens
            {
                get
                {
                    lock (_lock)
                    {
                        return _tokens.ToList();
                    }
                }
            }

            internal override Task<Socket> ConnectSocketAsync(IPEndPoint endPoint, CancellationToken cancellationToken)
            {
                int attempt;
                lock (_lock)
                {
                    _tokens.Add(cancellationToken);
                    attempt = _tokens.Count;
                }

                Task<Socket> task;
                if (Connects(attempt))
                {
                    task = base.ConnectSocketAsync(endPoint, cancellationToken);
                }
                else
                {
                    var silent = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously);
                    cancellationToken.Register(static s => ((TaskCompletionSource<Socket>)s!).TrySetCanceled(), silent);
                    if (CloseThrows)
                    {
                        cancellationToken.Register(static () => throw new ObjectDisposedException("close"));
                    }

                    task = silent.Task;
                }

                Started.Increment();
                return task;
            }
        }

        private sealed class LoopbackEndPoints : IIpEndPointService
        {
            public ValueTask<IPEndPoint?> GetIpEndPointAsync(string hostNameOrIpAddress, int port,
                CancellationToken cancellationToken = default) =>
                new(new IPEndPoint(IPAddress.Loopback, port));
        }
    }
}
