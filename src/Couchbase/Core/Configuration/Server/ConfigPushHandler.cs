#nullable enable
using System;
using System.Text;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.Configuration;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// Reads a config push the server sends on a KV connection and asks the refresher of that config to fetch it.
    /// It runs on the read loop of the connection.
    /// </summary>
    internal sealed partial class ConfigPushHandler
    {
        private readonly GlobalConfigRefresher _clusterRefresher;
        private readonly ILogger<ConfigPushHandler> _logger;
        private readonly Redactor _redactor;

        internal ConfigPushHandler(GlobalConfigRefresher clusterRefresher, ILogger<ConfigPushHandler> logger,
            Redactor redactor)
        {
            _clusterRefresher = clusterRefresher ?? throw new ArgumentNullException(nameof(clusterRefresher));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        }

        /// <summary>
        /// Handles one request the server sent on a KV connection.
        /// </summary>
        /// <param name="frame">The whole frame, header included. The caller owns it.</param>
        /// <param name="bucketRefresher">The refresher of the bucket the connection serves, or null.</param>
        public void Handle(ReadOnlySpan<byte> frame, BucketConfigRefresher? bucketRefresher)
        {
            if (!ClusterMapChangeNotificationFrame.TryRead(frame, out var push))
            {
                LogNotAConfigPush(frame.Length > HeaderOffsets.Opcode ? frame[HeaderOffsets.Opcode] : -1, frame.Length);
                return;
            }

            MetricTracker.KeyValue.TrackServerRequest(OpCode.ClusterMapChangeNotification);

            // The server sends a cluster config push to every connection, also to the ones that selected a bucket.
            if (push.Key.IsEmpty)
            {
                RequestRefresh(_clusterRefresher, in push);
            }
            else if (bucketRefresher is not null && bucketRefresher.IsFor(push.Key))
            {
                RequestRefresh(bucketRefresher, in push);
            }
            else if (_logger.IsEnabled(LogLevel.Debug))
            {
                LogPushForOtherBucket(_redactor.MetaData(Encoding.UTF8.GetString(push.Key.ToArray())));
            }
        }

        private static void RequestRefresh<TConfig>(ConfigRefresher<TConfig> refresher,
            in ClusterMapChangeNotificationFrame push)
            where TConfig : ConfigBase
        {
            if (push.TryGetVersion(out var version))
            {
                refresher.RequestRefresh(version);
            }
            else
            {
                refresher.RequestRefresh();
            }
        }

        [LoggerMessage(1, LogLevel.Debug, "Dropping a server request with opcode {opCode} and length {length}, it is not a config push")]
        private partial void LogNotAConfigPush(int opCode, int length);

        [LoggerMessage(2, LogLevel.Debug, "Dropping a config push for bucket {bucket}, the connection does not serve it")]
        private partial void LogPushForOtherBucket(Redacted<string> bucket);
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
