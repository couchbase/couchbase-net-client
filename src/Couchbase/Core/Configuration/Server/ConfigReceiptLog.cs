#nullable enable
using System;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// Logs each config when it arrives, as RFC 0087 "Topology changes" asks. It keeps the latest config received
    /// for the cluster and for each bucket, which can be newer than the config the SDK has applied.
    /// </summary>
    /// <remarks>
    /// The SDK calls it right after it parses a config, with the JSON as the server sent it, before it changes the
    /// config. A failure here is never passed to the caller: logging must not change how the SDK handles a config.
    /// </remarks>
    internal sealed partial class ConfigReceiptLog
    {
        /// <summary>
        /// The most of an unparseable config that the WARN line gives, in bytes.
        /// </summary>
        internal const int UnparseableTextLimit = 4096;

        private readonly ILogger<ConfigReceiptLog> _logger;
        private readonly Redactor _redactor;

        // The latest config of the cluster and of each bucket. A not-my-vbucket reply carries a config, so this is read on the op path:
        // the swap is lock-free, and only one thread can store, and so log, a given newer config.
        private readonly ConcurrentDictionary<ConfigScope, Latest> _latest = new();

        // 1 after the first failure is logged, so that a broken log gives one line and not one per config.
        private int _failureLogged;

        public ConfigReceiptLog(ILogger<ConfigReceiptLog> logger, Redactor redactor)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        }

        /// <summary>
        /// Records a config that the SDK parsed, and logs it if it is the first or a newer config of its scope, or
        /// older than the latest. A config at the same revision as the latest is not logged.
        /// </summary>
        /// <remarks>
        /// With INFO and DEBUG both off this does nothing, as no line could be logged.
        /// </remarks>
        /// <param name="config">The parsed config. Only its type, bucket name and revision are read.</param>
        /// <param name="json">The config as the server sent it, after decompression.</param>
        /// <param name="source">The node that sent the config, and how.</param>
        public void Received(ConfigBase config, ReadOnlySpan<byte> json, ConfigSource source)
        {
            try
            {
                if (!_logger.IsEnabled(LogLevel.Information) && !_logger.IsEnabled(LogLevel.Debug))
                {
                    return;
                }

                var scope = ConfigScope.Of(config);
                var version = config.ConfigVersion;

                // Most configs are at the latest revision, as every node pushes the same config. They return here
                // with no JSON read.
                _latest.TryGetValue(scope, out var previous);
                if (IsNotNewer(previous, scope, version, source))
                {
                    return;
                }

                var next = new Latest(version, ConfigFacts.Read(json));
                while (true)
                {
                    var stored = previous is null
                        ? _latest.TryAdd(scope, next)
                        : _latest.TryUpdate(scope, next, previous);
                    if (stored)
                    {
                        break;
                    }

                    // Another thread stored a config first. Only the thread that stores a revision logs it.
                    _latest.TryGetValue(scope, out previous);
                    if (IsNotNewer(previous, scope, version, source))
                    {
                        return;
                    }
                }

                if (previous is null)
                {
                    LogFirst(scope, version, source, json);
                    return;
                }

                var changes = next.Facts.ChangesFrom(previous.Facts, scope.IsCluster);
                var level = changes.IsMeaningful() ? LogLevel.Information : LogLevel.Debug;
                if (!_logger.IsEnabled(level))
                {
                    return;
                }

                var text = Redacted(json);
                if (scope.IsCluster)
                {
                    LogClusterChange(level, Revision(previous.Version), Revision(version), changes.ToCategoryList(),
                        _redactor.SystemData(source.Node), source.KindText, text);
                }
                else
                {
                    LogBucketChange(level, _redactor.MetaData(scope.BucketName!), Revision(previous.Version), Revision(version),
                        changes.ToCategoryList(), _redactor.SystemData(source.Node), source.KindText, text);
                }
            }
            catch (Exception e)
            {
                // Logging a config must never fail or affect how the SDK handles it.
                LogFailureOnce(e);
            }
        }

        /// <summary>
        /// Records a bucket config that the SDK dropped before the parse, as it is not newer than the config that the
        /// bucket applied. It logs the config if it is older than the latest of the bucket.
        /// </summary>
        /// <param name="bucketName">The bucket that the config names.</param>
        /// <param name="version">The version of the config.</param>
        /// <param name="source">The node that sent the config, and how.</param>
        public void Dropped(string bucketName, ConfigVersion version, ConfigSource source)
        {
            try
            {
                if (!_logger.IsEnabled(LogLevel.Debug))
                {
                    return;
                }

                var scope = new ConfigScope(bucketName);
                _latest.TryGetValue(scope, out var previous);
                IsNotNewer(previous, scope, version, source);
            }
            catch (Exception e)
            {
                // Logging a config must never fail or affect how the SDK handles it.
                LogFailureOnce(e);
            }
        }

        /// <summary>
        /// Forgets the latest config of the cluster and of every bucket, so the next config of each is logged as the first.
        /// </summary>
        /// <remarks>
        /// The parse of the config on which a rebootstrap from new DNS SRV records picks the network again calls
        /// this, as the records can lead to another cluster with lower revisions, whose configs would otherwise all be
        /// logged as older.
        /// </remarks>
        public void Forget() => _latest.Clear();

        /// <summary>
        /// Logs a config that the SDK could not parse, at WARN, with its first 4 KB.
        /// </summary>
        /// <param name="bucketName">The bucket the config was for, where the caller knows it.</param>
        /// <param name="text">The config as the server sent it, after decompression.</param>
        /// <param name="source">The node that sent the config, and how.</param>
        /// <param name="error">Why the parse failed.</param>
        public void Unparseable(string? bucketName, ReadOnlySpan<byte> text, ConfigSource source, Exception error)
        {
            try
            {
                if (!_logger.IsEnabled(LogLevel.Warning))
                {
                    return;
                }

                var start = text.Length > UnparseableTextLimit ? text.Slice(0, UnparseableTextLimit) : text;
                var redacted = Redacted(start);
                if (bucketName is null)
                {
                    LogUnparseable(_redactor.SystemData(source.Node), source.KindText, error.Message, redacted);
                }
                else
                {
                    LogUnparseableBucket(_redactor.MetaData(bucketName), _redactor.SystemData(source.Node),
                        source.KindText, error.Message, redacted);
                }
            }
            catch (Exception e)
            {
                // Logging a config must never fail or affect how the SDK handles it.
                LogFailureOnce(e);
            }
        }

        /// <summary>
        /// Logs a config whose Snappy body the SDK could not decompress, at WARN, as a config that it could not parse.
        /// </summary>
        /// <param name="bucketName">The bucket the config was for, where the caller knows it.</param>
        /// <param name="compressed">The body as the server sent it.</param>
        /// <param name="source">The node that sent the config, and how.</param>
        /// <param name="error">Why the decompression failed.</param>
        public void CannotDecompress(string? bucketName, ReadOnlySpan<byte> compressed, ConfigSource source,
            Exception error)
        {
            // The body is binary, so the line gives its start as base64. The text stays below the 4 KB limit.
            const int byteLimit = 3000;
            var start = compressed.Length > byteLimit ? compressed.Slice(0, byteLimit) : compressed;
            var text = "Snappy body as base64: " + Convert.ToBase64String(start.ToArray());
            Unparseable(bucketName, Encoding.UTF8.GetBytes(text), source, error);
        }

        // True when the config is at or below the latest of its scope, which it logs if older.
        private bool IsNotNewer(Latest? previous, ConfigScope scope, ConfigVersion version,
            ConfigSource source)
        {
            if (previous is null || version > previous.Version)
            {
                return false;
            }

            if (version < previous.Version)
            {
                LogOlder(scope, version, previous.Version, source);
            }

            return true;
        }

        // A config field of a new shape can make the facts read throw on every config, which would hide every line.
        // The first failure is logged so that this shows; later ones are not, so the log is not filled.
        private void LogFailureOnce(Exception e)
        {
            try
            {
                if (_logger.IsEnabled(LogLevel.Debug) && Interlocked.CompareExchange(ref _failureLogged, 1, 0) == 0)
                {
                    LogFailed(e);
                }
            }
            catch
            {
                // The logger itself failed. Nothing more can be done.
            }
        }

        private void LogFirst(ConfigScope scope, ConfigVersion version, ConfigSource source,
            ReadOnlySpan<byte> json)
        {
            if (!_logger.IsEnabled(LogLevel.Information))
            {
                return;
            }

            var text = Redacted(json);
            if (scope.IsCluster)
            {
                LogClusterFirst(Revision(version), _redactor.SystemData(source.Node), source.KindText, text);
            }
            else
            {
                LogBucketFirst(_redactor.MetaData(scope.BucketName!), Revision(version), _redactor.SystemData(source.Node),
                    source.KindText, text);
            }
        }

        private void LogOlder(ConfigScope scope, ConfigVersion version, ConfigVersion current,
            ConfigSource source)
        {
            if (!_logger.IsEnabled(LogLevel.Debug))
            {
                return;
            }

            if (scope.IsCluster)
            {
                LogClusterOlder(_redactor.SystemData(source.Node), source.KindText, Revision(version), Revision(current));
            }
            else
            {
                LogBucketOlder(_redactor.MetaData(scope.BucketName!), _redactor.SystemData(source.Node), source.KindText,
                    Revision(version), Revision(current));
            }
        }

        private Redacted<string> Redacted(ReadOnlySpan<byte> json) => _redactor.SystemData(Decode(json));

        private static string Decode(ReadOnlySpan<byte> json) =>
