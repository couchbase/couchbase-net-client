using System;
using System.IO;
using System.Net.Sockets;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.IO.Connections
{
    /// <summary>
    /// How a KV connection that was ready for operations ended (RFC 0087): closed, when the SDK planned it, or
    /// disconnected unexpectedly, for any other end, whoever started it.
    /// </summary>
    internal sealed class KvConnectionEnding
    {
        private KvConnectionEnding(bool isUnexpected, string reason, Exception? cause = null)
        {
            IsUnexpected = isUnexpected;
            Reason = reason;
            Cause = cause;
        }

        /// <summary>
        /// True for an unexpected disconnect, false for a close.
        /// </summary>
        public bool IsUnexpected { get; }

        /// <summary>
        /// Why the connection ended. For a close, why the SDK closed it. For an unexpected disconnect, the error, or
        /// that the server closed it.
        /// </summary>
        public string Reason { get; }

        /// <summary>
        /// The error that ended the connection, else null.
        /// </summary>
        /// <remarks>
        /// A connect attempt that fails because its connection ended reads it: the request in flight gets only a
        /// general transport failure, but this error can say why, for example a TLS 1.3 alert (RFC 0087).
        /// </remarks>
        public Exception? Cause { get; }

        /// <summary>
        /// A close with no more specific reason.
        /// </summary>
        public static readonly KvConnectionEnding ClosedBySdk = Closed("closed by the SDK");

        public static readonly KvConnectionEnding BucketClosed = Closed("the bucket was closed");

        public static readonly KvConnectionEnding ClusterDisposed = Closed("the cluster was disposed");

        public static readonly KvConnectionEnding PoolShrunk = Closed("the pool is reducing its connections");

        public static readonly KvConnectionEnding ClosedByServer = Unexpected("closed by server");

        public static KvConnectionEnding Closed(string reason) => new(false, reason);

        public static KvConnectionEnding Unexpected(string reason) => new(true, reason);

        /// <summary>
        /// A close because the config no longer lists the node, or its KV service.
        /// </summary>
        public static KvConnectionEnding NodeRemoved(ConfigVersion revision) =>
            Closed(FormattableString.Invariant($"node removed in revision {revision.Epoch}.{revision.Revision}"));

        /// <summary>
        /// An unexpected disconnect caused by an error, such as a connection reset.
        /// </summary>
        public static KvConnectionEnding Error(Exception error, string? context = null)
        {
            // A socket error reaches the stream as an IOException. Its inner error has the plain text.
            var text = error is IOException { InnerException: SocketException socketError }
                ? socketError.Message
                : error.Message;
            return new KvConnectionEnding(true, context is null ? text : $"{context}: {text}", error);
        }
    }

    /// <summary>
    /// What a KV connection needs to log its end, from the pool that made it ready for operations.
    /// </summary>
    internal sealed class KvReadyConnection
    {
        private readonly long _readyAt;

        public KvReadyConnection(ILogger logger, Redactor? redactor, HostEndpointWithPort endPoint, string? bucketName,
            TimeProvider clock, PeriodicStatsCollector? stats = null)
        {
            Stats = stats;
            Logger = logger;
            Redactor = redactor;
            EndPoint = endPoint;
            BucketName = bucketName;
            Clock = clock;
            _readyAt = clock.GetTimestamp();
        }

        public ILogger Logger { get; }

        /// <summary>The periodic stats that count the disconnect, or null when they are disabled.</summary>
        public PeriodicStatsCollector? Stats { get; }

        public Redactor? Redactor { get; }

        public HostEndpointWithPort EndPoint { get; }

        public string? BucketName { get; }

        public TimeProvider Clock { get; }

        /// <summary>
        /// How long the connection has been ready for operations.
        /// </summary>
        public TimeSpan Uptime => Clock.GetElapsedTime(_readyAt);
    }

    internal static partial class KvConnectLog
    {
        /// <summary>
        /// Logs the end of a connection that was ready for operations: an unexpected disconnect at WARN, a close at
        /// INFO. Never throws.
        /// </summary>
        public static void Ended(KvReadyConnection ready, IConnection connection, KvConnectionEnding ending)
        {
            try
            {
                ready.Stats?.Kv.RecordDisconnect(ending.IsUnexpected);

                var logger = ready.Logger;
                var level = ending.IsUnexpected ? LogLevel.Warning : LogLevel.Information;
                if (!logger.IsEnabled(level))
                {
                    return;
                }

                var redactor = ready.Redactor ?? NoRedaction;
                var remote = redactor.SystemData(ready.EndPoint.ToString());
                var tls = connection.IsSecure ? "TLS" : "no TLS";
                var local = redactor.SystemData(connection.LocalEndPoint?.ToString() ?? "unknown");
                var uptime = FormatUptime(ready.Uptime);
                var bucket = ready.BucketName;
                if (ending.IsUnexpected)
                {
                    if (bucket is null)
                    {
                        LogDisconnected(logger, remote, tls, local, connection.ContextId, uptime, ending.Reason);
                    }
                    else
                    {
                        LogDisconnectedFromBucket(logger, remote, tls, redactor.MetaData(bucket), local,
                            connection.ContextId, uptime, ending.Reason);
                    }
                }
                else if (bucket is null)
                {
                    LogClosed(logger, remote, tls, local, connection.ContextId, uptime, ending.Reason);
                }
                else
                {
                    LogClosedForBucket(logger, remote, tls, redactor.MetaData(bucket), local, connection.ContextId, uptime,
                        ending.Reason);
                }
            }
            catch
            {
                // Logging a connection event must never affect the connection (RFC 0087).
            }
        }

        /// <summary>
        /// A short duration, as in the RFC 0087 examples: 850ms, 2.1s, 54m18s, 3h02m.
        /// </summary>
        public static string FormatUptime(TimeSpan uptime)
        {
            if (uptime < TimeSpan.FromSeconds(1))
            {
                return FormattableString.Invariant($"{(long)uptime.TotalMilliseconds}ms");
            }

            if (uptime < TimeSpan.FromMinutes(1))
            {
                return FormattableString.Invariant($"{Math.Floor(uptime.TotalSeconds * 10) / 10:0.0}s");
            }

            if (uptime < TimeSpan.FromHours(1))
            {
                return FormattableString.Invariant($"{uptime.Minutes}m{uptime.Seconds:00}s");
            }

            return FormattableString.Invariant($"{(long)uptime.TotalHours}h{uptime.Minutes:00}m");
        }

        [LoggerMessage(LogLevel.Warning,
            "KV connection to {Remote} ({Tls}), local {Local}, id {ConnectionId}, disconnected unexpectedly after {Uptime}: {Reason}")]
        private static partial void LogDisconnected(ILogger logger, Redacted<string> remote, string tls, Redacted<string> local,
            string connectionId, string uptime, string reason);

        [LoggerMessage(LogLevel.Warning,
            "KV connection to {Remote} ({Tls}) for bucket [{Bucket}], local {Local}, id {ConnectionId}, disconnected unexpectedly after {Uptime}: {Reason}")]
        private static partial void LogDisconnectedFromBucket(ILogger logger, Redacted<string> remote, string tls,
            Redacted<string> bucket, Redacted<string> local, string connectionId, string uptime, string reason);

        [LoggerMessage(LogLevel.Information,
            "Closed KV connection to {Remote} ({Tls}), local {Local}, id {ConnectionId}, after {Uptime}: {Reason}")]
        private static partial void LogClosed(ILogger logger, Redacted<string> remote, string tls, Redacted<string> local,
            string connectionId, string uptime, string reason);

        [LoggerMessage(LogLevel.Information,
            "Closed KV connection to {Remote} ({Tls}) for bucket [{Bucket}], local {Local}, id {ConnectionId}, after {Uptime}: {Reason}")]
        private static partial void LogClosedForBucket(ILogger logger, Redacted<string> remote, string tls,
            Redacted<string> bucket, Redacted<string> local, string connectionId, string uptime, string reason);
    }
}
