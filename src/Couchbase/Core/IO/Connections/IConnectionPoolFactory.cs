#nullable enable

namespace Couchbase.Core.IO.Connections
{
    /// <summary>
    /// Creates a new <see cref="IConnectionPool"/>.
    /// </summary>
    internal interface IConnectionPoolFactory
    {
        /// <summary>
        /// Creates a new <see cref="IConnectionPool"/>.
        /// </summary>
        /// <param name="connectionInitializer">Prepares each new connection of the pool.</param>
        /// <param name="bucketName">The bucket each connection selects, or null for a cluster node.</param>
        IConnectionPool Create(IConnectionInitializer connectionInitializer, string? bucketName);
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
