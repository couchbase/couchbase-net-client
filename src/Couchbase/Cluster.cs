using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Client.Transactions;
using Couchbase.Core;
using Couchbase.Core.Bootstrapping;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Logging;
using Couchbase.Diagnostics;
using Couchbase.Core.Retry;
using Couchbase.Core.Retry.Query;
using Couchbase.Core.Retry.Search;
using Couchbase.Management.Analytics;
using Couchbase.Management.Buckets;
using Couchbase.Management.Eventing;
using Couchbase.Management.Query;
using Couchbase.Management.Search;
using Couchbase.Management.Users;
using Couchbase.Query;
using Couchbase.Query.Conversational;
using Couchbase.Search;
using Couchbase.Search.Queries.Script;
using Microsoft.Extensions.Logging;
using AnalyticsOptions = Couchbase.Analytics.AnalyticsOptions;
using Couchbase.Core.RateLimiting;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Management.Eventing.Internal;
using Couchbase.Utils;
using Couchbase.Core.IO.Operations;

#nullable enable

namespace Couchbase
{
    public partial class Cluster : ICluster, IBootstrappable, IConversationalQueryContext
    {
        internal const string RequiresUnreferencedCodeMessage =
            "The Couchbase SDK might require types that cannot be statically analyzed. Make sure all required types are preserved.";
        internal const string RequiresDynamicCodeMessage =
            "The Couchbase SDK might require types that cannot be statically analyzed and might need runtime code generation. Do not use for native AOT applications.";

        private readonly ILogger<Cluster> _logger;
        private readonly IRetryOrchestrator _retryOrchestrator;
        private readonly object _syncObject = new object();
        private bool _disposed;

        // The connection string without user info, under which this Cluster is counted as open (RFC 0087).
        private readonly string? _openClustersKey;
        private readonly ClusterContext _context;
        // Test seam: lets unit tests supply the config that capability checks read.
        internal ClusterContext Context => _context;
        private bool _hasBootStrapped = false;

        // Warn once on entering the failed state, not on every bootstrapper poll (2.5s by
        // default), which would warn forever on a cluster that stays down.
        private bool _bootstrapFailureLogged;

        private readonly SemaphoreSlim _bootstrapLock = new SemaphoreSlim(1);
        private readonly Redactor _redactor;
        private readonly IBootstrapper _bootstrapper;
        private readonly List<Exception> _deferredExceptions = new List<Exception>();
        private volatile ClusterState _clusterState;
        private readonly IRequestTracer _tracer;
        private readonly IRetryStrategy _retryStrategy;
        private readonly MeterForwarder? _meterForwarder;
        private readonly IAppTelemetryCollector _appTelemetryCollector;
        private CancellationTokenSource? _reauthCts;
        private readonly AuthenticatorType _authenticatorType;
        private readonly bool _ldapCompatible;
        // Internal is used to provide a seam for unit tests
        internal LazyService<IQueryClient> LazyQueryClient;
        internal LazyService<ISearchClient> LazySearchClient;
        internal LazyService<IAnalyticsClient> LazyAnalyticsClient;
        internal LazyService<IUserManager> LazyUserManager;
        internal LazyService<IBucketManager> LazyBucketManager;
        internal LazyService<IQueryIndexManager> LazyQueryManager;
        internal LazyService<ISearchIndexManager> LazySearchManager;
        internal LazyService<IAnalyticsIndexManager> LazyAnalyticsIndexManager;
        internal LazyService<IEventingFunctionManagerFactory> LazyEventingFunctionManagerFactory;

        internal Lazy<IEventingFunctionManager> LazyEventingFunctionManager;
        internal Lazy<Transactions> LazyTransactions;
        private readonly Lazy<IConversationalQuery> _lazyConversationalQuery;

