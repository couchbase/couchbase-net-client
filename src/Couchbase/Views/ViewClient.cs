using System;
using Couchbase.Core.Diagnostics.PeriodicStats;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.View;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Views
{
    [Obsolete("The View service has been deprecated use the Query service instead.")]
    internal sealed class ViewClient : HttpServiceBase, IViewClient
    {
        /// <inheritdoc />
        protected override StatsService StatsService => StatsService.Views;

        private readonly ITypeSerializer _serializer;
        private readonly ILogger<ViewClient> _logger;
        private readonly Redactor _redactor;
        private readonly IRequestTracer _tracer;
        private const string Success = "Success";

        public ViewClient(ICouchbaseHttpClientFactory httpClientFactory,
            ITypeSerializer serializer,
            ILogger<ViewClient> logger,
            Redactor redactor,
            IRequestTracer tracer)
            : base(httpClientFactory)
        {
            _serializer = serializer ?? throw new ArgumentNullException(nameof(ITypeSerializer));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
            _tracer = tracer;
        }

        public async Task<IViewResult<TKey, TValue>> ExecuteAsync<TKey, TValue>(IViewQuery query)
        {
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.ViewQuery, query);
            rootSpan.WithLocalAddress()
                .WithOperation(query);

            var uri = query.RawUri();
            rootSpan.WithRemoteAddress(uri);

            var requestStopwatch = LightweightStopwatch.StartNew();
            TimeSpan? operationElapsed;

            var success = false;
            try
            {

            using var encodingSpan = rootSpan.EncodingSpan();

            ViewResultBase<TKey, TValue> viewResult;

            var body = query.CreateRequestBody();
            try
            {
                _logger.LogDebug("Sending view request to: {uri}", _redactor.SystemData(uri));
                var content = new StringContent(body, Encoding.UTF8, MediaType.Json);
                encodingSpan.Dispose();

                using var dispatchSpan = rootSpan.DispatchSpan(query);

                var httpClient = CreateHttpClient();
                try
                {
                    // set timeout to infinite so we can stream results without the connection
                    // closing part way through
                    httpClient.Timeout = Timeout.InfiniteTimeSpan;

                    var request = new HttpRequestMessage(HttpMethod.Post, uri)
                    {
                        Content = content
                    };
                    HttpRequestPhases.Attach(request, (query as ViewQuery)?.Phases);

                    requestStopwatch.Restart();
                    var response = await httpClient.SendAsync(request, HttpClientFactory.DefaultCompletionOption, query.Token)
                        .ConfigureAwait(false);
                    operationElapsed = requestStopwatch.Elapsed;
                    dispatchSpan.Dispose();

                    var serializer = query.Serializer ?? _serializer;
                    if (response.IsSuccessStatusCode)
                    {
                        if (serializer is IStreamingTypeDeserializer streamingTypeDeserializer)
                        {
                            viewResult = new StreamingViewResult<TKey, TValue>(
                                response.StatusCode,
                                Success,
                                await response.Content.ReadAsStreamAsync().ConfigureAwait(false),
                                streamingTypeDeserializer,
                                ownedForCleanup: httpClient
                            );
                        }
                        else
                        {
                            viewResult = new BlockViewResult<TKey, TValue>(
                                response.StatusCode,
                                Success,
                                await response.Content.ReadAsStreamAsync().ConfigureAwait(false),
                                serializer,
                                ownedForCleanup: httpClient
                            );
                        }

                        await viewResult.InitializeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        if (serializer is IStreamingTypeDeserializer streamingTypeDeserializer)
                        {
                            viewResult = new StreamingViewResult<TKey, TValue>(
                                response.StatusCode,
                                await response.Content.ReadAsStringAsync().ConfigureAwait(false),
                                streamingTypeDeserializer
                            );
                        }
                        else
                        {
                            viewResult = new BlockViewResult<TKey, TValue>(
                                response.StatusCode,
                                await response.Content.ReadAsStringAsync().ConfigureAwait(false),
                                serializer
                            );
                        }

                        // We don't need to continue reading the response, cleanup the HttpClient
                        httpClient.Dispose();

                        await viewResult.InitializeAsync().ConfigureAwait(false);

                        var errorContext = new ViewContextError
                        {
                            DesignDocumentName = _redactor.MetaDataString(query.DesignDocName),
                            ViewName = _redactor.MetaDataString(query.ViewName),
                            ClientContextId = query.ClientContextId,
                            HttpStatus = response.StatusCode,
                            Errors = viewResult.Message
                        };

                        if (viewResult.ShouldRetry())
                        {
                            viewResult.NoRetryException = new CouchbaseException()
                            {
                                Context = errorContext
                            };
                            UpdateLastActivity();
                            rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                            success = true;
                            return viewResult;
                        }

                        if (viewResult.ViewNotFound())
                        {
                            throw new ViewNotFoundException("The queried view is not found on the server.")
                            {
                                Context = errorContext
                            };
                        }

                        // RFC 58: an HTTP 400 is an invalid argument.
                        if (response.StatusCode == HttpStatusCode.BadRequest)
                        {
                            throw new InvalidArgumentException(viewResult.Message)
                            {
                                Context = errorContext
                            };
                        }
                    }
                }
                catch
                {
                    // Ensure the HttpClient is disposed on an exception. On success scenarios it is disposed when the caller
                    // disposes of the returned IViewResult. HttpClient is not simply disposed in every case because doing so
                    // causes exceptions in .NET 4 when using HttpCompletionOption.ResponseHeadersRead because it closes the socket
                    // before the body is fully read.
                    httpClient.Dispose();
                    throw;
                }
            }
            catch (Exception e) when (e is OperationCanceledException || e is HttpRequestException)
            {
                operationElapsed = requestStopwatch.Elapsed;
                var context = new ViewContextError
                {
                    DesignDocumentName = _redactor.MetaDataString(query.DesignDocName),
                    ViewName = _redactor.MetaDataString(query.ViewName),
                    ClientContextId = query.ClientContextId,
                    HttpStatus = HttpStatusCode.RequestTimeout
                };

                throw HandleHttpException(
                    e,
                    rootSpan,
                    operationElapsed,
                    true, // View queries are non-mutating, so UnambiguousTimeoutException
                    context,
                    _logger);
            }

            UpdateLastActivity();
            rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            success = true;
            viewResult.Stats = HttpClientFactory;
            return viewResult;

            }
            finally
            {
                if (!success)
                {
                    rootSpan.SetStatus(RequestSpanStatusCode.Error);
                }
            }
        }

        private static HttpStatusCode GetStatusCode(string message)
        {
            var httpStatusCode = HttpStatusCode.ServiceUnavailable;
#if NET6_0_OR_GREATER
            var codes = Enum.GetValues<HttpStatusCode>();
#else
            var codes = (int[]) Enum.GetValues(typeof(HttpStatusCode));
#endif
            foreach (int code in codes)
            {
                if (message.Contains(code.ToString(CultureInfo.InvariantCulture)))
                {
                    httpStatusCode = (HttpStatusCode)code;
                    break;
                }
            }
            return httpStatusCode;
        }

        #region tracing
        private IRequestSpan RootSpan(string operation, IViewQuery query)
        {
            var span = _tracer.RequestSpan(operation, query.RequestSpanValue);
            if (span.CanWrite)
            {
                span.SetAttribute(OuterRequestSpans.Attributes.System.Key, OuterRequestSpans.Attributes.System.Value);
                span.SetAttribute(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.ViewQuery);
                span.SetAttribute(OuterRequestSpans.Attributes.BucketName, query.BucketName!);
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
