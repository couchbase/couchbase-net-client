using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.IO.Operations;

#nullable enable

namespace Couchbase.Core.IO.Connections
{
    /// <summary>
    /// Represents a pool of TCP connections to a Couchbase Server node.
    /// </summary>
    internal interface IConnectionPool : IDisposable
    {
        /// <summary>
        /// The <see cref="HostEndpointWithPort"/> of the server that the <see cref="IConnection"/>s are connected to.
        /// </summary>
        HostEndpointWithPort EndPoint { get; }

        /// <summary>
        /// Current size of the pool.
        /// </summary>
        public int Size { get; }

        /// <summary>
        /// Minimum number of connections in the pool.
        /// </summary>
        public int MinimumSize { get; }

        /// <summary>
        /// Maximum number of connections in the pool.
        /// </summary>
        public int MaximumSize { get; }

        /// <summary>
        /// The number of pending sends on the connection pool.
        /// </summary>
        public int PendingSends { get; }

        /// <summary>
        /// True until a connection of the pool finishes its setup for the first time. It stays false after that,
        /// also when the pool loses every connection.
        /// </summary>
        bool IsAwaitingFirstConnection { get; }

        /// <summary>
        /// True while <see cref="IsAwaitingFirstConnection"/> is true and a connect attempt has ended in a failure.
        /// A cancel or a dispose is no failure. A refused bucket select is one.
        /// </summary>
        bool HasFailedFirstConnect { get; }

        /// <summary>
        /// Initialize the connection pool, opening initial connections and generally preparing the pool for use.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>\
        /// <remarks>Task to observe for completion.</remarks>
        Task InitializeAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Send an operation via a connection in the pool.
        /// </summary>
        /// <param name="op"><see cref="IOperation"/> to send.</param>
        /// <param name="cancellationToken">Cancellation token which cancels the send. A write it cancels also closes the connection, which fails the operations in flight on it.</param>
        /// <returns>Task to observe for completion.</returns>
        /// <remarks>
        /// <para>
        /// Completion of the returned task indicates that the operation has been either sent or queued to be sent.
        /// The operation will be marked as complete when a response is received.
        /// </para>
        /// <para>
        /// A pool with no connection may throw <see cref="Couchbase.Core.Exceptions.KeyValue.SocketNotAvailableException"/>
        /// instead of queueing the operation.
        /// </para>
        /// </remarks>
        Task SendAsync(IOperation op, CancellationToken cancellationToken = default);

        /// <summary>
        /// If supported, sends an operation immediately, bypassing any queueing or other delays.
        /// When the operation is not queued the task will block waiting for the send to complete.
        /// </summary>
        /// <param name="op"><see cref="IOperation"/> to send.</param>
        /// <param name="cancellationToken">Cancellation token which cancels the send. A write it cancels also closes the connection, which fails the operations in flight on it.</param>
        /// <returns>True if sent immediately, or false if queued.</returns>
        /// <remarks>
        /// <para>
        /// Completion of the returned task indicates that the operation has been either sent or queued to be sent.
        /// The operation will be marked as complete when a response is received.
        /// </para>
        /// <para>
        /// This cannot jump an operation in line in front of an already-started write, it may block waiting for another
        /// write to complete before sending this operation. Also, if multiple operations are sent simultaneously via
        /// TrySendImmediatelyAsync they may block each other waiting for a connection to become available.
        /// </para>
        /// <para>
        /// A pool with no live connection may throw <see cref="Couchbase.Core.Exceptions.KeyValue.SocketNotAvailableException"/>
        /// instead of queueing the operation.
        /// </para>
        /// </remarks>
        Task<bool> TrySendImmediatelyAsync(IOperation op, CancellationToken cancellationToken = default);

        /// <summary>
        /// Requests that the connections in the pool be frozen, with no connections being added or removed.
        /// </summary>
        /// <returns>An <seealso cref="IAsyncDisposable"/> which releases the freeze when disposed.</returns>
        /// <remarks>
        /// Should be overriden by any derived class which supports rescaling connections.
        /// </remarks>
        ValueTask<IAsyncDisposable> FreezePoolAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Returns a snapshot in time list of the current connections in the pool.
        /// </summary>
        /// <returns>The current connections in the pool.</returns>
        IEnumerable<IConnection> GetConnections();

        /// <summary>
        /// Scale the pool up or down by a certain amount.
        /// </summary>
        /// <param name="delta">Amount to scale the pool.</param>
        /// <returns>Task to observer for completion.</returns>
        /// <remarks>
        /// It is assumed that the caller has already frozen the pool before calling ScalePool.
        /// Not freezing first so will have unexpected results.
        /// </remarks>
        Task ScaleAsync(int delta);

        /// <summary>
        /// Disposes the pool, giving the reason that its connections are closed (RFC 0087).
        /// </summary>
        void Dispose(KvConnectionEnding ending);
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
