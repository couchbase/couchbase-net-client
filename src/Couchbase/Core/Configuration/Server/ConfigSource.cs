#nullable enable

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// How the SDK received a config.
    /// </summary>
    /// <remarks>
    /// A KV config fetch does not say why it ran (bootstrap, poll or a fetch after a push), as the parse cannot see the
    /// caller. RFC 0087 makes the source optional.
    /// </remarks>
    internal enum ConfigSourceKind
    {
        /// <summary>A KV config fetch (GetClusterConfig).</summary>
        KvFetch,

        /// <summary>The config in a not-my-vbucket reply.</summary>
        NotMyVBucket,

        /// <summary>A config on an HTTP streaming connection.</summary>
        HttpStreaming,

        /// <summary>A config fetch over HTTP.</summary>
        HttpFetch,
    }

    /// <summary>
    /// The node that sent a config, and how. RFC 0087 lets the config log lines give it.
    /// </summary>
    /// <param name="Node">The node. It is formatted as host:port only when a line is logged.</param>
    /// <param name="Kind">How the config arrived.</param>
    internal readonly record struct ConfigSource(HostEndpointWithPort Node, ConfigSourceKind Kind)
    {
        /// <summary>
        /// The kind as the log lines give it, for example "KV fetch" or "HTTP streaming".
        /// </summary>
        public string KindText => Kind switch
        {
            ConfigSourceKind.KvFetch => "KV fetch",
            ConfigSourceKind.NotMyVBucket => "not-my-vbucket",
            ConfigSourceKind.HttpStreaming => "HTTP streaming",
            ConfigSourceKind.HttpFetch => "HTTP fetch",
            _ => Kind.ToString(),
        };
    }
}
