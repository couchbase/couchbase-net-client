using System;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.IO.Connections.DataFlow;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.IO.Connections
{
    /// <summary>
    /// Default implementation of <see cref="IConnectionPoolFactory"/>.
    /// </summary>
    internal class ConnectionPoolFactory : IConnectionPoolFactory
    {
        private readonly PeriodicStatsSource? _periodicStats;
        private readonly IConnectionFactory _connectionFactory;
        private readonly ClusterOptions _clusterOptions;
        private readonly IConnectionPoolScaleControllerFactory _scaleControllerFactory;
        private readonly Redactor _redactor;
        private readonly ILogger<DataFlowConnectionPool> _dataFlowLogger;
        private readonly TimeProvider _timeProvider;

        public ConnectionPoolFactory(IConnectionFactory connectionFactory, ClusterOptions clusterOptions,
            IConnectionPoolScaleControllerFactory scaleControllerFactory, Redactor redactor,
            ILogger<DataFlowConnectionPool> dataFlowLogger, TimeProvider timeProvider,
            PeriodicStatsSource? periodicStats = null)
        {
            _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _clusterOptions = clusterOptions ?? throw new ArgumentNullException(nameof(clusterOptions));
            _scaleControllerFactory = scaleControllerFactory ?? throw new ArgumentNullException(nameof(scaleControllerFactory));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
            _periodicStats = periodicStats;
            _dataFlowLogger = dataFlowLogger ?? throw new ArgumentNullException(nameof(dataFlowLogger));
        }

        /// <inheritdoc />
        /// <remarks>
        /// A cluster node gets one connection, as RFC 48 asks. It never gets <see cref="SingleConnectionPool"/>, because
        /// that pool does not retry a failed first connect.
        /// </remarks>
        public IConnectionPool Create(IConnectionInitializer connectionInitializer, string? bucketName)
        {
            if (bucketName is null)
            {
                return CreateDataFlowPool(connectionInitializer, bucketName, minimumSize: 1, maximumSize: 1);
            }

            if (_clusterOptions.NumKvConnections <= 1 && _clusterOptions.MaxKvConnections <= 1)
            {
                _dataFlowLogger.LogDebug("Using the SingleConnectionPool.");

                return new SingleConnectionPool(connectionInitializer, _connectionFactory, _dataFlowLogger, bucketName)
                {
                    ConnectTimeout = _clusterOptions.KvConnectTimeout,
                    ConnectClock = _timeProvider,
                    ConnectRedactor = _redactor,
                ConnectStats = _periodicStats?.Collector
                };
            }

            return CreateDataFlowPool(connectionInitializer, bucketName, _clusterOptions.NumKvConnections,
                _clusterOptions.MaxKvConnections);
        }

        private DataFlowConnectionPool CreateDataFlowPool(IConnectionInitializer connectionInitializer, string? bucketName, int minimumSize,
            int maximumSize)
        {
            _dataFlowLogger.LogDebug("Using the DataFlowConnectionPool.");

            var scaleController = _scaleControllerFactory.Create();

            return new DataFlowConnectionPool(connectionInitializer, _connectionFactory, scaleController,
                _redactor, _dataFlowLogger, _clusterOptions.KvSendQueueCapacity, bucketName)
            {
                MinimumSize = minimumSize,
                MaximumSize = maximumSize,
                ConnectTimeout = _clusterOptions.KvConnectTimeout,
                ConnectClock = _timeProvider,
                ConnectRedactor = _redactor,
                ConnectStats = _periodicStats?.Collector
            };
        }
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
