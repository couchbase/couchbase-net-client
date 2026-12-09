#nullable enable
using System;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Operations.Configuration;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Utils;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// Decodes a config push the server sends on a KV connection and routes it. It runs on the read loop of the
    /// connection.
    /// </summary>
    internal sealed class ConfigPushHandler
    {
        private readonly ITypeTranscoder _transcoder;
        private readonly IOperationCompressor _compressor;
        private readonly ClusterOptions _clusterOptions;
        private readonly Action<BucketConfig> _publishConfig;

        internal ConfigPushHandler(ITypeTranscoder transcoder, IOperationCompressor compressor,
            ClusterOptions clusterOptions, Action<BucketConfig> publishConfig)
        {
            _transcoder = transcoder ?? throw new ArgumentNullException(nameof(transcoder));
            _compressor = compressor ?? throw new ArgumentNullException(nameof(compressor));
            _clusterOptions = clusterOptions ?? throw new ArgumentNullException(nameof(clusterOptions));
            _publishConfig = publishConfig ?? throw new ArgumentNullException(nameof(publishConfig));
        }

        /// <summary>
        /// Handles one clustermap change notification.
        /// </summary>
        /// <param name="operationResponse">The frame of the push. This method disposes it.</param>
        /// <param name="nodeHost">The host of the node that got the push, which fixes the host names of the config.</param>
        /// <param name="refresher">The refresher that a push with no config asks for a refresh, or null.</param>
        public void Handle(SlicedMemoryOwner<byte> operationResponse, string nodeHost, ConfigRefresher? refresher)
        {
            BucketConfig? bucketConfig = null;
            using (operationResponse)
            {
                var clusterMapChangeNotificationOp = new ClusterMapChangeNotification
                {
                    Transcoder = _transcoder,
                    OperationCompressor = _compressor,
                    OriginHost = nodeHost
                };
                clusterMapChangeNotificationOp.HandleOperationCompleted(operationResponse);
                MetricTracker.KeyValue.TrackOperation(clusterMapChangeNotificationOp, TimeSpan.Zero, errorType: null);

                if (clusterMapChangeNotificationOp.HasExtras)
                {
                    refresher?.RequestRefresh(clusterMapChangeNotificationOp.GetConfigVersion);
                }
                else
                {
                    //assume the config is on the body
                    bucketConfig = clusterMapChangeNotificationOp.GetValue();
                }
            }

            if (bucketConfig is not null)
            {
                bucketConfig.NetworkResolution = _clusterOptions.EffectiveNetworkResolution;

                _publishConfig(bucketConfig);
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
