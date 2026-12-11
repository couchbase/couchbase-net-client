#nullable enable
using System;
using System.Threading.Tasks;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.Errors;
using Couchbase.Utils;

namespace Couchbase.Core.IO.Connections
{
    /// <summary>
    /// What the handshake of a new KV connection needs from the node that owns the connection.
    /// </summary>
    internal interface IKvHandshakeNode
    {
        HostEndpointWithPort EndPoint { get; }

        bool IsDisposed { get; }

        /// <summary>
        /// The error map of the server, which the op path of the node reads.
        /// </summary>
        ErrorMap ErrorMap { set; }

        Task<ResponseStatus> ExecuteOp(IConnection connection, IOperation op, CancellationTokenPair tokenPair = default);

        /// <summary>
        /// Stores the features the server agreed to in HELLO.
        /// </summary>
        void SetServerFeatures(ServerFeatureSet features);

        /// <summary>
        /// Handles a request the server sent on a connection of this node. The connection owns the frame.
        /// </summary>
        void HandleServerRequest(ReadOnlyMemory<byte> frame);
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
