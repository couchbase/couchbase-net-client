#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Logging;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Couchbase.UnitTests.Core.Diagnostics.Metrics;

// NCBC-4460. RFC 0087 "App telemetry".
[Collection("AppTelemetry")]
public class AppTelemetryLogTests
{
    private static readonly Uri NodeA = new("ws://127.0.0.1:1/_appTelemetry");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    #region App telemetry is off

    [Fact]
    public void DisabledByTheUser_LogsOffOnce()
    {
        var loggerFactory = new CapturingLoggerFactory();
        using var collector = CreateCollector(loggerFactory, options => options.WithAppTelemetryEnabled(false));

        collector.Initialize();
        collector.Initialize();

        Assert.Equal(new[] { "App telemetry is off: disabled by the user (AppTelemetry.Enabled is false)" },
            InfoAndAbove(loggerFactory));
    }

    [Fact]
    public void NoEndpointAdvertised_LogsOffOnce()
    {
        var loggerFactory = new CapturingLoggerFactory();
        using var collector = CreateCollector(loggerFactory);

        collector.OnClusterConfigUpdated(CreateConfig(1, hasPath: false));
        collector.OnClusterConfigUpdated(CreateConfig(2, hasPath: false));

        Assert.Equal(new[] { "App telemetry is off: the cluster does not advertise a telemetry endpoint" },
            InfoAndAbove(loggerFactory));
    }

    // The cluster config and the bucket configs have their own handlers, and each must log the line.
    [Fact]
    public void NoEndpointAdvertisedByABucketConfig_LogsOffOnce()
    {
        var loggerFactory = new CapturingLoggerFactory();
        using var collector = CreateCollector(loggerFactory);

        collector.OnBucketConfigUpdated(CreateBucketConfig(1));
        collector.OnBucketConfigUpdated(CreateBucketConfig(2));

        Assert.Equal(new[] { "App telemetry is off: the cluster does not advertise a telemetry endpoint" },
            InfoAndAbove(loggerFactory));
    }

    [Fact]
    public void EndpointAdvertised_LogsNoOffLine()
    {
        var loggerFactory = new CapturingLoggerFactory();
        using var collector = CreateCollector(loggerFactory);

        collector.OnClusterConfigUpdated(CreateConfig(1, hasPath: true));

        Assert.Empty(InfoAndAbove(loggerFactory));
    }

    #endregion

    #region Connections

    // The loop runs synchronously until it parks on the backoff timer, so the line is logged when StartAsync returns.
    [Fact]
    public async Task ConnectFailed_IsAWarningWithTheErrorAndTheNextAttempt()
    {
        var loggerFactory = new CapturingLoggerFactory();
        using var collector = CreateCollector(loggerFactory);
        using var handler = new WebSocketClientHandler(collector,
            (_, _) => Task.FromException(new InvalidOperationException("Connection refused")), new FakeTimeProvider());
        using var cts = new CancellationTokenSource();
        handler.UpdateRemotes(new[] { NodeA });

        var loop = handler.StartAsync(cts.Token);

        var entry = Assert.Single(loggerFactory.Entries, e => e.Level >= LogLevel.Information);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal("Failed to connect to app telemetry endpoint ws://127.0.0.1:1/_appTelemetry: Connection refused; next attempt in 100ms", entry.Message);
        cts.Cancel();
        await loop.WaitAsync(Deadline);
    }

    [Fact]
    public async Task ConnectedThenClosedByTheServer_LogsBothWithTheUptime()
    {
        var loggerFactory = new CapturingLoggerFactory();
        var time = new FakeTimeProvider();
        using var collector = CreateCollector(loggerFactory);
        WebSocketClientHandler handler = null!;
        handler = new WebSocketClientHandler(collector, (remote, _) =>
        {
            handler.OnConnected(remote);
            time.Advance(TimeSpan.FromMinutes(182));
            return Task.CompletedTask;
        }, time);
        using var cts = new CancellationTokenSource();
        handler.UpdateRemotes(new[] { NodeA });

        var loop = handler.StartAsync(cts.Token);

        Assert.Equal(new[]
        {
            "Connected to app telemetry endpoint ws://127.0.0.1:1/_appTelemetry (from cluster config)",
            "Disconnected from app telemetry endpoint ws://127.0.0.1:1/_appTelemetry after 3h02m: closed by the server; next attempt in 100ms",
        }, InfoAndAbove(loggerFactory));
        cts.Cancel();
        await loop.WaitAsync(Deadline);
        handler.Dispose();
    }

