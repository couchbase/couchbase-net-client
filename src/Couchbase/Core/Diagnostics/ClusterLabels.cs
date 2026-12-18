namespace Couchbase.Core.Diagnostics;
#nullable enable

/// <summary>
/// The name and the UUID of the cluster, as spans and metrics show them. An instance never changes, so a reader
/// always gets a name and a UUID that belong together.
/// </summary>
internal sealed class ClusterLabels(string? clusterName, string? clusterUuid)
{
    public string? ClusterUuid { get; } = clusterUuid;
    public string? ClusterName { get; } = clusterName;

    public bool IsSame(string? clusterName, string? clusterUuid) =>
        ClusterName == clusterName && ClusterUuid == clusterUuid;
}
