#if NETCOREAPP3_1_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core.Bootstrapping;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.Retry;
using Couchbase.Diagnostics;
using Couchbase.Client.Transactions;
using Couchbase.Core;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.Management.Analytics;
using Couchbase.Management.Buckets;
using Couchbase.Management.Eventing;
using Couchbase.Management.Query;
using Couchbase.Management.Search;
using Couchbase.Management.Users;
using Couchbase.Protostellar.Analytics.V1;
using Couchbase.Protostellar.Query.V1;
using Couchbase.Query;
using Couchbase.Search;
using Couchbase.Stellar.Analytics;
using Couchbase.Stellar.Core;
using Couchbase.Stellar.Core.Retry;
using Couchbase.Stellar.Management.Buckets;
using Couchbase.Stellar.Management.Query;
using Couchbase.Stellar.Management.Search;
using Couchbase.Stellar.Query;
using Couchbase.Stellar.Search;
using Couchbase.Stellar.Util;
using Couchbase.Utils;
using Grpc.Core;
using Grpc.Health.V1;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Couchbase.Stellar;

#nullable enable

internal class StellarCluster : ICluster, IBootstrappable, IClusterExtended
{
    private readonly ClusterOptions _clusterOptions;
    private readonly List<Exception> _deferredExceptions = new();
    private readonly IBucketManager _bucketManager;
    private readonly ISearchIndexManager _searchIndexManager;
    private readonly IQueryIndexManager _queryIndexManager;
    private readonly IAnalyticsClient _analyticsClient;
    private readonly IStellarSearchClient _searchClient;
    private readonly IQueryClient _queryClient;
    private Metadata _metaData;
    private readonly ConcurrentDictionary<string, IBucket> _buckets = new();
    private readonly ILogger<StellarCluster> _logger;
    private readonly Redactor _redactor;
    internal Redactor Redactor => _redactor;
    private volatile bool _disposed;
    private readonly IServiceProvider _clusterServices;
    private readonly bool _isCompressionEnabled;

    // The SocketsHttpHandler backing the gRPC channel when this cluster created the channel
    // itself (the real-connect path). gRPC does not take ownership of a caller-supplied handler
    // unless GrpcChannelOptions.DisposeHttpClient is set, so we keep a reference and dispose it
    // ourselves. Null when the channel was injected (e.g. unit tests), in which case the channel
    // owns its transport.
    private readonly SocketsHttpHandler? _socketsHandler;

    // Drives the WaitUntilReady timeout budget. Injectable so tests can run the health-check
    // retry loop on a FakeTimeProvider instead of the wall clock. The initializer is what the
    // public ClusterOptions constructor below gets; the internal constructor overwrites it.
    private readonly TimeProvider _timeProvider = TimeProvider.System;

    // The trace span name for WaitUntilReady. Not in OuterRequestSpans: it names no service and is
    // not an operation span.
    private const string WaitUntilReadySpanName = "wait_until_ready";

    internal Health.HealthClient HealthClient { get; set; }


    internal StellarCluster(IBucketManager bucketManager, ISearchIndexManager searchIndexManager,
        IQueryIndexManager queryIndexManager, IQueryClient queryClient,
        IAnalyticsClient analyticsClient, IStellarSearchClient searchClient,
        Metadata metaData, IRequestTracer requestTracer, GrpcChannel grpcChannel,
        ITypeSerializer typeSerializer, IRetryOrchestrator retryHandler, ClusterOptions clusterOptions,
        IOperationCompressor operationCompressor,
        CompressionAlgorithm compressionAlgorithm = CompressionAlgorithm.None,
        TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _bucketManager = bucketManager;
        _searchIndexManager = searchIndexManager;
        _queryClient = queryClient;
        _analyticsClient = analyticsClient;
        _searchClient = searchClient;
        _clusterOptions = clusterOptions;
        _queryIndexManager = queryIndexManager;
        _metaData = metaData;
        RequestTracer = requestTracer;
        GrpcChannel = grpcChannel;
        CallInvoker = grpcChannel.Intercept(new GrpcTracingInterceptor());
        HealthClient = new Health.HealthClient(CallInvoker);
        TypeSerializer = typeSerializer;
        TypeTranscoder = _clusterOptions.Transcoder ?? new JsonTranscoder(TypeSerializer);
        OperationCompressor = operationCompressor;
        _isCompressionEnabled = _clusterOptions.Compression && compressionAlgorithm != CompressionAlgorithm.None;
        RetryHandler = retryHandler;
        _redactor = new Redactor(_clusterOptions);
        _logger = new Logger<StellarCluster>(_clusterOptions.Logging ?? new NullLoggerFactory());
        _clusterServices = new StellarServiceProvider(this);
    }

