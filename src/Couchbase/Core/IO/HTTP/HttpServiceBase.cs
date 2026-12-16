using System;
using Couchbase.Core.Diagnostics.PeriodicStats;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.IO.HTTP
{
    /// <summary>
    /// Base class for HTTP services to inherit from to provide consistent access to clusterOptions,
    /// http client and data mapper.
    /// </summary>
    internal abstract class HttpServiceBase
    {
        private const string ConnectionIdHeaderName = "cb-client-id";

        protected HttpServiceBase(ICouchbaseHttpClientFactory httpClientFactory)
        {
            HttpClientFactory = httpClientFactory;
        }

        /// <summary>
        /// Factory to get a one-time use <see cref="HttpClient"/> used to execute the HTTP request against the Couchbase server.
        /// </summary>
        protected ICouchbaseHttpClientFactory HttpClientFactory { get; set; }

        /// <summary>
        /// Counts the errors that arrive while the application reads the rows. Null when the periodic stats are
        /// disabled, so that a result does not wrap its rows for nothing.
        /// </summary>
        protected ICouchbaseHttpClientFactory? RowErrorStats => HttpClientFactory.CountsErrors ? HttpClientFactory : null;

        /// <summary>
        /// Gets or sets the last activity.
        /// </summary>
        public DateTime? LastActivity { get; private set; }

        /// <summary>
        /// Gets the connection identifier for this HTTP service instance.
        /// </summary>
        public ulong ConnectionId { get; } = SequenceGenerator.GetRandomLong();

        /// <summary>
        /// Clock for the deadline that <see cref="CreateDeadline"/> makes. Tests replace it.
        /// </summary>
        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

        /// <summary>
        /// Makes the deadline for a call that has no attempt token. The source ends at the timeout or
        /// when the caller's token is cancelled. Returns null when an attempt token is set.
        /// </summary>
        protected CancellationTokenSource? CreateDeadline(CancellationToken attemptToken, TimeSpan timeout,
            CancellationToken callerToken) =>
            // The retry logic always passes a token that can be cancelled, so a token that cannot means
            // the caller has no retry logic, such as an index manager.
            attemptToken.CanBeCanceled ? null : TimeProvider.CreateCancellationTokenPairSource(timeout, callerToken);

        /// <summary>
        /// The clusterOptions context for this instance.
        /// </summary>
       // protected ConfigHandlerBase Context { get; set; }

        protected void UpdateLastActivity()
        {
            LastActivity = DateTime.UtcNow;
        }

        /// <summary>
        /// The service this client sends to, under which the periodic stats count its requests (RFC 0087).
        /// </summary>
        protected abstract StatsService StatsService { get; }

        /// <summary>
        /// Creates a one-time use <see cref="HttpClient"/>.
        /// </summary>
        /// <param name="timeout">Optional timeout override.</param>
        /// <remarks>
        /// It is safe to dispose this after every use. It reuses the inner HttpMessageHandler.
        /// </remarks>
        protected HttpClient CreateHttpClient(TimeSpan? timeout = null)
        {
            var httpClient = HttpClientFactory.Create(StatsService);

            // set custom header for client / connection ID
            httpClient.DefaultRequestHeaders.Add(ConnectionIdHeaderName, HttpClientFactory.InstanceId.FormatConnectionId(ConnectionId));

            if (timeout != null)
            {
                httpClient.Timeout = timeout.GetValueOrDefault();
            }

            return httpClient;
        }

        protected Exception HandleHttpException<TErrorContext>(
            Exception ex,
            IRequestSpan span,
            TimeSpan? elapsed,
            bool isReadOnly,
            TErrorContext context,
            ILogger logger) where TErrorContext : IErrorContext
        {
            switch (ex)
            {
                case OperationCanceledException:
                {
                    //treat as an orphaned response
                    span.LogOrphaned();
                    span.SetStatus(RequestSpanStatusCode.Error);

                    logger.LogDebug(ex, "Request timeout");
                    if (isReadOnly)
                    {
                        return new UnambiguousTimeoutException("The request was timed out via the Token.", ex)
                        {
                            Context = context
                        };
                    }

                    return new AmbiguousTimeoutException("The request was timed out via the Token.", ex)
                    {
                        Context = context
                    };
                }
                case HttpRequestException:
                    logger.LogDebug(ex, "Request canceled");

                    //treat as an orphaned response
                    span.LogOrphaned();
                    span.SetStatus(RequestSpanStatusCode.Error);

                    return new RequestCanceledException("The request was canceled.", ex)
                    {
                        Context = context
                    };
                default:
                    return ex;
            }
        }
    }
}

#region [ License information          ]

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2017 Couchbase, Inc.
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