    // Each session starts not connected, so a failed connect after a closed connection is a failure.
    [Fact]
    public async Task ConnectFailed_AfterAClosedConnection_IsAWarning()
    {
        var loggerFactory = new CapturingLoggerFactory();
        using var collector = CreateCollector(loggerFactory);
        var sessions = 0;
        WebSocketClientHandler handler = null!;
        handler = new WebSocketClientHandler(collector, (remote, token) =>
        {
            switch (++sessions)
            {
                case 1:
                    handler.OnConnected(remote);
                    // A new remote set wakes the loop at once, so the next session runs without a timer.
                    handler.UpdateRemotes(new[] { NodeA });
                    return Task.CompletedTask;
                case 2:
                    return Task.FromException(new InvalidOperationException("Connection refused"));
                default:
                    return Task.Delay(Timeout.Infinite, token);
            }
        }, new FakeTimeProvider());
        using var cts = new CancellationTokenSource();
        handler.UpdateRemotes(new[] { NodeA });

        var loop = handler.StartAsync(cts.Token);

        Assert.Equal(2, sessions);
        Assert.StartsWith("Failed to connect to app telemetry endpoint", InfoAndAbove(loggerFactory).Last());
        cts.Cancel();
        await loop.WaitAsync(Deadline);
        handler.Dispose();
    }

    [Fact]
    public async Task Connected_ToTheUserEndpoint_GivesItsSource()
    {
        var loggerFactory = new CapturingLoggerFactory();
        using var collector = CreateCollector(loggerFactory, options => options.WithAppTelemetryEndpoint(NodeA));
        WebSocketClientHandler handler = null!;
        handler = new WebSocketClientHandler(collector, (remote, token) =>
        {
            handler.OnConnected(remote);
            return Task.Delay(Timeout.Infinite, token);
        }, new FakeTimeProvider());
        using var cts = new CancellationTokenSource();
        handler.UpdateRemotes(new[] { NodeA });

        var loop = handler.StartAsync(cts.Token);
        cts.Cancel();
        await loop.WaitAsync(Deadline);

        Assert.Equal(new[]
        {
            "Connected to app telemetry endpoint ws://127.0.0.1:1/_appTelemetry (from the AppTelemetry.Endpoint setting)",
            "Disconnected from app telemetry endpoint ws://127.0.0.1:1/_appTelemetry after 0ms: the cluster is closing",
        }, InfoAndAbove(loggerFactory));
        handler.Dispose();
    }

    // The application's endpoint can hold a password or a token, which no line may give.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Endpoint_IsLoggedWithoutItsSecrets(bool connects)
    {
        var endpoint = new Uri("ws://alice:S3cret@127.0.0.1:1/path?token=T0ken");
        var loggerFactory = new CapturingLoggerFactory();
        using var collector = CreateCollector(loggerFactory, options => options.WithAppTelemetryEndpoint(endpoint));
        WebSocketClientHandler handler = null!;
        handler = new WebSocketClientHandler(collector, (remote, token) =>
        {
            // Gives the ws:// warning. It does not connect.
            handler.CreateWebSocket(remote, out _).Dispose();
            if (!connects)
            {
                return Task.FromException(new InvalidOperationException("Connection refused"));
            }

            handler.OnConnected(remote);
            return Task.Delay(Timeout.Infinite, token);
        }, new FakeTimeProvider());
        using var cts = new CancellationTokenSource();
        handler.UpdateRemotes(new[] { endpoint });

        var loop = handler.StartAsync(cts.Token);
        cts.Cancel();
        await loop.WaitAsync(Deadline);

        var lines = InfoAndAbove(loggerFactory);
        Assert.Equal(connects ? 3 : 2, lines.Count);
        Assert.All(lines, line => Assert.Contains("ws://127.0.0.1:1/path", line));
        Assert.DoesNotContain(loggerFactory.Entries, e =>
            e.Message.Contains("alice") || e.Message.Contains("S3cret") || e.Message.Contains("T0ken"));
        handler.Dispose();
    }

