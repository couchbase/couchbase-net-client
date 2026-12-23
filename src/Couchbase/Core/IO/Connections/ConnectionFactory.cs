using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.IO.Connections
{
    /// <summary>
    ///     Default implementation for <see cref="IConnectionFactory" />.
    /// </summary>
    internal partial class ConnectionFactory : IConnectionFactory
    {
        internal static readonly TimeSpan ConnectAttemptInterval = TimeSpan.FromSeconds(1);

        private readonly ClusterOptions _clusterOptions;
        private readonly IIpEndPointService _ipEndPointService;
        private readonly ILogger<MultiplexingConnection> _multiplexLogger;
        private readonly ILogger<SslConnection> _sslLogger;
        private readonly Redactor _redactor;
        private readonly ICertificateValidationCallbackFactory _callbackFactory;
        private readonly TimeProvider _timeProvider;
        private readonly SdkInstanceId _instanceId;

        public ConnectionFactory(ClusterOptions clusterOptions,
            IIpEndPointService ipEndPointService,
            ILogger<MultiplexingConnection> multiplexLogger,
            ILogger<SslConnection> sslLogger,
            Redactor redactor,
            ICertificateValidationCallbackFactory callbackFactory,
            TimeProvider timeProvider,
            SdkInstanceId instanceId)
        {
            _clusterOptions = clusterOptions ?? throw new ArgumentNullException(nameof(clusterOptions));
            _ipEndPointService = ipEndPointService ?? throw new ArgumentNullException(nameof(ipEndPointService));
            _multiplexLogger = multiplexLogger ?? throw new ArgumentNullException(nameof(multiplexLogger));
            _sslLogger = sslLogger ?? throw new ArgumentNullException(nameof(sslLogger));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
            _callbackFactory = callbackFactory ?? throw new ArgumentNullException(nameof(callbackFactory));
            _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            _instanceId = instanceId ?? throw new ArgumentNullException(nameof(instanceId));
        }

        /// <inheritdoc />
        public async Task<IConnection> CreateAndConnectAsync(HostEndpointWithPort hostEndpoint,
            KvConnectAttempt? connectAttempt, CancellationToken cancellationToken = default)
        {
            if (connectAttempt is not null)
            {
                connectAttempt.UsesTls = _clusterOptions.EffectiveEnableTls;
                connectAttempt.Stage = KvConnectStage.Tcp;
            }

            var endPoint = await _ipEndPointService.GetIpEndPointAsync(hostEndpoint.Host, hostEndpoint.Port, cancellationToken)
                .ConfigureAwait(false);
            if (endPoint is null)
            {
                throw new ConnectException($"Unable to resolve host '{hostEndpoint}'.");
            }

            // The resolved address is otherwise unlogged on .NET Core and later, so a connect
            // failure cannot be attributed to an address after the fact.
            _multiplexLogger.LogDebug("Connecting to {Host} at {Address}.",
                _redactor.SystemData(hostEndpoint.Host), _redactor.SystemData(endPoint));

            // The caller's token carries the deadline: the pool bounds the whole connect, from here to select
            // bucket, with one KvConnectTimeout, and reports a timeout.
            var token = cancellationToken;
            var start = _timeProvider.GetTimestamp();

            Socket socket;
            int attempt;
            try
            {
                (socket, attempt) = await StaggeredConnect.RunAsync(
                        static (s, attempt, token) => s.Factory.StartAttempt(s.EndPoint, s.Host, s.Start, attempt, token),
                        (Factory: this, EndPoint: endPoint, Host: hostEndpoint.Host, Start: start),
                        MaxConnectAttempts(), ConnectAttemptInterval, _timeProvider, token)
                    .ConfigureAwait(false);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }

            SslStream? sslStream = null;
            try
            {
                if (attempt > 1)
                {
                    LogAttemptWon(_multiplexLogger, attempt, _redactor.SystemData(hostEndpoint.Host),
                        _timeProvider.GetElapsedTime(start));
                }

                SetKeepAlives(socket, endPoint);

                // Made now, not with the connection, so that a failure in the TLS handshake has an ID to log.
                var connectionId = ConnectionIdProvider.GetRandomLong();
                connectAttempt?.TcpConnected(socket.LocalEndPoint, connectionId, _instanceId.FormatConnectionId(connectionId));

                if (!_clusterOptions.EffectiveEnableTls)
                {
                    return new MultiplexingConnection(socket, _clusterOptions.Tuning.MaximumInFlightOperationsPerConnection, _multiplexLogger, hostEndpoint.Host, connectionId, _instanceId, _timeProvider);
                }

                if (connectAttempt is not null)
                {
                    connectAttempt.Stage = KvConnectStage.Tls;
                }

                var authenticator = _clusterOptions.GetEffectiveAuthenticator();

                //The endpoint we are connecting to
                var targetHost = _clusterOptions.ForceIpAsTargetHost
                    ? endPoint.Address.ToString()
                    : hostEndpoint.Host;

                sslStream = CreateKvSslStream(new NetworkStream(socket, true), _callbackFactory, authenticator);

                // Closing the socket ends a pending handshake on every target. Some authenticators ignore the token.
                var closeOnCancel = token.Register(static s => ((Socket)s!).Dispose(), socket);
                try
                {
                    await authenticator.AuthenticateSslStream(sslStream, targetHost, _clusterOptions, _callbackFactory, token, _sslLogger).ConfigureAwait(false);
                }
                finally
                {
                    closeOnCancel.Dispose();
                }

                // The socket may have closed just as the handshake finished.
                token.ThrowIfCancellationRequested();

                var isSecure = sslStream.IsAuthenticated && sslStream.IsSigned && sslStream.IsEncrypted;
                _sslLogger.LogDebug("IsAuthenticated {0} on {1}", sslStream.IsAuthenticated, _redactor.SystemData(targetHost));
                _sslLogger.LogDebug("IsSigned {0} on {1}", sslStream.IsSigned, _redactor.SystemData(targetHost));
                _sslLogger.LogDebug("IsEncrypted {0} on {1}", sslStream.IsEncrypted, _redactor.SystemData(targetHost));

                //punt if we cannot successfully authenticate
                if (!isSecure) throw new AuthenticationException($"The SSL/TLS connection could not be authenticated on [{targetHost}].");

                connectAttempt?.TlsNegotiated(sslStream);

                return new SslConnection(sslStream, _clusterOptions.Tuning.MaximumInFlightOperationsPerConnection,
                    socket.LocalEndPoint!, socket.RemoteEndPoint!, _sslLogger, _multiplexLogger, hostEndpoint.Host,
                    connectionId, _instanceId, _timeProvider);
            }
            catch (Exception)
            {
                if (sslStream is not null && connectAttempt is not null)
                {
                    connectAttempt.TlsRejectReason = TlsRejection.Take(sslStream);
                }

                Cleanup(sslStream, socket);
                if (!token.IsCancellationRequested)
                {
                    throw;
                }

                if (sslStream is not null)
                {
                    LogTlsCancelled(_sslLogger, _redactor.SystemData(hostEndpoint.Host));
                }

                throw new OperationCanceledException(token);
            }
        }

        /// <summary>
        /// Connects one TCP socket. On a cancel it closes the socket and throws <see cref="OperationCanceledException"/>.
        /// </summary>
        internal virtual async Task<Socket> ConnectSocketAsync(IPEndPoint endPoint, CancellationToken cancellationToken)
        {
            var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
#if NET5_0_OR_GREATER
                await socket.ConnectAsync(endPoint, cancellationToken).ConfigureAwait(false);
#else
                using (cancellationToken.Register(static s => ((Socket)s!).Dispose(), socket))
                {
                    await socket.ConnectAsync(endPoint).ConfigureAwait(false);
                }
#endif
                cancellationToken.ThrowIfCancellationRequested();
                return socket;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // Closing the socket ends the connect with an error of its own on some targets.
                socket.Dispose();
                throw new OperationCanceledException(cancellationToken);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private Task<Socket> StartAttempt(IPEndPoint endPoint, string host, long start, int attempt,
            CancellationToken cancellationToken)
        {
            if (attempt > 1)
            {
                LogAttemptStarted(_multiplexLogger, attempt, _redactor.SystemData(host), _timeProvider.GetElapsedTime(start));
            }

            return ConnectSocketAsync(endPoint, cancellationToken);
        }

        /// <summary>
        /// The attempt limit, lowered so that no attempt is due at or after the deadline.
        /// </summary>
        private int MaxConnectAttempts()
        {
            var max = Math.Max(1, _clusterOptions.Experiments.MaxKvConnectAttempts);
            var timeout = _clusterOptions.KvConnectTimeout;
            if (timeout == Timeout.InfiniteTimeSpan)
            {
                return max;
            }

            var startable = Math.Ceiling(timeout.Ticks / (double)ConnectAttemptInterval.Ticks);
            return (int)Math.Max(1, Math.Min(max, startable));
        }

        private void SetKeepAlives(Socket socket, IPEndPoint endPoint)
        {
#if NETCOREAPP3_0_OR_GREATER
            _multiplexLogger.LogDebug("Setting TCP Keep-Alives using SocketOptions - enable keep-alives {EnableTcpKeepAlives}, time {TcpKeepAliveTime}, interval {TcpKeepAliveInterval}.",
                _clusterOptions.EnableTcpKeepAlives, _clusterOptions.TcpKeepAliveTime, _clusterOptions.TcpKeepAliveInterval);

            if (!socket.TryEnableKeepAlives(_clusterOptions.EnableTcpKeepAlives,
                (int)_clusterOptions.TcpKeepAliveTime.TotalSeconds,
                (int)_clusterOptions.TcpKeepAliveInterval.TotalSeconds, out string setKeepAliveMessage)
            )
            {
                _multiplexLogger.LogWarning("{message}", setKeepAliveMessage);
            }
#else
            _multiplexLogger.LogDebug(
                "Setting TCP Keep-Alives using Socket.IOControl on {endpoint} - enable tcp keep-alives {EnableTcpKeepAlives}, time {TcpKeepAliveTime}, interval {TcpKeepAliveInterval}",
                endPoint, _clusterOptions.EnableTcpKeepAlives, _clusterOptions.TcpKeepAliveTime,
                _clusterOptions.TcpKeepAliveInterval);

            if (!socket.TrySetKeepAlives(_clusterOptions.EnableTcpKeepAlives,
                (uint) _clusterOptions.TcpKeepAliveTime.TotalMilliseconds,
                (uint) _clusterOptions.TcpKeepAliveInterval.TotalMilliseconds, out var setKeepAliveMessage)
            )
                _multiplexLogger.LogWarning("{message}", setKeepAliveMessage);
#endif
        }

        /// <summary>
        /// Disposes what a failed connect leaves open.
        /// </summary>
        private static void Cleanup(SslStream? sslStream, Socket socket)
        {
            try
            {
                sslStream?.Dispose();
            }
            catch
            {
                // The socket is closed below either way.
            }

            socket.Dispose();
        }

        [LoggerMessage(LogLevel.Debug, "Starting KV connect attempt {Attempt} to {Host}, {Elapsed} after the first.")]
        private static partial void LogAttemptStarted(ILogger logger, int attempt, Redacted<string> host, TimeSpan elapsed);

        [LoggerMessage(LogLevel.Debug, "KV connect attempt {Attempt} to {Host} connected first, {Elapsed} after the first attempt.")]
        private static partial void LogAttemptWon(ILogger logger, int attempt, Redacted<string> host, TimeSpan elapsed);

        [LoggerMessage(LogLevel.Debug, "The TLS handshake with {Host} was cancelled before it finished.")]
        private static partial void LogTlsCancelled(ILogger logger, Redacted<string> host);

        /// <summary>
        /// Creates the KV <see cref="SslStream"/>. On .NET Core 3.1 and later the authenticator gives the KV
        /// certificate validation callback in SslClientAuthenticationOptions. The netstandard
        /// AuthenticateAsClientAsync overloads take no callback, so there it must be given to the constructor,
        /// or TlsSettings.KvCertificateValidationCallback and KvIgnoreRemoteCertificateNameMismatch are not used.
        /// </summary>
        internal static SslStream CreateKvSslStream(Stream innerStream, ICertificateValidationCallbackFactory callbackFactory,
            IAuthenticator authenticator)
        {
#if NETCOREAPP3_1_OR_GREATER
            return new SslStream(innerStream, false);
#else
            // Only the SDK's authenticators are known to use the overload without a callback. A custom authenticator
            // may give its own callback in SslClientAuthenticationOptions, and SslStream refuses two callbacks.
            return authenticator is BaseAuthenticator
                ? new SslStream(innerStream, false, callbackFactory.CreateForKv())
                : new SslStream(innerStream, false);
#endif
        }
    }
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2021 Couchbase, Inc.
 *
 *    Licensed under the Apache License, Version 2.0 (the "License");
 *    you may not use this file except in compliance with the License.
 *    You may obtain a copy of the License at
 *
 *        http://www.apache.org/licenses/LICENSE-2.0
 *
 *    Unless required by applicable law or agreed to in writing, software
 *    distributed under the License is distributed on an "AS IS" BASIS,
 *    WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 *    See the License for the specific language governing permissions and
 *    limitations under the License.
 *
 * ************************************************************/
