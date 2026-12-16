#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Couchbase.Client.Transactions.Config;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Diagnostics.Tracing.OrphanResponseReporting;
using Couchbase.Core.Diagnostics.Tracing.ThresholdTracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.Logging;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Couchbase.UnitTests.Core.Logging
{
    // NCBC-4460. RFC 0087 "SDK startup", "Multiple Cluster objects" and "Credentials never logged".
    public class SdkStartupLogTests
    {
        private const string Password = "S3cret-p@ss-4460";
        private const string UserName = "app-user-4460";

        #region Startup line

        [Fact]
        public void NewCluster_LogsOneStartupLineWithTheFacts()
        {
            var connectionString = UniqueConnectionString();
            var loggerFactory = new CapturingLoggerFactory();

            using var cluster = CreateCluster(connectionString, loggerFactory);

            var line = Assert.Single(StartupLines(loggerFactory));
            Assert.StartsWith($"SDK started: {SdkStartupLog.SdkVersion}, ", line);
            Assert.Contains($", {SdkStartupLog.Platform()}, ", line);
            Assert.Matches("(server|workstation) GC(, GC memory limit [0-9]+MB)?, [0-9]+ CPUs", line);
            Assert.Contains($"{Environment.ProcessorCount} CPUs", line);
            Assert.Contains($"instance {cluster.Context.InstanceId.Text}, ", line);
            Assert.Contains($", {connectionString}, 1 Cluster open for this connection string", line);
            Assert.Contains("config {", line);
        }

        // RFC 0087: a fact that cannot be read must not stop the line. Here the settings cannot be read.
        [Fact]
        public void AFactThatCannotBeRead_DoesNotStopTheLine()
        {
            var loggerFactory = new CapturingLoggerFactory();

            SdkStartupLog.Log(loggerFactory.CreateLogger("test"), new Redactor(RedactionLevel.None),
                new ClusterOptions { TlsSettings = null! }, SdkInstanceId.Standalone, "couchbase://host", (1, 1));

            var line = Assert.Single(StartupLines(loggerFactory));
            Assert.StartsWith($"SDK started: {SdkStartupLog.SdkVersion}, ", line);
            Assert.EndsWith("config unknown", line);
            var cause = Assert.Single(loggerFactory.Entries,
                e => e.Message == "The SDK could not read a fact for its startup line.");
            Assert.Equal(LogLevel.Debug, cause.Level);
            Assert.IsType<NullReferenceException>(cause.Exception);
        }

        // RFC 0087: the instance ID is written as in the HELLO connection ID, so one search finds it in both logs.
        [Fact]
        public void InstanceId_IsWrittenAsInTheConnectionId()
        {
            var loggerFactory = new CapturingLoggerFactory();
            using var cluster = CreateCluster(UniqueConnectionString(), loggerFactory);

            Assert.Matches("^[0-9a-f]{16}$", cluster.Context.InstanceId.Text);
        }

        [Fact]
        public void Settings_AreValidJsonWithTheValuesInEffect()
        {
            var options = new ClusterOptions { KvTimeout = TimeSpan.FromMilliseconds(2500), NumKvConnections = 3 };
            options.TlsSettings.KvIgnoreRemoteCertificateNameMismatch = true;

            using var settings = JsonDocument.Parse(SdkStartupLog.Settings(options, new Redactor(RedactionLevel.None)));

            var root = settings.RootElement;
            Assert.Equal("2.5s", root.GetProperty("KvTimeout").GetString());
            Assert.Equal(3, root.GetProperty("NumKvConnections").GetInt32());
            Assert.True(root.GetProperty("TlsSettings").GetProperty("KvIgnoreRemoteCertificateNameMismatch").GetBoolean());
            Assert.Equal("auto", root.GetProperty("NetworkResolution").GetString());
            Assert.Equal("0.83", root.GetProperty("CompressionMinRatio").GetRawText());
        }

        // The list is written by hand, so this test fails when an option is added and not logged.
        [Theory]
        [MemberData(nameof(OptionTypes))]
        public void Settings_GiveEveryOption(Type optionType, string path)
        {
            using var settings = JsonDocument.Parse(SdkStartupLog.Settings(new ClusterOptions(),
                new Redactor(RedactionLevel.None)));
            var node = settings.RootElement;
            foreach (var part in path.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries))
            {
                node = node.GetProperty(part);
            }

            var missing = optionType
                .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(property => property.Name)
                .Where(name => !NotInTheList.ContainsKey(name) || !NotInTheList[name].Contains(optionType))
                .Where(name => !node.TryGetProperty(name, out _))
                .ToList();

            Assert.Empty(missing);
        }

        public static IEnumerable<object[]> OptionTypes() => new[]
        {
            new object[] { typeof(ClusterOptions), "" },
            new object[] { typeof(TlsSettings), nameof(ClusterOptions.TlsSettings) },
            new object[] { typeof(AppTelemetryOptions), nameof(ClusterOptions.AppTelemetry) },
            new object[] { typeof(TracingOptions), nameof(ClusterOptions.TracingOptions) },
            new object[] { typeof(ThresholdOptions), nameof(ClusterOptions.ThresholdOptions) },
            new object[] { typeof(OrphanOptions), nameof(ClusterOptions.OrphanTracingOptions) },
            new object[] { typeof(CircuitBreakerConfiguration), nameof(ClusterOptions.CircuitBreakerConfiguration) },
            new object[] { typeof(TuningOptions), nameof(ClusterOptions.Tuning) },
            new object[] { typeof(ExperimentalOptions), nameof(ClusterOptions.Experiments) },
            new object[] { typeof(TransactionsConfig), nameof(ClusterOptions.TransactionsConfig) },
            new object[] { typeof(TransactionCleanupConfig), "TransactionsConfig.CleanupConfig" },
        };

        // The options that the list leaves out on purpose, and why.
        private static readonly Dictionary<string, Type[]> NotInTheList = new()
        {
            // The connection string is in the line itself, without user info.
            ["ConnectionString"] = new[] { typeof(ClusterOptions) },
            // Credentials are never logged (RFC 0087).
            ["UserName"] = new[] { typeof(ClusterOptions) },
            ["Password"] = new[] { typeof(ClusterOptions) },
            // Obsolete options that only forward to TlsSettings, which gives them.
            ["IgnoreRemoteCertificateNameMismatch"] = new[] { typeof(ClusterOptions) },
            ["KvIgnoreRemoteCertificateNameMismatch"] = new[] { typeof(ClusterOptions) },
            ["KvCertificateCallbackValidation"] = new[] { typeof(ClusterOptions) },
            ["HttpIgnoreRemoteCertificateMismatch"] = new[] { typeof(ClusterOptions) },
            ["HttpCertificateCallbackValidation"] = new[] { typeof(ClusterOptions) },
            ["EnabledSslProtocols"] = new[] { typeof(ClusterOptions) },
            ["EnableCertificateRevocation"] = new[] { typeof(ClusterOptions) },
            // Not supported on Windows, where the list leaves it out.
            ["EnabledTlsCipherSuites"] = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? new[] { typeof(ClusterOptions) } : Array.Empty<Type>(),
        };

        [Fact]
        public void Settings_ObjectOptionsGiveTheirTypeAndCallbacksGiveOnlySet()
        {
            var options = new ClusterOptions();
            options.TlsSettings.KvCertificateValidationCallback = (_, _, _, _) => true;

            using var settings = JsonDocument.Parse(SdkStartupLog.Settings(options, new Redactor(RedactionLevel.None)));

            var tls = settings.RootElement.GetProperty("TlsSettings");
            Assert.Equal("set", tls.GetProperty("KvCertificateValidationCallback").GetString());
            Assert.Equal("none", tls.GetProperty("HttpCertificateValidationCallback").GetString());
        }

        [Fact]
        public void Redaction_TagsTheConnectionStringAndTheBucketNames()
        {
            var connectionString = UniqueConnectionString();
            var loggerFactory = new CapturingLoggerFactory();
            var options = Options(connectionString, loggerFactory);
            options.RedactionLevel = RedactionLevel.Full;
            options.Buckets = new List<string> { "travel-sample" };

            using var cluster = new Cluster(options);

            var line = Assert.Single(StartupLines(loggerFactory));
            Assert.Contains($"<sd>{connectionString}</sd>", line);
            Assert.Contains("\"Buckets\":[\"<md>travel-sample</md>\"]", line);
        }

        [Theory]
        [InlineData(75, "75ms")]
        [InlineData(2500, "2.5s")]
        [InlineData(60000, "60s")]
        [InlineData(-1, "infinite")]
        public void FormatDuration_IsShort(int milliseconds, string expected)
        {
            Assert.Equal(expected, SdkStartupLog.FormatDuration(TimeSpan.FromMilliseconds(milliseconds)));
        }

        #endregion

        #region Credentials never logged

        [Fact]
        public void StartupLine_GivesNoCredential()
        {
            var connectionString = UniqueConnectionString(userInfo: "alice-4460@");
            var loggerFactory = new CapturingLoggerFactory();

            using var cluster = CreateCluster(connectionString, loggerFactory);

            var text = string.Join("\n", loggerFactory.Entries.Select(e => e.Message));
            Assert.Single(StartupLines(loggerFactory));
            Assert.DoesNotContain(Password, text);
            Assert.DoesNotContain(UserName, text);
            Assert.DoesNotContain("alice-4460", text);
            Assert.Contains("\"Authenticator\":\"PasswordAuthenticator\"", text);
        }

        #endregion

        // The application's telemetry endpoint can hold a password too.
        [Fact]
        public void StartupLine_GivesTheAppTelemetryEndpointWithoutItsSecrets()
        {
            var loggerFactory = new CapturingLoggerFactory();
            var options = Options(UniqueConnectionString(), loggerFactory);
            options.AppTelemetry.Endpoint = new Uri("wss://alice:S3cret@telemetry.example.com/path?token=T0ken");

            using var cluster = new Cluster(options);

            var line = Assert.Single(StartupLines(loggerFactory));
            Assert.Contains("\"Endpoint\":\"wss://telemetry.example.com/path\"", line);
            Assert.DoesNotContain("S3cret", line);
            Assert.DoesNotContain("T0ken", line);
        }

        #region Multiple Cluster objects

        [Fact]
        public void SecondOpenCluster_ForTheSameConnectionString_LogsAWarning()
        {
            var connectionString = UniqueConnectionString();
            var loggerFactory = new CapturingLoggerFactory();

            using var first = CreateCluster(connectionString, loggerFactory);
            Assert.Empty(Warnings(loggerFactory));
            using var second = CreateCluster(connectionString, loggerFactory);

            var warning = Assert.Single(Warnings(loggerFactory));
            Assert.StartsWith($"2 SDK Cluster objects are now open at once for {connectionString}, above the warning limit of 1.", warning);
            Assert.Contains("MaxAllowedInstances", warning);
            Assert.Contains("2 Cluster open for this connection string", StartupLines(loggerFactory)[1]);
        }

        // RFC 0087 lets the SDK count per connection string, so connecting to two clusters gives no warning.
        [Fact]
        public void OpenClusters_ForOtherConnectionStrings_LogNoWarning()
        {
            var loggerFactory = new CapturingLoggerFactory();

            using var first = CreateCluster(UniqueConnectionString(), loggerFactory);
            using var second = CreateCluster(UniqueConnectionString(), loggerFactory);

            Assert.Empty(Warnings(loggerFactory));
        }

        [Fact]
        public void DisposedCluster_IsNoLongerCounted_AndADoubleDisposeReleasesOnce()
        {
            var connectionString = UniqueConnectionString();
            var loggerFactory = new CapturingLoggerFactory();
            using var kept = CreateCluster(connectionString, loggerFactory);

            var disposed = CreateCluster(connectionString, loggerFactory);
            disposed.Dispose();
            disposed.Dispose();
            using var next = CreateCluster(connectionString, loggerFactory);

            // The second and the third each took the count to 2, so each logged the warning. Had the double dispose
            // released two counts, the third would be at 1.
            Assert.Equal(2, Warnings(loggerFactory).Count);
            Assert.Contains("2 Cluster open for this connection string", StartupLines(loggerFactory)[2]);
        }

        [Fact]
        public void MaxAllowedInstances_RaisesTheLimit()
        {
            var connectionString = UniqueConnectionString();
            var loggerFactory = new CapturingLoggerFactory();

            using var first = CreateCluster(connectionString, loggerFactory, maxAllowedInstances: 2);
            using var second = CreateCluster(connectionString, loggerFactory, maxAllowedInstances: 2);

            Assert.Empty(Warnings(loggerFactory));
        }

        [Fact]
        public void MaxAllowedInstances_FromTheConnectionString()
        {
            var options = new ClusterOptions().WithConnectionString("couchbase://localhost?max_allowed_instances=4");

            Assert.Equal(4, options.MaxAllowedInstances);
        }

        [Fact]
        public void MaxAllowedInstances_Negative_Throws()
        {
            Assert.Throws<InvalidArgumentException>(() => new ClusterOptions { MaxAllowedInstances = -1 });
        }

        [Fact]
        public void OpenClusters_CountsPerKeyAndInAll()
        {
            var open = new OpenClusters();

            Assert.Equal((1, 1), open.Open("a"));
            Assert.Equal((1, 2), open.Open("b"));
            Assert.Equal((2, 3), open.Open("a"));
            open.Close("a");
            open.Close("unknown");
            Assert.Equal((2, 3), open.Open("a"));
        }

        #endregion

        #region Risky security config

        [Fact]
        public void SafeConfig_LogsNoSecurityWarning()
        {
            Assert.Empty(RiskyConfigWarnings(new ClusterOptions().WithConnectionString("couchbases://cb.example.com")));
        }

        [Fact]
        public void IgnoreNameMismatch_LogsAWarningForEachService()
        {
            var options = new ClusterOptions().WithConnectionString("couchbases://cb.example.com");
            options.TlsSettings.KvIgnoreRemoteCertificateNameMismatch = true;
            options.TlsSettings.HttpIgnoreRemoteCertificateNameMismatch = true;

            Assert.Collection(RiskyConfigWarnings(options),
                w => Assert.StartsWith("Server certificate host name verification is disabled for KV connections (TlsSettings.KvIgnoreRemoteCertificateNameMismatch=true)", w),
                w => Assert.StartsWith("Server certificate host name verification is disabled for HTTP connections (TlsSettings.HttpIgnoreRemoteCertificateNameMismatch=true)", w));
        }

        // A callback replaces all of the SDK's checks, so the name mismatch setting has no effect and is not reported.
        [Fact]
        public void ValidationCallback_LogsThatItReplacesTheChecks()
        {
            var options = new ClusterOptions().WithConnectionString("couchbases://cb.example.com");
            options.TlsSettings.KvCertificateValidationCallback = (_, _, _, _) => true;
            options.TlsSettings.KvIgnoreRemoteCertificateNameMismatch = true;

            var warning = Assert.Single(RiskyConfigWarnings(options));
            Assert.StartsWith("Server certificate verification for KV connections is done by an application callback (TlsSettings.KvCertificateValidationCallback)", warning);
        }

        // The certificate settings take effect only with TLS.
        [Fact]
        public void CertificateSettingsWithoutTls_LogNoWarning()
        {
            var options = new ClusterOptions().WithConnectionString("couchbase://db.example.com");
            options.TlsSettings.KvIgnoreRemoteCertificateNameMismatch = true;

            Assert.Empty(RiskyConfigWarnings(options));
        }

        [Fact]
        public void CapellaWithoutTls_LogsAWarning()
        {
            var warning = Assert.Single(RiskyConfigWarnings(
                new ClusterOptions().WithConnectionString("couchbase://cb.abc123.cloud.couchbase.com")));

            Assert.StartsWith("The connection string uses a Capella host name, but TLS is not enabled.", warning);
            Assert.Contains("couchbases://", warning);
        }

        // RFC 0087: once per Cluster, at creation, not on each connect.
        [Fact]
        public void NewCluster_LogsTheSecurityWarningsOnce()
        {
            var loggerFactory = new CapturingLoggerFactory();
            var options = Options($"couchbase://cb.{Guid.NewGuid():N}.cloud.couchbase.com", loggerFactory);

            using var cluster = new Cluster(options);

            Assert.Single(loggerFactory.Entries, e => e.Message.StartsWith("The connection string uses a Capella host name"));
        }

        private static IReadOnlyList<string> RiskyConfigWarnings(ClusterOptions options)
        {
            var loggerFactory = new CapturingLoggerFactory();
            SdkStartupLog.LogRiskySecurityConfig(loggerFactory.CreateLogger("test"), options);
            return loggerFactory.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();
        }

        #endregion

        #region Helpers

        private static string UniqueConnectionString(string userInfo = "") =>
            $"couchbase://{userInfo}startup-{Guid.NewGuid():N}.example.com";

        private static ClusterOptions Options(string connectionString, ILoggerFactory loggerFactory) =>
            new ClusterOptions()
                .WithConnectionString(connectionString)
                .WithPasswordAuthentication(UserName, Password)
                .WithLogging(loggerFactory);

        private static Cluster CreateCluster(string connectionString, ILoggerFactory loggerFactory,
            int maxAllowedInstances = 1)
        {
            var options = Options(connectionString, loggerFactory);
            options.MaxAllowedInstances = maxAllowedInstances;
            return new Cluster(options);
        }

        private static IReadOnlyList<string> StartupLines(CapturingLoggerFactory loggerFactory) =>
            loggerFactory.Entries
                .Where(e => e.Level == LogLevel.Information && e.Message.StartsWith("SDK started: "))
                .Select(e => e.Message)
                .ToList();

        private static IReadOnlyList<string> Warnings(CapturingLoggerFactory loggerFactory) =>
            loggerFactory.Entries
                .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("SDK Cluster objects are now open"))
                .Select(e => e.Message)
                .ToList();

        #endregion
    }
}
