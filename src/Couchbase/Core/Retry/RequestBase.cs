using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Utils;

#nullable enable

namespace Couchbase.Core.Retry
{
    public abstract class RequestBase : IRequest
    {
        private protected readonly Stopwatch? Stopwatch = Stopwatch.StartNew();

        private IRetryStrategy? _retryStrategy;

        public uint Attempts { get; set; }

        public IRetryStrategy RetryStrategy
        {
            get => _retryStrategy ??= new BestEffortRetryStrategy();
            set => _retryStrategy = value;
        }
        public TimeSpan Timeout { get; set; }
        public TimeSpan Elapsed => Stopwatch?.Elapsed ?? TimeSpan.Zero;
        public CancellationToken Token { get; set; }
        public string? ClientContextId { get; set; }
        public abstract  bool Idempotent { get; }
        public List<RetryReason> RetryReasons { get; set; } = new();
        public string? Statement { get; set; }

        /// <summary>
        /// Nodes that failed with transport errors during previous retry attempts.
        /// Used to avoid re-selecting the same broken node on retry.
        /// </summary>
        internal List<Uri>? ExcludedNodes { get; set; }

        /// <summary>
        /// The req phases of this request for the periodic stats (RFC 0087), or null when the stats are off. The
        /// service client puts it on the message of each attempt.
        /// </summary>
        internal HttpRequestPhases? Phases { get; set; }

        /// <summary>
        /// An error that is a normal answer to this request, so the periodic stats do not count it. A view ping asks
        /// for a view that does not exist, and a healthy node answers that it is not found.
        /// </summary>
        internal Type? ExpectedErrorType { get; set; }

        #region Tracing and Metrics

        /// <inheritdoc />
        public abstract void StopRecording();

        /// <inheritdoc />
        public virtual void StopRecording(Type? errorType) => StopRecording(); // Fallback behavior, should override in derived classes

        /// <inheritdoc />
        [Obsolete("Unused, will be removed in a future version.")]
        public IValueRecorder Recorder
        {
            get => NoopValueRecorder.Instance;
            set { }
        }

        public void LogOrphaned()
        {
            throw new NotImplementedException();
        }

        #endregion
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