#if NETSTANDARD2_0
            Encoding.UTF8.GetString(json.ToArray());
#else
            Encoding.UTF8.GetString(json);
#endif

        /// <summary>
        /// A revision as RFC 0087 writes it: epoch.rev.
        /// </summary>
        internal static string Revision(ConfigVersion version) =>
            version.ToString();

        private sealed class Latest
        {
            public Latest(ConfigVersion version, ConfigFacts facts)
            {
                Version = version;
                Facts = facts;
            }

            public ConfigVersion Version { get; }

            public ConfigFacts Facts { get; }
        }

        [LoggerMessage(LogLevel.Information,
            "Saw cluster-level config for the first time, at revision {Revision}, from {Node} ({Source}): {Config}")]
        private partial void LogClusterFirst(string revision, Redacted<HostEndpointWithPort> node, string source, Redacted<string> config);

        [LoggerMessage(LogLevel.Information,
            "Saw config for bucket [{Bucket}] for the first time, at revision {Revision}, from {Node} ({Source}): {Config}")]
        private partial void LogBucketFirst(Redacted<string> bucket, string revision, Redacted<HostEndpointWithPort> node, string source, Redacted<string> config);

        [LoggerMessage(Message =
            "Change to cluster-level config (revision {Previous} -> {Revision}) [{Changes}] from {Node} ({Source}): {Config}")]
        private partial void LogClusterChange(LogLevel level, string previous, string revision, string changes,
            Redacted<HostEndpointWithPort> node, string source, Redacted<string> config);

        [LoggerMessage(Message =
            "Change to config for bucket [{Bucket}] (revision {Previous} -> {Revision}) [{Changes}] from {Node} ({Source}): {Config}")]
        private partial void LogBucketChange(LogLevel level, Redacted<string> bucket, string previous, string revision,
            string changes, Redacted<HostEndpointWithPort> node, string source, Redacted<string> config);

        [LoggerMessage(LogLevel.Debug,
            "Ignored cluster-level config from {Node} ({Source}): revision {Revision} is older than current {Current}")]
        private partial void LogClusterOlder(Redacted<HostEndpointWithPort> node, string source, string revision, string current);

        [LoggerMessage(LogLevel.Debug,
            "Ignored config for bucket [{Bucket}] from {Node} ({Source}): revision {Revision} is older than current {Current}")]
        private partial void LogBucketOlder(Redacted<string> bucket, Redacted<HostEndpointWithPort> node, string source, string revision,
            string current);

        [LoggerMessage(LogLevel.Debug,
            "The config log failed, and the SDK logs no more of its failures. Configs may not be logged.")]
        private partial void LogFailed(Exception exception);

        [LoggerMessage(LogLevel.Warning,
            "Ignored config from {Node} ({Source}), as it could not be parsed ({Error}): {Config}")]
        private partial void LogUnparseable(Redacted<HostEndpointWithPort> node, string source, string error, Redacted<string> config);

        [LoggerMessage(LogLevel.Warning,
            "Ignored config for bucket [{Bucket}] from {Node} ({Source}), as it could not be parsed ({Error}): {Config}")]
        private partial void LogUnparseableBucket(Redacted<string> bucket, Redacted<HostEndpointWithPort> node, string source, string error,
            Redacted<string> config);
    }
}
