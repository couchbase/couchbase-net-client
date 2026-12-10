#nullable enable
using System.Threading;

namespace Couchbase.Core
{
    /// <summary>
    /// The dispose state and the cancel token of the cluster context, for the types that the context creates.
    /// </summary>
    internal sealed class ClusterLifetime
    {
        private readonly CancellationTokenSource _tokenSource;
        private int _disposed;

        internal ClusterLifetime(CancellationTokenSource tokenSource)
        {
            _tokenSource = tokenSource;
        }

        /// <summary>
        /// The token of the context. The read throws <see cref="System.ObjectDisposedException"/> after the context
        /// disposed the source.
        /// </summary>
        internal CancellationToken CancellationToken => _tokenSource.Token;

        /// <summary>
        /// True once the context started to dispose.
        /// </summary>
        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>
        /// Sets the disposed flag and returns true for the one call that set it. The flag is set in one atomic step,
        /// as two parallel calls could both see the flag clear and both run the whole dispose.
        /// </summary>
        internal bool TryMarkDisposed() => Interlocked.Exchange(ref _disposed, 1) == 0;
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
