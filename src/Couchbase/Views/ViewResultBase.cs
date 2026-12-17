using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.Retry;
using Couchbase.Utils;

#nullable enable

namespace Couchbase.Views
{
    /// <summary>
    /// Abstract base implementation of <seealso cref="IViewResult{TKey, TValue}"/>.
    /// </summary>
    /// <typeparam name="TKey">Type of the key for each result row.</typeparam>
    /// <typeparam name="TValue">Type of the value for each result row.</typeparam>
    [Obsolete("The View service has been deprecated use the Query service instead.")]
    internal abstract class ViewResultBase<TKey, TValue> : IViewResult<TKey, TValue>, IServiceResultExceptionInfo
    {
        private readonly IDisposable? _ownedForCleanup;

        /// <summary>
        /// Creates a new ViewResultBase.
        /// </summary>
        /// <param name="statusCode">HTTP status code returned with result.</param>
        /// <param name="message">Message about result.</param>
        protected ViewResultBase(HttpStatusCode statusCode, string message)
        {
            StatusCode = statusCode;
            Message = message ?? throw new ArgumentNullException(nameof(message));
        }

        /// <summary>
        /// Creates a new ViewResultBase.
        /// </summary>
        /// <param name="statusCode">HTTP status code returned with result.</param>
        /// <param name="message">Message about result.</param>
        /// <param name="responseStream"><see cref="Stream"/> to read.</param>
        /// <param name="decodeSpan">Span to complete once decoding is done.</param>
        /// <param name="ownedForCleanup">Additional object to dispose when complete.</param>
        protected ViewResultBase(HttpStatusCode statusCode, string message, Stream responseStream,
            IDisposable? decodeSpan = null, IDisposable? ownedForCleanup = null)
            : this(statusCode, message)
        {
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (responseStream is null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(responseStream));
            }

            ResponseStream = responseStream;
            DecodeSpan = decodeSpan;
            _ownedForCleanup = ownedForCleanup;
        }

        /// <inheritdoc />
        public IAsyncEnumerable<IViewRow<TKey, TValue>> Rows => this;

        /// <summary>
        /// Response stream being deserialized.
        /// </summary>
        protected Stream? ResponseStream { get; }

        protected IDisposable? DecodeSpan { get; }
        public HttpStatusCode StatusCode { get; }
        public string Message { get; }

        /// <inheritdoc />
        public ViewMetaData? MetaData { get; protected set; }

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
            // View status code retry strategy
            // https://docs.google.com/document/d/1GhRxvPb7xakLL4g00FUi6fhZjiDaP33DTJZW7wfSxrI/edit
            switch (StatusCode)
            {
                case HttpStatusCode.MultipleChoices: // 300
                case HttpStatusCode.MovedPermanently: // 301
                case HttpStatusCode.Found: // 302
                    RetryReason = RetryReason.ViewsNoActivePartition;
                    break;
                case HttpStatusCode.SeeOther: // 303
                case HttpStatusCode.TemporaryRedirect: //307
                case HttpStatusCode.Gone: //401
                case HttpStatusCode.RequestTimeout: // 408
                case HttpStatusCode.Conflict: // 409
                case HttpStatusCode.PreconditionFailed: // 412
                case HttpStatusCode.RequestedRangeNotSatisfiable: // 416
                case HttpStatusCode.ExpectationFailed: // 417
                case HttpStatusCode.NotImplemented: //501
                case HttpStatusCode.BadGateway: // 502
                case HttpStatusCode.ServiceUnavailable: // 503
                case HttpStatusCode.GatewayTimeout: // 504
                    RetryReason = RetryReason.ViewsTemporaryFailure;
                    break;
                case HttpStatusCode.NotFound: // 404
                    if (Message.Contains("\"reason\":\"missing\""))
                    {
                        RetryReason = RetryReason.ViewsTemporaryFailure;
                    }
                    break;
                case HttpStatusCode.InternalServerError: // 500
                    if(Message.Contains("error") && Message.Contains("{not_found, missing_named_view}") ||
                       Message.Contains("badarg"))
                    {
                        RetryReason = RetryReason.ViewsTemporaryFailure;
                    }
                    break;
                default:
                    RetryReason = RetryReason.NoRetry;
                    return;
            }
        }

        public RetryReason RetryReason { get; protected set; } = RetryReason.NoRetry;

        public Exception? NoRetryException { get; set; }

        /// <summary>
        /// Counts an error that arrives while the application reads the rows (RFC 0087), or null to count none.
        /// </summary>
        internal ICouchbaseHttpClientFactory? Stats { get; set; }

        /// <summary>
        /// Initializes the reader, and reads all attributes until result rows are encountered.
        /// This must be called before properties are valid.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A task.</returns>
        public abstract Task InitializeAsync(CancellationToken cancellationToken = default);

        /// <inheritdoc />
        public abstract IAsyncEnumerator<IViewRow<TKey, TValue>> GetAsyncEnumerator(CancellationToken cancellationToken = default);

        /// <inheritdoc />
        public virtual void Dispose()
        {
            ResponseStream?.Dispose();
            DecodeSpan?.Dispose();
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
