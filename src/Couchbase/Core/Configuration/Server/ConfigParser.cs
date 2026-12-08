#nullable enable
using System;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Transcoders;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// Turns the body of a KV config reply into a <see cref="BucketConfig"/>.
    /// </summary>
    internal static class ConfigParser
    {
        /// <summary>
        /// Decompresses the body when the Snappy flag is set, then deserializes it.
        /// </summary>
        public static BucketConfig? Parse(ReadOnlyMemory<byte> body, DataType dataType, IOperationCompressor compressor,
            IRequestSpan span, ITypeTranscoder transcoder, Flags flags, OpCode opCode)
        {
            if ((dataType & DataType.Snappy) != DataType.None)
            {
                using var decompressed = compressor.Decompress(body, span);
                return transcoder.Decode<BucketConfig>(decompressed.Memory, flags, opCode);
            }

            return transcoder.Decode<BucketConfig>(body, flags, opCode);
        }

        /// <summary>
        /// Replaces the $HOST placeholder with the Uri.Host used to bootstrap. This occurs in a single-node cluster.
        /// </summary>
        /// <param name="config">Configuration to update.</param>
        /// <param name="host">New host value for $HOST.</param>
        public static void ReplacePlaceholderWithBootstrapHost(this BucketConfig config, string host)
        {
            const string hostPlaceHolder = "$HOST";
            foreach (var nodesExt in config.NodesExt)
            {
                nodesExt.Hostname ??= host;

                if (nodesExt.Hostname.Contains(hostPlaceHolder))
                    nodesExt.Hostname = nodesExt.Hostname.Replace(hostPlaceHolder, host);
            }

            if (config.Nodes != null)
            {
                foreach (var node in config.Nodes)
                {
                    node.Hostname ??= host;

                    if (node.Hostname.Contains(hostPlaceHolder))
                        node.Hostname = node.Hostname.Replace(hostPlaceHolder, host);
                }
            }

            if (config.VBucketServerMap?.ServerList != null)
            {
                var servers = config.VBucketServerMap.ServerList;
                for (var i = 0; i < servers.Length; i++)
                {
                    servers[i] = servers[i].Replace(hostPlaceHolder, host);
                }
            }
        }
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
