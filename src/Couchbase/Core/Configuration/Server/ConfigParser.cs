#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.Text;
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
    /// <para>
    /// The parser logs each config with the <see cref="ConfigReceiptLog"/> as RFC 0087 asks: a config it can read right
    /// after the parse, before the network is applied, and a config it cannot read with its first 4 KB.
    /// </para>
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
        /// <param name="receiptLog">The config log of the cluster.</param>
        /// <param name="source">The node that sent the config, and how.</param>
        /// <param name="pickNetworkAgain">True to pick the network again on this config with
        /// <see cref="NetworkSelector.SelectAgain"/>, for the seed fetch of a rebootstrap from new DNS SRV records. The
        /// config log then forgets the configs of the old cluster before it logs this one.</param>
        /// <returns>The config, or null when the body is empty or the config is ignored.</returns>
        public static ClusterConfig? ParseClusterConfig(ReadOnlyMemory<byte> body, DataType dataType, string originHost,
            ITypeTranscoder transcoder, IOperationCompressor? compressor, IRequestSpan span, NetworkSelector selector,
            ConfigReceiptLog receiptLog, ConfigSource source, bool pickNetworkAgain = false)
        {
            ThrowIfNoOriginHost(originHost);
            ThrowIfNoSelector(selector);
            ThrowIfNoReceiptLog(receiptLog);

            var config = Decode<ClusterConfig>(body, dataType, originHost, transcoder, compressor, span, receiptLog,
                source, bucketName: null, pickNetworkAgain);
            if (config is null)
            {
                return null;
            }

            if (pickNetworkAgain)
            {
                config.ApplyNetwork(selector.SelectAgain(config));
                return config;
            }

            return ApplyNetwork(config, selector);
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
        /// <param name="receiptLog">The config log of the cluster.</param>
        /// <param name="source">The node that sent the config, and how.</param>
        /// <param name="bucketName">The bucket that was asked for, if known, for the log of a config that the SDK cannot
        /// read.</param>
        /// <returns>The config, or null when the body is empty or the config is ignored.</returns>
        public static BucketConfig? ParseBucketConfig(ReadOnlyMemory<byte> body, DataType dataType, string originHost,
            ITypeTranscoder transcoder, IOperationCompressor? compressor, IRequestSpan span, NetworkSelector selector,
            ConfigReceiptLog receiptLog, ConfigSource source, string? bucketName = null)
        {
            ThrowIfNoOriginHost(originHost);
            ThrowIfNoSelector(selector);
            ThrowIfNoReceiptLog(receiptLog);

            var config = Decode<BucketConfig>(body, dataType, originHost, transcoder, compressor, span, receiptLog,
                source, bucketName, forgetOldCluster: false);
            return config is null ? null : ApplyNetwork(config, selector);
        }

        /// <summary>
        /// Parses one line of the HTTP config stream of a bucket and fixes the host names.
        /// </summary>
        /// <param name="json">The config as JSON text.</param>
        /// <param name="originHost">The host of the node that sent the config.</param>
        /// <param name="selector">The network selector of the cluster.</param>
        /// <param name="receiptLog">The config log of the cluster.</param>
        /// <param name="source">The node that sent the config, and how.</param>
        /// <param name="bucketName">The bucket that was asked for, if known, for the log of a config that the SDK cannot
        /// read.</param>
        /// <returns>The config, or null when the config is ignored.</returns>
        public static BucketConfig? ParseBucketConfig(string json, string originHost, NetworkSelector selector,
            ConfigReceiptLog receiptLog, ConfigSource source, string? bucketName = null)
        {
            ThrowIfNoOriginHost(originHost);
            ThrowIfNoSelector(selector);
            ThrowIfNoReceiptLog(receiptLog);

            return ParseAndLog(Encoding.UTF8.GetBytes(json), originHost, selector, receiptLog, source, bucketName);
        }

        /// <summary>
        /// Parses the bucket config in an HTTP reply and fixes the host names.
        /// </summary>
        /// <param name="stream">The body of the reply.</param>
        /// <param name="originHost">The host of the node that sent the config.</param>
        /// <param name="selector">The network selector of the cluster.</param>
        /// <param name="receiptLog">The config log of the cluster.</param>
        /// <param name="source">The node that sent the config, and how.</param>
        /// <param name="bucketName">The bucket that was asked for, if known, for the log of a config that the SDK cannot
        /// read.</param>
        /// <param name="cancellationToken">Cancels the read.</param>
        /// <returns>The config, or null when the config is ignored.</returns>
        public static async Task<BucketConfig?> ParseBucketConfigAsync(Stream stream, string originHost,
            NetworkSelector selector, ConfigReceiptLog receiptLog, ConfigSource source, string? bucketName,
            CancellationToken cancellationToken)
        {
            ThrowIfNoOriginHost(originHost);
            ThrowIfNoSelector(selector);
            ThrowIfNoReceiptLog(receiptLog);

            // The log needs the JSON as the server sent it, so the body is read whole first.
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, 81920, cancellationToken).ConfigureAwait(false);
            return ParseAndLog(new ReadOnlySpan<byte>(buffer.GetBuffer(), 0, (int)buffer.Length), originHost, selector,
                receiptLog, source, bucketName);
        }

        private static BucketConfig? ParseAndLog(ReadOnlySpan<byte> json, string originHost, NetworkSelector selector,
            ConfigReceiptLog receiptLog, ConfigSource source, string? bucketName)
        {
            BucketConfig config;
            try
            {
                config = CheckAndFixHostNames(
                    JsonSerializer.Deserialize(json, InternalSerializationContext.Default.BucketConfig), originHost);
            }
            catch (Exception e)
            {
                receiptLog.Unparseable(bucketName, json, source, e);
                throw;
            }

            receiptLog.Received(config, json, source);
            return ApplyNetwork(config, selector);
        }

        /// <summary>
        /// Decompresses the body of a KV reply when the Snappy bit is set, then decodes, checks and logs the config.
        /// </summary>
        /// <returns>The config, or null when the transcoder gives none.</returns>
        private static TConfig? Decode<TConfig>(ReadOnlyMemory<byte> body, DataType dataType, string originHost,
            ITypeTranscoder transcoder, IOperationCompressor? compressor, IRequestSpan span,
            ConfigReceiptLog receiptLog, ConfigSource source, string? bucketName, bool forgetOldCluster)
            where TConfig : ConfigBase
        {
            if ((dataType & DataType.Snappy) == DataType.None)
            {
                return DecodeJson<TConfig>(transcoder, body, originHost, receiptLog, source, bucketName,
                    forgetOldCluster);
            }

            if (compressor is null)
            {
                ThrowHelper.ThrowInvalidOperationException("The config body is compressed and no compressor is set.");
            }

            IMemoryOwner<byte> decompressed;
            try
            {
                decompressed = compressor.Decompress(body, span);
            }
            catch (Exception e)
            {
                receiptLog.CannotDecompress(bucketName, body.Span, source, e);
                throw;
            }

            // The log needs the JSON, so it runs before the decompressed buffer goes back to the pool.
            using var _ = decompressed;
            return DecodeJson<TConfig>(transcoder, decompressed.Memory, originHost, receiptLog, source, bucketName,
                forgetOldCluster);
        }

        private static TConfig? DecodeJson<TConfig>(ITypeTranscoder transcoder, ReadOnlyMemory<byte> json,
            string originHost, ConfigReceiptLog receiptLog, ConfigSource source, string? bucketName,
            bool forgetOldCluster) where TConfig : ConfigBase
        {
            TConfig? config;
            try
            {
                config = transcoder.Decode<TConfig>(json, JsonFlags, OpCode.GetClusterConfig);
                if (config is null)
                {
                    return null;
                }

                config = CheckAndFixHostNames(config, originHost);
            }
            catch (Exception e)
            {
                receiptLog.Unparseable(bucketName, json.Span, source, e);
                throw;
            }

            if (forgetOldCluster)
            {
                // The selector picks again on this config, as the DNS SRV records can lead to another cluster with
                // lower revisions. The log forgets the old cluster here and not when the fetch is sent, so that a late
                // config of the old cluster cannot make this one look older.
                receiptLog.Forget();
            }

            receiptLog.Received(config, json.Span, source);
            return config;
        }

        private static TConfig? ApplyNetwork<TConfig>(TConfig config, NetworkSelector selector)
            where TConfig : ConfigBase
        {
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

        private static void ThrowIfNoReceiptLog(ConfigReceiptLog receiptLog)
        {
            if (receiptLog is null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(receiptLog));
            }
        }

        /// <summary>
        /// Checks that the SDK can use the config, replaces the $HOST placeholder with the origin host, and gives the
        /// origin host to a nodesExt entry with no host name. A server node with no host name set names itself $HOST in
        /// its config.
        /// </summary>
        /// <exception cref="JsonException">The config is null, has no nodesExt list, or is a bucket config with no
        /// bucket name.</exception>
        private static TConfig CheckAndFixHostNames<TConfig>(TConfig? config, string originHost) where TConfig : ConfigBase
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

            if (config is BucketConfig bucketConfig)
            {
                if (string.IsNullOrEmpty(bucketConfig.Name))
                {
                    ThrowHelper.ThrowJsonException(
                        "The config has no bucket name, and the SDK cannot use it as a bucket config.");
                }

                FixBucketHostNames(bucketConfig, originHost);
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