    private StellarCluster(ClusterOptions clusterOptions)
    {
        _clusterOptions = clusterOptions;
        _redactor = new Redactor(_clusterOptions);
        _logger = new Logger<StellarCluster>(_clusterOptions.Logging ?? new NullLoggerFactory());
        RequestTracer = CreateRequestTracer(clusterOptions);
        TypeSerializer = clusterOptions.Serializer ?? DefaultSerializer.Instance;
        TypeTranscoder = clusterOptions.Transcoder ?? new JsonTranscoder(TypeSerializer);

        var serviceProvider = clusterOptions.BuildServiceProvider();
        OperationCompressor = serviceProvider.GetRequiredService<IOperationCompressor>();
        var compressionAlgorithm = serviceProvider.GetRequiredService<ICompressionAlgorithm>();
        _isCompressionEnabled = _clusterOptions.Compression && compressionAlgorithm.Algorithm != CompressionAlgorithm.None;

        var socketsHandler = new SocketsHttpHandler
        {
            EnableMultipleHttp2Connections = true,
            PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
            KeepAlivePingDelay = TimeSpan.FromSeconds(20),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            // RFC 77: CNG's server span must be a child of the gRPC client span, not of an unrecorded
            // HttpClient activity.
            ActivityHeadersPropagator = new GrpcTraceContextPropagator(DistributedContextPropagator.Current),
        };
        _socketsHandler = socketsHandler;
        var authenticator = _clusterOptions.GetEffectiveAuthenticator() ?? throw new NullReferenceException($"{nameof(_clusterOptions.Authenticator)} should not be null");
        var certificateCallbackFactory = new CertificateValidationCallbackFactory(_clusterOptions, new Logger<CertificateValidationCallbackFactory>(_clusterOptions.Logging ?? new NullLoggerFactory()), _redactor);

        authenticator.AuthenticateHttpHandler(socketsHandler, clusterOptions, certificateCallbackFactory, _logger);

        var grpcChannelOptions = new GrpcChannelOptions()
        {
            LoggerFactory = clusterOptions.Logging,
            HttpHandler = socketsHandler,
            MaxReceiveMessageSize = 25 * 1024 * 1024, // 25 MiB (26214400 bytes) per RFC 77; accommodates the 20MB max doc plus overhead (gRPC default of 4MB is too small)
        };

        GrpcChannel = GrpcChannel.ForAddress(_clusterOptions.ConnectionStringValue!.GetStellarBootstrapUri(), grpcChannelOptions);
        CallInvoker = GrpcChannel.Intercept(new GrpcTracingInterceptor());
        var retryHandler = new StellarRetryHandler(TimeProvider.System,
            new Logger<StellarRetryHandler>(_clusterOptions.Logging ?? new NullLoggerFactory()), _redactor);
        RetryHandler = retryHandler;
        HealthClient = new Health.HealthClient(CallInvoker);

        _bucketManager = new StellarBucketManager(this);
        _searchIndexManager = new StellarSearchIndexManager(this);
        _queryIndexManager = new StellarQueryIndexManager(this);
        _queryClient = new StellarQueryClient(this,
            new QueryService.QueryServiceClient(CallInvoker),
            TypeSerializer,
            retryHandler);
        _metaData = new Metadata();
        _analyticsClient = new StellarAnalyticsClient(this,
            new AnalyticsService.AnalyticsServiceClient(CallInvoker),
            retryHandler);
        _searchClient = new StellarSearchClient(this);

        authenticator.AuthenticateGrpcMetadata(_metaData);
        _clusterServices = new StellarServiceProvider(this);
    }