        internal Cluster(ClusterOptions clusterOptions)
        {
            if (clusterOptions == null)
            {
                throw new InvalidConfigurationException("ClusterOptions is null.");
            }
            // Throw early if no credentials were provided
            var authenticator = clusterOptions.GetEffectiveAuthenticator();
            // Cache the authenticator type to prevent user from changing it with cluster.Authenticator()
            _authenticatorType = authenticator.AuthenticatorType;
            _ldapCompatible = authenticator is PasswordAuthenticator { IsLdapCompatible: true };

            var configTokenSource = new CancellationTokenSource();
            _context = new ClusterContext(this, configTokenSource, clusterOptions);

            _context.Start();

            LazyQueryClient = new LazyService<IQueryClient>(_context.ServiceProvider);
            LazyAnalyticsClient = new LazyService<IAnalyticsClient>(_context.ServiceProvider);
            LazySearchClient = new LazyService<ISearchClient>(_context.ServiceProvider);
            LazyQueryManager = new LazyService<IQueryIndexManager>(_context.ServiceProvider);
            LazyBucketManager = new LazyService<IBucketManager>(_context.ServiceProvider);
            LazyUserManager = new LazyService<IUserManager>(_context.ServiceProvider);
            LazySearchManager = new LazyService<ISearchIndexManager>(_context.ServiceProvider);
            LazyAnalyticsIndexManager = new LazyService<IAnalyticsIndexManager>(_context.ServiceProvider);
            LazyEventingFunctionManagerFactory = new LazyService<IEventingFunctionManagerFactory>(_context.ServiceProvider);
            LazyEventingFunctionManager = new Lazy<IEventingFunctionManager>(() => LazyEventingFunctionManagerFactory.GetValueOrThrow().CreateClusterLevel());
            LazyTransactions = new(() => Client.Transactions.Transactions.Create(this, clusterOptions.TransactionsConfig));
            _lazyConversationalQuery = new(() => new ConversationalQuery(this));
            _context.ClusterCapsChanged += OnClusterCapsChanged;

            _logger = _context.ServiceProvider.GetRequiredService<ILogger<Cluster>>();
            _retryOrchestrator = _context.ServiceProvider.GetRequiredService<IRetryOrchestrator>();
            _redactor = _context.ServiceProvider.GetRequiredService<Redactor>();
            _tracer = _context.ServiceProvider.GetRequiredService<IRequestTracer>();
            if (_tracer is RequestTracerWrapper wrapper)
            {
                wrapper.ClusterContext = _context;
                wrapper.ResolveAndSetConvention();
            }
            _retryStrategy = _context.ServiceProvider.GetRequiredService<IRetryStrategy>();

            var meter = _context.ServiceProvider.GetRequiredService<IMeter>();
            if (meter is not NoopMeter)
            {
                // Don't instantiate the meter forwarder if we're using the NoopMeter, since the meter forwarder
                // will create subscriptions to the .NET metrics and start collecting/forwarding data. We can avoid
                // this performance penalty when we know we're doing nothing with the data.
                _meterForwarder = new MeterForwarder(meter);
            }

            _appTelemetryCollector = _context.ServiceProvider.GetRequiredService<IAppTelemetryCollector>();
            _appTelemetryCollector.ClusterContext = _context;

            var bootstrapperFactory = _context.ServiceProvider.GetRequiredService<IBootstrapperFactory>();
            _bootstrapper = bootstrapperFactory.Create(clusterOptions.BootstrapPollInterval);

            // Counted last, as Dispose releases the count, and a constructor that throws gives no Cluster to dispose.
            _openClustersKey = clusterOptions.ConnectionStringValue?.ToStringWithoutUserInfo() ?? string.Empty;
            var open = OpenClusters.Process.Open(_openClustersKey);
            SdkStartupLog.Log(_logger, _redactor, clusterOptions, _context.InstanceId, _openClustersKey, open);
        }

        /// <inheritdoc />
        public IServiceProvider ClusterServices => _context.ServiceProvider;

        #region Connect

        [RequiresUnreferencedCode(RequiresUnreferencedCodeMessage)]
        [RequiresDynamicCode(RequiresDynamicCodeMessage)]
        public static Task<ICluster> ConnectAsync(string connectionString, Action<ClusterOptions> configureOptions) =>
            ConnectAsync(connectionString, configureOptions, CancellationToken.None);

        [RequiresUnreferencedCode(RequiresUnreferencedCodeMessage)]
        [RequiresDynamicCode(RequiresDynamicCodeMessage)]
        public static Task<ICluster> ConnectAsync(string connectionString, Action<ClusterOptions> configureOptions,
            CancellationToken cancellationToken)
        {
            var options = new ClusterOptions();
            configureOptions.Invoke(options);

            return ConnectAsync(connectionString, options, cancellationToken);
        }

