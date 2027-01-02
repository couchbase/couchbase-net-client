using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Retry;
using System;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace Couchbase.Query
{
    /// <summary>
    /// An interface for client-side support for executing N1QL queries against a Couchbase Server.
    /// </summary>
    internal interface IQueryClient : IQueryCacheInvalidator
    {
        /// <summary>
        /// Gets the timestamp of the last activity.
        /// </summary>
        DateTime? LastActivity { get; }

        /// <summary>
        /// Asynchronously executes an a N1QL query request against a Couchbase Server.
        /// </summary>
        /// <typeparam name="T">The Type to cast the resulting rows to.</typeparam>
        /// <param name="statement">The query statement.</param>
        /// <param name="options">The <see cref="QueryOptions"/> to execute.</param>
        /// <param name="request">The underlying request representing this operation. Used internally for state tracking.</param>
        /// <param name="attemptToken">Token from the retry logic that ends this attempt. Without it, the
        /// client ends the call at the options timeout.</param>
        /// <returns>A <see cref="Task{T}"/> that can be awaited on for the results.</returns>
        Task<IQueryResult<T>> QueryAsync<T>(string statement, QueryOptions options, IRequest? request = null,
            CancellationToken attemptToken = default);

        void UpdateClusterCapabilities(ClusterCapabilities clusterCapabilities);
    }
}

#region [ License information          ]

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2014 Couchbase, Inc.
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
