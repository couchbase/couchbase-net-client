using System;
using System.Net;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Operations;
using Couchbase.Diagnostics;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.IO.Connections
{
    internal sealed class SslConnection : IConnection
    {
        private readonly ILogger<SslConnection> _logger;
        private readonly SslStream _sslStream;
        private readonly MultiplexingConnection _multiplexingConnection;

        public SslConnection(SslStream stream, int maximumInFlightOperations, EndPoint localEndPoint, EndPoint remoteEndPoint,
            ILogger<SslConnection> logger, ILogger<MultiplexingConnection> multiplexingLogger,
            string? logicalRemoteHostname = null, ulong? connectionId = null, SdkInstanceId? instanceId = null,
            TimeProvider? timeProvider = null)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));

            _sslStream = stream ?? throw new ArgumentNullException(nameof(stream));
            _multiplexingConnection = new MultiplexingConnection(_sslStream, maximumInFlightOperations,
                localEndPoint, remoteEndPoint, multiplexingLogger, logicalRemoteHostname, connectionId, instanceId,
                timeProvider);
        }

        public string ContextId => _multiplexingConnection.ContextId;

        /// <inheritdoc />
        public ulong ConnectionId => _multiplexingConnection.ConnectionId;

        /// <inheritdoc />
        public bool IsConnected => _multiplexingConnection.IsConnected;

        /// <inheritdoc />
        public EndPoint EndPoint => _multiplexingConnection.EndPoint;

        /// <inheritdoc />
        public EndPoint LocalEndPoint => _multiplexingConnection.LocalEndPoint;

        /// <inheritdoc />
        public EndpointState EndpointState
        {
            get => _multiplexingConnection.EndpointState;
            set => _multiplexingConnection.EndpointState = value;
        }

        /// <inheritdoc />
        public bool IsAuthenticated
        {
            get => _multiplexingConnection.IsAuthenticated;
            set => _multiplexingConnection.IsAuthenticated = value;
        }

        /// <inheritdoc />
        public bool IsSecure => _sslStream.IsEncrypted;

        /// <inheritdoc />
        public bool IsDead => _multiplexingConnection.IsDead;

        /// <inheritdoc />
        public CancellationToken ClosedToken => _multiplexingConnection.ClosedToken;

        /// <inheritdoc />
        public TimeSpan IdleTime => _multiplexingConnection.IdleTime;

        /// <inheritdoc />
        public ServerFeatureSet ServerFeatures
        {
            get => _multiplexingConnection.ServerFeatures;
            set => _multiplexingConnection.ServerFeatures = value;
        }

        /// <inheritdoc />
        public string? SupportedSaslMechanisms
        {
            get => _multiplexingConnection.SupportedSaslMechanisms;
            set => _multiplexingConnection.SupportedSaslMechanisms = value;
        }

        public string RemoteHost => _multiplexingConnection.RemoteHost;

        public string LocalHost => _multiplexingConnection.LocalHost;

        public Action<ReadOnlyMemory<byte>>? OnServerRequest
        {
            get => _multiplexingConnection.OnServerRequest;
            set => _multiplexingConnection.OnServerRequest = value;
        }

        /// <inheritdoc />
        public ValueTask SendAsync(ReadOnlyMemory<byte> request, IOperation operation,
            CancellationToken cancellationToken = default) =>
            _multiplexingConnection.SendAsync(request, operation, cancellationToken);

        /// <inheritdoc />
        public void Dispose()
        {
            _multiplexingConnection.Dispose();
        }

        /// <inheritdoc />
        public ValueTask CloseAsync(TimeSpan timeout) => _multiplexingConnection.CloseAsync(timeout);

        /// <inheritdoc />
        public void OnReady(KvReadyConnection ready) => _multiplexingConnection.OnReady(ready);

        /// <inheritdoc />
        public void SetEnding(KvConnectionEnding ending) => _multiplexingConnection.SetEnding(ending);

        /// <inheritdoc />
        public KvConnectionEnding? Ending => _multiplexingConnection.Ending;

        /// <inheritdoc />
        public void AddTags(IRequestSpan span) => _multiplexingConnection.AddTags(span);
    }
}

#region [ License information          ]

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2017 Couchbase, Inc.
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

#endregion
