#nullable enable
using System;
using System.Text;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// The parts of a config that changed from the latest config received, as RFC 0087 names them.
    /// </summary>
    [Flags]
    internal enum ConfigChanges
    {
        None = 0,

        // Cluster-level and bucket configs.
        Nodes = 1 << 0,
        ClusterCapabilities = 1 << 1,
        ClusterIdentity = 1 << 2,

        // Bucket configs only.
        BucketCapabilities = 1 << 3,
        Locator = 1 << 4,
        BucketType = 1 << 5,
        BucketUuid = 1 << 6,
        FastForwardMap = 1 << 7,
        NumReplicas = 1 << 8,
        NumPartitions = 1 << 9,
        PartitionMap = 1 << 10,
        CollectionsManifest = 1 << 11,
    }

    internal static class ConfigChangesExtensions
    {
        /// <summary>
        /// The categories that RFC 0087 compares for a cluster-level config.
        /// </summary>
        public const ConfigChanges ClusterCategories =
            ConfigChanges.Nodes | ConfigChanges.ClusterCapabilities | ConfigChanges.ClusterIdentity;

        // PARTITION_MAP changes very often during a rebalance, and COLLECTIONS_MANIFEST on each scope or
        // collection create or drop, so they alone do not make a change meaningful.
        private const ConfigChanges NotMeaningful = ConfigChanges.PartitionMap | ConfigChanges.CollectionsManifest;

        /// <summary>
        /// Whether any category that RFC 0087 calls meaningful changed. Such a change is logged at INFO.
        /// </summary>
        public static bool IsMeaningful(this ConfigChanges changes) => (changes & ~NotMeaningful) != ConfigChanges.None;

        /// <summary>
        /// The categories in RFC 0087 form, for example "NODES, FAST_FORWARD_MAP". Empty for no change.
        /// </summary>
        public static string ToCategoryList(this ConfigChanges changes)
        {
            if (changes == ConfigChanges.None)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            Append(builder, changes, ConfigChanges.Nodes, "NODES");
            Append(builder, changes, ConfigChanges.ClusterCapabilities, "CLUSTER_CAPABILITIES");
            Append(builder, changes, ConfigChanges.ClusterIdentity, "CLUSTER_IDENTITY");
            Append(builder, changes, ConfigChanges.BucketCapabilities, "BUCKET_CAPABILITIES");
            Append(builder, changes, ConfigChanges.Locator, "LOCATOR");
            Append(builder, changes, ConfigChanges.BucketType, "BUCKET_TYPE");
            Append(builder, changes, ConfigChanges.BucketUuid, "BUCKET_UUID");
            Append(builder, changes, ConfigChanges.FastForwardMap, "FAST_FORWARD_MAP");
            Append(builder, changes, ConfigChanges.NumReplicas, "NUM_REPLICAS");
            Append(builder, changes, ConfigChanges.NumPartitions, "NUM_PARTITIONS");
            Append(builder, changes, ConfigChanges.PartitionMap, "PARTITION_MAP");
            Append(builder, changes, ConfigChanges.CollectionsManifest, "COLLECTIONS_MANIFEST");
            return builder.ToString();
        }

        private static void Append(StringBuilder builder, ConfigChanges changes, ConfigChanges category, string name)
        {
            if ((changes & category) == ConfigChanges.None)
            {
                return;
            }

            if (builder.Length > 0)
            {
                builder.Append(", ");
            }

            builder.Append(name);
        }
    }
}