    public static async Task<ICluster> ConnectAsync(string connectionString, ClusterOptions? clusterOptions = null)
    {
        clusterOptions ??= new ClusterOptions();
        var opts = clusterOptions.WithConnectionString(connectionString);
        return await ConnectAsync(opts).ConfigureAwait(false);
    }

    public static Task<ICluster> ConnectAsync(ClusterOptions clusterOptions)
    {
        // Note: We intentionally do NOT call GrpcChannel.ConnectAsync() here.
        // Pre-connecting creates a raw TCP socket via the subchannel transport
        // that sits idle until the first RPC. Proxies (HAProxy/nginx on OpenShift)
        // kill idle sockets before HTTP/2 can be negotiated, causing permanent
        // "unable to establish HTTP/2 connection" failures (grpc-dotnet#2343).
        // Instead, the channel connects lazily on the first RPC, ensuring the
        // socket connect and HTTP/2 negotiation happen in one shot.
        var cluster = new StellarCluster(clusterOptions);
        return Task.FromResult<ICluster>(cluster);
    }

    internal IRequestTracer RequestTracer { get; }

    /// <summary>
    /// Builds the tracer the same way the classic cluster does (see ClusterOptions.BuildServiceProvider),
    /// so Stellar spans get the attribute names of the configured
    /// <see cref="ClusterOptions.ObservabilitySemanticConvention"/>.
    /// </summary>
    internal static IRequestTracer CreateRequestTracer(ClusterOptions clusterOptions) =>
        clusterOptions.TracingOptions is { Enabled: true, RequestTracer: not NoopRequestTracer }
            ? new RequestTracerWrapper(clusterOptions.TracingOptions.RequestTracer,
                clusterOptions.ObservabilitySemanticConvention)
            : NoopRequestTracer.Instance;
    internal ITypeTranscoder TypeTranscoder { get; }
    internal IOperationCompressor OperationCompressor { get; }
    internal bool IsCompressionEnabled => _isCompressionEnabled;

    private void CheckIfDisposed()
    {
        if (_disposed)
        {
            ThrowHelper.ThrowObjectDisposedException(nameof(StellarCluster));
        }
    }

    private async Task ConnectGrpcAsync(TimeSpan kvConnectTimeout)
    {
        CheckIfDisposed();

        var stopwatch = new Stopwatch();
        using var cts = new CancellationTokenSource(kvConnectTimeout);
        try
        {
            _deferredExceptions.Clear();
            stopwatch.Start();
            await GrpcChannel.ConnectAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e)
        {
            stopwatch.Stop();
            if (cts.IsCancellationRequested)
            {
                var ex = new Couchbase.Core.Exceptions.TimeoutException(
                    ExceptionUtil.GetMessage(ExceptionUtil.ConnectTimeoutExceptionMsg,
                        _clusterOptions.ConnectionString, stopwatch.Elapsed.TotalSeconds, kvConnectTimeout),
                    e);
                _deferredExceptions.Add(ex);
            }
            else
            {
                _deferredExceptions.Add(new ConnectException(
                    ExceptionUtil.GetMessage(ExceptionUtil.ConnectException, _clusterOptions.ConnectionString), e));
            }
        }
        catch (Exception e)
        {
            stopwatch.Stop();
            _deferredExceptions.Add(new ConnectException(
                ExceptionUtil.GetMessage(ExceptionUtil.ConnectException, _clusterOptions.ConnectionString), e));
        }
        finally
        {
            stopwatch.Stop();
        }
    }
    internal IRetryOrchestrator RetryHandler { get; }

    internal GrpcChannel GrpcChannel { get; }

    /// <summary>
    /// The <see cref="GrpcChannel"/> with <see cref="GrpcTracingInterceptor"/>. Every gRPC client must use this.
    /// </summary>
    internal CallInvoker CallInvoker { get; }

    /// <summary>
    /// The <see cref="SocketsHttpHandler"/> this cluster created and owns, or <c>null</c> when the
    /// gRPC channel was injected. Exposed for tests to verify it is disposed with the cluster.
    /// </summary>
    internal SocketsHttpHandler? OwnedHttpHandler => _socketsHandler;

