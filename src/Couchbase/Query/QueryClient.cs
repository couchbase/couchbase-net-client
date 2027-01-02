using System;
using Couchbase.Core.Diagnostics.PeriodicStats;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.Query;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Query.Conversational;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Query
{
    /// <summary>
    /// A <see cref="QueryClient" /> implementation for executing N1QL queries against a Couchbase Server.
    /// </summary>
    internal sealed class QueryClient : HttpServiceBase, IQueryClient
    {
        /// <inheritdoc />
        protected override StatsService StatsService => StatsService.Query;

        internal const string Error5000MsgQueryPortIndexNotFound = "queryport.indexNotFound";
        internal const string TransactionsBeginWork = "BEGIN WORK";

        private static readonly string DefaultClientContextId = Guid.Empty.ToString();

        private readonly ConcurrentDictionary<string, QueryPlan> _queryCache = new();
        private readonly SystemTextJsonSerializer _queryPlanSerializer =
            SystemTextJsonSerializer.Create(QuerySerializerContext.Default);
        private readonly IServiceUriProvider _serviceUriProvider;
        private readonly ITypeSerializer _serializer;
        private readonly IFallbackTypeSerializerProvider _fallbackTypeSerializerProvider;
        private readonly ILogger<QueryClient> _logger;
        private readonly IRequestTracer _tracer;
        private readonly Redactor _redactor;
        // Set from the config thread and read by queries on any thread.
        internal volatile bool EnhancedPreparedStatementsEnabled;
        internal volatile bool UseReplicaEnabled;

        public QueryClient(
            ICouchbaseHttpClientFactory clientFactory,
            IServiceUriProvider serviceUriProvider,
            ITypeSerializer serializer,
            IFallbackTypeSerializerProvider fallbackTypeSerializerProvider,
            ILogger<QueryClient> logger,
            IRequestTracer tracer,
            Redactor redactor)
            : base(clientFactory)
        {
            // ReSharper disable ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (serviceUriProvider is null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(serviceUriProvider));
            }
            if (serializer is null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(serializer));
            }
            if (fallbackTypeSerializerProvider is null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(fallbackTypeSerializerProvider));
            }
            if (logger is null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(logger));
            }
            if (tracer is null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(tracer));
            }
            if (redactor is null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(redactor));
            }
            // ReSharper restore ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract

            _serviceUriProvider = serviceUriProvider;
            _serializer = serializer;
            _fallbackTypeSerializerProvider = fallbackTypeSerializerProvider;
            _logger = logger;
            _tracer = tracer;
            _redactor = redactor;
        }

        /// <inheritdoc />
        public int InvalidateQueryCache()
        {
            var count = _queryCache.Count;
            _queryCache.Clear();
            return count;
        }

        /// <inheritdoc />
        public async Task<IQueryResult<T>> QueryAsync<T>(string statement, QueryOptions options, IRequest? request = null,
            CancellationToken attemptToken = default)
        {
            QueryResultBase<T> result;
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
                result.Stats = RowErrorStats;
            }
            else if (request is null)
            {
                // Nothing retries it, so this attempt is the failure.
                HttpClientFactory.RecordError(StatsService, (result.NoRetryException ?? new CouchbaseException()).GetType());
            }

            return result;
        }

        private async Task<QueryResultBase<T>> SendQueryAsync<T>(string statement, QueryOptions options, IRequest? request,
            CancellationToken attemptToken)
        {
            //It's possible to reuse the QueryOptions which may cause odd threading behaviour
            //So we'll clone it if it has already been used
            options = options.CloneIfUsedAlready();

            var hasRetryLogic = HasRetryLogic(attemptToken);
            using var deadline = CreateDeadline(attemptToken, options.TimeoutValue ?? ClusterOptions.Default.QueryTimeout,
                options.Token);
            attemptToken = deadline.FallbackToToken(attemptToken);

            if (options.UseReplicaHasValue && !UseReplicaEnabled)
            {
                throw new FeatureNotAvailableException("The Read from Replica feature is only supported with Couchbase Server 7.6 and later");
            }

            if (string.IsNullOrEmpty(options.CurrentContextId))
            {
                options.ClientContextId(Guid.NewGuid().ToString());
            }

            using var rootSpan = RootSpan(RootSpanName(options.Conversational), options)
                .WithOperationId(options)
                .WithLocalAddress();

            // A conversational statement can contain the prompt, so it stays off the span.
            if (options.Conversational is null)
            {
                rootSpan.WithStatement(statement, options.HasParameters);
            }

            // Every attempt is timed as part of the request, the PREPARE of a prepared statement too.
            var phases = (request as RequestBase)?.Phases;

            bool success = false;
            try
            {
                // does this query use a prepared plan?
                if (options.IsAdHoc)
                {
                    // don't use prepared plan, execute query directly
                    options.Statement(statement);
                    var resultAdhoc = await ExecuteQuery<T>(options, options.Serializer ?? _serializer, rootSpan, phases, request, attemptToken, hasRetryLogic).ConfigureAwait(false);
                    rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                    success = true;
                    return resultAdhoc;
                }

                // try find cached query plan
                if (_queryCache.TryGetValue(statement, out var queryPlan))
                {
                    // if an upgrade has happened, don't use query plans that have an encoded plan
                    if (!EnhancedPreparedStatementsEnabled || string.IsNullOrWhiteSpace(queryPlan.EncodedPlan))
                    {
                        using var prepareAndExecuteSpan = _tracer.RequestSpan(OuterRequestSpans.ServiceSpan.Internal.PrepareAndExecute, rootSpan);

                        // plan is valid, execute query with it
                        options.Prepared(queryPlan, statement);
                        var resultCached = await ExecuteQuery<T>(options, options.Serializer ?? _serializer, rootSpan, phases, request, attemptToken, hasRetryLogic).ConfigureAwait(false);
                        rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                        success = true;
                        return resultCached;
                    }

                    // entry is stale, remove from cache
                    _queryCache.TryRemove(statement, out _);
                }

                // create prepared statement
                var prepareStatement = statement;
                if (!prepareStatement.StartsWith("PREPARE ", StringComparison.InvariantCultureIgnoreCase))
                {
                    prepareStatement = $"PREPARE {statement}";
                }

                // set prepared statement
                options.Statement(prepareStatement);

                // server supports combined prepare & execute
                if (EnhancedPreparedStatementsEnabled)
                {
                    _logger.LogDebug("Using enhanced prepared statement behavior for request {currentContextId}", options.CurrentContextId);
                    // execute combined prepare & execute query
                    options.AutoExecute(true);
                    // The request goes in so that a failed connect excludes its node from the retry.
                    var result = await ExecuteQuery<T>(options, options.Serializer ?? _serializer, rootSpan, phases, request, attemptToken, hasRetryLogic).ConfigureAwait(false);

                    // add/replace query plan name in query cache
                    if (result is StreamingQueryResult<T> streamingResult) // NOTE: hack to not make 'PreparedPlanName' property public
                    {
                        var plan = new QueryPlan {Name = streamingResult.PreparedPlanName, Text = statement};
                        _queryCache.AddOrUpdate(statement, plan, static (_, p) => p);
                    }

                    rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                    success = true;
                    return result;
                }

                _logger.LogDebug("Using legacy prepared statement behavior for request {currentContextId}", options.CurrentContextId);

                // older style, prepare then execute
                using var preparedResult = await ExecuteQuery<QueryPlan>(options, _queryPlanSerializer, rootSpan, phases, request, attemptToken, hasRetryLogic).ConfigureAwait(false);
                if (preparedResult.RetryReason != RetryReason.NoRetry)
                {
                    // A PREPARE flagged for retry has no rows to read, so give the retry signal to the caller.
                    return new BlockQueryResult<T>(Stream.Null, options.Serializer ?? _serializer)
                    {
                        RetryReason = preparedResult.RetryReason,
                        NoRetryException = preparedResult.NoRetryException
                    };
                }

                queryPlan = await preparedResult.FirstAsync(attemptToken).ConfigureAwait(false);

                // add plan to cache and execute
                _queryCache.TryAdd(statement, queryPlan);
                options.Prepared(queryPlan, statement);

                // execute query using plan
                var finalResult = await ExecuteQuery<T>(options, options.Serializer ?? _serializer, rootSpan, phases, request, attemptToken, hasRetryLogic).ConfigureAwait(false);
                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                success = true;
                return finalResult;
            }
            finally
            {
                if (!success)
                {
                    rootSpan.SetStatus(RequestSpanStatusCode.Error);
                }
            }
        }

        private async Task<QueryResultBase<T>> ExecuteQuery<T>(QueryOptions options, ITypeSerializer serializer, IRequestSpan span,
            HttpRequestPhases? phases, IRequest? request, CancellationToken attemptToken, bool hasRetryLogic)
        {
            var currentContextId = options.CurrentContextId ?? DefaultClientContextId;

            QueryErrorContext ErrorContextFactory(QueryResultBase<T> failedQueryResult, HttpStatusCode statusCode)
            {
                // We use a local function to capture context like options and currentContextId

                return new()
                {
                    ClientContextId = options.CurrentContextId,
                    Parameters = _redactor.UserDataString(options.GetAllParametersAsJson(serializer)),
                    Statement = _redactor.UserDataString(options.StatementValue),
                    Message = GetErrorMessage(failedQueryResult, currentContextId, statusCode),
                    Errors = failedQueryResult.Errors,
                    HttpStatus = statusCode,
                    QueryStatus = failedQueryResult.MetaData?.Status ?? QueryStatus.Fatal,
                    Conversational = options.Conversational
                };
            }

            // try get Query node, excluding nodes that failed on prior retries
            var requestBase = request as RequestBase;
            var targetNodeUuid = options.Conversational?.TargetNodeUuid;
            IClusterNode queryNode;
            Uri queryUri;
            if (targetNodeUuid is null)
            {
                queryNode = _serviceUriProvider.GetRandomQueryNode(requestBase?.ExcludedNodes);
                queryUri = options.LastDispatchedNode ?? queryNode.QueryUri;
            }
            else
            {
                queryNode = _serviceUriProvider.GetQueryNode(targetNodeUuid)
                            ?? throw CreateTargetNodeUnavailableException(options.Conversational!);
                queryUri = queryNode.QueryUri;
            }

            var requestStopwatch = LightweightStopwatch.StartNew();
            TimeSpan? operationElapsed;

            span.WithRemoteAddress(queryUri);

            using var encodingSpan = span.EncodingSpan();
            using var content = options.GetRequestBody(serializer, _fallbackTypeSerializerProvider);
            encodingSpan.Dispose();

            _logger.LogDebug("Sending query {contextId} to node {endpoint}.", options.CurrentContextId, queryUri);

            QueryResultBase<T>? queryResult = null;
            try
            {
                using var dispatchSpan = span.DispatchSpan(options)
                    .WithLocalAddress()
                    .WithRemoteAddress(queryUri)
                    .WithPeerAddress(queryUri)
                    .WithLocalId(options.CurrentContextId)
                    .WithLocalPort((uint)queryUri.Port);

                var httpClient = CreateHttpClient(Timeout.InfiniteTimeSpan);
                try
                {
                    var httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, queryUri)
                    {
                        Content = content
                    };
                    HttpRequestPhases.Attach(httpRequestMessage, phases);

    #if NET5_0_OR_GREATER
                    //oddly only works when set on the HttpRequestMessage - this just forwards what was set from ClusterOptions.Experiments
                    httpRequestMessage.VersionPolicy = httpClient.DefaultVersionPolicy;
                    httpRequestMessage.Version = httpClient.DefaultRequestVersion;
    #endif

                    requestStopwatch.Restart();

                    var response = await SendAsync(httpClient, httpRequestMessage,
                        options.StreamResultsInternal
                            ? HttpCompletionOption.ResponseHeadersRead
                            : HttpClientFactory.DefaultCompletionOption,
                        attemptToken).ConfigureAwait(false);

                    operationElapsed = requestStopwatch.Elapsed;

                    dispatchSpan.Dispose();

                    var stream = await response.Content.ReadAsStreamAsync(attemptToken).ConfigureAwait(false);

                    if (serializer is IStreamingTypeDeserializer streamingDeserializer)
                    {
                        queryResult = new StreamingQueryResult<T>(stream, streamingDeserializer, ErrorContextFactory, ownedForCleanup: httpClient,
                            rowsToken: options.Token);
                    }
                    else
                    {
                        queryResult = new BlockQueryResult<T>(stream, serializer, ownedForCleanup: httpClient);
                    }

                    queryResult.HttpStatusCode = response.StatusCode;
                    queryResult.Success = response.StatusCode == HttpStatusCode.OK;

                    //read the header and stop when we reach the queried rows
                    await queryResult.InitializeAsync(attemptToken).ConfigureAwait(false);

                    if (response.StatusCode != HttpStatusCode.OK || queryResult.MetaData?.Status != QueryStatus.Success)
                    {
                        _logger.LogDebug("Request {currentContextId} has failed because {status}.",
                            currentContextId, queryResult.MetaData?.Status);

                        if (queryResult.ShouldRetry(EnhancedPreparedStatementsEnabled))
                        {
                            queryResult.NoRetryException = queryResult.CreateExceptionForError(ErrorContextFactory(queryResult, response.StatusCode));
                            if (queryResult.Errors.Any(x=>x.Code == 4040 && EnhancedPreparedStatementsEnabled))
                            {
                                //clear the cache of stale query plan
                                var statement = options.StatementValue ?? string.Empty;
                                if (_queryCache.TryRemove(statement, out var queryPlan))
                                {
                                    _logger.LogDebug("Query plan is stale for {currentContextId}. Purging plan {queryPlanName}.", currentContextId, queryPlan.Name);
                                }
                            }
                            _logger.LogDebug("Request {currentContextId} is being retried.", currentContextId);
                            return queryResult;
                        }

                        var context = ErrorContextFactory(queryResult, response.StatusCode);

                        if (queryResult.MetaData?.Status == QueryStatus.Timeout)
                        {
                            MetricTracker.AppTelemetry.TrackOperation(
                                operationElapsed,
                                queryNode.NodesAdapter?.CanonicalHostname,
                                queryNode.NodesAdapter?.AlternateHostname,
                                queryNode.NodeUuid,
                                AppTelemetryServiceType.Query,
                                AppTelemetryCounterType.TimedOut);

                            if (options.IsIdempotent)
                            {
                                throw new UnambiguousTimeoutException
                                {
                                    Context = context
                                };
                            }

                            throw new AmbiguousTimeoutException
                            {
                                Context = context
                            };
                        }
                        queryResult.ThrowExceptionOnError(context);
                    }
                    else if (options.StatementValue == TransactionsBeginWork)
                    {
                        // Internal support for Transactions query node affinity
                        // If the result has a "txid" row, grab the value and add it to the affinity map.
                        queryResult.MetaData.LastDispatchedToNode = queryUri;
                    }
                }
                catch
                {
                    // Ensure the HttpClient is disposed on an exception. On success scenarios it is disposed when the caller
                    // disposes of the returned IQueryResult. HttpClient is not simply disposed in every case because doing so
                    // causes exceptions in .NET 4 when using HttpCompletionOption.ResponseHeadersRead because it closes the socket
                    // before the body is fully read.
                    queryResult?.Dispose();
                    httpClient.Dispose();
                    throw;
                }
            }
            catch (OperationCanceledException e)
            {
                operationElapsed = requestStopwatch.Elapsed;
                //treat as an orphaned response
                span.LogOrphaned();

                MetricTracker.AppTelemetry.TrackOperation(
                    operationElapsed,
                    queryNode.NodesAdapter?.CanonicalHostname,
                    queryNode.NodesAdapter?.AlternateHostname,
                    queryNode.NodeUuid,
                    AppTelemetryServiceType.Query,
                    AppTelemetryCounterType.TimedOut);

                var context = new QueryErrorContext
                {
                    ClientContextId = options.CurrentContextId,
                    Parameters = _redactor.UserDataString(options.GetAllParametersAsJson(serializer)),
                    Statement = _redactor.UserDataString(options.StatementValue),
                    HttpStatus = HttpStatusCode.RequestTimeout,
                    QueryStatus = QueryStatus.Fatal
                };

                _logger.LogDebug(LoggingEvents.QueryEvent, e, "Request timeout.");
                if (options.IsIdempotent)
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
                _logger.LogDebug(LoggingEvents.QueryEvent, e, "Request canceled");

                //treat as an orphaned response
                span.LogOrphaned();

                MetricTracker.AppTelemetry.TrackOperation(
                    operationElapsed,
                    queryNode.NodesAdapter?.CanonicalHostname,
                    queryNode.NodesAdapter?.AlternateHostname,
                    queryNode.NodeUuid,
                    AppTelemetryServiceType.Query,
                    AppTelemetryCounterType.Canceled);

                var context = new QueryErrorContext
                {
                    ClientContextId = options.CurrentContextId,
                    Parameters = _redactor.UserDataString(options.GetAllParametersAsJson(serializer)),
                    Statement = _redactor.UserDataString(options.StatementValue),
                    HttpStatus = HttpStatusCode.RequestTimeout,
                    QueryStatus = QueryStatus.Fatal
                };

                var canceled = new RequestCanceledException("The query was canceled.", e)
                {
                    Context = context
                };

                // Retriable transport error → exclude this node and let the orchestrator re-dispatch
                // A request with a target node keeps that node, so the retry goes to the same node.
                if (targetNodeUuid is null
                        ? e.TryExcludeFailedNode(options.IsIdempotent, requestBase, queryUri)
                        : e.IsRetriableTransportError(options.IsIdempotent))
                {
                    if (!hasRetryLogic)
                    {
                        throw canceled;
                    }

                    _logger.LogDebug(LoggingEvents.QueryEvent,
                        "Request {currentContextId} hit a retriable transport error on node {endpoint}, will retry.",
                        currentContextId, queryUri);

                    if (targetNodeUuid is null)
                    {
                        // Clear LastDispatchedNode so the next retry picks a new node
                        options.LastDispatchedNode = null;
                    }

                    // Synthetic result flagged for retry, so the orchestrator re-dispatches the request.
                    // NoRetryException is surfaced only if the retry strategy decides not to retry.
                    var failResult = new BlockQueryResult<T>(Stream.Null, serializer);
                    failResult.RetryReason = RetryReason.ServiceNotAvailable;
                    failResult.NoRetryException = canceled;
                    return failResult;
                }

                throw canceled;
            }

            MetricTracker.AppTelemetry.TrackOperation(
                operationElapsed,
                queryNode.NodesAdapter?.CanonicalHostname,
                queryNode.NodesAdapter?.AlternateHostname,
                queryNode.NodeUuid,
                AppTelemetryServiceType.Query,
                AppTelemetryCounterType.Total);

            _logger.LogDebug("Request {contextId} has succeeded.", options.CurrentContextId);
            return queryResult;
        }

        public void UpdateClusterCapabilities(ClusterCapabilities clusterCapabilities)
        {
            if (!EnhancedPreparedStatementsEnabled && clusterCapabilities.EnhancedPreparedStatementsEnabled)
            {
                EnhancedPreparedStatementsEnabled = true;
                _logger.LogInformation("Enabling Enhanced Prepared Statements");
            }

            if (!UseReplicaEnabled && clusterCapabilities.UseReplicaEnabled)
            {
                UseReplicaEnabled = true;
                _logger.LogInformation("Enabling Read From Replica Feature");
            }

        }

        // BEGIN, RESUME and one-shot queries report the Query service as unreachable.
        private static CouchbaseException CreateTargetNodeUnavailableException(ConversationalRequest conversational) =>
            ConversationalChatCurrentlyUnavailableException.AppliesTo(conversational.Operation)
                ? new ConversationalChatCurrentlyUnavailableException(conversational, context: null)
                : new ServiceNotAvailableException(ServiceType.Query);

        private string GetErrorMessage<T>(QueryResultBase<T> queryResult, string requestId, HttpStatusCode statusCodeFallback)
        {
            var error = queryResult?.Errors?.FirstOrDefault();
            if (error != null)
            {
                _logger.LogDebug("The request {requestId} failed because: {message} [{code}]", requestId, error.Message, error.Code);
                return $"{error.Message} [{error.Code}]";
            }

            _logger.LogDebug("The request {requestId} failed for an unknown reason with HTTP {statusCode}", requestId,
                (int)statusCodeFallback);
            return $"HTTP {(int)statusCodeFallback}";
        }

        #region tracing
        private static string RootSpanName(ConversationalRequest? conversational) => conversational?.Operation switch
        {
            null => OuterRequestSpans.ServiceSpan.N1QLQuery,
            ConversationalOperation.Query => OuterRequestSpans.ServiceSpan.ConversationalQuery,
            ConversationalOperation.BeginChat => OuterRequestSpans.ServiceSpan.ConversationalQueryBeginChat,
            ConversationalOperation.Ask => OuterRequestSpans.ServiceSpan.ConversationalQueryAsk,
            ConversationalOperation.Pause => OuterRequestSpans.ServiceSpan.ConversationalQueryPause,
            ConversationalOperation.Resume => OuterRequestSpans.ServiceSpan.ConversationalQueryResume,
            ConversationalOperation.End => OuterRequestSpans.ServiceSpan.ConversationalQueryEnd,
            _ => OuterRequestSpans.ServiceSpan.N1QLQuery
        };

        private IRequestSpan RootSpan(string operation, QueryOptions options)
        {
            var span = _tracer.RequestSpan(operation, options.RequestSpanValue);
            if (span.CanWrite)
            {
                span.SetAttribute(OuterRequestSpans.Attributes.System.Key, OuterRequestSpans.Attributes.System.Value);
                span.SetAttribute(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.N1QLQuery);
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
 *    @copyright 2014 Couchbase, Inc.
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
