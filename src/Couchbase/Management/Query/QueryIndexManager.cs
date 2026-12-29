#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Logging;
using Couchbase.Query;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;


namespace Couchbase.Management.Query
{
    internal class QueryIndexManager : IQueryIndexManager
    {
        // The watch polls with an exponential backoff from 50 ms to 1 s, like the Java SDK.
        private static readonly TimeSpan WatchIndexInitialDelay = TimeSpan.FromMilliseconds(50);
        private static readonly TimeSpan WatchIndexMaxDelay = TimeSpan.FromSeconds(1);
        private const string DefaultScopeOrCollection = "_default";

        private readonly IQueryClient _queryClient;
        private readonly ILogger<QueryIndexManager> _logger;
        private readonly Redactor _redactor;
        private readonly IRequestTracer _tracer;
        private readonly TimeProvider _timeProvider;
        private readonly TimeSpan _managementTimeout;

        public QueryIndexManager(IQueryClient queryClient, ILogger<QueryIndexManager> logger, Redactor redactor,
            IRequestTracer? tracer = null, TimeProvider? timeProvider = null, ClusterOptions? clusterOptions = null)
        {
            _queryClient = queryClient ?? throw new ArgumentNullException(nameof(queryClient));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
            _tracer = tracer ?? NoopRequestTracer.Instance;
            _timeProvider = timeProvider ?? TimeProvider.System;
            // Each query of an operation without a deadline gets this timeout, as the server needs a finite one.
            _managementTimeout = clusterOptions?.ManagementTimeout ?? ClusterOptions.Default.ManagementTimeout;
        }

