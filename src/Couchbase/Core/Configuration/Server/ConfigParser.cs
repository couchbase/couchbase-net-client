#nullable enable
using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Utils;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// Turns a config from the network into a <see cref="ClusterConfig"/> or a <see cref="BucketConfig"/> and maps
    /// it on the network of the cluster. The caller knows which kind it asked for and picks the entry.
    /// </summary>
    /// <remarks>
    /// The parser keeps two results apart. A config that the SDK cannot read throws a parse error, as for a config
    /// with no nodesExt list. A config that the SDK can read, and in which no node has an address on the picked
    /// network, is ignored. The parser returns null for it and throws nothing, and each caller treats that as no new
    /// config.
    /// </remarks>
    internal static class ConfigParser
    {
        private const string HostPlaceholder = "$HOST";

        private static readonly Flags JsonFlags = new()
        {
            Compression = Couchbase.Core.IO.Operations.Compression.None,
            DataFormat = DataFormat.Json,
            TypeCode = TypeCode.Object
        };

        /// <summary>
        /// Parses the cluster config in the body of a KV reply from a connection with no bucket. It decompresses the
        /// body when the Snappy bit is set, deserializes it and fixes the host names.
        /// </summary>
        /// <param name="body">The body of the reply.</param>
        /// <param name="dataType">The data type of the reply.</param>
        /// <param name="originHost">The host of the node that sent the reply.</param>
        /// <param name="transcoder">The transcoder that deserializes the config.</param>
        /// <param name="compressor">The compressor for a Snappy body.</param>
        /// <param name="span">The parent span of the decompression.</param>
        /// <param name="selector">The network selector of the cluster.</param>
        /// <param name="pickNetworkAgain">True to pick the network again on this config with
        /// <see cref="NetworkSelector.SelectAgain"/>, for the seed fetch of a rebootstrap from new DNS SRV records.</param>
        /// <returns>The config, or null when the body is empty or the config is ignored.</returns>
        public static ClusterConfig? ParseClusterConfig(ReadOnlyMemory<byte> body, DataType dataType, string originHost,
            ITypeTranscoder transcoder, IOperationCompressor? compressor, IRequestSpan span, NetworkSelector selector,
            bool pickNetworkAgain = false)
        {
            ThrowIfNoOriginHost(originHost);
            ThrowIfNoSelector(selector);

            var config = Decode<ClusterConfig>(body, dataType, transcoder, compressor, span);
            if (config is null)
            {
                return null;
            }

            config = FixHostNames(config, originHost);
            if (pickNetworkAgain)
            {
                config.ApplyNetwork(selector.SelectAgain(config));
                return config;
            }

            var network = selector.Select(config);
            if (network is null)
            {
                return null;
            }

            config.ApplyNetwork(network);
            return config;
        }

        /// <summary>
        /// Parses the bucket config in the body of a KV reply from a bucket connection, as a config fetch or a
        /// not-my-vbucket reply. It decompresses the body when the Snappy bit is set, deserializes it and fixes the
        /// host names.
        /// </summary>
        /// <param name="body">The body of the reply.</param>
        /// <param name="dataType">The data type of the reply.</param>
        /// <param name="originHost">The host of the node that sent the reply.</param>
        /// <param name="transcoder">The transcoder that deserializes the config.</param>
        /// <param name="compressor">The compressor for a Snappy body.</param>
        /// <param name="span">The parent span of the decompression.</param>
        /// <param name="selector">The network selector of the cluster.</param>
        /// <returns>The config, or null when the body is empty or the config is ignored.</returns>
        public static BucketConfig? ParseBucketConfig(ReadOnlyMemory<byte> body, DataType dataType, string originHost,
            ITypeTranscoder transcoder, IOperationCompressor? compressor, IRequestSpan span, NetworkSelector selector)
        {
            ThrowIfNoOriginHost(originHost);
            ThrowIfNoSelector(selector);

            var config = Decode<BucketConfig>(body, dataType, transcoder, compressor, span);
            return config is null ? null : FinishBucketConfig(config, originHost, selector);
        }

        /// <summary>
        /// Parses one line of the HTTP config stream of a bucket and fixes the host names.
        /// </summary>
        /// <param name="json">The config as JSON text.</param>
        /// <param name="originHost">The host of the node that sent the config.</param>
        /// <param name="selector">The network selector of the cluster.</param>
        /// <returns>The config, or null when the config is ignored.</returns>
        public static BucketConfig? ParseBucketConfig(string json, string originHost, NetworkSelector selector)
        {
            ThrowIfNoOriginHost(originHost);
            ThrowIfNoSelector(selector);

            var config = JsonSerializer.Deserialize(json, InternalSerializationContext.Default.BucketConfig);
            return FinishBucketConfig(config, originHost, selector);
        }

        /// <summary>
        /// Parses the bucket config in an HTTP reply and fixes the host names.
        /// </summary>
        /// <param name="stream">The body of the reply.</param>
        /// <param name="originHost">The host of the node that sent the config.</param>
        /// <param name="selector">The network selector of the cluster.</param>
        /// <param name="cancellationToken">Cancels the read.</param>
        /// <returns>The config, or null when the config is ignored.</returns>
        public static async Task<BucketConfig?> ParseBucketConfigAsync(Stream stream, string originHost,
            NetworkSelector selector, CancellationToken cancellationToken)
        {
            ThrowIfNoOriginHost(originHost);
            ThrowIfNoSelector(selector);

            var config = await JsonSerializer
                .DeserializeAsync(stream, InternalSerializationContext.Default.BucketConfig, cancellationToken)
                .ConfigureAwait(false);
            return FinishBucketConfig(config, originHost, selector);
        }

        private static TConfig? Decode<TConfig>(ReadOnlyMemory<byte> body, DataType dataType,
            ITypeTranscoder transcoder, IOperationCompressor? compressor, IRequestSpan span)
            where TConfig : ConfigBase
        {
            if ((dataType & DataType.Snappy) != DataType.None)
            {
                if (compressor is null)
                {
                    ThrowHelper.ThrowInvalidOperationException(
                        "The config body is compressed and no compressor is set.");
                }

                using var decompressed = compressor.Decompress(body, span);
                return transcoder.Decode<TConfig>(decompressed.Memory, JsonFlags, OpCode.GetClusterConfig);
            }

            return transcoder.Decode<TConfig>(body, JsonFlags, OpCode.GetClusterConfig);
        }

        private static BucketConfig? FinishBucketConfig(BucketConfig? config, string originHost,
            NetworkSelector selector)
        {
            config = FixHostNames(config, originHost);
            if (string.IsNullOrEmpty(config.Name))
            {
                ThrowHelper.ThrowJsonException(
                    "The config has no bucket name, and the SDK cannot use it as a bucket config.");
            }

            FixBucketHostNames(config, originHost);

            var network = selector.Select(config);
            if (network is null)
            {
                return null;
            }

            config.ApplyNetwork(network);
            return config;
        }

        private static void ThrowIfNoOriginHost(string originHost)
        {
            if (string.IsNullOrEmpty(originHost))
            {
                ThrowHelper.ThrowArgumentException("A config needs the host of the node that sent it.",
                    nameof(originHost));
            }
        }

        private static void ThrowIfNoSelector(NetworkSelector selector)
        {
            if (selector is null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(selector));
            }
        }

        /// <summary>
        /// Replaces the $HOST placeholder in nodesExt with the origin host, and gives the origin host to an entry with
        /// no host name. A server node with no host name set names itself $HOST in its config.
        /// </summary>
        /// <exception cref="JsonException">The config is null or has no nodesExt list.</exception>
        private static TConfig FixHostNames<TConfig>(TConfig? config, string originHost) where TConfig : ConfigBase
        {
            if (config is null)
            {
                ThrowHelper.ThrowJsonException("The config is null.");
            }

            if (config.NodesExt is null)
            {
                ThrowHelper.ThrowJsonException("The config has no nodesExt list, and the SDK cannot use it.");
            }

            foreach (var nodesExt in config.NodesExt)
            {
                nodesExt.Hostname = ReplacePlaceholder(nodesExt.Hostname, originHost);
            }

            return config;
        }

        /// <summary>
        /// Replaces the $HOST placeholder in the nodes list and in the vBucket server list of a bucket config.
        /// </summary>
        private static void FixBucketHostNames(BucketConfig config, string originHost)
        {
            if (config.Nodes != null)
            {
                foreach (var node in config.Nodes)
                {
                    node.Hostname = ReplacePlaceholder(node.Hostname, originHost);
                }
            }

            if (config.VBucketServerMap?.ServerList != null)
            {
                var servers = config.VBucketServerMap.ServerList;
                for (var i = 0; i < servers.Length; i++)
                {
                    servers[i] = ReplacePlaceholder(servers[i], originHost);
                }
            }
        }

        private static string ReplacePlaceholder(string? hostname, string originHost) =>
            hostname?.Replace(HostPlaceholder, originHost) ?? originHost;
    }
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2026 Couchbase, Inc.
 *
 *    Licensed under the Apache License, Version 2.0 (the "License");
 *    you may not use this file except in compliance with the License.
 *    You may obtain a copy of the License at
 *
 *        http://www.apache.org/licenses/LICENSE-2.0
 *
 *    Unless required by applicable law or agreed to in writing, software
 *    distributed under the License is distributed on an "AS IS" BASIS,
 *    WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 *    See the License for the specific language governing permissions and
 *    limitations under the License.
 *
 * ************************************************************/
