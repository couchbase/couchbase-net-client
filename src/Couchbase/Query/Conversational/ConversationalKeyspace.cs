using Couchbase.Core.Compatibility;
using Couchbase.Core.Exceptions;
using Couchbase.KeyValue;
using Couchbase.Utils;

#nullable enable

namespace Couchbase.Query.Conversational;

/// <summary>
/// Names a collection for a conversational query. It does not open the bucket.
/// </summary>
/// <param name="BucketName">The bucket name.</param>
/// <param name="ScopeName">The scope name.</param>
/// <param name="CollectionName">The collection name.</param>
[InterfaceStability(Level.Volatile)]
public sealed record ConversationalKeyspace(string BucketName, string ScopeName, string CollectionName)
{
    /// <summary>
    /// Copies the bucket, scope and collection names of an open collection.
    /// </summary>
    /// <param name="collection">The collection.</param>
    /// <exception cref="InvalidArgumentException">The collection is null.</exception>
    public ConversationalKeyspace(ICouchbaseCollection collection)
        : this(NotNull(collection).Scope.Bucket.Name, collection.Scope.Name, collection.Name)
    {
    }

    private static ICouchbaseCollection NotNull(ICouchbaseCollection collection)
    {
        if (collection is null)
        {
            ThrowHelper.ThrowInvalidArgumentException("The collection cannot be null.");
        }

        return collection;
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