    [Theory]
    [InlineData("ws://10.0.0.12:8091/_appTelemetry", "ws://10.0.0.12:8091/_appTelemetry")]
    [InlineData("wss://user:pass@host.example.com/a?token=x#y", "wss://host.example.com/a")]
    [InlineData("user:pass@host.example.com/a", "(not a ws:// or wss:// URI)")]
    [InlineData("/pass", "(not a ws:// or wss:// URI)")]
    [InlineData(null, null)]
    public void EndpointText_LeavesOutTheSecrets(string? endpoint, string? expected) =>
        Assert.Equal(expected, AppTelemetryEndpointText.For(
            endpoint is null ? null : new Uri(endpoint, UriKind.RelativeOrAbsolute)));

    [Fact]
    public async Task Endpoint_IsRedactedAsSystemData()
    {
        var loggerFactory = new CapturingLoggerFactory();
        using var collector = CreateCollector(loggerFactory, options => options.RedactionLevel = RedactionLevel.Full);
        using var handler = new WebSocketClientHandler(collector,
            (_, _) => Task.FromException(new InvalidOperationException("Connection refused")), new FakeTimeProvider());
        using var cts = new CancellationTokenSource();
        handler.UpdateRemotes(new[] { NodeA });

        var loop = handler.StartAsync(cts.Token);

        Assert.Contains("<sd>ws://127.0.0.1:1/_appTelemetry</sd>", Assert.Single(InfoAndAbove(loggerFactory)));
        cts.Cancel();
        await loop.WaitAsync(Deadline);
    }

    [Theory]
    [InlineData(45, "45s")]
    [InlineData(725, "12m05s")]
    [InlineData(10920, "3h02m")]
    public void FormatUptime_IsShort(int seconds, string expected)
    {
        Assert.Equal(expected, WebSocketClientHandler.FormatUptime(TimeSpan.FromSeconds(seconds)));
    }

    #endregion

    #region Helpers

    private static AppTelemetryCollector CreateCollector(CapturingLoggerFactory loggerFactory,
        Action<ClusterOptions>? configure = null)
    {
        var options = new ClusterOptions().WithPasswordAuthentication("username", "password").WithLogging(loggerFactory);
        configure?.Invoke(options);
        var context = new ClusterContext(null, options);
        return new AppTelemetryCollector(context, new Redactor(options.RedactionLevel),
            new Logger<AppTelemetryCollector>(loggerFactory));
    }

    private static IReadOnlyList<string> InfoAndAbove(CapturingLoggerFactory loggerFactory) =>
        loggerFactory.Entries.Where(e => e.Level >= LogLevel.Information && e.Category.Contains(".AppTelemetry."))
            .Select(e => e.Message)
            .ToList();

    private static ClusterConfig CreateConfig(ulong rev, bool hasPath) =>
        JsonSerializer.Deserialize(ConfigJson(rev, hasPath), InternalSerializationContext.Default.ClusterConfig)!;

    private static BucketConfig CreateBucketConfig(ulong rev) =>
        JsonSerializer.Deserialize(ConfigJson(rev, hasPath: false, "default"),
            InternalSerializationContext.Default.BucketConfig)!;

    private static string ConfigJson(ulong rev, bool hasPath, string? bucketName = null)
    {
        var config = new Dictionary<string, object>
        {
            ["rev"] = rev,
            ["nodesExt"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["hostname"] = "127.0.0.1",
                    ["services"] = new Dictionary<string, int> { ["mgmt"] = 1, ["kv"] = 11210 },
                    ["appTelemetryPath"] = hasPath ? "/_appTelemetry" : null,
                },
            },
        };
        if (bucketName is not null)
        {
            config["name"] = bucketName;
        }

        return JsonSerializer.Serialize(config);
    }

    #endregion
}
