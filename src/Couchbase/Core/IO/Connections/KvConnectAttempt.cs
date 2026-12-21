using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.IO.Connections
{
    /// <summary>
    /// The stage that a KV connect attempt reached (RFC 0087). Fetching the error map counts as <see cref="Hello"/>.
    /// </summary>
    internal enum KvConnectStage
    {
        Tcp,
        Tls,
        Hello,
        Auth,
        SelectBucket
    }

    /// <summary>
    /// Why a KV connect attempt failed: the connection failure categories of RFC 0087.
    /// </summary>
    internal enum KvConnectFailureCategory
    {
        ConnectTimeout,
        ConnectionRefused,
        TlsFailure,
        AuthenticationFailure,
        BucketNotAccessible,
        BucketNotOnNode,
        Other
    }

    /// <summary>
    /// One attempt to make a KV connection ready for operations, from the TCP connect to select bucket. The pool
    /// makes it, the connection factory and the initializer move its stage forward, and the pool logs the outcome.
    /// </summary>
    /// <remarks>
    /// Not thread safe. One attempt runs one step at a time, and each step ends before the next reads the attempt.
    /// </remarks>
    internal sealed class KvConnectAttempt
    {
        private readonly TimeProvider _clock;
        private readonly long _startedAt;

        public KvConnectAttempt(int number, TimeProvider clock)
        {
            Number = number;
            _clock = clock;
            _startedAt = clock.GetTimestamp();
        }

        /// <summary>
        /// The number of the attempt: the round of connects that it belongs to, from 1. See
        /// <see cref="ConnectionPoolBase.NextConnectRound"/>.
        /// </summary>
        public int Number { get; }

        /// <summary>
        /// The stage that the attempt is in, or failed in.
        /// </summary>
        public KvConnectStage Stage { get; set; } = KvConnectStage.Tcp;

        /// <summary>
        /// Whether the connection uses TLS.
        /// </summary>
        public bool UsesTls { get; set; }

        /// <summary>
        /// The local address once TCP connected, else null.
        /// </summary>
        public EndPoint? LocalEndPoint { get; private set; }

        /// <summary>
        /// The connection ID that the connection sends in HELLO, once TCP connected, else null. It is made before the
        /// TLS handshake, so that a TLS failure has an ID too.
        /// </summary>
        public ulong? ConnectionId { get; private set; }

        /// <summary>
        /// The time since the attempt started.
        /// </summary>
        public TimeSpan Elapsed => _clock.GetElapsedTime(_startedAt);

        /// <summary>
        /// Records that TCP connected, with the local address and the ID that the connection will send in HELLO.
        /// </summary>
        public void TcpConnected(EndPoint? localEndPoint, ulong connectionId, string contextId)
        {
            LocalEndPoint = localEndPoint;
            ConnectionId = connectionId;
            ContextId = contextId;
        }

        /// <summary>
        /// The connection ID as the connection sends it in HELLO, with the SDK instance, once TCP connected, else
        /// null.
        /// </summary>
        public string? ContextId { get; private set; }

        /// <summary>
        /// The TLS protocol version and cipher suite once the handshake finished, for example
        /// "TLSv1.3, TLS_AES_256_GCM_SHA384", else null. The cipher suite is left out on targets whose TLS library
        /// does not give it (RFC 0087).
        /// </summary>
        public string? TlsDetail { get; set; }

        /// <summary>
        /// Why the SDK rejected the server's certificate, when it did, else null.
        /// </summary>
        public string? TlsRejectReason { get; set; }

        /// <summary>
        /// Records the TLS protocol version and cipher suite that the handshake negotiated. Never throws.
        /// </summary>
        public void TlsNegotiated(SslStream stream)
        {
            try
            {
                var protocol = ProtocolName(stream.SslProtocol);
#if NETCOREAPP3_0_OR_GREATER
                TlsDetail = $"{protocol}, {stream.NegotiatedCipherSuite}";
#else
                TlsDetail = protocol;
#endif
            }
            catch
            {
                // The line then says only "TLS". Logging must never affect the connection (RFC 0087).
                TlsDetail = null;
            }
        }

        /// <summary>
        /// The name of a TLS protocol version, as in the RFC 0087 examples: TLSv1.3.
        /// </summary>
        /// <remarks>
        /// The values, not the names: TLS 1.3 is not in netstandard2.0, and TLS 1.0 and 1.1 are obsolete.
        /// </remarks>
        public static string ProtocolName(SslProtocols protocol) => (int)protocol switch
        {
            12288 => "TLSv1.3",
            3072 => "TLSv1.2",
            768 => "TLSv1.1",
            192 => "TLSv1.0",
            _ => protocol.ToString()
        };

        /// <summary>
        /// The name of a stage, as RFC 0087 writes it.
        /// </summary>
        public static string StageName(KvConnectStage stage) => stage switch
        {
            KvConnectStage.Tcp => "tcp",
            KvConnectStage.Tls => "tls",
            KvConnectStage.Hello => "hello",
            KvConnectStage.Auth => "auth",
            KvConnectStage.SelectBucket => "select_bucket",
            _ => stage.ToString()
        };

        /// <summary>
        /// The category of a failed attempt, from the error of the step or the error that ended the connection.
        /// </summary>
        /// <param name="error">The error of the step that failed. Set to <paramref name="connectionError"/> when that
        /// one gives the category.</param>
        /// <param name="connectionError">The error that ended the connection, or null.</param>
        /// <param name="attempt">The attempt.</param>
        /// <param name="deadlineExpired">Whether the attempt's KvConnectTimeout deadline ended it.</param>
        public static KvConnectFailureCategory Classify(ref Exception error, Exception? connectionError,
            KvConnectAttempt attempt, bool deadlineExpired)
        {
            var category = Classify(error, attempt.Stage, deadlineExpired, attempt.UsesTls);

            // When the connection ends during a step, the step gets only a general transport failure. The error
            // that ended the connection says why, for example a TLS 1.3 alert at the HELLO read (RFC 0087).
            if (connectionError is not null && !deadlineExpired)
            {
                var connectionCategory = Classify(connectionError, attempt.Stage, deadlineExpired: false,
                    attempt.UsesTls);
                if (connectionCategory == KvConnectFailureCategory.TlsFailure ||
                    category == KvConnectFailureCategory.Other)
                {
                    error = connectionError;
                    category = connectionCategory;
                }
            }

            return category;
        }

        /// <summary>
        /// The category of a failed attempt.
        /// </summary>
        /// <param name="error">The error that ended the attempt.</param>
        /// <param name="stage">The stage that the attempt failed in.</param>
        /// <param name="deadlineExpired">Whether the attempt's KvConnectTimeout deadline ended it.</param>
        /// <param name="usesTls">Whether the connection uses TLS.</param>
        public static KvConnectFailureCategory Classify(Exception error, KvConnectStage stage, bool deadlineExpired,
            bool usesTls = false)
        {
            if (deadlineExpired)
            {
                return KvConnectFailureCategory.ConnectTimeout;
            }

            if (error is AggregateException { InnerExceptions.Count: 1 } aggregate)
            {
                error = aggregate.InnerExceptions[0];
            }

            switch (error)
            {
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused }:
                    return KvConnectFailureCategory.ConnectionRefused;
                case SocketException { SocketErrorCode: SocketError.TimedOut }:
                case Couchbase.Core.Exceptions.TimeoutException:
                case System.TimeoutException:
                    return KvConnectFailureCategory.ConnectTimeout;
                case Couchbase.Management.Buckets.BucketNotFoundException when stage == KvConnectStage.SelectBucket:
                case Couchbase.Core.Exceptions.BucketNotFoundException when stage == KvConnectStage.SelectBucket:
                    // Select bucket NOT_FOUND (0x01): the node does not host the bucket.
                    return KvConnectFailureCategory.BucketNotOnNode;
                case AuthenticationFailureException when stage == KvConnectStage.SelectBucket:
                    // Select bucket NO_ACCESS (0x24): the credentials were accepted, but the bucket does not exist
                    // or the user has no access to it. The server does not say which.
                    return KvConnectFailureCategory.BucketNotAccessible;
                case AuthenticationFailureException:
                    return KvConnectFailureCategory.AuthenticationFailure;
                case System.Security.Authentication.AuthenticationException:
                case { InnerException: System.Security.Authentication.AuthenticationException }:
                    return KvConnectFailureCategory.TlsFailure;
                case IOException when stage == KvConnectStage.Tls:
                    return KvConnectFailureCategory.TlsFailure;
                case IOException { InnerException: { } cause } when usesTls && stage > KvConnectStage.Tls &&
                                                                     IsFromTlsLayer(cause):
                    // In TLS 1.3 the server checks the client certificate after the client's handshake is done. A
                    // rejection arrives as an alert that the HELLO read cannot decrypt (RFC 0087: stage hello).
                    return KvConnectFailureCategory.TlsFailure;
                default:
                    return KvConnectFailureCategory.Other;
            }
        }

        /// <summary>
        /// Whether an inner exception of a stream's IOException came from the TLS layer, not from the socket. The TLS
        /// layer's types are internal or differ by platform: OpenSSL's SslException on Linux, Win32Exception on
        /// Windows.
        /// </summary>
        private static bool IsFromTlsLayer(Exception cause) =>
            cause is not (SocketException or IOException or ObjectDisposedException or OperationCanceledException);

        /// <summary>
        /// The reason for a TLS failure: the innermost error. The outer errors only say "see inner exception", and
        /// the innermost one names the TLS alert, for example "tlsv1 alert unknown ca".
        /// </summary>
        public static string TlsErrorText(Exception error, Redactor redactor, string? host = null)
        {
            var inner = error;
            while (inner.InnerException is { } next)
            {
                inner = next;
            }

            return RedactHost(inner.Message, redactor, host);
        }

        private static string RedactHost(string message, Redactor redactor, string? host) =>
            !string.IsNullOrEmpty(host) && redactor.RedactionLevel != RedactionLevel.None
                ? message.Replace(host, redactor.SystemDataString(host))
                : message;

        /// <summary>
        /// A short text for the error that ended the attempt.
        /// </summary>
        /// <remarks>
        /// The SDK's own messages can name the host, for example a failed DNS lookup or TLS authentication. The host
        /// is system data, so each place that the message names it is redacted.
        /// </remarks>
        public static string ErrorText(Exception error, bool deadlineExpired, TimeSpan timeout, Redactor redactor,
            string? host = null)
        {
            if (deadlineExpired)
            {
                return timeout == System.Threading.Timeout.InfiniteTimeSpan
                    ? "connect timed out"
                    : $"connect timed out after {(long)timeout.TotalMilliseconds}ms";
            }

            var inner = error is AggregateException { InnerExceptions.Count: 1 } aggregate
                ? aggregate.InnerExceptions[0]
                : error;

            // RFC 0087: the identity, the mechanism, the status and the server's error ref.
            if (inner is SaslAuthenticationFailedException saslFailure)
            {
                return saslFailure.Describe(redactor);
            }

            return RedactHost(inner.Message, redactor, host);
        }
    }

    /// <summary>
    /// The RFC 0087 log lines for KV connect attempts.
    /// </summary>
    internal static partial class KvConnectLog
    {
        private static readonly Redactor NoRedaction = new(RedactionLevel.None);

        /// <summary>
        /// Logs a connection that is ready for operations, at INFO. Never throws.
        /// </summary>
        public static void Connected(ILogger logger, Redactor? redactor, HostEndpointWithPort endPoint,
            string? bucketName, IConnection connection, KvConnectAttempt attempt)
        {
            try
            {
                if (!logger.IsEnabled(LogLevel.Information))
                {
                    return;
                }

                redactor ??= NoRedaction;
                var remote = redactor.SystemData(endPoint.ToString());
                var tls = connection.IsSecure ? attempt.TlsDetail ?? "TLS" : "no TLS";
                var local = redactor.SystemData(connection.LocalEndPoint?.ToString() ?? "unknown");
                var elapsedMs = (long)attempt.Elapsed.TotalMilliseconds;
                if (bucketName is null)
                {
                    LogConnected(logger, remote, tls, local, connection.ContextId, attempt.Number, elapsedMs);
                }
                else
                {
                    LogConnectedToBucket(logger, remote, tls, redactor.MetaData(bucketName), local,
                        connection.ContextId, attempt.Number, elapsedMs);
                }
            }
            catch
            {
                // Logging a connection event must never affect the connection (RFC 0087).
            }
        }

        /// <summary>
        /// Logs a failed connect attempt: at DEBUG when the node does not host the bucket, else at WARN. Never
        /// throws.
        /// </summary>
        /// <param name="logger">The logger.</param>
        /// <param name="redactor">The redactor, or null to log untagged.</param>
        /// <param name="endPoint">The node.</param>
        /// <param name="bucketName">The bucket that the attempt selects, else null.</param>
        /// <param name="attempt">The attempt.</param>
        /// <param name="error">The error that ended the attempt.</param>
        /// <param name="deadlineExpired">Whether the attempt's KvConnectTimeout deadline ended it.</param>
        /// <param name="timeout">The KvConnectTimeout.</param>
        /// <param name="connectionError">The error that ended the attempt's connection, if it ended with one.</param>
        /// <returns>The level of the line, whether or not the logger takes that level.</returns>
        public static LogLevel Failed(ILogger logger, Redactor? redactor, HostEndpointWithPort endPoint,
            string? bucketName, KvConnectAttempt attempt, Exception error, bool deadlineExpired, TimeSpan timeout,
            Exception? connectionError = null)
        {
            var level = LogLevel.Warning;
            try
            {
                var category = KvConnectAttempt.Classify(ref error, connectionError, attempt, deadlineExpired);

                // The node does not host the bucket. That is expected at bootstrap, so it is not a warning.
                level = category == KvConnectFailureCategory.BucketNotOnNode ? LogLevel.Debug : LogLevel.Warning;
                if (!logger.IsEnabled(level))
                {
                    return level;
                }

                redactor ??= NoRedaction;
                var remote = redactor.SystemData(endPoint.ToString());
                var tls = attempt.UsesTls ? "TLS" : "no TLS";
                var elapsedMs = (long)attempt.Elapsed.TotalMilliseconds;
                var stage = KvConnectAttempt.StageName(attempt.Stage);
                // The TLS library's error does not say why the SDK rejected the server certificate, so that reason
                // replaces it. Any other TLS failure gives the TLS layer's own reason, such as the server's alert.
                var errorText = category != KvConnectFailureCategory.TlsFailure
                    ? KvConnectAttempt.ErrorText(error, deadlineExpired, timeout, redactor, endPoint.Host)
                    : attempt.TlsRejectReason ?? KvConnectAttempt.TlsErrorText(error, redactor, endPoint.Host);
                Redacted<string>? bucket = bucketName is null ? null : redactor.MetaData(bucketName);

                if (attempt.ContextId is { } id)
                {
                    // After TCP connected, the line has the local address and the ID, to match the server's logs.
                    var local = redactor.SystemData(attempt.LocalEndPoint?.ToString() ?? "unknown");
                    if (bucket is { } b)
                    {
                        LogFailedConnectedToBucket(logger, level, remote, tls, b, local, id, attempt.Number, elapsedMs,
                            stage, category, errorText);
                    }
                    else
                    {
                        LogFailedConnected(logger, level, remote, tls, local, id, attempt.Number, elapsedMs, stage,
                            category, errorText);
                    }
                }
                else if (bucket is { } b)
                {
                    LogFailedToBucket(logger, level, remote, tls, b, attempt.Number, elapsedMs, stage, category,
                        errorText);
                }
                else
                {
                    LogFailed(logger, level, remote, tls, attempt.Number, elapsedMs, stage, category, errorText);
                }
            }
            catch
            {
                // Logging a connection event must never affect the connection (RFC 0087).
            }

            return level;
        }

        [LoggerMessage(LogLevel.Information,
            "Connected to KV {Remote} ({Tls}), local {Local}, id {ConnectionId}, attempt {Attempt} in {ElapsedMs}ms")]
        private static partial void LogConnected(ILogger logger, Redacted<string> remote, string tls,
            Redacted<string> local, string connectionId, int attempt, long elapsedMs);

        [LoggerMessage(LogLevel.Information,
            "Connected to KV {Remote} ({Tls}) for bucket [{Bucket}], local {Local}, id {ConnectionId}, attempt {Attempt} in {ElapsedMs}ms")]
        private static partial void LogConnectedToBucket(ILogger logger, Redacted<string> remote, string tls,
            Redacted<string> bucket, Redacted<string> local, string connectionId, int attempt, long elapsedMs);

        [LoggerMessage(Message =
            "Failed to connect to KV {Remote} ({Tls}), attempt {Attempt} after {ElapsedMs}ms, at stage {Stage}: {Category} ({Error})")]
        private static partial void LogFailed(ILogger logger, LogLevel level, Redacted<string> remote, string tls,
            int attempt, long elapsedMs, string stage, KvConnectFailureCategory category, string error);

        [LoggerMessage(Message =
            "Failed to connect to KV {Remote} ({Tls}) for bucket [{Bucket}], attempt {Attempt} after {ElapsedMs}ms, at stage {Stage}: {Category} ({Error})")]
        private static partial void LogFailedToBucket(ILogger logger, LogLevel level, Redacted<string> remote,
            string tls, Redacted<string> bucket, int attempt, long elapsedMs, string stage,
            KvConnectFailureCategory category, string error);

        [LoggerMessage(Message =
            "Failed to connect to KV {Remote} ({Tls}), local {Local}, id {ConnectionId}, attempt {Attempt} after {ElapsedMs}ms, at stage {Stage}: {Category} ({Error})")]
        private static partial void LogFailedConnected(ILogger logger, LogLevel level, Redacted<string> remote,
            string tls, Redacted<string> local, string connectionId, int attempt, long elapsedMs, string stage,
            KvConnectFailureCategory category, string error);

        [LoggerMessage(Message =
            "Failed to connect to KV {Remote} ({Tls}) for bucket [{Bucket}], local {Local}, id {ConnectionId}, attempt {Attempt} after {ElapsedMs}ms, at stage {Stage}: {Category} ({Error})")]
        private static partial void LogFailedConnectedToBucket(ILogger logger, LogLevel level,
            Redacted<string> remote, string tls, Redacted<string> bucket, Redacted<string> local, string connectionId,
            int attempt, long elapsedMs, string stage, KvConnectFailureCategory category, string error);
    }
}
