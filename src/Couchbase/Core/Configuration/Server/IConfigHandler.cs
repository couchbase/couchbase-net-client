using System;

#nullable enable

namespace Couchbase.Core.Configuration.Server
{
    internal interface IConfigHandler : IDisposable
    {
        /// <summary>
        /// Starts the config handler
        /// </summary>
        void Start();

        /// <summary>
        /// Starts the HTTP streaming listener of a bucket, for a cluster where KV does not serve configs.
        /// </summary>
        /// <param name="name">The name of the bucket, or null to start the listener of every bucket.</param>
        void StartHttpStreaming(string? name = null);

        /// <summary>
        /// Publishes a cluster config. It goes to App Telemetry and to the cluster context, not to the buckets.
        /// </summary>
        /// <param name="config">The cluster config to publish.</param>
        void PublishClusterConfig(ClusterConfig config);

        /// <summary>
        /// Publishes a bucket config. It goes to App Telemetry, to the cluster context for the cluster capabilities
        /// and labels, and to every bucket subscriber.
        /// </summary>
        /// <param name="config">The bucket config to publish.</param>
        void PublishBucketConfig(BucketConfig config);

        /// <summary>
        /// Starts to send configs to the cluster context. Before this call the context gets no config.
        /// </summary>
        void SubscribeCluster();

        /// <summary>
        /// Subscribe to the config handler to receive cluster map updates.
        /// </summary>
        /// <param name="configSubscriber">The <see cref="IConfigUpdateEventSink"/> subscriber.</param>
        void Subscribe(IConfigUpdateEventSink configSubscriber);

        /// <summary>
        /// Unsubscribes the subscriber.
        /// </summary>
        /// <param name="configSubscriber"></param>
        void Unsubscribe(IConfigUpdateEventSink configSubscriber);
    }
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2021 Couchbase, Inc.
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
