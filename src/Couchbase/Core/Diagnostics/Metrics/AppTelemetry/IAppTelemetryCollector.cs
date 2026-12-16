using System;
using Couchbase.Core.Compatibility;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Authentication.Authenticators;

namespace Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
#nullable enable

[InterfaceStability(Level.Volatile)]
internal interface IAppTelemetryCollector : IDisposable
{
    /// <summary>
    /// Increments metrics for a given operation. Called directly from the hot path
    /// via <see cref="MetricTracker.AppTelemetry.TrackOperation"/>.
    /// </summary>
    void IncrementMetrics(TimeSpan? operationLatency, string? node, string? alternateNode, string? nodeUuid,
        AppTelemetryServiceType serviceType,
        AppTelemetryCounterType counterType,
        AppTelemetryRequestType? requestType = null,
        string? bucket = null);

    /// <summary>
    /// Records a KV latency in the histogram only, with no counter. Called via
    /// <see cref="MetricTracker.AppTelemetry.TrackLatency"/>.
    /// </summary>
    void RecordLatency(TimeSpan latency, string? node, string? alternateNode, string? nodeUuid,
        AppTelemetryRequestType requestType, string? bucket);

    void Initialize();

    /// <summary>
    /// Updates the App Telemetry endpoints from a cluster config.
    /// </summary>
    void OnClusterConfigUpdated(ClusterConfig config);

    /// <summary>
    /// Updates the App Telemetry endpoints from a bucket config.
    /// </summary>
    void OnBucketConfigUpdated(BucketConfig config);

    /// <summary>
    /// Drops the App Telemetry endpoints of a bucket that is no longer tracked, such as a closed bucket.
    /// </summary>
    void OnConfigRemoved(string configName);

    void Disable();
    void Enable();

    bool TryExportMetricsAndReset(out string metricsString);

    ClusterContext? ClusterContext { get; set; }
    TimeSpan Backoff { get; set; }
    TimeSpan PingInterval { get; set; }
    TimeSpan PingTimeout { get; set; }
    IAuthenticator? Authenticator { get; set; }

    /// <summary>
    /// The App Telemetry endpoint the application configured, as read when the collector was created. Null when the
    /// remotes come from the cluster. This is the endpoint that must never be given the cluster's credentials.
    /// </summary>
    Uri? OverrideEndpoint { get; }
}
