#nullable enable
namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// What a config describes: the cluster, or one bucket. A bucket can have any name, so the cluster has none.
    /// </summary>
    /// <param name="BucketName">The name of the bucket, or null for the cluster.</param>
    internal readonly record struct ConfigScope(string? BucketName)
    {
        /// <summary>
        /// The scope of <paramref name="config"/>, from its type.
        /// </summary>
        public static ConfigScope Of(ConfigBase config) => new((config as BucketConfig)?.Name);

        public bool IsCluster => BucketName is null;
    }
}
