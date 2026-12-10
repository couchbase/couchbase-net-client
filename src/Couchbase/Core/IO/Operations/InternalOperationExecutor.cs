using System;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.Logging;
using Couchbase.Utils;

namespace Couchbase.Core.IO.Operations
{
    internal static class InternalOperationExecutor
    {
        /// <summary>
        /// Executes an operation that the client sends to a node for its own use, such as Hello or GetManifest.
        /// Handles timeouts and metrics tracking, forwarding the actual execution to the provided executor.
        /// The provided projector may process the result and throw exceptions if necessary.
        /// </summary>
        /// <typeparam name="TConnection">Type of connection.</typeparam>
        /// <typeparam name="TOperation">Type of operation.</typeparam>
        /// <typeparam name="TResult">Type of result.</typeparam>
        /// <param name="connection">The <see cref="IConnectionPool"/> or <see cref="IConnection"/> to use.</param>
        /// <param name="operation">The operation to execute.</param>
        /// <param name="executor">One of the ExecuteOp or ExecuteOpImmediatelyAsync delegates of the node.</param>
        /// <param name="projector">
        /// Callback to perform projections on the result. The redactor comes back as a lambda
        /// parameter, like the executor's state, so the callback can stay static and keep its
        /// compiler-cached delegate rather than allocating a closure per call.
        /// </param>
        /// <param name="redactor">Redactor for the projector and for the timeout exception.</param>
        /// <param name="timeout">Timeout of the operation.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The result returned by the <paramref name="projector" />.</returns>
        internal static async Task<TResult> ExecuteAsync<TConnection, TOperation, TResult>(
            TConnection connection,
            TOperation operation,
            Func<TConnection, TOperation, CancellationTokenPair, Task<ResponseStatus>> executor,
            Func<ResponseStatus, TOperation, Redactor, TResult> projector,
            Redactor redactor,
            TimeSpan timeout,
            CancellationToken cancellationToken)
            where TOperation : class, IOperation
        {
            Type outcomeErrorType = null;

            using var ctp = CancellationTokenPairSourcePool.Shared.Rent(timeout, cancellationToken);
            try
            {
                var status = await executor(connection, operation, ctp.TokenPair)
                    .ConfigureAwait(false);

                return projector(status, operation, redactor);
            }
            catch (OperationCanceledException ex) when (ctp.IsInternalCancellation)
            {
                //Check to see if it was because of a "hung" socket which causes the token to timeout
                var timeoutException = ThrowHelper.CreateTimeoutException(operation, ex, redactor);
                outcomeErrorType = timeoutException.GetType();
                throw timeoutException;
            }
            catch (Exception ex)
            {
                outcomeErrorType = ex.GetType();
                throw;
            }
            finally
            {
                operation.StopRecording(outcomeErrorType);
            }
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