    internal ClusterOptions ClusterOptions => _clusterOptions;

    internal ITypeSerializer TypeSerializer { get; }

    public IServiceProvider ClusterServices => _clusterServices;

    public IQueryIndexManager QueryIndexes
    {
        get
        {
            CheckIfDisposed();
            return _queryIndexManager;
        }
    }

    public IAnalyticsIndexManager AnalyticsIndexes =>
        throw ThrowHelper.ThrowFeatureNotAvailableException("Analytics Index Management", "Protostellar");

    public ISearchIndexManager SearchIndexes
    {
        get
        {
            CheckIfDisposed();
            return _searchIndexManager;
        }
    }

    public IBucketManager Buckets
    {
        get
        {
            CheckIfDisposed();
            return _bucketManager;
        }
    }

    public IUserManager Users =>
        throw ThrowHelper.ThrowFeatureNotAvailableException("User Management", "Protostellar");

    public IEventingFunctionManager EventingFunctions =>
        throw ThrowHelper.ThrowFeatureNotAvailableException("Eventing Functions", "Protostellar");

    public Transactions Transactions =>
        throw ThrowHelper.ThrowFeatureNotAvailableException("Transactions", "Protostellar");

    public async Task<IAnalyticsResult<T>> AnalyticsQueryAsync<T>(string statement, AnalyticsOptions? options = null)
    {
        CheckIfDisposed();
        ThrowIfBootStrapFailed();

        options ??= new AnalyticsOptions();
        return await _analyticsClient.QueryAsync<T>(statement, options).ConfigureAwait(false);
    }

    public ValueTask<IBucket> BucketAsync(string name)
    {
        CheckIfDisposed();
        return new ValueTask<IBucket>(_buckets.GetOrAdd(name, new StellarBucket(name, this)));
    }

    #region Diagnostics - Not Supported

    public Task<IDiagnosticsReport> DiagnosticsAsync(DiagnosticsOptions? options = null) =>
        throw ThrowHelper.ThrowFeatureNotAvailableException("Diagnostics", "Protostellar");

    public Task<IPingReport> PingAsync(PingOptions? options = null) =>
        throw ThrowHelper.ThrowFeatureNotAvailableException("Ping", "Protostellar");