        [RequiresUnreferencedCode(RequiresUnreferencedCodeMessage)]
        [RequiresDynamicCode(RequiresDynamicCodeMessage)]
        public static Task<ICluster> ConnectAsync(string connectionString, ClusterOptions? options)
        {
            return ConnectAsync(connectionString, options, CancellationToken.None);
        }

        [RequiresUnreferencedCode(RequiresUnreferencedCodeMessage)]
        [RequiresDynamicCode(RequiresDynamicCodeMessage)]
        public static Task<ICluster> ConnectAsync(string connectionString, ClusterOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return ConnectAsync((options ?? new ClusterOptions()).WithConnectionString(connectionString), cancellationToken);
        }

        [RequiresUnreferencedCode(RequiresUnreferencedCodeMessage)]
        [RequiresDynamicCode(RequiresDynamicCodeMessage)]
        public static Task<ICluster> ConnectAsync(string connectionString, string username, string password)
            => ConnectAsync(connectionString, username, password, CancellationToken.None);

        [RequiresUnreferencedCode(RequiresUnreferencedCodeMessage)]
        [RequiresDynamicCode(RequiresDynamicCodeMessage)]
        public static Task<ICluster> ConnectAsync(string connectionString, string username, string password,
            CancellationToken cancellationToken)
        {
#pragma warning disable CS0618 // Type or member is obsolete
            return ConnectAsync(connectionString, new ClusterOptions
            {
                UserName = username,
                Password = password
            }, cancellationToken);
#pragma warning restore CS0618 // Type or member is obsolete
        }

        [RequiresUnreferencedCode(RequiresUnreferencedCodeMessage)]
        [RequiresDynamicCode(RequiresDynamicCodeMessage)]
        public static Task<ICluster> ConnectAsync(ClusterOptions options) =>
            ConnectAsync(options, CancellationToken.None);

        [RequiresUnreferencedCode(RequiresUnreferencedCodeMessage)]
        [RequiresDynamicCode(RequiresDynamicCodeMessage)]
        public static async Task<ICluster> ConnectAsync(ClusterOptions options, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(options);

            var connectionString = options.ConnectionStringValue ?? throw new ArgumentException(
                $"{nameof(options)} must have a connection string.", nameof(options));
            var schema = connectionString.Scheme;

            LoggingNotEnabledWarning.Instance.WarnOnce(options.Logging);

#if NETCOREAPP3_1_OR_GREATER
            if (schema is Scheme.Couchbase2)
            {
                //Couchbase CNG clusters
                return await Stellar.StellarCluster.ConnectAsync(options).ConfigureAwait(false);
            }
#endif
            //Couchbase on-premise and cappella clusters
            //try to bootstrap for GC3P; if pre-6.6 this will fail and bootstrapping will
            //happen at the bucket level. In this case the caller can open a bucket and
            //resubmit the cluster level request.
            var cluster = new Cluster(options);
            try
            {
                await ((IBootstrappable)cluster).BootStrapAsync(cancellationToken).ConfigureAwait(false);
                cluster.StartBootstrapper();

                // BootStrapAsync defers most failures rather than throwing, so reaching here
                // does not mean the cluster is usable.
                if (!cluster.IsBootstrapped)
                {
                    cluster._logger.LogWarning(
                        "ConnectAsync is returning a cluster which has not bootstrapped; cluster-level operations will fail "
                        + "until it does. If the cluster is 6.5 or earlier this is expected — it bootstraps per-bucket, so "
                        + "open a bucket instead. Otherwise, await WaitUntilReadyAsync(..) to wait for bootstrapping to complete.");
                }

                // We can re-ify the Transactions now that we are bootstrapped.  We need
                // to do this because extSDKIntegration means we may configure the cleanup
                // to clean one or several collections when creating the cluster, and intend
                // for this to happen even in absence of this instance creating transactions.
                if (ShouldEagerlyInitializeTransactions(options.TransactionsConfig))
                {
                    _ = cluster.LazyTransactions.Value;
                }
                return cluster;
            }
            catch (Exception)
            {
                // Dispose the cluster on failure or cancellation, then rethrow the exception, to stop any background tasks from running.
                await cluster.DisposeAsync().ConfigureAwait(false);

                throw;
            }
        }

