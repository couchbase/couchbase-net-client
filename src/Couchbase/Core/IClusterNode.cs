using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.Errors;
using Couchbase.Management.Buckets;

namespace Couchbase.Core
{
    internal interface IClusterNode : IDisposable
    {
        /// <summary>
        /// Disposes the node, giving the reason that its KV connections are closed (RFC 0087).
        /// </summary>
        void Dispose(Couchbase.Core.IO.Connections.KvConnectionEnding ending);

        IBucket Owner { get; set; }
        NodeAdapter NodesAdapter { get; set; }

        /// <summary>
        /// Makes the node take the next <see cref="NodesAdapter"/> whatever its config version.
        /// </summary>
        /// <remarks>
        /// A rebootstrap can reach a cluster with its own revision space, where the view of this node is too new.
        /// </remarks>
        void ForgetNodesAdapterVersion();
        HostEndpointWithPort EndPoint { get; }
        /// <summary>
        /// The Node's GUID, internal to the SDK.
        /// </summary>
        string NodeUuid { get; }
        BucketType BucketType { get; }

        /// <summary>
        /// The name of the bucket of the node, or null for a node with no bucket.
        /// </summary>
        string BucketName { get; }

        /// <summary>
        /// Endpoints by which this node may be referenced for key/value operations.
        /// </summary>
        /// <remarks>
        /// May change over time depending on bootstrap status.
        /// </remarks>
        IReadOnlyCollection<HostEndpointWithPort> KeyEndPoints { get; }

        Uri EventingUri { get; set; }
        Uri QueryUri { get; set; }
        Uri AnalyticsUri { get; set; }
        Uri SearchUri { get; set; }
        Uri ViewsUri { get; set; }
        Uri ManagementUri { get; set; }
        ErrorMap ErrorMap { get; set; }
        ServerFeatureSet ServerFeatures { get; }
        IConnectionPool ConnectionPool { get; }

        bool HasViews { get; }
        bool HasAnalytics { get; }
        bool HasQuery { get; }
        bool HasSearch { get; }
        bool HasKv { get; }
        bool HasEventing { get; }
        bool HasManagement { get; }
        DateTime? LastViewActivity { get; }
        DateTime? LastQueryActivity { get; }
        DateTime? LastSearchActivity { get; }
        DateTime? LastAnalyticsActivity { get; }
        DateTime? LastEventingActivity { get; }
        Task<Manifest> GetManifest();

        /// <summary>
        /// Fetches the cluster config, on a node with no bucket.
        /// </summary>
        /// <param name="latestVersionOnClient">The version the client has. A server that supports it then returns a config only when it has a newer one.</param>
        /// <param name="timeout">The timeout of the fetch. It is <see cref="ClusterOptions.KvTimeout"/> when null.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The config, or null when the server has nothing newer than <paramref name="latestVersionOnClient"/>.</returns>
        Task<ClusterConfig> GetClusterConfig(ConfigVersion? latestVersionOnClient = default, TimeSpan? timeout = default,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Fetches the cluster config, then picks the network of the cluster again on it and maps it on that network.
        /// A rebootstrap from new DNS SRV records calls this on its seed, as the records can lead to another cluster.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The config. It is never ignored for its network.</returns>
        Task<ClusterConfig> GetClusterConfigAndPickNetwork(CancellationToken cancellationToken);

        /// <summary>
        /// Fetches the config of the bucket that the node has selected.
        /// </summary>
        /// <param name="latestVersionOnClient">The version the client has. A server that supports it then returns a config only when it has a newer one.</param>
        /// <param name="timeout">The timeout of the fetch. It is <see cref="ClusterOptions.KvTimeout"/> when null.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The config, or null when the server has nothing newer than <paramref name="latestVersionOnClient"/>.</returns>
        Task<BucketConfig> GetBucketConfig(ConfigVersion? latestVersionOnClient = default, TimeSpan? timeout = default,
            CancellationToken cancellationToken = default);

        Task<ResponseStatus> ExecuteOp(IConnection connection, IOperation op, CancellationTokenPair tokenPair = default);

        Task<ResponseStatus> SendAsync(IOperation op, CancellationTokenPair tokenPair = default);

        /// <summary>
        /// Notifies when the <see cref="KeyEndPoints"/> collection is changed.
        /// </summary>
        event NotifyCollectionChangedEventHandler KeyEndPointsChanged;

        bool IsDead{ get; }

        /// <summary>
        /// True while the connection pool has never had a live connection. A config refresher does not ask such a node.
        /// </summary>
        bool IsAwaitingFirstConnection { get; }

        /// <summary>
        /// True while <see cref="IsAwaitingFirstConnection"/> is true and a connect attempt has failed. A config refresher
        /// counts such a node as a failed fetch.
        /// </summary>
        bool HasFailedFirstConnect { get; }

        /// <summary>
        /// Re-authenticates all existing KV connections in the connection pool using the current authenticator.
        /// This is used when a new JWT is provided as a result of a token refresh.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Task representing the re-authentication operation.</returns>
        /// <remarks>
        /// This method is a best-effort operation. If a connection fails to re-authenticate, it will be
        /// marked as dead and eventually replaced. The method will not throw exceptions for individual
        /// connection re-authentication failures.
        /// </remarks>
        Task ReauthenticateKvConnectionsAsync(CancellationToken cancellationToken = default);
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
