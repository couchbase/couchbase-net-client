using System;
using System.Collections.Generic;
using System.Threading.Tasks;

#nullable enable

namespace Couchbase.Management.Query
{
    public interface IQueryIndexManager
    {
        Task<IEnumerable<QueryIndex>> GetAllIndexesAsync(string bucketName, GetAllQueryIndexOptions? options = null);

        Task CreateIndexAsync(string bucketName, string indexName, IEnumerable<string> indexKeys, CreateQueryIndexOptions? options = null);

        Task CreatePrimaryIndexAsync(string bucketName, CreatePrimaryQueryIndexOptions? options = null);

        Task DropIndexAsync(string bucketName, string indexName, DropQueryIndexOptions? options = null);

        Task DropPrimaryIndexAsync(string bucketName, DropPrimaryQueryIndexOptions? options = null);

        Task BuildDeferredIndexesAsync(string bucketName, BuildDeferredQueryIndexOptions? options = null);

        /// <summary>
        /// Polls the indexes until they are all online.
        /// </summary>
        /// <param name="bucketName">The bucket. Without a scope and collection, the indexes are those of the default collection.</param>
        /// <param name="indexNames">The names of the indexes to watch.</param>
        /// <param name="options">Any optional parameters. <see cref="WatchQueryIndexOptions.Timeout"/> limits the whole watch.</param>
        /// <returns>A <see cref="Task"/> for awaiting.</returns>
        /// <exception cref="System.ArgumentNullException"><paramref name="bucketName"/> or <paramref name="indexNames"/> is null.</exception>
        /// <exception cref="Couchbase.Core.Exceptions.InvalidArgumentException">An index name is null, or the timeout is negative and not <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>.</exception>
        /// <exception cref="Couchbase.Core.Exceptions.IndexNotFoundException">An index, or the primary index when watched, does not exist.</exception>
        /// <exception cref="Couchbase.Core.Exceptions.UnambiguousTimeoutException">An index is not online when the timeout ends.</exception>
        /// <exception cref="System.OperationCanceledException">The cancellation token was cancelled.</exception>
        Task WatchIndexesAsync(string bucketName, IEnumerable<string> indexNames, WatchQueryIndexOptions? options = null);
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
