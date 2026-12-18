using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.Analytics;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.Retry;
using Couchbase.Query;
using Couchbase.Utils;

#nullable enable

namespace Couchbase.Analytics
{
    internal abstract class AnalyticsResultBase<T> : IAnalyticsResult<T>, IServiceResultExceptionInfo
    {
        private readonly IDisposable? _ownedForCleanup;

        /// <summary>
        /// Creates a new AnalyticsResultBase.
        /// </summary>
        /// <param name="responseStream"><see cref="Stream"/> to read.</param>
        /// <param name="ownedForCleanup">Additional object to dispose when complete.</param>
        protected AnalyticsResultBase(Stream responseStream, IDisposable? ownedForCleanup = null)
        {
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (responseStream is null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(responseStream));
            }

            ResponseStream = responseStream;
            _ownedForCleanup = ownedForCleanup;
        }

        /// <inheritdoc />
        public IAsyncEnumerable<T> Rows => this;

        /// <summary>
        /// Response stream being deserialized.
        /// </summary>
        protected Stream ResponseStream { get; }

        /// <inheritdoc />
        public AnalyticsMetaData? MetaData { get; set; }

        public List<Error> Errors { get; set; } = new List<Error>();
        public HttpStatusCode HttpStatusCode { get; set; }

        /// <summary>
        /// If the response indicates the request is retryable, returns true.
        /// </summary>
        /// <returns></returns>
        /// <remarks>
        /// Intended for internal use only.
        /// </remarks>
        public bool ShouldRetry()
        {
            SetRetryReasonIfFailed();
            return RetryReason != RetryReason.NoRetry;
        }

        private void SetRetryReasonIfFailed()
        {
            if (HttpStatusCode == HttpStatusCode.OK)
                RetryReason = RetryReason.NoRetry;
            else
            {
                foreach (var error in Errors)
                {
                    switch (error.Code)
                    {
                        case 21002:
                            throw new AmbiguousTimeoutException("Analytics query timed out.");
                        case 23000:
                        case 23003:
                        case 23007:
                            RetryReason = RetryReason.AnalyticsTemporaryFailure;
                            return;
                    }
                }
            }
        }

        public RetryReason RetryReason { get; internal set; } = RetryReason.NoRetry;

        public Exception? NoRetryException { get; set; }

        /// <summary>
        /// Counts an error that arrives while the application reads the rows (RFC 0087), or null to count none.
        /// </summary>
        internal ICouchbaseHttpClientFactory? Stats { get; set; }

        /// <summary>
        /// Makes the error context for errors that come after the rows, or null when nothing set it.
        /// </summary>
        internal Func<AnalyticsErrorContext>? ErrorContextFactory { get; set; }

        /// <summary>
        /// Throws the errors that came with the response, if it has any (RFC 0058).
        /// </summary>
        internal void ThrowIfErrors()
        {
            if (Errors.Count > 0)
            {
                throw AnalyticsClient.CreateExceptionForError(this,
                    ErrorContextFactory?.Invoke() ?? new AnalyticsErrorContext { HttpStatus = HttpStatusCode, Errors = Errors });
            }
        }

        /// <summary>
        /// Initializes the reader, and reads all attributes until result rows are encountered.
        /// This must be called before properties are valid.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A task.</returns>
        public abstract Task InitializeAsync(CancellationToken cancellationToken = default);

        /// <inheritdoc />
        public abstract IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default);

        /// <inheritdoc />
        public virtual void Dispose()
        {
            ResponseStream?.Dispose();
            _ownedForCleanup?.Dispose();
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
