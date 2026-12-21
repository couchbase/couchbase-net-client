using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.IO.Connections
{
    /// <summary>
    /// Base class for implementations of <see cref="IConnectionPool"/>.
    /// </summary>
    internal abstract class ConnectionPoolBase : IConnectionPool
    {
        #region Metrics

        private static readonly WeakInstanceRegistry<ConnectionPoolBase> _connectionPools = new();

        private long _trackingId;

        /// <summary>
        /// Add a connection pool to the list of active connection pools. We don't want to do this in the ConnectionPoolBase
        /// constructor because the constructor of the inherited class will not be complete yet. This will generally be the
        /// last method called by the inherited class constructor.
        /// </summary>
        /// <param name="connectionPool">Connection pool to track.</param>
        protected void TrackConnectionPool(ConnectionPoolBase connectionPool)
        {
            connectionPool._trackingId = _connectionPools.Add(connectionPool);
        }

        /// <summary>
        /// Remove this connection pool from the list of active connection pools. Inheritors must call this from
        /// <see cref="Dispose()"/>, otherwise the pool is only untracked once it has been garbage collected.
        /// </summary>
        protected void UntrackConnectionPool()
        {
            _connectionPools.Remove(_trackingId);
        }

        public static int GetSendQueueLength() => GetSendQueueLength(_connectionPools);

        /// <summary>
        /// Computes the send queue length over an explicit registry. Exists so that unit tests can exercise
        /// the aggregation against a registry they own; the process-wide one cannot be asserted on because
        /// test classes running in parallel create pools of their own.
        /// </summary>
        internal static int GetSendQueueLength(WeakInstanceRegistry<ConnectionPoolBase> registry) => registry
            .EnumerateLive()
            .Sum(static p => p.PendingSends);

        /// <summary>
        /// For UNIT TESTING ONLY. Whether this pool is still in the set tracked for diagnostics. Membership
        /// of a specific instance is unaffected by pools which other tests create in parallel.
        /// </summary>
        internal bool IsTrackedForDiagnostics => _connectionPools.EnumerateLive().Contains(this);

        #endregion

        private readonly IConnectionInitializer _connectionInitializer;
        private readonly IConnectionFactory _connectionFactory;
        private readonly ILogger<IConnectionPool> _logger;
        private volatile bool _hasConnected;
        private volatile bool _connectFailed;

        /// <inheritdoc />
        public bool IsAwaitingFirstConnection => !_hasConnected;

        /// <inheritdoc />
        public bool HasFailedFirstConnect => !_hasConnected && _connectFailed;

        /// <summary>
        /// Tells a connect that fails during a dispose from a failed connect. The base returns false, because a pool
        /// that cancels the connect token on dispose needs no other check. The DataFlow pool does not cancel its first round, so a dispose there can count as failed.
        /// </summary>
        protected virtual bool IsDisposed => false;

        /// <inheritdoc />
        public HostEndpointWithPort EndPoint => _connectionInitializer.EndPoint;

        /// <inheritdoc />
        public abstract int Size { get; }

        /// <inheritdoc />
        public abstract int MinimumSize { get; set; }

        /// <inheritdoc />
        public abstract int MaximumSize { get; set; }

        /// <inheritdoc />
        public abstract int PendingSends { get; }

        /// <summary>
        /// The bucket that each new connection selects, or null when the connections select no bucket.
        /// A bucket node gives it at creation, and it never changes.
        /// </summary>
        protected string? BucketName { get; }

        /// <summary>
        /// The deadline of each connect attempt, from the DNS lookup to select bucket: KvConnectTimeout (RFC 0059).
        /// <see cref="Timeout.InfiniteTimeSpan"/> means that only the caller's token limits an attempt.
        /// </summary>
        internal TimeSpan ConnectTimeout { get; set; } = Timeout.InfiniteTimeSpan;

        /// <summary>
        /// The clock of the <see cref="ConnectTimeout"/> deadline.
        /// </summary>
        internal TimeProvider ConnectClock { get; set; } = TimeProvider.System;

        /// <summary>
        /// The redactor of the connect timeout log, or null to log the endpoint untagged.
        /// </summary>
        internal Redactor? ConnectRedactor { get; set; }

        /// <summary>
        /// The periodic stats that count connects and disconnects (RFC 0087), or null when they are disabled.
        /// </summary>
        internal PeriodicStatsCollector? ConnectStats { get; set; }

        /// <summary>
        /// Creates a new ConnectionPoolBase.
        /// </summary>
        /// <param name="connectionInitializer">Handler for initializing new connections.</param>
        /// <param name="connectionFactory">Factory for creating new connections.</param>
        /// <param name="logger">The logger for logging.</param>
        /// <param name="bucketName">The bucket that each new connection selects, or null for none.</param>
        protected ConnectionPoolBase(IConnectionInitializer connectionInitializer,
            IConnectionFactory connectionFactory, ILogger<IConnectionPool> logger, string? bucketName = null)
        {
            _connectionInitializer = connectionInitializer ?? throw new ArgumentNullException(nameof(connectionInitializer));
            _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _logger = logger;
            BucketName = bucketName;
        }

        /// <summary>
        /// Helper method which creates and initializes a new <see cref="IConnection"/> when needed by the pool.
        /// </summary>
        /// <param name="round">The round of this connect, from <see cref="NextConnectRound"/>. Connects that the pool
        /// starts together share one round.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The new connection.</returns>
        /// <remarks>
        /// The connection will be initialized. If <see cref="BucketName"/> is not null the initial bucket will be selected automatically.
        /// </remarks>
        protected async Task<IConnection> CreateConnectionAsync(int round, CancellationToken cancellationToken)
        {
            // One deadline bounds the whole attempt, and each step uses the time that remains.
            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var deadlineTimer = ConnectTimeout == Timeout.InfiniteTimeSpan
                ? null
                : ConnectClock.CreateTimer(static s => CancelDeadline((CancellationTokenSource)s!), deadlineCts,
                    ConnectTimeout, Timeout.InfiniteTimeSpan);
            var token = deadlineCts.Token;
            var attempt = new KvConnectAttempt(round, ConnectClock);

            IConnection? connection = null;
            try
            {
                connection = await _connectionFactory
                    .CreateAndConnectAsync(EndPoint, attempt, token)
                    .ConfigureAwait(false);

                // The initializer moves the stage to auth after HELLO and the error map.
                attempt.Stage = KvConnectStage.Hello;
                await _connectionInitializer.InitializeConnectionAsync(connection, attempt, token)
                    .ConfigureAwait(false);

                if (BucketName != null)
                {
                    attempt.Stage = KvConnectStage.SelectBucket;
                    await _connectionInitializer.SelectBucketAsync(connection, BucketName, token)
                        .ConfigureAwait(false);
                }

                _hasConnected = true;
                // Start again at 1, unless another connect of this round failed.
                Interlocked.CompareExchange(ref _lastFailedRound, 0, round - 1);
                KvConnectLog.Connected(_logger, ConnectRedactor, EndPoint, BucketName, connection, attempt);
                ConnectStats?.Kv.RecordConnected();
                connection.OnReady(new KvReadyConnection(_logger, ConnectRedactor, EndPoint, BucketName, ConnectClock,
                    ConnectStats));
                return connection;
            }
            catch(Exception e)
            {
                // A cancelled connect can end with an error of another type, so the token and the dispose flag decide.
                var abandoned = cancellationToken.IsCancellationRequested || IsDisposed;
                var deadlineExpired = token.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
                if (!abandoned)
                {
                    _connectFailed = true;
                    Volatile.Write(ref _lastFailedRound, round);
                }

                // Read before the dispose. The error that ended the connection says more than the error of the
                // step that it failed, which is only a general transport failure.
                var connectionError = connection?.Ending?.Cause;

                if (connection is not null)
                {
                    // Be sure to cleanup the connection if bootstrap fails.
                    // Use the synchronous dispose as we don't need to wait for in-flight operations to complete.
                    connection.Dispose();
                }

                try
                {
                    _logger.LogDebug(e, "Connection creation to {endpoint} failed.",
                        ConnectRedactor?.SystemData(EndPoint) ?? (object)EndPoint);
                }
                catch
                {
                    // RFC 0087: logging must never affect the handling of a connection.
                }

                // RFC 0087: an attempt that the SDK abandons, for example at shutdown, is neither connected nor
                // failed, so it is not logged.
                if (!abandoned)
                {
                    // RFC 0087: every failure is a Warning, repeats too. The attempt number shows a repeat.
                    var level = KvConnectLog.Failed(_logger, ConnectRedactor, EndPoint, BucketName, attempt, e,
                        deadlineExpired, ConnectTimeout, connectionError);
                    if (level >= LogLevel.Warning)
                    {
                        Interlocked.Increment(ref _warnedConnectFailures);
                    }
                    ConnectStats?.Kv.RecordConnectFailed(
                        KvConnectAttempt.Classify(ref e, connectionError, attempt, deadlineExpired));
                }

                if (deadlineExpired)
                {
                    // Report a connect timeout in every stage, as the TCP connect does.
                    throw new SocketException(ConnectionTimedOut);
                }

                throw;
            }
        }

        private const int ConnectionTimedOut = 10060;

        // The latest round with a failed connect, or 0 when the last round had none.
        private int _lastFailedRound;

        /// <summary>
        /// The number of the next round of connects, which is the attempt number in the connect logs. RFC 0087 lets an
        /// SDK that connects in parallel count rounds. The number goes up while a round has a failed connect, and goes
        /// back to 1 after a round with none. The pool runs one round at a time.
        /// </summary>
        protected int NextConnectRound() => Volatile.Read(ref _lastFailedRound) + 1;

        private int _warnedConnectFailures;

        /// <summary>
        /// How many failed connect attempts the pool logged at WARN. A pool that logs its own line for a failed round
        /// reads it before and after the round, so that one failure does not give two warnings.
        /// </summary>
        protected int WarnedConnectFailures => Volatile.Read(ref _warnedConnectFailures);

        private static void CancelDeadline(CancellationTokenSource cts)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // The attempt already ended. Either way it sees the cancel.
            }
        }

        /// <inheritdoc />
        public virtual ValueTask<IAsyncDisposable> FreezePoolAsync(CancellationToken cancellationToken = default) =>
            new ValueTask<IAsyncDisposable>(NullAsyncDisposable.Instance);

        /// <inheritdoc />
        public abstract Task InitializeAsync(CancellationToken cancellationToken = default);

        /// <inheritdoc />
        public abstract Task SendAsync(IOperation operation, CancellationToken cancellationToken = default);

        /// <inheritdoc />
        public virtual async Task<bool> TrySendImmediatelyAsync(IOperation op, CancellationToken cancellationToken = default)
        {
            await SendAsync(op, cancellationToken).ConfigureAwait(false);

            return false;
        }

        /// <inheritdoc />
        public abstract IEnumerable<IConnection> GetConnections();

        /// <inheritdoc />
        public abstract Task ScaleAsync(int delta);

        /// <inheritdoc />
        public abstract void Dispose();

        /// <inheritdoc />
        public void Dispose(KvConnectionEnding ending)
        {
            CloseReason = ending;
            Dispose();
        }

        /// <summary>
        /// Why the pool closes its connections when it is disposed (RFC 0087).
        /// </summary>
        protected KvConnectionEnding CloseReason { get; private set; } = KvConnectionEnding.ClosedBySdk;

        /// <summary>
        /// Closes a connection now, recording <see cref="CloseReason"/> as the reason.
        /// </summary>
        protected void CloseForDispose(IConnection connection)
        {
            connection.SetEnding(CloseReason);
            connection.Dispose();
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