    #endregion

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var bucket in _buckets.Values)
        {
            bucket.Dispose();
        }
        GrpcChannel.Dispose();

        // Dispose the handler we own so its connection pool and keep-alive ping timers are torn
        // down promptly. GrpcChannel.Dispose() does not do this for a caller-supplied handler.
        _socketsHandler?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public Task<IQueryResult<T>> QueryAsync<T>(string statement, QueryOptions? options = null)
    {
        CheckIfDisposed();
        ThrowIfBootStrapFailed();

        return _queryClient.QueryAsync<T>(statement, options!);
    }

    public async Task<ISearchResult> SearchQueryAsync(string indexName, ISearchQuery query, SearchOptions? options = null)
    {
        CheckIfDisposed();
        ThrowIfBootStrapFailed();

        return await _searchClient.QueryAsync(indexName, query, options).ConfigureAwait(false);
    }

    public async Task WaitUntilReadyAsync(TimeSpan timeout, WaitUntilReadyOptions? options = null)
    {
        CheckIfDisposed();

        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new UnambiguousTimeoutException($"Timed out after {timeout}.");
        }

        var opts = options ?? new WaitUntilReadyOptions();
        var userToken = opts.CancellationTokenValue;

        // A caller token that has already fired aborts before any health check, matching the
        // loop-top check in the classic Cluster.WaitUntilReadyAsync.
        userToken.ThrowIfCancellationRequested();

        using var traceSpan = TraceSpan(WaitUntilReadySpanName, null);

        // Keep the timeout in its own source rather than using cts.CancelAfter: it lets the catch
        // below identify a timeout exactly instead of inferring it, and it routes the timer through
        // the injected TimeProvider so tests can drive the budget without the wall clock.
        using var timeoutCts = timeout != Timeout.InfiniteTimeSpan
            ? _timeProvider.CreateCancellationTokenSource(timeout)
            : new CancellationTokenSource();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(userToken, timeoutCts.Token);

        var request = new StellarRequest(_timeProvider)
        {
            Idempotent = true,
            Timeout = timeout,
            Token = cts.Token,
            Span = traceSpan,
        };

        // The last non-SERVING status seen, if any. The fabricated RpcException that drives the retry
        // is swallowed by the retry loop, so without this a server stuck in NOT_SERVING is reported as
        // a bare timeout with no hint of why. (RFC 77 defers the full lastException to CNG-4.)
        HealthCheckResponse.Types.ServingStatus? lastStatus = null;
        string TimeoutMessage() => lastStatus is null
            ? $"Timed out after {timeout}."
            : $"Timed out after {timeout}. The last health check reported serving status {lastStatus}.";

        try
        {
            await RetryHandler.RetryAsync(async () =>
            {
                // Pass the caller's token, not cts.Token: the timeout must surface via the gRPC
                // deadline as UnambiguousTimeoutException, not race the linked token into a
                // RequestCanceledException.
                var callOptions = new CallOptions(
                    headers: new Metadata(),
                    deadline: request.RemainingTimeout.FromNow(),
                    cancellationToken: userToken);

                var response = await HealthClient.CheckAsync(new HealthCheckRequest(), callOptions);

                if (response.Status != HealthCheckResponse.Types.ServingStatus.Serving)
                {
                    lastStatus = response.Status;
                    _logger.LogDebug(
                        "WaitUntilReady: couchbase2 health check reported serving status {status} after {attempts} attempt(s); retrying.",
                        response.Status, request.Attempts + 1);

                    throw new RpcException(new Status(StatusCode.Unavailable,
                        $"couchbase2 server reported serving status {response.Status}"));
                }

                return WaitUntilReadyResult.Instance;
            }, request).ConfigureAwait(false);
        }
        catch (Exception e) when (userToken.IsCancellationRequested && IsCancellationOutcome(e))
        {
            // Classic parity (Cluster/BucketBase.WaitUntilReadyAsync): when the caller's own token is
            // what fired, rethrow as OperationCanceledException — normal .NET cancellation semantics —
            // and let it win over a timeout raised in the same moment. Left alone, the same user action
            // would surface as a timeout (the retry loop's cancelled-token check) or as
            // RequestCanceledException (gRPC CANCELLED), depending on where the token landed.
            throw new OperationCanceledException(
                "WaitUntilReady was canceled by the CancellationToken supplied in the options.", e, userToken);
        }
        catch (UnambiguousTimeoutException e)
        {
            // The timeout is spotted in three places — the gRPC deadline, the retry loop's cancelled-token
            // check, and timeoutCts below — each with its own wording. Normalize the message so callers see
            // one, carrying the retry context forward.
            var timedOut = new UnambiguousTimeoutException(TimeoutMessage(), e) { Context = e.Context };
            timedOut.RetryReasons.AddRange(e.RetryReasons);
            throw timedOut;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new UnambiguousTimeoutException(TimeoutMessage());
        }
    }

    /// <summary>
    /// Whether <paramref name="e"/> is one of the outcomes the retry loop or gRPC produce for a
    /// cancelled token, as opposed to a genuine failure that happened to race the cancellation.
    /// </summary>
    private static bool IsCancellationOutcome(Exception e) =>
        e is OperationCanceledException or RequestCanceledException
            or UnambiguousTimeoutException or AmbiguousTimeoutException;

    private sealed class WaitUntilReadyResult : IServiceResult
    {
        public static readonly WaitUntilReadyResult Instance = new();
        public RetryReason RetryReason => RetryReason.NoRetry;
    }

    public CallOptions GrpcCallOptions() => new (headers: _metaData);

    public CallOptions GrpcCallOptions(CancellationToken cancellationToken) => new (headers: _metaData, cancellationToken: cancellationToken);

    public CallOptions GrpcCallOptions(TimeSpan? timeout, CancellationToken cancellationToken) =>
        new (headers: _metaData, deadline: timeout.FromNow(), cancellationToken: cancellationToken);

    private IRequestSpan TraceSpan(string attr, IRequestSpan? parentSpan) =>
        this.RequestTracer.RequestSpan(attr, parentSpan);

    /// <summary>
    /// Starts the span of a management operation, as RFC 77 requires for couchbase2.
    /// </summary>
    /// <param name="spanName">The RFC 67 span name, for example "manager_buckets_create_bucket".</param>
    /// <param name="service">The RFC 67 service: "query", "search" or "management".</param>
    /// <param name="protostellarOperation">The Protostellar RPC name, for example "CreateBucket".
    /// Null for a composite operation (WatchIndexes), which has no db.operation.</param>
    /// <param name="parentSpan">The parent span from the options, if any.</param>
    internal IRequestSpan ManagerSpan(string spanName, string service, string? protostellarOperation,
        IRequestSpan? parentSpan)
    {
        var span = RequestTracer.RequestSpan(spanName, parentSpan);
        if (span.CanWrite)
        {
            span.SetAttribute(OuterRequestSpans.Attributes.System.Key, OuterRequestSpans.Attributes.System.Value);
            span.SetAttribute(OuterRequestSpans.Attributes.Service, service);
            if (protostellarOperation is not null)
            {
                span.SetAttribute(OuterRequestSpans.Attributes.Operation, protostellarOperation);
            }
        }

        return span;
    }

    #region Bootstrapping/start up error propagation

    public Task BootStrapAsync(CancellationToken cancellationToken = default) =>
        throw ThrowHelper.ThrowFeatureNotAvailableException("BootStrap", "Protostellar");

    public bool IsBootstrapped => _deferredExceptions.Count == 0;

    public List<Exception> DeferredExceptions => _deferredExceptions;


    /// <summary>
    /// Throw an exception if the bucket is not bootstrapped successfully.
    /// </summary>
    internal void ThrowIfBootStrapFailed()
    {
        if (!IsBootstrapped)
        {
            ThrowBootStrapFailed();
        }
    }

    /// <summary>
    /// Throw am AggregateException with deferred bootstrap exceptions.
    /// </summary>
    /// <remarks>
    /// This is a separate method from <see cref="ThrowIfBootStrapFailed"/> to allow that method to
    /// be inlined for the fast, common path where there the bucket is bootstrapped.
    /// </remarks>
    private void ThrowBootStrapFailed()
    {
        throw new AggregateException($"Bootstrapping for the cluster as failed.", DeferredExceptions);
    }

    #endregion

    /// <summary>
    /// Updates the authenticator used by this cluster.
    /// </summary>
    /// <param name="authenticator">The new authenticator to use.</param>
    public void Authenticator(IAuthenticator authenticator)
    {
        if (authenticator == null) throw new ArgumentNullException(nameof(authenticator));

        _clusterOptions.Authenticator = authenticator;

        var newMetaData = new Metadata();
        authenticator.AuthenticateGrpcMetadata(newMetaData);

        // Update the metadata instance used for all subsequent gRPC calls
        _metaData = newMetaData;
    }

    /// <inheritdoc />
    void IClusterExtended.RemoveBucket(string bucketName)
    {
        _buckets.TryRemove(bucketName, out _);
    }

    /// <inheritdoc />
    bool IClusterExtended.BucketExists(string bucketName)
    {
        return _buckets.TryGetValue(bucketName, out _);
    }

    /// <summary>
    /// Minimal <see cref="IServiceProvider"/> that exposes the services already
    /// held by <see cref="StellarCluster"/> through the standard
    /// <see cref="ICluster.ClusterServices"/> contract.
    /// </summary>
    private sealed class StellarServiceProvider : IServiceProvider
    {
        private readonly StellarCluster _cluster;

        public StellarServiceProvider(StellarCluster cluster) => _cluster = cluster;

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IRequestTracer))
                return _cluster.RequestTracer;
            if (serviceType == typeof(ITypeTranscoder))
                return _cluster.TypeTranscoder;
            if (serviceType == typeof(ITypeSerializer))
                return _cluster.TypeSerializer;
            if (serviceType == typeof(Redactor) || serviceType == typeof(IRedactor))
                return _cluster._redactor;
            if (serviceType == typeof(ILoggerFactory))
                return _cluster._clusterOptions.Logging;

            return null;
        }
    }
}
#endif