        public async Task BuildDeferredIndexesAsync(string bucketName, BuildDeferredQueryIndexOptions? options = null)
        {
            options ??= BuildDeferredQueryIndexOptions.Default;

            using var rootSpan = RootSpan(OuterRequestSpans.ManagerSpan.Query.BuildDeferredQueryIndex, options.RequestSpanValue);
            _logger.LogInformation("Attempting to build deferred query indexes on bucket {bucketName}",
                _redactor.MetaData(bucketName));

            Validate(bucketName, options.ScopeNameValue!, options.CollectionNameValue!);
            ValidateTimeout(options.TimeoutValue);

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Query.BuildDeferredQueryIndex,
                rootSpan,
                bucketName);
            try
            {
                // The timeout limits the whole operation: the list and the BUILD share it. The deadline also stops
                // a list whose rows stall, which the query's own timeout does not cover.
                using var deadline = new OperationDeadline(_timeProvider, options.TimeoutValue, options.TokenValue);

                // Without a scope and collection, the keyspace is the bucket, which is the default collection
                // (RFC 0054). Listing the whole bucket would also return other collections' indexes.
                deadline.ThrowIfCallerCancelled();
                if (!deadline.TryGetQueryTimeout(_managementTimeout, out var listTimeout))
                {
                    throw BuildTimeout(options.TimeoutValue, null);
                }

                IEnumerable<QueryIndex> indexes;
                try
                {
                    indexes = await GetAllIndexesAsync(bucketName,
                        KeyspaceIndexesOptions(options.ScopeNameValue, options.CollectionNameValue, options.QueryContext,
                            deadline.Token, listTimeout, rootSpan)).ConfigureAwait(false);
                }
                catch (Exception e) when (OperationDeadline.IsInterruption(e))
                {
                    // No BUILD was sent, so a list that the deadline ends is an unambiguous timeout.
                    deadline.ThrowIfCallerCancelled();
                    if (deadline.Expired)
                    {
                        throw BuildTimeout(options.TimeoutValue, e);
                    }

                    throw;
                }

                // Nothing deferred: the list completed, so there is nothing left to do, even if the deadline has now passed.
                var deferred = indexes.Where(i => i.State == "deferred" && i.Name != null).Select(i => i.Name).ToList();
                if (deferred.Count > 0)
                {
                    // One statement for all of them: concurrent BUILDs on one keyspace can fail on the server.
                    var statement = QueryGenerator.CreateBuildDeferredIndexesStatement(bucketName, deferred, options);
                    deadline.ThrowIfCallerCancelled();
                    if (!deadline.TryGetQueryTimeout(_managementTimeout, out var buildTimeout))
                    {
                        throw BuildTimeout(options.TimeoutValue, null);
                    }

                    try
                    {
                        // Dispose the result: it owns the response stream and the HTTP client.
                        using var result = await _queryClient.QueryAsync<dynamic>(statement,
                            queryOptions =>
                            {
                                queryOptions.CancellationToken(deadline.Token);
                                queryOptions.Timeout(buildTimeout);
                                if (options.QueryContext != null) queryOptions.QueryContext = options.QueryContext;
                            }).ConfigureAwait(false);
                    }
                    catch (Exception e) when (OperationDeadline.IsInterruption(e))
                    {
                        // The query client reports the caller's cancellation as a timeout.
                        deadline.ThrowIfCallerCancelled();
                        throw;
                    }
                }

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                if (exception is not OperationCanceledException)
                {
                    _logger.LogError(exception, "Error trying to build deferred query indexes on {bucketName}",
                        _redactor.MetaData(bucketName));
                }
                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task CreateIndexAsync(string bucketName, string indexName, IEnumerable<string> indexKeys, CreateQueryIndexOptions? options = null)
        {
            options ??= CreateQueryIndexOptions.Default;

            using var rootSpan = RootSpan(OuterRequestSpans.ManagerSpan.Query.CreateQueryIndex, options.RequestSpanValue);
            _logger.LogInformation("Attempting to create query index {indexName} on bucket {bucketName}",
                _redactor.MetaData(indexName), _redactor.MetaData(bucketName));

            Validate(bucketName, options.ScopeNameValue!, options.CollectionNameValue!);

            if (indexName == null)
            {
                throw new ArgumentNullException(nameof(indexName));
            }
            if(indexKeys == null)
            {
                throw new ArgumentNullException(nameof(indexKeys));
            }

            var enumerable = indexKeys as string[] ?? indexKeys.ToArray();
            if(!enumerable.Any())
            {
                throw new ArgumentOutOfRangeException(nameof(indexKeys));
            }

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Query.CreateQueryIndex,
                rootSpan,
                bucketName);
            try
            {
                var statement = QueryGenerator.CreateIndexStatement(bucketName, indexName, enumerable, options);
                // Dispose the result: it owns the response stream and the HTTP client.
                using var result = await _queryClient.QueryAsync<dynamic>(statement,
                    queryOptions =>
                    {
                        queryOptions.CancellationToken(options.TokenValue);
                        queryOptions.Timeout(options.TimeoutValue);
                        if (options.QueryContext != null) queryOptions.QueryContext = options.QueryContext;
                    }).ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (IndexExistsException e)
            {
                tracker.SetError(e);
                if (!options.IgnoreIfExistsValue)
                {
                    _logger.LogError(e, "Error trying to create primary query index on {bucketName}",
                        _redactor.MetaData(bucketName));

                    rootSpan.SetStatus(RequestSpanStatusCode.Error);

                    throw;
                }

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Error trying to create query index {indexName} on {bucketName}",
                    _redactor.MetaData(indexName), _redactor.MetaData(bucketName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task CreatePrimaryIndexAsync(string bucketName, CreatePrimaryQueryIndexOptions? options = null)
        {
            options ??= CreatePrimaryQueryIndexOptions.Default;

            using var rootSpan = RootSpan(OuterRequestSpans.ManagerSpan.Query.CreatePrimaryQueryIndex, options.RequestSpanValue);
            _logger.LogInformation("Attempting to create primary query index on bucket {bucketName}", _redactor.MetaData(bucketName));

            Validate(bucketName, options.ScopeNameValue!, options.CollectionNameValue!);

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Query.CreatePrimaryQueryIndex,
                rootSpan,
                bucketName);
            try
            {
                var statement = QueryGenerator.CreatePrimaryIndexStatement(bucketName, options);
                // Dispose the result: it owns the response stream and the HTTP client.
                using var result = await _queryClient.QueryAsync<dynamic>(statement,
                    queryOptions =>
                    {
                        queryOptions.CancellationToken(options.TokenValue);
                        queryOptions.Timeout(options.TimeoutValue);
                        if (options.QueryContext != null) queryOptions.QueryContext = options.QueryContext;
                    }).ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (IndexExistsException e)
            {
                tracker.SetError(e);
                if (!options.IgnoreIfExistsValue)
                {
                    _logger.LogError(e, "Error trying to create primary query index on {bucketName}",
                        _redactor.MetaData(bucketName));

                    rootSpan.SetStatus(RequestSpanStatusCode.Error);

                    throw;
                }

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (Exception e)
            {
                tracker.SetError(e);
                _logger.LogError(e, "Error trying to create primary query index on {bucketName}",
                    _redactor.MetaData(bucketName));
                rootSpan.SetStatus(RequestSpanStatusCode.Error);
                throw;
            }
        }

        public async Task DropIndexAsync(string bucketName, string indexName, DropQueryIndexOptions? options = null)
        {
            options ??= DropQueryIndexOptions.Default;

            using var rootSpan = RootSpan(OuterRequestSpans.ManagerSpan.Query.DropQueryIndex, options.RequestSpanValue);
            _logger.LogInformation("Attempting to drop query index {indexName} on bucket {bucketName}",
                _redactor.MetaData(indexName), _redactor.MetaData(bucketName));

            Validate(bucketName, options.ScopeNameValue!, options.CollectionNameValue!);

            if (indexName == null)
            {
                throw new ArgumentNullException(nameof(indexName));
            }

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Query.DropQueryIndex,
                rootSpan,
                bucketName);
            try
            {
                var statement = QueryGenerator.CreateDropIndexStatement(bucketName, indexName, options);
                // Dispose the result: it owns the response stream and the HTTP client.
                using var result = await _queryClient.QueryAsync<dynamic>(statement,
                    queryOptions =>
                    {
                        queryOptions.CancellationToken(options.TokenValue);
                        queryOptions.Timeout(options.TimeoutValue);
                        if (options.QueryContext != null) queryOptions.QueryContext = options.QueryContext;
                    }).ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (IndexNotFoundException) when (options.IgnoreIfNotExistsValue)
            {
                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Error trying to drop query index {indexName} on {bucketName}",
                    _redactor.MetaData(indexName), _redactor.MetaData(bucketName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task DropPrimaryIndexAsync(string bucketName, DropPrimaryQueryIndexOptions? options = null)
        {
            options ??= DropPrimaryQueryIndexOptions.Default;

            using var rootSpan = RootSpan(OuterRequestSpans.ManagerSpan.Query.DropPrimaryQueryIndex, options.RequestSpanValue);
            _logger.LogInformation("Attempting to drop primary query index on bucket {bucketName}",
                _redactor.MetaData(bucketName));

            Validate(bucketName, options.ScopeNameValue!, options.CollectionNameValue!);

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Query.DropPrimaryQueryIndex,
                rootSpan,
                bucketName);
            try
            {
                var statement = QueryGenerator.CreateDropPrimaryIndexStatement(bucketName, options);
                // Dispose the result: it owns the response stream and the HTTP client.
                using var result = await _queryClient.QueryAsync<dynamic>(statement,
                    queryOptions =>
                    {
                        queryOptions.CancellationToken(options.TokenValue);
                        queryOptions.Timeout(options.TimeoutValue);
                        if (options.QueryContext != null) queryOptions.QueryContext = options.QueryContext;
                    }).ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (IndexNotFoundException) when (options.IgnoreIfNotExistsValue)
            {
                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Error trying to drop query index on {bucketName}",
                    _redactor.MetaData(bucketName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task<IEnumerable<QueryIndex>> GetAllIndexesAsync(string bucketName, GetAllQueryIndexOptions? options = null)
        {
            options ??= GetAllQueryIndexOptions.Default;

            using var rootSpan = RootSpan(OuterRequestSpans.ManagerSpan.Query.GetAllQueryIndexes, options.RequestSpanValue);
            _logger.LogInformation("Attempting to get query indexes for bucket {bucketName}",
                _redactor.MetaData(bucketName));

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Query.GetAllQueryIndexes,
                rootSpan,
                bucketName);
            try
            {
                var queryOptions = new QueryOptions()
                    .Parameter("bucketName", bucketName)
                    .CancellationToken(options.TokenValue)
                    .Timeout(options.TimeoutValue);

                if (options.QueryContext != null) queryOptions.QueryContext = options.QueryContext;

                if (!string.IsNullOrWhiteSpace(options.ScopeNameValue))
                {
                    queryOptions.Parameter("scopeName", options.ScopeNameValue!);
                }
                if (!string.IsNullOrWhiteSpace(options.CollectionNameValue))
                {
                    queryOptions.Parameter("collectionName", options.CollectionNameValue!);
                }

                var statement = QueryGenerator.CreateGetAllIndexesStatement(options);
                // Dispose the result: it owns the response stream and the HTTP client, also when a token ends the read.
                using var result = await _queryClient.QueryAsync<QueryIndex>(statement, queryOptions)
                    .ConfigureAwait(false);

                var indexes = new List<QueryIndex>();
                // The query's own timeout ends when the result is returned, so the token must also stop the read.
                // A serializer that reads a row synchronously (the default, Newtonsoft) cannot be stopped inside
                // a row: that limit is in the query result, not here.
                await foreach (var row in result.WithCancellation(options.TokenValue).ConfigureAwait(false))
                {
                    indexes.Add(row);
                }

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                return indexes;
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                if (exception is not OperationCanceledException)
                {
                    _logger.LogError(exception, "Error trying to get query indexes for bucket {bucketName}",
                        _redactor.MetaData(bucketName));
                }

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task WatchIndexesAsync(string bucketName, IEnumerable<string> indexNames, WatchQueryIndexOptions? options = null)
        {
            options ??= WatchQueryIndexOptions.Default;
            if (indexNames == null)
            {
                throw new ArgumentNullException(nameof(indexNames));
            }

            using var rootSpan = RootSpan(OuterRequestSpans.ManagerSpan.Query.WatchQueryIndex, options.RequestSpanValue);
            var names = new HashSet<string>(indexNames, StringComparer.Ordinal);
            if (names.Contains(null!))
            {
                ThrowHelper.ThrowInvalidArgumentException("An index name must not be null.");
            }
            var indexesToWatch = string.Join(", ", names);
            _logger.LogInformation("Attempting to watch pending indexes ({indexesToWatch}) for bucket {bucketName}",
                _redactor.MetaData(indexesToWatch), _redactor.MetaData(bucketName));

            Validate(bucketName, options.ScopeNameValue!, options.CollectionNameValue!);
            ValidateTimeout(options.TimeoutValue);

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Query.WatchQueryIndex,
                rootSpan,
                bucketName);
            try
            {
                // The timeout limits the whole watch, not each poll (RFC 0054). The deadline also stops a poll
                // whose rows stall, which the query's own timeout does not cover. An infinite timeout has no deadline.
                var timeout = options.TimeoutValue;
                using var deadline = new OperationDeadline(_timeProvider, timeout, options.TokenValue);
                var delay = WatchIndexInitialDelay;
                Dictionary<string, string>? notReady = null;
                Exception? pollError = null;

                while (true)
                {
                    deadline.ThrowIfCallerCancelled();
                    if (!deadline.TryGetQueryTimeout(_managementTimeout, out var pollTimeout))
                    {
                        throw WatchTimeout(timeout, notReady, pollError);
                    }

                    IEnumerable<QueryIndex>? indexes = null;
                    try
                    {
                        indexes = await GetAllIndexesAsync(bucketName,
                            KeyspaceIndexesOptions(options.ScopeNameValue, options.CollectionNameValue,
                                options.QueryContext, deadline.Token, pollTimeout, rootSpan)).ConfigureAwait(false);
                        pollError = null;
                    }
                    catch (Exception e) when (OperationDeadline.IsInterruption(e))
                    {
                        // A poll that ends early is a cancellation if the caller cancelled, and a watch timeout if
                        // the deadline passed. Otherwise the poll timed out by itself: poll again after the wait.
                        deadline.ThrowIfCallerCancelled();
                        if (deadline.Expired)
                        {
                            throw WatchTimeout(timeout, notReady, e);
                        }

                        pollError = e;
                    }

                    if (indexes != null)
                    {
                        notReady = IndexesNotReady(indexes, names, options.WatchPrimaryValue);
                        if (notReady.Count == 0)
                        {
                            break;
                        }

                        _logger.LogInformation("Still waiting for indexes to complete building ({indexesToWatch})",
                            _redactor.MetaData(indexesToWatch));
                    }

                    if (!deadline.TryCapDelay(delay, out var cappedDelay))
                    {
                        throw WatchTimeout(timeout, notReady, pollError);
                    }

                    try
                    {
                        await _timeProvider.Delay(cappedDelay, deadline.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException e)
                    {
                        deadline.ThrowIfCallerCancelled();
                        throw WatchTimeout(timeout, notReady, pollError ?? e);
                    }

                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, WatchIndexMaxDelay.Ticks));
                }

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                if (exception is not OperationCanceledException)
                {
                    _logger.LogError(exception,
                        "Error trying to watch pending indexes ({indexesToWatch}) for bucket {bucketName}",
                        _redactor.MetaData(indexesToWatch), _redactor.MetaData(bucketName));
                }

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        /// <summary>
        /// Returns the name and state of each watched index that is not online. Throws
        /// <see cref="IndexNotFoundException"/> if a watched index, or the primary index when
        /// <paramref name="watchPrimary"/> is set, does not exist.
        /// </summary>
        private Dictionary<string, string> IndexesNotReady(IEnumerable<QueryIndex> indexes, ISet<string> names, bool watchPrimary)
        {
            var matching = indexes
                .Where(i => i.Name != null && (names.Contains(i.Name) || (watchPrimary && i.IsPrimary)))
                .ToList();

            if (watchPrimary && !matching.Any(i => i.IsPrimary))
            {
                throw new IndexNotFoundException($"Index not found: {_redactor.MetaData("#primary")}");
            }

            var missing = names.Except(matching.Select(i => i.Name), StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
            {
                throw new IndexNotFoundException($"Index not found: {_redactor.MetaData(string.Join(", ", missing))}");
            }

            var notReady = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var index in matching.Where(i => i.State != "online"))
            {
                notReady[index.Name] = index.State;
            }
            return notReady;
        }

        private UnambiguousTimeoutException WatchTimeout(TimeSpan timeout, Dictionary<string, string>? notReady, Exception? inner)
        {
            var message = $"A requested index is still not ready after {timeout}.";
            if (notReady != null)
            {
                var states = string.Join(", ", notReady.Select(kv => $"{kv.Key} -> {kv.Value}"));
                message += $" Unready index name -> state: {_redactor.MetaData(states)}";
            }
            return inner == null
                ? new UnambiguousTimeoutException(message)
                : new UnambiguousTimeoutException(message, inner);
        }

        private static UnambiguousTimeoutException BuildTimeout(TimeSpan timeout, Exception? inner)
        {
            var message = $"The timeout of {timeout} ended before the deferred indexes could be built.";
            return inner == null
                ? new UnambiguousTimeoutException(message)
                : new UnambiguousTimeoutException(message, inner);
        }

        /// <summary>
        /// Options to list the indexes of one keyspace. Without a scope and collection the keyspace is the
        /// bucket, which is the default collection.
        /// </summary>
        private static GetAllQueryIndexOptions KeyspaceIndexesOptions(string? scopeName, string? collectionName,
            string? queryContext, CancellationToken token, TimeSpan timeout, IRequestSpan parentSpan)
        {
            var options = new GetAllQueryIndexOptions
            {
                ScopeNameValue = scopeName ?? DefaultScopeOrCollection,
                CollectionNameValue = collectionName ?? DefaultScopeOrCollection,
                QueryContext = queryContext
            };
            options.CancellationToken(token);
            options.Timeout(timeout);
            options.RequestSpan(parentSpan);
            return options;
        }

        private static void ValidateTimeout(TimeSpan timeout)
        {
            if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                ThrowHelper.ThrowInvalidArgumentException(
                    $"The timeout must not be negative, except Timeout.InfiniteTimeSpan. It was {timeout}.");
            }
        }

        /// <summary>
        /// The end of an operation's timeout, and a token that ends when the deadline passes or the caller
        /// cancels. Pass the token to each query and to the read of its rows: the query's own timeout ends when
        /// the result is returned, so only this token stops a stall in the rows, where the serializer reads
        /// them asynchronously.
        /// <see cref="Timeout.InfiniteTimeSpan"/> means no deadline.
        /// </summary>
        private sealed class OperationDeadline : IDisposable
        {
            // A longer timeout would overflow the timer and HttpClient.Timeout, so it means no deadline.
            private static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

            // The query timeout is sent in whole milliseconds, and "0ms" would turn off the server's timeout.
            private static readonly TimeSpan MinQueryTimeout = TimeSpan.FromMilliseconds(1);

            private readonly TimeProvider _timeProvider;
            private readonly long _started;
            private readonly TimeSpan _timeout;
            private readonly CancellationToken _callerToken;
            private readonly CancellationTokenSource _deadlineSource;
            private readonly CancellationTokenSource _linkedSource;

            public OperationDeadline(TimeProvider timeProvider, TimeSpan timeout, CancellationToken callerToken)
            {
                _timeProvider = timeProvider;
                _started = timeProvider.GetTimestamp();
                _timeout = timeout > MaxTimeout ? Timeout.InfiniteTimeSpan : timeout;
                _callerToken = callerToken;
                _deadlineSource = timeProvider.CreateCancellationTokenSource(_timeout);
                try
                {
                    _linkedSource = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _deadlineSource.Token);
                }
                catch
                {
                    _deadlineSource.Dispose();
                    throw;
                }
            }

            /// <summary>Ends when the deadline passes or the caller cancels.</summary>
            public CancellationToken Token => _linkedSource.Token;

            private bool IsInfinite => _timeout == Timeout.InfiniteTimeSpan;

            public bool Expired => !TryGetRemaining(out _);

            /// <summary>
            /// The timeout for the next query: the time left, at least 1 ms, or <paramref name="noDeadlineTimeout"/>
            /// without a deadline. False if the deadline has passed. Reads the clock once.
            /// </summary>
            public bool TryGetQueryTimeout(TimeSpan noDeadlineTimeout, out TimeSpan timeout)
            {
                if (IsInfinite)
                {
                    timeout = noDeadlineTimeout;
                    return true;
                }

                if (!TryGetRemaining(out var remaining))
                {
                    timeout = TimeSpan.Zero;
                    return false;
                }

                timeout = remaining < MinQueryTimeout ? MinQueryTimeout : remaining;
                return true;
            }

            /// <summary>
            /// The delay, cut so that it ends no later than the deadline. False if the deadline has passed.
            /// Reads the clock once.
            /// </summary>
            public bool TryCapDelay(TimeSpan delay, out TimeSpan capped)
            {
                if (IsInfinite)
                {
                    capped = delay;
                    return true;
                }

                if (!TryGetRemaining(out var remaining))
                {
                    capped = TimeSpan.Zero;
                    return false;
                }

                capped = remaining < delay ? remaining : delay;
                return true;
            }

            /// <summary>The time left, from one read of the clock. False if the deadline has passed.</summary>
            private bool TryGetRemaining(out TimeSpan remaining)
            {
                if (IsInfinite)
                {
                    remaining = Timeout.InfiniteTimeSpan;
                    return true;
                }

                remaining = _timeout - _timeProvider.GetElapsedTime(_started);
                return !_deadlineSource.IsCancellationRequested && remaining > TimeSpan.Zero;
            }

            public void ThrowIfCallerCancelled() => _callerToken.ThrowIfCancellationRequested();

            /// <summary>
            /// Whether the exception can be a query that a token ended. The query client reports any
            /// cancellation, the caller's too, as a timeout.
            /// </summary>
            public static bool IsInterruption(Exception e) =>
                e is OperationCanceledException or AmbiguousTimeoutException or UnambiguousTimeoutException;

            public void Dispose()
            {
                _linkedSource.Dispose();
                _deadlineSource.Dispose();
            }
        }

        private void Validate(string bucketName, string scope, string collection)
        {
            if (string.IsNullOrEmpty(bucketName))
            {
                throw new ArgumentNullException(nameof(bucketName));
            }
            if(scope == null && collection == null)
            {
                return;
            }
            if(scope == null && collection != null)
            {
                throw new ArgumentNullException(nameof(scope));
            }
            if (scope != null && collection == null)
            {
                throw new ArgumentNullException(nameof(collection));
            }
        }

        private IRequestSpan RootSpan(string operation, IRequestSpan? parentSpan) =>
            _tracer.RequestSpan(operation, parentSpan)
                .WithCommonTags()
                .WithService(OuterRequestSpans.ServiceSpan.N1QLQuery);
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