        /// <summary>
        /// Decides whether the Transactions subsystem should be initialized eagerly at connect time.
        /// </summary>
        /// <remarks>
        /// Eager init is only worthwhile when there is startup cleanup work to do: lost cleanup is
        /// enabled AND collections were explicitly configured (the EXT_SDK_INTEGRATION "cleanup-only
        /// client" case). For a default cluster the cleanup set is empty until the first transaction
        /// runs, and that first transaction materializes Transactions anyway, so eager init would only
        /// spin up idle cleanup machinery and permanently consume a thread-pool thread, hurting
        /// non-transaction applications (NCBC-4218).
        /// </remarks>
        internal static bool ShouldEagerlyInitializeTransactions(Client.Transactions.Config.TransactionsConfig transactionsConfig)
        {
            var cleanupConfig = transactionsConfig.CleanupConfig;
            var hasConfiguredCollections = cleanupConfig.CollectionsList.Count > 0
                || transactionsConfig.MetadataCollection != null;
            return cleanupConfig.CleanupLostAttempts && hasConfiguredCollections;
        }

        #endregion

        #region Authenticator

        /// <inheritdoc/>
        public void Authenticator(IAuthenticator authenticator)
        {
            if (_authenticatorType != authenticator.AuthenticatorType)
            {
                throw new InvalidArgumentException($"Cannot change authenticator type from {_authenticatorType.GetDescription()} to {authenticator.AuthenticatorType.GetDescription()} on an existing Cluster.");
            }

            // A swap between LdapCompatible and the default would otherwise fail only when a new
            // non-TLS KV connection opens, or silently keep PLAIN going for a non-LDAP user.
            var ldapCompatible = authenticator is PasswordAuthenticator { IsLdapCompatible: true };
            if (_ldapCompatible != ldapCompatible)
            {
                throw new InvalidArgumentException(_ldapCompatible
                    ? "Cannot change from a PasswordAuthenticator.LdapCompatible authenticator to a default PasswordAuthenticator on an existing Cluster. Use PasswordAuthenticator.LdapCompatible(username, password) to change the password."
                    : "Cannot change from a default PasswordAuthenticator to a PasswordAuthenticator.LdapCompatible authenticator on an existing Cluster. Use new PasswordAuthenticator(username, password) to change the password.");
            }

            _context.ClusterOptions.Authenticator = authenticator;

            // RFC 0087: one INFO line for each update, not one for each connection.
            Couchbase.Core.IO.Authentication.CredentialLog.Updated(_logger, _redactor, authenticator);

            if (authenticator is JwtAuthenticator)
            {
                LogJwtAuthenticatorTriggeringKvReAuthentication();

                // Cancel any potential previous re-authentication in progress
                _reauthCts?.Cancel();
                _reauthCts?.Dispose();

                // Link cancellation to cluster's lifetime
                _reauthCts = CancellationTokenSource.CreateLinkedTokenSource(_context.CancellationToken);

                // Fire-and-forget so we don't block the caller
                _ = ReauthenticateAllKvNodesAsync(_reauthCts.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Re-authenticates all existing KV connections across all nodes asynchronously.
        /// This is called when a JwtAuthenticator is set to re-auth existing connections with a new JWT.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token linked to cluster lifetime and re-auth cancellation.</param>
        private async Task ReauthenticateAllKvNodesAsync(CancellationToken cancellationToken)
        {
            try
            {
                var nodes = _context.GetAllNodes();
                if (nodes.Count == 0)
                {
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();

                LogReAuthenticatingKvConnectionsOnNodeCount(nodes.Count);

                // Re-authenticate on all nodes (each node handles re-authenticating its own connections)
                var tasks = nodes
                    .Where(node => node.HasKv && !node.IsDead)
                    .Select(node => node.ReauthenticateKvConnectionsAsync(cancellationToken));

                await Task.WhenAll(tasks).ConfigureAwait(false);

                LogKvConnectionReAuthenticationCompleted();
            }
            catch (OperationCanceledException)
            {
                // Re-authentication was cancelled (either cluster disposed or new Authenticator() call).
                LogKvConnectionReAuthenticationCancelled();
            }
            catch (Exception ex)
            {
                // Re-authentication is best-effort. We log any unexpected errors but don't throw.
                // Individual connection failures are handled in ReauthenticateKvConnectionsAsync.
                LogErrorDuringKvConnectionReAuthentication(ex);
            }
        }

        #endregion

        #region Bucket

        public ValueTask<IBucket> BucketAsync(string name)
        {
            if (IsBootstrapped)
            {
                if (_hasBootStrapped)
                {
                    // The most common path is an already bootstrapped cluster, so we want to avoid
                    // heap allocations along that path using ValueTask. Since _hasBootStrapped is already
                    // set to true, we don't need to await GetOrCreateBucketAsync here just to set it to true again.
                    // By avoiding the await we also avoid some heap allocations for tasks and continuations.

                    return _context.GetOrCreateBucketAsync(name);
                }

                return new ValueTask<IBucket>(GetOrCreateBucketAsync(name));
            }

            var message = _deferredExceptions.Count == 0
                ? "Cluster has not yet bootstrapped. Call WaitUntilReadyAsync(..) to wait for it to complete."
                : "The Cluster cannot bootstrap. Check the inner exceptions for details.";

            return new ValueTask<IBucket>(
                Task.FromException<IBucket>(new AggregateException(message, _deferredExceptions)));
        }

        private async Task<IBucket> GetOrCreateBucketAsync(string name)
        {
            // This is a separate method rather than a lambda within BucketAsync to prevent allocating
            // a closure in the hot path where we are already bootstrapped.

            var bucket = await _context.GetOrCreateBucketAsync(name).ConfigureAwait(false);
            _hasBootStrapped = true; //for legacy pre-6.5 servers
            return bucket;
        }

        #endregion

        #region Diagnostics

        /// <inheritdoc />
        public async Task<IDiagnosticsReport> DiagnosticsAsync(DiagnosticsOptions? options = null)
        {
            options ??= new DiagnosticsOptions();
            return await DiagnosticsReportProvider.CreateDiagnosticsReportAsync(_context, options.ReportIdValue ?? Guid.NewGuid().ToString())
                .ConfigureAwait(false);
        }

        public async Task<IPingReport> PingAsync(PingOptions? options = null)
        {
            options ??= new PingOptions();

            return await DiagnosticsReportProvider.
               CreatePingReportAsync(_context, _context.GlobalConfig, bucketName: null, options).
               ConfigureAwait(false);
        }

        /// <summary>
        /// Waits until bootstrapping has completed and query, search and analytics are ready, as only a bucket level
        /// wait checks KV and views.
        /// </summary>
        /// <param name="timeout">The amount of time to wait for the desired <see cref="ClusterState"/>.</param>
        /// <param name="options">The optional arguments.</param>
        public async Task WaitUntilReadyAsync(TimeSpan timeout, WaitUntilReadyOptions? options = null)
        {
            if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                // Already timed out
                throw new UnambiguousTimeoutException($"Timed out after {timeout}.");
            }

            options ??= new WaitUntilReadyOptions();
            if(options.DesiredStateValue == ClusterState.Offline)
                throw new InvalidArgumentException(
                    $"{nameof(ClusterState.Offline)} is not a valid desired state for WaitUntilReady.");

            using var ctps = CancellationTokenPairSourcePool.Shared.Rent(timeout, options.CancellationTokenValue);
            CancellationToken token = ctps.Token;

            var bootstrappable = (IBootstrappable)this;
            try
            {
                await WaitUntilReadyEvaluator.PollAsync(_context, options, bucketName: null,
                    () => _context.GlobalConfig,
                    async cancellationToken =>
                    {
                        if (!IsBootstrapped)
                        {
                            // Don't forward the cancellation token to BootStrapAsync here, otherwise we could leave
                            // the cluster object in an odd state. Instead, just stop waiting if the token is canceled.
                            await bootstrappable.BootStrapAsync(CancellationToken.None).WaitAsync(cancellationToken).ConfigureAwait(false);
                            if (!IsBootstrapped)
                            {
                                return false;
                            }
                        }

                        if (_context.GlobalConfig is null)
                            throw new NotSupportedException(
                                "Cluster level WaitUntilReady is only supported by Couchbase Server 6.5 or greater. " +
                                "If you think this exception is caused by another error, please check your SDK logs for detail.");

                        return true;
                    },
                    state => _clusterState = state,
                    _logger, token).ConfigureAwait(false);
            }
            catch (RateLimitedException)
            {
                throw;
            }
            catch (NotSupportedException)
            {
                throw;
            }
            catch (OperationCanceledException e)
            {
                if (ctps.IsExternalCancellation)
                {
                    // If the token was canceled because the supplied token was canceled, rethrow as this matches
                    // normal .NET cancellation semantics.
                    throw;
                }
                else
                {
                    // If the token was canceled due to timeout, throw UnambiguousTimeoutException
                    throw new UnambiguousTimeoutException($"Timed out after {timeout} with {_context.Nodes.Count} nodes.", e);
                }
            }
            catch (Exception e)
            {
                throw new CouchbaseException("An error has occurred, see the inner exception for details.", e);
            }
        }

        #endregion

        #region Query

        public async Task<IQueryResult<T>> QueryAsync<T>(string statement, QueryOptions? options = null)
        {
            options ??= new QueryOptions();
            options.TimeoutValue ??= _context.ClusterOptions.QueryTimeout;

            var request = new QueryRequest
            {
                Options = options,
                Statement = statement,
                Token = options.Token,
                Timeout = options.TimeoutValue.GetValueOrDefault(),
                RetryStrategy =  options.RetryStrategyValue ?? _retryStrategy
            };

            async Task<IQueryResult<T>> Func(CancellationToken attemptToken)
            {
                var client1 = LazyQueryClient.GetValueOrThrow();
                var statement1 = statement;
                var options1 = options!;
                return await client1.QueryAsync<T>(statement1, options1, request, attemptToken).ConfigureAwait(false);
            }

            return await _retryOrchestrator.RetryAsync(Func, request).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public IConversationalQuery ConversationalQuery => _lazyConversationalQuery.Value;

        IEnumerable<IClusterNode> IConversationalQueryContext.Nodes => _context.Nodes;

        bool IConversationalQueryContext.EnableTls => _context.ClusterOptions.EffectiveEnableTls;

        bool? IConversationalQueryContext.HasConversationalQueryCapability =>
            _context.HasClusterCap(ClusterCapabilities.CONVERSATIONAL_QUERY);

        void IConversationalQueryContext.ThrowIfNotBootstrapped() => ThrowIfNotBootstrapped();

        #endregion

        #region Analytics

        public async Task<IAnalyticsResult<T>> AnalyticsQueryAsync<T>(string statement, AnalyticsOptions? options = default)
        {
            options ??= new AnalyticsOptions();

            if (!options.TimeoutValue.HasValue)
            {
                options.Timeout(_context.ClusterOptions.AnalyticsTimeout);
            }

            if (string.IsNullOrWhiteSpace(options.ClientContextIdValue))
            {
                options.ClientContextId(Guid.NewGuid().ToString());
            }

            ThrowIfNotBootstrapped();

            if(options.RetryStrategyValue == null)
            {
                options.RetryStrategy(_retryStrategy);
            }

            var request = AnalyticsRequest.Create(statement, options);

            async Task<IAnalyticsResult<T>> Func(CancellationToken attemptToken)
            {
                var client1 = LazyAnalyticsClient.GetValueOrThrow();
                var options1 = options;
                return await client1.QueryAsync<T>(statement, options1, request, attemptToken).ConfigureAwait(false);
            }

            return await _retryOrchestrator.RetryAsync(Func, request).ConfigureAwait(false);
        }

        #endregion

        #region Search

        public async Task<ISearchResult> SearchQueryAsync(string indexName, ISearchQuery query, SearchOptions? options = default)
        {
            var searchRequest = SearchRequest.Create(query);
            return await SearchAsync(indexName, searchRequest, options).ConfigureAwait(false);
        }

        public async Task<ISearchResult> SearchAsync(
            string indexName,
            SearchRequest searchRequest,
            SearchOptions? options = default)
        {
            options ??= new SearchOptions();
            options.TimeoutValue ??= _context.ClusterOptions.SearchTimeout;

            // Both write the top-level "score" field, so this is checked before the capability check
            // below, and so raises the same error against any server version.
            options.ValidateScoring();

            ThrowIfNotBootstrapped();
            // The RFC asks to wait until the GlobalConfig is ready.  That should be handled by ThrowIfNotBootstrapped.
            if (searchRequest.Scope is not null)
            {
                _context.AssertClusterCap(ClusterCapabilities.SCOPED_SEARCH_INDEX,
                    "This API is for use with scoped indexes, which require Couchbase Server 7.6.0 or above, with at least one search node");
            }

            if (searchRequest.VectorSearch is not null)
            {
                _context.AssertClusterCap(ClusterCapabilities.VECTOR_SEARCH,
                    "Vector queries are available from Couchbase Server 7.6.0 and above, with at least one search node");
            }

            if (options.ScoringValue?.RequiresScoreFusionCapability == true)
            {
                _context.AssertClusterCap(ClusterCapabilities.SCORE_FUSION,
                    "Score fusion is not available on this version of Couchbase Server");
            }

            if (searchRequest.ContainsCustomScriptQuery())
            {
                _context.AssertClusterCap(ClusterCapabilities.SEARCH_UDF_QUERY,
                    "Custom score or filter queries are not available on this version of Couchbase Server");
            }

            FtsSearchRequest ftsSearchRequest = new()
            {
                Index = indexName,
                Query = searchRequest.SearchQuery,
                Options = options,
                Token = options.Token,
                Timeout = options.TimeoutValue.Value,
                RetryStrategy = options.RetryStrategyValue ?? _retryStrategy
            };

            async Task<ISearchResult> Func(CancellationToken attemptToken)
            {
                var client1 = LazySearchClient.GetValueOrThrow();
                return await client1.QueryAsync(indexName, ftsSearchRequest, searchRequest.VectorSearch, searchRequest.Scope, attemptToken).ConfigureAwait(false);
            }

            return await _retryOrchestrator.RetryAsync(Func, ftsSearchRequest).ConfigureAwait(false);
        }
        #endregion

        #region Management

        /// <inheritdoc />
        public IQueryIndexManager QueryIndexes => LazyQueryManager.GetValueOrThrow();

        /// <inheritdoc />
        public IAnalyticsIndexManager AnalyticsIndexes => LazyAnalyticsIndexManager.GetValueOrThrow();

        /// <inheritdoc />
        public ISearchIndexManager SearchIndexes => LazySearchManager.GetValueOrThrow();

        /// <inheritdoc />
        public IBucketManager Buckets => LazyBucketManager.GetValueOrThrow();

        /// <inheritdoc />
        public IUserManager Users => LazyUserManager.GetValueOrThrow();

        /// <inheritdoc />
        public IEventingFunctionManager EventingFunctions => LazyEventingFunctionManager.Value
            ?? throw new CouchbaseException($"Service {nameof(IEventingFunctionManagerFactory)} is not registered.");

        #endregion

        #region Transactions
        public  Couchbase.Client.Transactions.Transactions Transactions => LazyTransactions.Value;
        #endregion

        #region Misc

        internal void UpdateClusterCapabilities()
        {
            // Client may be null if the service was not registered
            var queryClient = LazyQueryClient.Value;
            var config = _context.ClusterCapsConfig;
            if (queryClient is not null && config is not null)
            {
                queryClient.UpdateClusterCapabilities(config.GetClusterCapabilities());
            }
        }

        // Bootstrap creates the client even before caps are known, so a change only needs to reach a created client.
        private void OnClusterCapsChanged()
        {
            if (LazyQueryClient.IsValueCreated) UpdateClusterCapabilities();
        }

        #endregion

        #region Bootstrapping error handling and propagation

        internal void StartBootstrapper()
        {
            _bootstrapper.Start(this);
        }

        async Task IBootstrappable.BootStrapAsync(CancellationToken cancellationToken)
        {
            try
            {
                await _context.BootstrapGlobalAsync(cancellationToken).ConfigureAwait(false);

                //if we succeeded set the state of the cluster to bootstrapped
                _hasBootStrapped = _context.GlobalConfig != null;
                _deferredExceptions.Clear();
                _bootstrapFailureLogged = false;

                //start the collector here now that we have bootstrapped and global bootstrap is not null
                _appTelemetryCollector.Initialize();

                UpdateClusterCapabilities();
            }
            catch (AuthenticationFailureException e)
            {
                _deferredExceptions.Add(e);

                //auth failed so bubble up exception and clean up resources
#pragma warning disable CS0618 // Type or member is obsolete
                _logger.LogError(e,
                    "Could not authenticate user {username}",
                    _redactor.UserData(_context.ClusterOptions.UserName ?? string.Empty));
#pragma warning restore CS0618 // Type or member is obsolete

                _context.RemoveAllNodes();
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Don't trap OperationCanceledException if the caller requested cancellation
                throw;
            }
            catch (Exception e)
            {
                _deferredExceptions.Add(e);

                // Deferring is only excusable for 6.5-or-earlier, which bootstraps per-bucket.
                // Anything else deferred here fails every cluster-level operation until a later
                // attempt succeeds, so entering that state warrants more than Debug.
                if (!_bootstrapFailureLogged)
                {
                    _bootstrapFailureLogged = true;

                    _logger.LogWarning(e,
                        "Error encountered bootstrapping the cluster; cluster-level operations will fail until it bootstraps. "
                        + "This is expected only for clusters at 6.5 or earlier, which bootstrap per-bucket instead. "
                        + "Further failures will be logged at Debug until it bootstraps.");
                }
                else
                {
                    _logger.LogDebug(e, "The cluster still has not bootstrapped.");
                }
            }
        }

        private bool IsBootstrapped => _deferredExceptions.Count == 0 && _context.Nodes.Count > 0;
        bool IBootstrappable.IsBootstrapped => IsBootstrapped;

        List<Exception> IBootstrappable.DeferredExceptions => _deferredExceptions;

        private void ThrowIfNotBootstrapped()
        {
            if (this is IBootstrappable b)
            {
                if (!b.IsBootstrapped && b.DeferredExceptions.Any())
                {
                    throw new AggregateException("Cannot bootstrap cluster.", _deferredExceptions);
                }
            }
        }

        /// <summary>
        /// Seam for unit tests and for supporting non-GC3P servers (prior to v6.5).
        /// </summary>
        protected internal virtual async Task EnsureBootstrapped()
        {
            if (_hasBootStrapped)
            {
                return;
            }

            // if no buckets registered in cluster, throw exception
            if (!_context.ClusterOptions.Buckets.Any())
            {
                throw new CouchbaseException("Unable to bootstrap - please open a bucket or add a bucket name to the clusterOptions.");
            }

            await _bootstrapLock.WaitAsync().ConfigureAwait(false);
            try
            {
                // check again to make sure we still need to bootstrap
                if (_hasBootStrapped)
                {
                    return;
                }

                // try to bootstrap first bucket in cluster; we need this because pre-6.5 servers do not support GC3P so we need to open a bucket
                var bucketName = _context.ClusterOptions.Buckets.First();
                _logger.LogDebug("Attempting to bootstrap bucket {bucketname}", _redactor.MetaData(bucketName));
                await BucketAsync(bucketName).ConfigureAwait(false);
                UpdateClusterCapabilities();
            }
            finally
            {
                _bootstrapLock.Release(1);
            }
        }

        #endregion

        #region Dispose

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed) return;
            lock (_syncObject)
            {
                if (_disposed) return;
                LazyTransactions.Value?.Dispose();
                _disposed = true;
                if (_openClustersKey is not null)
                {
                    OpenClusters.Process.Close(_openClustersKey);
                }

                _reauthCts?.Cancel();
                _reauthCts?.Dispose();
                _reauthCts = null;

                _bootstrapper.Dispose();
                _context.Dispose();
                _meterForwarder?.Dispose();
                _appTelemetryCollector.Dispose();
            }
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (LazyTransactions.IsValueCreated)
                {
                    _logger.LogDebug("Cluster is disposing of the Transactions...");
                    await LazyTransactions.Value.DisposeAsync().CAF();
                    _logger.LogDebug("Transactions are disposed.");
                }
                Dispose();
            }
            catch (Exception ex)
            {
                 _logger.LogError(ex, "Error in DisposeAsync");
            }
        }

        #endregion

        #region  Logging

        [LoggerMessage(LogLevel.Debug, "JwtAuthenticator set. Triggering re-authentication of existing KV connections")]
        partial void LogJwtAuthenticatorTriggeringKvReAuthentication();

        [LoggerMessage(LogLevel.Debug, "Re-authenticating KV connections on {nodeCount} node(s)")]
        partial void LogReAuthenticatingKvConnectionsOnNodeCount(int nodeCount);

        [LoggerMessage(LogLevel.Information, "KV connection re-authentication completed")]
        partial void LogKvConnectionReAuthenticationCompleted();

        [LoggerMessage(LogLevel.Debug, "KV connection re-authentication was cancelled")]
        partial void LogKvConnectionReAuthenticationCancelled();

        [LoggerMessage(LogLevel.Warning, "Error during KV connection re-authentication")]
        partial void LogErrorDuringKvConnectionReAuthentication(Exception ex);

        [LoggerMessage(LogLevel.Warning, "Exception in AuthenticationStale event handler for connection {connectionId}")]
        partial void LogExceptionInAuthStaleEventHandlerForConnectionId(Exception ex, string connectionId);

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
