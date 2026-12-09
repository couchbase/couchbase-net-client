#nullable enable
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Couchbase.Core
{
    /// <summary>
    /// A read-only view of the open buckets of the cluster context. It reads the same dictionary as the context.
    /// </summary>
    internal sealed class OpenBucketsView
    {
        private readonly ConcurrentDictionary<string, BucketBase> _buckets;

        internal OpenBucketsView(ConcurrentDictionary<string, BucketBase> buckets)
        {
            _buckets = buckets;
        }

        internal bool IsEmpty => _buckets.IsEmpty;

        internal bool TryGet(string name, [NotNullWhen(true)] out BucketBase? bucket) =>
            _buckets.TryGetValue(name, out bucket);

        /// <summary>
        /// A copy of the open buckets at the time of the call.
        /// </summary>
        internal ICollection<BucketBase> Snapshot() => _buckets.Values;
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
