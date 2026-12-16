using System;
using Couchbase.Core.Diagnostics.PeriodicStats;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.Analytics;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Utils;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Analytics
{
    internal class AnalyticsClient : HttpServiceBase, IAnalyticsClient
    {
        /// <inheritdoc />
        protected override StatsService StatsService => StatsService.Analytics;

        internal const string AnalyticsRequiresUnreferencedMembersWarning =
            "Couchbase Analytics might require types that cannot be statically analyzed. Make sure all required types are preserved.";
        internal const string AnalyticsRequiresDynamicCodeWarning =
            "Couchbase Analytics might require types that cannot be statically analyzed and might need runtime code generation. Do not use for native AOT applications.";

        private readonly IServiceUriProvider _serviceUriProvider;
        private readonly ITypeSerializer _typeSerializer;
        private readonly ILogger<AnalyticsClient> _logger;
        private readonly IRequestTracer _tracer;
        private readonly Redactor _redactor;
        internal const string AnalyticsPriorityHeaderName = "Analytics-Priority";

        [RequiresUnreferencedCode(AnalyticsRequiresUnreferencedMembersWarning)]
        [RequiresDynamicCode(AnalyticsRequiresDynamicCodeWarning)]
        public AnalyticsClient(
            ICouchbaseHttpClientFactory httpClientFactory,
            IServiceUriProvider serviceUriProvider,
            ITypeSerializer typeSerializer,
            ILogger<AnalyticsClient> logger,
            IRequestTracer tracer,
            Redactor redactor)
            : base(httpClientFactory)
        {
            _serviceUriProvider = serviceUriProvider ?? throw new ArgumentNullException(nameof(serviceUriProvider));
            _typeSerializer = typeSerializer ?? throw new ArgumentNullException(nameof(typeSerializer));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
            _tracer = tracer;
        }

        /// <inheritdoc />
        [RequiresUnreferencedCode(AnalyticsRequiresUnreferencedMembersWarning)]
        [RequiresDynamicCode(AnalyticsRequiresDynamicCodeWarning)]
        [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2046",
            Justification = "This type may not be constructed without encountering a warning.")]
        [UnconditionalSuppressMessage("AOT", "IL3051",
            Justification = "This type may not be constructed without encountering a warning.")]
        public async Task<IAnalyticsResult<T>> QueryAsync<T>(string statement, AnalyticsOptions options, IRequest? request = null,
            CancellationToken attemptToken = default)
        {
            AnalyticsResultBase<T> result;
            try
            {
                result = await SendQueryAsync<T>(statement, options, request, attemptToken).ConfigureAwait(false);
            }
            catch (Exception e) when (request is null)
            {
                // Index management does not use the retry orchestrator, which counts the other errors (RFC 0087).
                HttpClientFactory.RecordError(StatsService, e.GetType());
                throw;
            }

            if (result.RetryReason == RetryReason.NoRetry)
            {
                // An error in the rows is thrown while the application reads them, so count it then.
                result.Stats = RowErrorStats;
            }
            else if (request is null)
            {
                // Nothing retries it, so this attempt is the failure.
                HttpClientFactory.RecordError(StatsService, (result.NoRetryException ?? new CouchbaseException()).GetType());
            }

            return result;
        }

        private async Task<AnalyticsResultBase<T>> SendQueryAsync<T>(string statement, AnalyticsOptions options, IRequest? request,
            CancellationToken attemptToken)
        {
            var hasRetryLogic = HasRetryLogic(attemptToken);
            using var deadline = CreateDeadline(attemptToken,
                options.TimeoutValue ?? ClusterOptions.Default.AnalyticsTimeout, options.Token);
            attemptToken = deadline.FallbackToToken(attemptToken);

            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.AnalyticsQuery, options)
                .WithOperationId(options)
                .WithLocalAddress();

            // try get Analytics node, excluding nodes that failed on prior retries
            var requestBase = request as RequestBase;
            var analyticsNode = _serviceUriProvider.GetRandomAnalyticsNode(requestBase?.ExcludedNodes);
            var analyticsUri = analyticsNode.AnalyticsUri;
            var requestStopwatch = LightweightStopwatch.StartNew();
            TimeSpan operationElapsed;

            rootSpan.WithRemoteAddress(analyticsUri);

            _logger.LogDebug("Sending analytics query with a context id {contextId} to server {searchUri}",
                options.ClientContextIdValue, analyticsUri);

            using var encodingSpan = rootSpan.EncodingSpan();

            AnalyticsResultBase<T> result;
            var body = options.GetFormValuesAsJson(statement);

            using (var content = new StringContent(body, Encoding.UTF8, MediaType.Json))
            {
                try
                {
                    var httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, analyticsUri)
                    {
                        Content = content
                    };
                    HttpRequestPhases.Attach(httpRequestMessage, requestBase?.Phases);

                    if (options.PriorityValue != 0)
                    {
                        httpRequestMessage.Headers.Add(AnalyticsPriorityHeaderName, [
                            options.PriorityValue.ToStringInvariant()
                        ]);
                    }

                    encodingSpan.Dispose();
                    using var dispatchSpan = rootSpan.DispatchSpan(options);
                    var httpClient = CreateHttpClient(Timeout.InfiniteTimeSpan);
                    // Set once the result owns the response and the HttpClient, so that a throw disposes them all.
                    AnalyticsResultBase<T>? owner = null;
                    try
                    {
                        requestStopwatch.Restart();
                        var response = await SendAsync(httpClient, httpRequestMessage, HttpClientFactory.DefaultCompletionOption, attemptToken)
                            .ConfigureAwait(false);
                        operationElapsed = requestStopwatch.Elapsed;

                        MetricTracker.AppTelemetry.TrackOperation(
                            operationElapsed,
                            analyticsNode.NodesAdapter?.CanonicalHostname,
                            analyticsNode.NodesAdapter?.AlternateHostname,
                            analyticsNode.NodeUuid,
                            AppTelemetryServiceType.Analytics,
                            AppTelemetryCounterType.Total);

                        dispatchSpan.Dispose();

                        var stream = await response.Content.ReadAsStreamAsync(attemptToken).ConfigureAwait(false);

                        if (_typeSerializer is IStreamingTypeDeserializer streamingTypeDeserializer)
                        {
                            result = new StreamingAnalyticsResult<T>(stream, streamingTypeDeserializer, ownedForCleanup: httpClient)
                            {
                                HttpStatusCode = response.StatusCode
                            };
                        }
                        else
                        {
                            result = new BlockAnalyticsResult<T>(stream, _typeSerializer, ownedForCleanup: httpClient)
                            {
                                HttpStatusCode = response.StatusCode
                            };
                        }

                        owner = result;
                        await result.InitializeAsync(attemptToken).ConfigureAwait(false);

                        var statusCode = response.StatusCode;
                        AnalyticsErrorContext CreateErrorContext() => new()
                        {
                            ClientContextId = options.ClientContextIdValue,
                            HttpStatus = statusCode,
                            Statement = _redactor.UserDataString(statement),
                            Parameters = _redactor.UserDataString(options.GetParametersAsJson()),
                            Errors = result.Errors
                        };

                        // An HTTP 200 can carry errors too. A streamed response usually sends them after the rows,
                        // so the result throws them when the application has read the rows.
                        if (statusCode != HttpStatusCode.OK || result.Errors.Count > 0)
                        {
                            var context = CreateErrorContext();

                            if (result.ShouldRetry())
                            {
                                result.NoRetryException = CreateExceptionForError(result, context);
                                UpdateLastActivity();
                                return result;
                            }

                            // RFC 0058: a failure that maps to no specific error is still a CouchbaseException.
                            throw CreateExceptionForError(result, context);
                        }

                        result.ErrorContextFactory = CreateErrorContext;
                    }
                    catch
                    {
                        // Ensure the HttpClient is disposed on an exception. On success scenarios it is disposed when the caller
                        // disposes of the returned IAnalyticsResult. HttpClient is not simply disposed in every case because doing so
                        // causes exceptions in .NET 4 when using HttpCompletionOption.ResponseHeadersRead because it closes the socket
                        // before the body is fully read.
                        // The caller does not get a result to dispose when this throws, so dispose it here: its reader and
                        // response stream, and the HttpClient that it owns.
                        if (owner is not null)
                        {
                            owner.Dispose();
                        }
                        else
                        {
                            httpClient.Dispose();
                        }

                        throw;
                    }
                }
                catch (OperationCanceledException e)
                {
                    operationElapsed = requestStopwatch.Elapsed;
                    //treat as an orphaned response
                    rootSpan.LogOrphaned();

                    MetricTracker.AppTelemetry.TrackOperation(
                        operationElapsed,
                        analyticsNode.NodesAdapter?.CanonicalHostname,
                        analyticsNode.NodesAdapter?.AlternateHostname,
                        analyticsNode.NodeUuid,
                        AppTelemetryServiceType.Analytics,
                        AppTelemetryCounterType.TimedOut);

                    var context = new AnalyticsErrorContext
                    {
                        ClientContextId = options.ClientContextIdValue,
                        Statement = _redactor.UserDataString(statement),
                        Parameters = _redactor.UserDataString(options.GetParametersAsJson())
                    };

                    _logger.LogDebug(LoggingEvents.AnalyticsEvent, e, "Analytics request timeout.");
                    if (options.ReadonlyValue)
                    {
                        throw new UnambiguousTimeoutException("The query was timed out via the Token.", e)
                        {
                            Context = context
                        };
                    }

                    throw new AmbiguousTimeoutException("The query was timed out via the Token.", e)
                    {
                        Context = context
                    };
                }
                catch (HttpRequestException e)
                {
                    operationElapsed = requestStopwatch.Elapsed;
                    //treat as an orphaned response
                    rootSpan.LogOrphaned();

                    MetricTracker.AppTelemetry.TrackOperation(
                        operationElapsed,
                        analyticsNode.NodesAdapter?.CanonicalHostname,
                        analyticsNode.NodesAdapter?.AlternateHostname,
                        analyticsNode.NodeUuid,
                        AppTelemetryServiceType.Analytics,
                        AppTelemetryCounterType.Canceled);

                    var context = new AnalyticsErrorContext
                    {
                        ClientContextId = options.ClientContextIdValue,
                        Statement = _redactor.UserDataString(statement),
                        Parameters = _redactor.UserDataString(options.GetParametersAsJson())
                    };

                    var canceled = new RequestCanceledException("The query was canceled.", e)
                    {
                        Context = context
                    };

                    // Retriable transport error → exclude this node and let the orchestrator re-dispatch
                    if (e.TryExcludeFailedNode(options.ReadonlyValue, requestBase, analyticsUri))
                    {
                        if (!hasRetryLogic)
                        {
                            throw canceled;
                        }

                        _logger.LogDebug(LoggingEvents.AnalyticsEvent, e,
                            "Analytics request hit a retriable transport error on node {endpoint}, will retry.",
                            analyticsUri);

                        // Synthetic result flagged for retry so the orchestrator re-dispatches to another node;
                        // NoRetryException is surfaced only if the retry strategy decides not to retry.
                        result = new BlockAnalyticsResult<T>(Stream.Null, _typeSerializer);
                        result.RetryReason = RetryReason.ServiceNotAvailable;
                        result.NoRetryException = canceled;
                        UpdateLastActivity();
                        return result;
                    }

                    _logger.LogDebug(LoggingEvents.AnalyticsEvent, e, "Analytics request cancelled.");
                    throw canceled;
                }
            }

            UpdateLastActivity();
            return result;
        }

        /// <summary>
        /// Create the appropriate Exception for an error context
        /// </summary>
        /// <typeparam name="T">Result type</typeparam>
        /// <param name="result">Result</param>
        /// <param name="context">Error context</param>
        /// <returns>The exception to throw: a <see cref="CouchbaseException"/> when no specific error maps.</returns>
        internal static CouchbaseException CreateExceptionForError<T>(AnalyticsResultBase<T> result, AnalyticsErrorContext context)
        {
            // An HTTP error response with this code throws in ShouldRetry; this is for one in an HTTP 200 response.
            if (result.Timeout()) return new AmbiguousTimeoutException("Analytics query timed out.", context);
            if (result.LinkNotFound()) return new LinkNotFoundException(context);
            if (result.DataverseExists()) return new DataverseExistsException(context);
            if (result.DatasetExists()) return new DatasetExistsException();
            if (result.DataverseNotFound()) return new DataverseNotFoundException(context);
            if (result.DataSetNotFound()) return new DatasetNotFoundException(context);
            if (result.JobQueueFull()) return new JobQueueFullException(context);
            if (result.InternalServerFailure()) return new InternalServerFailureException(context);
            if (result.AuthenticationFailure()) return new AuthenticationFailureException(context);
            if (result.TemporaryFailure()) return new TemporaryFailureException(context);
            if (result.IndexNotFound()) return new IndexNotFoundException(context);
            if (result.IndexExists()) return new IndexExistsException(context);
            if (result.ParsingFailure()) return new ParsingFailureException(context);
            if (result.CompilationFailure()) return new CompilationFailureException(context);

            // RFC 58: an HTTP 400 that no error code above maps is an invalid argument.
            if (context.HttpStatus == HttpStatusCode.BadRequest) return new InvalidArgumentException(context);

            return new CouchbaseException(context);
        }

        #region tracing
        private IRequestSpan RootSpan(string operation, AnalyticsOptions options)
        {
            var span = _tracer.RequestSpan(operation, options.RequestSpanValue);
            if (span.CanWrite)
            {
                span.SetAttribute(OuterRequestSpans.Attributes.System.Key, OuterRequestSpans.Attributes.System.Value);
                span.SetAttribute(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.AnalyticsQuery);
                span.SetAttribute(OuterRequestSpans.Attributes.BucketName, options.BucketName!);
                span.SetAttribute(OuterRequestSpans.Attributes.ScopeName, options.ScopeName!);
                span.SetAttribute(OuterRequestSpans.Attributes.Operation, operation);
            }

            return span;
        }
        #endregion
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
