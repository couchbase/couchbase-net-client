#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

namespace Couchbase.Core.Logging
{
    /// <summary>
    /// The INFO line that a new <see cref="Cluster"/> logs about the SDK and its settings (RFC 0087, "SDK startup"),
    /// and the WARN when too many Cluster objects are open (RFC 0087, "Multiple Cluster objects").
    /// </summary>
    /// <remarks>
    /// The setting list is written by hand, as the SDK has AOT and trim annotations. A unit test fails when an option is
    /// not in it. It never gives a credential: no authenticator, user name, password, token or key (RFC 0087,
    /// "Credentials never logged").
    /// </remarks>
    internal static partial class SdkStartupLog
    {
        /// <summary>
        /// The SDK name, version and git hash, for example "couchbase-net-client 3.11.0 (git 1a2b3c4d5e)".
        /// </summary>
        internal static readonly string SdkVersion = Fact(ReadSdkVersion);

        /// <summary>
        /// Logs the startup line, and the WARN when the open Clusters for this connection string are above the limit.
        /// </summary>
        public static void Log(ILogger logger, IRedactor redactor, ClusterOptions options, SdkInstanceId instanceId,
            string connectionString, (int ForKey, int Total) open)
        {
            try
            {
                if (logger.IsEnabled(LogLevel.Information))
                {
                    LogStarted(logger, SdkVersion, Fact(Platform, logger), Fact(Memory, logger), Environment.ProcessorCount, instanceId.Text,
                        redactor.SystemData(connectionString), open.ForKey, open.Total,
                        Fact(() => Settings(options, redactor), logger));
                }

                LogRiskySecurityConfig(logger, options);

                if (open.ForKey > options.MaxAllowedInstances)
                {
                    LogTooManyClusters(logger, open.ForKey, redactor.SystemData(connectionString),
                        options.MaxAllowedInstances);
                }
            }
            catch (Exception e)
            {
                // A startup log must never stop the Cluster from being created.
                logger.LogDebug(e, "The SDK could not write its startup line.");
            }
        }

        /// <summary>
        /// Logs a WARN for each risky security setting (RFC 0087, "Risky security config").
        /// </summary>
        /// <remarks>
        /// The certificate settings take effect only with TLS, so they are checked only then. A name mismatch setting
        /// turns off the host name check and keeps the certificate chain check. A validation callback replaces all of
        /// the SDK's checks, and the SDK cannot tell what the callback checks.
        /// </remarks>
        internal static void LogRiskySecurityConfig(ILogger logger, ClusterOptions options)
        {
            if (!logger.IsEnabled(LogLevel.Warning))
            {
                return;
            }

            if (options.EffectiveEnableTls)
            {
                var tls = options.TlsSettings;
                if (tls.KvCertificateValidationCallback is not null)
                {
                    LogCallbackReplacesValidation(logger, "KV", "TlsSettings.KvCertificateValidationCallback");
                }
                else if (tls.KvIgnoreRemoteCertificateNameMismatch)
                {
                    LogHostnameCheckOff(logger, "KV", "TlsSettings.KvIgnoreRemoteCertificateNameMismatch");
                }

                if (tls.HttpCertificateValidationCallback is not null)
                {
                    LogCallbackReplacesValidation(logger, "HTTP", "TlsSettings.HttpCertificateValidationCallback");
                }
                else if (tls.HttpIgnoreRemoteCertificateNameMismatch)
                {
                    LogHostnameCheckOff(logger, "HTTP", "TlsSettings.HttpIgnoreRemoteCertificateNameMismatch");
                }
            }
            else if (options.IsCapella)
            {
                LogCapellaWithoutTls(logger);
            }
        }

        /// <summary>
        /// The OS, its architecture and the .NET runtime, for example "Linux 6.8.0 X64, .NET 10.0.0".
        /// </summary>
        internal static string Platform() =>
            $"{RuntimeInformation.OSDescription.Trim()} {RuntimeInformation.OSArchitecture}, {RuntimeInformation.FrameworkDescription}";

