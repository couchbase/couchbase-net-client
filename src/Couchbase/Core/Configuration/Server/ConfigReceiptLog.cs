#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// Logs each config when it arrives, as RFC 0087 "Topology changes" asks. It keeps the latest config received
    /// for each config name, which can be newer than the config the SDK has applied.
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
        private readonly IRedactor _redactor;
        private readonly Dictionary<string, Latest> _latest = new(StringComparer.Ordinal);

        public ConfigReceiptLog(ILogger<ConfigReceiptLog> logger, IRedactor redactor)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        }

        /// <summary>
        /// Records a config that the SDK parsed, and logs it if it is the first or a newer config of its name, or
        /// older than the latest. A config at the same revision as the latest is not logged.
        /// </summary>
        /// <param name="config">The parsed config. Only its name and revision are read.</param>
        /// <param name="json">The config as the server sent it, after decompression.</param>
        /// <param name="source">The node that sent the config, and how.</param>
        public void Received(BucketConfig config, ReadOnlySpan<byte> json, ConfigSource source)
        {
            try
            {
                var name = config.Name ?? BucketConfig.GlobalBucketName;
                var isClusterLevel = name == BucketConfig.GlobalBucketName;
                var version = config.ConfigVersion;

                Latest? previous;
                ConfigFacts facts;
                lock (_latest)
                {
                    if (_latest.TryGetValue(name, out previous))
                    {
                        if (version == previous.Version)
                        {
                            // Every node pushes the same config, so this is constant noise.
                            return;
                        }

                        if (version < previous.Version)
                        {
                            LogOlder(name, isClusterLevel, version, previous.Version, source);
                            return;
                        }
                    }

                    facts = ConfigFacts.Read(json);
                    _latest[name] = new Latest(version, facts);
                }

                if (previous is null)
                {
                    LogFirst(name, isClusterLevel, version, source, json);
                    return;
                }

                var changes = facts.ChangesFrom(previous.Facts, isClusterLevel);
                var level = changes.IsMeaningful() ? LogLevel.Information : LogLevel.Debug;
                if (!_logger.IsEnabled(level))
                {
                    return;
                }

                var text = Redacted(json);
                if (isClusterLevel)
                {
                    LogClusterChange(level, Revision(previous.Version), Revision(version), changes.ToCategoryList(),
                        _redactor.SystemData(source.Node), source.KindText, text);
                }
                else
                {
                    LogBucketChange(level, _redactor.MetaData(name), Revision(previous.Version), Revision(version),
                        changes.ToCategoryList(), _redactor.SystemData(source.Node), source.KindText, text);
                }
            }
            catch
            {
                // Logging a config must never fail or affect how the SDK handles it.
            }
        }

        /// <summary>
        /// Forgets the latest config of every name, so the next config of each is logged as the first.
        /// </summary>
        /// <remarks>
        /// A rebootstrap from new DNS SRV records calls this, as the records can lead to another cluster with lower
        /// revisions, whose configs would otherwise all be logged as older.
        /// </remarks>
        public void Forget()
        {
            lock (_latest)
            {
                _latest.Clear();
            }
        }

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
            catch
            {
                // Logging a config must never fail or affect how the SDK handles it.
            }
        }

        private void LogFirst(string name, bool isClusterLevel, ConfigVersion version, ConfigSource source,
            ReadOnlySpan<byte> json)
        {
            if (!_logger.IsEnabled(LogLevel.Information))
            {
                return;
            }

            var text = Redacted(json);
            if (isClusterLevel)
            {
                LogClusterFirst(Revision(version), _redactor.SystemData(source.Node), source.KindText, text);
            }
            else
            {
                LogBucketFirst(_redactor.MetaData(name), Revision(version), _redactor.SystemData(source.Node),
                    source.KindText, text);
            }
        }

        private void LogOlder(string name, bool isClusterLevel, ConfigVersion version, ConfigVersion current,
            ConfigSource source)
        {
            if (!_logger.IsEnabled(LogLevel.Debug))
            {
                return;
            }

            if (isClusterLevel)
            {
                LogClusterOlder(_redactor.SystemData(source.Node), source.KindText, Revision(version), Revision(current));
            }
            else
            {
                LogBucketOlder(_redactor.MetaData(name), _redactor.SystemData(source.Node), source.KindText,
                    Revision(version), Revision(current));
            }
        }

        private object? Redacted(ReadOnlySpan<byte> json) => _redactor.SystemData(Decode(json));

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
        private partial void LogClusterFirst(string revision, object? node, string source, object? config);

        [LoggerMessage(LogLevel.Information,
            "Saw config for bucket [{Bucket}] for the first time, at revision {Revision}, from {Node} ({Source}): {Config}")]
        private partial void LogBucketFirst(object? bucket, string revision, object? node, string source, object? config);

        [LoggerMessage(Message =
            "Change to cluster-level config (revision {Previous} -> {Revision}) [{Changes}] from {Node} ({Source}): {Config}")]
        private partial void LogClusterChange(LogLevel level, string previous, string revision, string changes,
            object? node, string source, object? config);

        [LoggerMessage(Message =
            "Change to config for bucket [{Bucket}] (revision {Previous} -> {Revision}) [{Changes}] from {Node} ({Source}): {Config}")]
        private partial void LogBucketChange(LogLevel level, object? bucket, string previous, string revision,
            string changes, object? node, string source, object? config);

        [LoggerMessage(LogLevel.Debug,
            "Ignored cluster-level config from {Node} ({Source}): revision {Revision} is older than current {Current}")]
        private partial void LogClusterOlder(object? node, string source, string revision, string current);

        [LoggerMessage(LogLevel.Debug,
            "Ignored config for bucket [{Bucket}] from {Node} ({Source}): revision {Revision} is older than current {Current}")]
        private partial void LogBucketOlder(object? bucket, object? node, string source, string revision,
            string current);

        [LoggerMessage(LogLevel.Warning,
            "Ignored config from {Node} ({Source}), as it could not be parsed ({Error}): {Config}")]
        private partial void LogUnparseable(object? node, string source, string error, object? config);

        [LoggerMessage(LogLevel.Warning,
            "Ignored config for bucket [{Bucket}] from {Node} ({Source}), as it could not be parsed ({Error}): {Config}")]
        private partial void LogUnparseableBucket(object? bucket, object? node, string source, string error,
            object? config);
    }
}