        /// <summary>
        /// The garbage collector in use and, where the runtime gives it, the memory that it can use, for example
        /// "server GC, GC memory limit 2048MB". With no limit on the process, that is the physical memory.
        /// </summary>
        internal static string Memory()
        {
            var gc = GCSettings.IsServerGC ? "server GC" : "workstation GC";
#if NETCOREAPP3_0_OR_GREATER
            var limit = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (limit > 0)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0}, GC memory limit {1}MB", gc, limit / (1024 * 1024));
            }
#endif
            return gc;
        }

        /// <summary>
        /// A fact for the startup line, or "unknown" when it cannot be read, so that one fact never stops the line
        /// (RFC 0087, "SDK startup"). The cause goes to <paramref name="logger"/> at DEBUG.
        /// </summary>
        private static string Fact(Func<string> read, ILogger? logger = null)
        {
            try
            {
                return read();
            }
            catch (Exception e)
            {
                logger?.LogDebug(e, "The SDK could not read a fact for its startup line.");
                return "unknown";
            }
        }

        /// <summary>
        /// Every setting with the value in effect, as a JSON object. Each key is the name of the option.
        /// </summary>
        internal static string Settings(ClusterOptions options, IRedactor redactor)
        {
            using var stream = new MemoryStream();
            // Relaxed escaping keeps the redaction tags readable, as in <md>travel-sample</md>. The text goes to a log,
            // not into HTML.
            using (var writer = new Utf8JsonWriter(stream,
                       new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                WriteSettings(new SettingsWriter(writer, redactor), options);
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        // Each option of ClusterOptions and of its nested options, in the order of the class. An option that holds an
        // object gives the type of the object, or "none". The obsolete options that only forward to TlsSettings are
        // given once, under TlsSettings.
#pragma warning disable CS0618 // Obsolete options still take effect, so they are logged.
        private static void WriteSettings(SettingsWriter w, ClusterOptions o)
        {
            w.Text(nameof(o.NetworkResolution), o.NetworkResolution);
            w.Bool(nameof(o.EnableTls), o.EnableTls);
            w.Bool("EffectiveEnableTls", o.EffectiveEnableTls);
            w.Bool(nameof(o.EnableDnsSrvResolution), o.EnableDnsSrvResolution);
            w.Kind(nameof(o.DnsResolver), o.DnsResolver);
            w.Kind(nameof(o.Authenticator), o.Authenticator);
            w.Bool(nameof(o.EnableCertificateAuthentication), o.EnableCertificateAuthentication);
            w.Kind(nameof(o.X509CertificateFactory), o.X509CertificateFactory);
            w.Bool(nameof(o.ForceIpAsTargetHost), o.ForceIpAsTargetHost);
            w.MetaDataList(nameof(o.Buckets), o.Buckets);
            w.SystemText(nameof(o.PreferredServerGroup), o.PreferredServerGroup);

            w.Time(nameof(o.KvConnectTimeout), o.KvConnectTimeout);
            w.Time(nameof(o.HttpConnectTimeout), o.HttpConnectTimeout);
            w.Time(nameof(o.KvTimeout), o.KvTimeout);
            w.Time(nameof(o.KvDurabilityTimeout), o.KvDurabilityTimeout);
            w.Time(nameof(o.KvScanTimeout), o.KvScanTimeout);
            w.Time(nameof(o.ViewTimeout), o.ViewTimeout);
            w.Time(nameof(o.QueryTimeout), o.QueryTimeout);
            w.Time(nameof(o.AnalyticsTimeout), o.AnalyticsTimeout);
            w.Time(nameof(o.SearchTimeout), o.SearchTimeout);
            w.Time(nameof(o.ManagementTimeout), o.ManagementTimeout);
            w.Time(nameof(o.ConfigUpdatingTimeout), o.ConfigUpdatingTimeout);

            w.Bool(nameof(o.EnableConfigPolling), o.EnableConfigPolling);
            w.Time(nameof(o.ConfigPollInterval), o.ConfigPollInterval);
            w.Time(nameof(o.ConfigPollFloorInterval), o.ConfigPollFloorInterval);
            w.Time(nameof(o.ConfigIdleRedialTimeout), o.ConfigIdleRedialTimeout);
            w.Time(nameof(o.BootstrapPollInterval), o.BootstrapPollInterval);
            w.Int(nameof(o.BootstrapHttpPort), o.BootstrapHttpPort);
            w.Int(nameof(o.BootstrapHttpPortTls), o.BootstrapHttpPortTls);

            w.Int(nameof(o.NumKvConnections), o.NumKvConnections);
            w.Int(nameof(o.MaxKvConnections), o.MaxKvConnections);
            w.Time(nameof(o.IdleKvConnectionTimeout), o.IdleKvConnectionTimeout);
            w.Int(nameof(o.KvSendQueueCapacity), o.KvSendQueueCapacity);
            w.Int(nameof(o.MaxHttpConnections), o.MaxHttpConnections);
            w.Time(nameof(o.IdleHttpConnectionTimeout), o.IdleHttpConnectionTimeout);
            w.Time(nameof(o.HttpConnectionLifetime), o.HttpConnectionLifetime);
            w.Bool(nameof(o.EnableExpect100Continue), o.EnableExpect100Continue);
            w.Bool(nameof(o.EnableTcpKeepAlives), o.EnableTcpKeepAlives);
            w.Time(nameof(o.TcpKeepAliveTime), o.TcpKeepAliveTime);
            w.Time(nameof(o.TcpKeepAliveInterval), o.TcpKeepAliveInterval);
            w.Bool(nameof(o.ForceIPv4), o.ForceIPv4);
            w.Bool(nameof(o.UnorderedExecutionEnabled), o.UnorderedExecutionEnabled);
            w.Bool(nameof(o.EnableMutationTokens), o.EnableMutationTokens);
            w.Bool(nameof(o.EnableOperationDurationTracing), o.EnableOperationDurationTracing);
            w.Int(nameof(o.MaxAllowedInstances), o.MaxAllowedInstances);

            w.Bool(nameof(o.Compression), o.Compression);
            w.Int(nameof(o.CompressionMinSize), o.CompressionMinSize);
            w.Number(nameof(o.CompressionMinRatio), o.CompressionMinRatio);

            w.Text(nameof(o.RedactionLevel), o.RedactionLevel.ToString());
            w.Text(nameof(o.ObservabilitySemanticConvention), o.ObservabilitySemanticConvention.ToString());
            w.Kind(nameof(o.Logging), o.Logging);
            w.Kind(nameof(o.Serializer), o.Serializer);
            w.Kind(nameof(o.Transcoder), o.Transcoder);
            w.Kind(nameof(o.RetryStrategy), o.RetryStrategy);

            var tls = o.TlsSettings;
            w.Object(nameof(o.TlsSettings));
            w.Kind(nameof(tls.TrustedServerCertificateFactory), tls.TrustedServerCertificateFactory);
            w.Bool(nameof(tls.KvIgnoreRemoteCertificateNameMismatch), tls.KvIgnoreRemoteCertificateNameMismatch);
            w.Bool(nameof(tls.HttpIgnoreRemoteCertificateNameMismatch), tls.HttpIgnoreRemoteCertificateNameMismatch);
            w.Kind(nameof(tls.KvCertificateValidationCallback), tls.KvCertificateValidationCallback);
            w.Kind(nameof(tls.HttpCertificateValidationCallback), tls.HttpCertificateValidationCallback);
            w.Text(nameof(tls.EnabledSslProtocols), tls.EnabledSslProtocols.ToString());
            w.Bool(nameof(tls.EnableCertificateRevocation), tls.EnableCertificateRevocation);
            w.End();
#if NETCOREAPP3_1_OR_GREATER
            if (!OperatingSystem.IsWindows())
            {
                var suites = o.EnabledTlsCipherSuites;
                w.TextList("EnabledTlsCipherSuites", suites?.ConvertAll(suite => suite.ToString()));
            }
#endif

            var appTelemetry = o.AppTelemetry;
            w.Object(nameof(o.AppTelemetry));
            w.Bool(nameof(appTelemetry.Enabled), appTelemetry.Enabled);
            w.SystemText(nameof(appTelemetry.Endpoint), AppTelemetryEndpointText.For(appTelemetry.Endpoint));
            w.Time(nameof(appTelemetry.Backoff), appTelemetry.Backoff);
            w.Time(nameof(appTelemetry.PingInterval), appTelemetry.PingInterval);
            w.Time(nameof(appTelemetry.PingTimeout), appTelemetry.PingTimeout);
            w.End();

            var stats = o.PeriodicStats;
            w.Object(nameof(o.PeriodicStats));
            w.Text(nameof(stats.Mode), stats.Mode.ToString());
            w.Time(nameof(stats.Interval), stats.Interval);
            w.Int(nameof(stats.SubWindows), stats.SubWindows);
            w.Int(nameof(stats.SampleEvery), stats.SampleEvery);
            w.Int(nameof(stats.BreakdownOnRequestErrors), stats.BreakdownOnRequestErrors);
            w.Int(nameof(stats.BreakdownOnRequestTimeouts), stats.BreakdownOnRequestTimeouts);
            w.Int(nameof(stats.BreakdownOnUnexpectedDisconnects), stats.BreakdownOnUnexpectedDisconnects);
            w.Int(nameof(stats.BreakdownOnAvgProcessCpuPercent), stats.BreakdownOnAvgProcessCpuPercent);
            w.Time(nameof(stats.BreakdownOnSdkDelay), stats.BreakdownOnSdkDelay);
            w.Kind(nameof(stats.OnReport), stats.OnReport);
            w.End();

            var tracing = o.TracingOptions;
            w.Object(nameof(o.TracingOptions));
            w.Bool(nameof(tracing.Enabled), tracing.Enabled);
            w.Kind(nameof(tracing.RequestTracer), tracing.RequestTracer);
            w.End();

            var threshold = o.ThresholdOptions;
            w.Object(nameof(o.ThresholdOptions));
            w.Bool(nameof(threshold.Enabled), threshold.Enabled);
            w.Time(nameof(threshold.EmitInterval), threshold.EmitInterval);
            w.Int(nameof(threshold.SampleSize), threshold.SampleSize);
            w.Time(nameof(threshold.KvThreshold), threshold.KvThreshold);
            w.Time(nameof(threshold.QueryThreshold), threshold.QueryThreshold);
            w.Time(nameof(threshold.ViewsThreshold), threshold.ViewsThreshold);
            w.Time(nameof(threshold.SearchThreshold), threshold.SearchThreshold);
            w.Time(nameof(threshold.AnalyticsThreshold), threshold.AnalyticsThreshold);
            w.Kind(nameof(threshold.ThresholdListener), threshold.ThresholdListener);
            w.End();

            var orphan = o.OrphanTracingOptions;
            w.Object(nameof(o.OrphanTracingOptions));
            w.Bool(nameof(orphan.Enabled), orphan.Enabled);
            w.Time(nameof(orphan.EmitInterval), orphan.EmitInterval);
            w.Int(nameof(orphan.SampleSize), orphan.SampleSize);
            w.Kind(nameof(orphan.OrphanListener), orphan.OrphanListener);
            w.End();

            var meter = o.LoggingMeterOptions;
            w.Object(nameof(o.LoggingMeterOptions));
            w.Bool("Enabled", meter.EnabledValue);
            w.Bool("ReportingEnabled", meter.ReportingEnabledValue);
            w.Time("EmitInterval", meter.EmitIntervalValue);
            w.Kind("LoggingMeter", meter.LoggingMeterValue);
            w.End();

            var breaker = o.CircuitBreakerConfiguration;
            w.Object(nameof(o.CircuitBreakerConfiguration));
            if (breaker is not null)
            {
                w.Bool(nameof(breaker.Enabled), breaker.Enabled);
                w.Int(nameof(breaker.VolumeThreshold), breaker.VolumeThreshold);
                w.Int(nameof(breaker.ErrorThresholdPercentage), breaker.ErrorThresholdPercentage);
                w.Time(nameof(breaker.SleepWindow), breaker.SleepWindow);
                w.Time(nameof(breaker.RollingWindow), breaker.RollingWindow);
                w.Time(nameof(breaker.CanaryTimeout), breaker.CanaryTimeout);
                w.Kind(nameof(breaker.CompletionCallback), breaker.CompletionCallback);
            }
            w.End();

            var tuning = o.Tuning;
            w.Object(nameof(o.Tuning));
            w.Int(nameof(tuning.MaximumOperationBuilderCapacity), tuning.MaximumOperationBuilderCapacity);
            w.Int(nameof(tuning.MaximumRetainedOperationBuilders), tuning.MaximumRetainedOperationBuilders);
            w.Int(nameof(tuning.MaximumInFlightOperationsPerConnection), tuning.MaximumInFlightOperationsPerConnection);
            w.Bool(nameof(tuning.StreamHttpResponseBodies), tuning.StreamHttpResponseBodies);
            w.End();

            var experiments = o.Experiments;
            w.Object(nameof(o.Experiments));
            w.Bool(nameof(experiments.ChannelConnectionPools), experiments.ChannelConnectionPools);
            w.Bool(nameof(experiments.EnableHttpVersion2), experiments.EnableHttpVersion2);
            w.Bool(nameof(experiments.EnablePushConfig), experiments.EnablePushConfig);
            w.Bool(nameof(experiments.EnablePollingWithPushConfig), experiments.EnablePollingWithPushConfig);
            w.Int(nameof(experiments.MaxKvConnectAttempts), experiments.MaxKvConnectAttempts);
            w.End();

            var transactions = o.TransactionsConfig;
            w.Object(nameof(o.TransactionsConfig));
            w.Time(nameof(transactions.ExpirationTime), transactions.ExpirationTime);
            w.Time(nameof(transactions.KeyValueTimeout), transactions.KeyValueTimeout);
            w.Text(nameof(transactions.DurabilityLevel), transactions.DurabilityLevel.ToString());
            w.Kind(nameof(transactions.LoggerFactory), transactions.LoggerFactory);
            w.MetaDataText(nameof(transactions.MetadataCollection), transactions.MetadataCollection?.ToString());
            w.Text(nameof(transactions.ScanConsistency), transactions.ScanConsistency?.ToString());
            var cleanup = transactions.CleanupConfig;
            w.Object(nameof(transactions.CleanupConfig));
            w.Bool(nameof(cleanup.CleanupLostAttempts), cleanup.CleanupLostAttempts);
            w.Bool(nameof(cleanup.CleanupClientAttempts), cleanup.CleanupClientAttempts);
            w.Time(nameof(cleanup.CleanupWindow), cleanup.CleanupWindow);
            w.MetaDataList(nameof(cleanup.CollectionsList), cleanup.CollectionsList?.Select(k => k.ToString()));
            w.End();
            w.End();
        }
#pragma warning restore CS0618

        private static string ReadSdkVersion()
        {
            var informational = CurrentAssembly.Current
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (string.IsNullOrEmpty(informational))
            {
                return $"couchbase-net-client {CurrentAssembly.Version}";
            }

            // The build adds the git commit after a plus sign: 3.11.0+1a2b3c4d5e6f...
            var plus = informational!.IndexOf('+');
            if (plus < 0)
            {
                return $"couchbase-net-client {informational}";
            }

            var hash = informational.Substring(plus + 1);
            return $"couchbase-net-client {informational.Substring(0, plus)} (git {(hash.Length > 10 ? hash.Substring(0, 10) : hash)})";
        }

        /// <summary>
        /// A duration as a short text: "75ms", "2.5s", or "infinite".
        /// </summary>
        internal static string FormatDuration(TimeSpan value)
        {
            if (value == System.Threading.Timeout.InfiniteTimeSpan || value == TimeSpan.MaxValue)
            {
                return "infinite";
            }

            return value < TimeSpan.FromSeconds(1)
                ? value.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture) + "ms"
                : value.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + "s";
        }

        [LoggerMessage(1, LogLevel.Information,
            "SDK started: {Sdk}, {Platform}, {Memory}, {Cpus} CPUs, instance {Instance}, {ConnectionString}, {OpenForConnectionString} Cluster open for this connection string and {OpenTotal} in the process, config {Settings}")]
        private static partial void LogStarted(ILogger logger, string sdk, string platform, string memory, int cpus,
            string instance, object? connectionString, int openForConnectionString, int openTotal, string settings);

        [LoggerMessage(2, LogLevel.Warning,
            "{Open} SDK Cluster objects are now open at once for {ConnectionString}, above the warning limit of {Limit}. This may be a resource leak: reuse a single Cluster object, and dispose each one when it is no longer needed. If this many is intended, raise the limit with ClusterOptions.MaxAllowedInstances.")]
        private static partial void LogTooManyClusters(ILogger logger, int open, object? connectionString, int limit);

        [LoggerMessage(3, LogLevel.Warning,
            "Server certificate host name verification is disabled for {Service} connections ({Setting}=true), so the SDK cannot detect a man-in-the-middle with a trusted certificate for another host. The certificate chain is still checked. Use this for testing only.")]
        private static partial void LogHostnameCheckOff(ILogger logger, string service, string setting);

        [LoggerMessage(4, LogLevel.Warning,
            "Server certificate verification for {Service} connections is done by an application callback ({Setting}), in place of the SDK's checks. If the callback accepts any certificate, the SDK cannot detect a man-in-the-middle.")]
        private static partial void LogCallbackReplacesValidation(ILogger logger, string service, string setting);

        [LoggerMessage(5, LogLevel.Warning,
            "The connection string uses a Capella host name, but TLS is not enabled. Capella requires TLS, so connecting will fail. Use couchbases:// to enable TLS.")]
        private static partial void LogCapellaWithoutTls(ILogger logger);

        /// <summary>
        /// Writes the settings, each as a JSON value.
        /// </summary>
        private readonly struct SettingsWriter(Utf8JsonWriter writer, IRedactor redactor)
        {
            public void Bool(string name, bool value) => writer.WriteBoolean(name, value);

            public void Bool(string name, bool? value)
            {
                if (value is { } set)
                {
                    writer.WriteBoolean(name, set);
                }
                else
                {
                    writer.WriteNull(name);
                }
            }

            public void Int(string name, long value) => writer.WriteNumber(name, value);

            // A float, as the decimal of its 7 significant digits: 0.83. Writing the float or a double gives
            // 0.829999983 on .NET Framework and 0.8299999833106995 after widening.
            public void Number(string name, float value) => writer.WriteNumber(name, (decimal)value);

            public void Time(string name, TimeSpan value) => writer.WriteString(name, FormatDuration(value));

            public void Time(string name, TimeSpan? value)
            {
                if (value is { } set)
                {
                    Time(name, set);
                }
                else
                {
                    writer.WriteNull(name);
                }
            }

            public void Text(string name, string? value)
            {
                if (value is null)
                {
                    writer.WriteNull(name);
                }
                else
                {
                    writer.WriteString(name, value);
                }
            }

            public void SystemText(string name, string? value) =>
                Text(name, value is null ? null : redactor.SystemData(value)?.ToString());

            public void MetaDataText(string name, string? value) =>
                Text(name, value is null ? null : redactor.MetaData(value)?.ToString());

            public void TextList(string name, System.Collections.Generic.IEnumerable<string>? values) =>
                List(name, values, value => value);

            public void MetaDataList(string name, System.Collections.Generic.IEnumerable<string>? values)
            {
                var redactorCopy = redactor;
                List(name, values, value => redactorCopy.MetaData(value)?.ToString() ?? string.Empty);
            }

            /// <summary>
            /// The type of an object option, "none", or "set" for a callback, which never gives its target.
            /// </summary>
            public void Kind(string name, object? value) =>
                writer.WriteString(name, value switch
                {
                    null => "none",
                    Delegate => "set",
                    _ => value.GetType().Name,
                });

            public void Object(string name) => writer.WriteStartObject(name);

            public void End() => writer.WriteEndObject();

            private void List(string name, System.Collections.Generic.IEnumerable<string>? values,
                Func<string, string> format)
            {
                if (values is null)
                {
                    writer.WriteNull(name);
                    return;
                }

                writer.WriteStartArray(name);
                foreach (var value in values)
                {
                    writer.WriteStringValue(format(value));
                }

                writer.WriteEndArray();
            }
        }
    }
}
