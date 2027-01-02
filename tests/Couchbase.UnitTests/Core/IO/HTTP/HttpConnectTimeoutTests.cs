#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.Query;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Retry.Query;
using Couchbase.Core.Retry.Search;
using Couchbase.Management.Query;
using Couchbase.Query;
using Couchbase.Query.Conversational;
using Couchbase.Search;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.HTTP;

/// <summary>
/// Query, Search and Analytics send a request to another node when the HTTP handler does not set up a
/// new connection within <see cref="ClusterOptions.HttpConnectTimeout"/>. Every other cancel stays a timeout.
/// </summary>
public class HttpConnectTimeoutTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly Uri NodeA = new("http://a:8093/");
    private static readonly Uri NodeB = new("http://b:8093/");

    #region Callers with no retry logic, refused connect

    [Fact]
    public async Task Query_NoRetryLogic_RefusedConnect_Throws()
    {
        var client = CreateQueryClient(new HangingHandler((_, _) => ThrowConnectionRefused()), Provider());
        client.TimeProvider = new FakeTimeProvider();

        var ex = await Assert.ThrowsAsync<RequestCanceledException>(() =>
            client.QueryAsync<dynamic>("SELECT 1", new QueryOptions()).WaitAsync(Deadline));

        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    [Fact]
    public async Task Analytics_NoRetryLogic_RefusedConnect_Throws()
    {
        var client = CreateAnalyticsClient(new HangingHandler((_, _) => ThrowConnectionRefused()));
        client.TimeProvider = new FakeTimeProvider();

        var ex = await Assert.ThrowsAsync<RequestCanceledException>(() =>
            client.QueryAsync<dynamic>("SELECT 1", new AnalyticsOptions()).WaitAsync(Deadline));

        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    [Fact]
    public async Task QueryIndexManager_GetAllIndexes_RefusedConnect_Throws()
    {
        var client = CreateQueryClient(new HangingHandler((_, _) => ThrowConnectionRefused()), Provider());
        client.TimeProvider = new FakeTimeProvider();
        var manager = new QueryIndexManager(client, new Mock<ILogger<QueryIndexManager>>().Object,
            new Redactor(RedactionLevel.None));

        var ex = await Assert.ThrowsAsync<RequestCanceledException>(() =>
            manager.GetAllIndexesAsync("default").WaitAsync(Deadline));

        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    #endregion

#if NETCOREAPP3_1_OR_GREATER

    #region Connect timeout with a live attempt token

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_ConnectTimeout_RetriesOnAnotherNode(bool readOnly)
    {
        var handler = new HangingHandler((_, _) => ThrowConnectTimeout());
        var client = CreateQueryClient(handler, Provider());
        var options = new QueryOptions().Readonly(readOnly);
        var request = new QueryRequest { Options = options };
        using var attempt = new CancellationTokenSource();

        using var result = await client.QueryAsync<dynamic>("SELECT 1", options, request, attempt.Token)
            .WaitAsync(Deadline);

        Assert.Equal(RetryReason.ServiceNotAvailable, result.RetryReason);
        Assert.Equal(new[] { NodeA }, request.ExcludedNodes);
        AssertNamesConnectTimeout(result);
    }

    [Fact]
    public async Task Query_TargetNodeConnectTimeout_RetriesOnTheSameNode()
    {
        var handler = new HangingHandler((_, _) => ThrowConnectTimeout());
        var provider = Provider();
        provider.Setup(p => p.GetQueryNode("uuid-a")).Returns(Node(NodeA));
        var client = CreateQueryClient(handler, provider);
        var options = new QueryOptions
        {
            Conversational = new ConversationalRequest(ConversationalOperation.Ask, "chat-1", "uuid-a")
        };
        var request = new QueryRequest { Options = options };
        using var attempt = new CancellationTokenSource();

        using var result = await client.QueryAsync<dynamic>("USING AI hello", options, request, attempt.Token)
            .WaitAsync(Deadline);

        Assert.Equal(RetryReason.ServiceNotAvailable, result.RetryReason);
        Assert.Null(request.ExcludedNodes);
        Assert.Equal(new Uri?[] { NodeA }, handler.Uris);
        AssertNamesConnectTimeout(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Analytics_ConnectTimeout_RetriesOnAnotherNode(bool readOnly)
    {
        var handler = new HangingHandler((_, _) => ThrowConnectTimeout());
        var client = CreateAnalyticsClient(handler);
        var options = new AnalyticsOptions().Readonly(readOnly).Timeout(TimeSpan.FromSeconds(75));
        var request = AnalyticsRequest.Create("SELECT 1", options);
        using var attempt = new CancellationTokenSource();

        using var result = await client.QueryAsync<dynamic>("SELECT 1", options, request, attempt.Token)
            .WaitAsync(Deadline);

        Assert.Equal(RetryReason.ServiceNotAvailable, result.RetryReason);
        Assert.Equal(new[] { NodeA }, request.ExcludedNodes);
        AssertNamesConnectTimeout(result);
    }

    [Fact]
    public async Task Search_ConnectTimeout_RetriesOnAnotherNode()
    {
        var handler = new HangingHandler((_, _) => ThrowConnectTimeout());
        var client = CreateSearchClient(handler);
        var request = new FtsSearchRequest { Index = "idx" };
        using var attempt = new CancellationTokenSource();

        var result = await client.QueryAsync("idx", request, null, null, attempt.Token).WaitAsync(Deadline);

        Assert.Equal(RetryReason.ServiceNotAvailable, result.RetryReason);
        Assert.Equal(new[] { NodeA }, request.ExcludedNodes);
        AssertNamesConnectTimeout(result);
    }

    #endregion

    #region Every other cancel stays a timeout

    public static TheoryData<string> OtherCancels => new()
    {
        "plain cancel",
        "inner exception is not a timeout",
        "deadline passed"
    };

    [Theory]
    [MemberData(nameof(OtherCancels))]
    public async Task Query_OtherCancel_IsATimeout(string cancel)
    {
        using var attempt = new CancellationTokenSource();
        var handler = new HangingHandler((_, _) => ThrowOtherCancel(cancel, attempt));
        var client = CreateQueryClient(handler, Provider());
        var options = new QueryOptions();
        var request = new QueryRequest { Options = options };

        var ex = await Assert.ThrowsAsync<AmbiguousTimeoutException>(() =>
            client.QueryAsync<dynamic>("SELECT 1", options, request, attempt.Token).WaitAsync(Deadline));

        AssertClientTimeout(ex, handler, request);
    }

    [Theory]
    [MemberData(nameof(OtherCancels))]
    public async Task Analytics_OtherCancel_IsATimeout(string cancel)
    {
        using var attempt = new CancellationTokenSource();
        var handler = new HangingHandler((_, _) => ThrowOtherCancel(cancel, attempt));
        var client = CreateAnalyticsClient(handler);
        var options = new AnalyticsOptions().Timeout(TimeSpan.FromSeconds(75));
        var request = AnalyticsRequest.Create("SELECT 1", options);

        var ex = await Assert.ThrowsAsync<AmbiguousTimeoutException>(() =>
            client.QueryAsync<dynamic>("SELECT 1", options, request, attempt.Token).WaitAsync(Deadline));

        AssertClientTimeout(ex, handler, request);
    }

    [Theory]
    [MemberData(nameof(OtherCancels))]
    public async Task Search_OtherCancel_IsATimeout(string cancel)
    {
        using var attempt = new CancellationTokenSource();
        var handler = new HangingHandler((_, _) => ThrowOtherCancel(cancel, attempt));
        var client = CreateSearchClient(handler);
        var request = new FtsSearchRequest { Index = "idx" };

        var ex = await Assert.ThrowsAsync<AmbiguousTimeoutException>(() =>
            client.QueryAsync("idx", request, null, null, attempt.Token).WaitAsync(Deadline));

        AssertClientTimeout(ex, handler, request);
    }

    [Fact]
    public async Task Query_ConnectTimeoutAfterCallerCancel_IsATimeout()
    {
        using var caller = new CancellationTokenSource();
        var attemptToken = default(CancellationToken);
        var handler = new HangingHandler((_, _) =>
        {
            caller.Cancel();
            throw ConnectTimeoutShape(attemptToken);
        });
        var client = CreateQueryClient(handler, Provider());
        var options = new QueryOptions();
        var request = new QueryRequest
        {
            Options = options,
            Statement = "SELECT 1",
            Token = caller.Token,
            Timeout = TimeSpan.FromSeconds(75)
        };

        var ex = await Assert.ThrowsAsync<AmbiguousTimeoutException>(() =>
            CreateRetryOrchestrator(new FakeTimeProvider()).RetryAsync(token =>
            {
                attemptToken = token;
                return client.QueryAsync<dynamic>(request.Statement, options, request, token);
            }, request).WaitAsync(Deadline));

        AssertClientTimeout(ex, handler, request);
    }

    #endregion

    #region The send method

    [Fact]
    public async Task SendAsync_ConnectTimeoutShape_ThrowsHttpConnectTimeoutException()
    {
        using var client = CreateHttpClient((_, _) => ThrowConnectTimeout(), Timeout.InfiniteTimeSpan);
        using var attempt = new CancellationTokenSource();

        var ex = await Assert.ThrowsAsync<HttpConnectTimeoutException>(() => Send(client, attempt.Token));

        Assert.Contains(nameof(ClusterOptions.HttpConnectTimeout), ex.Message);
        Assert.IsType<System.TimeoutException>(Assert.IsType<TaskCanceledException>(ex.InnerException).InnerException);
    }

    public static TheoryData<string> SendCancels => new()
    {
        "plain cancel",
        "inner exception is not a timeout",
        "deadline passed",
        "finite HttpClient.Timeout"
    };

    [Theory]
    [MemberData(nameof(SendCancels))]
    public async Task SendAsync_OtherCancel_StaysACancel(string cancel)
    {
        using var attempt = new CancellationTokenSource();
        var timeout = Timeout.InfiniteTimeSpan;
        Func<int, CancellationToken, Task<HttpResponseMessage>?> respond = (_, _) => ThrowOtherCancel(cancel, attempt);
        if (cancel == "finite HttpClient.Timeout")
        {
            // The timer of HttpClient.Timeout never fires in this test, so HttpClient passes the shape through.
            timeout = TimeSpan.FromHours(1);
            respond = (_, _) => ThrowConnectTimeout();
        }

        using var client = CreateHttpClient(respond, timeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(client, attempt.Token));
    }

    // Real timer, as the runtime has no clock seam for its connect limit. The connect never completes.
    // Only the connect limit can end the test, so a slow runner delays the result but cannot change it.
    [Theory]
    [InlineData("1.1")]
    [InlineData("2.0")]
    public async Task SendAsync_RuntimeConnectTimeout_ThrowsHttpConnectTimeoutException(string version)
    {
        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(50),
            ConnectCallback = static async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                throw new InvalidOperationException("Not reached.");
            }
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Post, NodeA)
        {
            Content = new StringContent("{}"),
            Version = System.Version.Parse(version),
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        using var attempt = new CancellationTokenSource();

        await Assert.ThrowsAsync<HttpConnectTimeoutException>(() =>
            HttpServiceBase.SendAsync(client, request, HttpCompletionOption.ResponseContentRead, attempt.Token)
                .WaitAsync(TimeSpan.FromSeconds(60)));
    }

    #endregion

    #region Prepared statements, refused connect

    // A query that is not ad hoc sends PREPARE first. A failed connect there must exclude the node and give the
    // retry signal, as for an ad hoc query.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Query_NotAdHoc_RefusedConnectOnPrepare_RetriesOnAnotherNode(bool enhancedPreparedStatements)
    {
        var handler = new HangingHandler((_, _) => ThrowConnectionRefused());
        var client = CreateQueryClient(handler, Provider());
        client.EnhancedPreparedStatementsEnabled = enhancedPreparedStatements;
        var options = new QueryOptions().AdHoc(false);
        var request = new QueryRequest { Options = options };
        using var attempt = new CancellationTokenSource();

        using var result = await client.QueryAsync<dynamic>("SELECT 1", options, request, attempt.Token)
            .WaitAsync(Deadline);

        Assert.Equal(RetryReason.ServiceNotAvailable, result.RetryReason);
        Assert.Equal(new[] { NodeA }, request.ExcludedNodes);
        Assert.IsType<RequestCanceledException>(Assert.IsAssignableFrom<IServiceResultExceptionInfo>(result).NoRetryException);
    }

    #endregion

    #region End to end with the retry logic

    [Fact]
    public async Task Query_ConnectTimeoutOnNodeA_SucceedsOnNodeB()
    {
        var timeProvider = new FakeTimeProvider();
        var handler = new HangingHandler((call, _) => call == 1
            ? AdvanceThenThrowConnectTimeout(timeProvider)
            : Task.FromResult(SuccessResponse()));
        var client = CreateQueryClient(handler, ProviderAThenB());
        var options = new QueryOptions();
        var request = new QueryRequest
        {
            Options = options,
            Statement = "SELECT 1",
            Timeout = TimeSpan.FromSeconds(75)
        };

        using var result = await CreateRetryOrchestrator(timeProvider).RetryAsync(
            token => client.QueryAsync<dynamic>(request.Statement, options, request, token), request)
            .WaitAsync(Deadline);

        Assert.Equal(RetryReason.NoRetry, result.RetryReason);
        Assert.Equal(new Uri?[] { NodeA, NodeB }, handler.Uris);
        Assert.Equal(new[] { NodeA }, request.ExcludedNodes);
        Assert.Equal(1u, request.Attempts);
    }

    [Fact]
    public async Task Query_EveryNodeTimesOutOnConnect_DeadlinePassesDuringAConnect()
    {
        // With a 25 s timeout and a 10 s connect limit, the third connect is still waiting at the deadline,
        // which cancels the attempt token like the handler would.
        var timeProvider = new FakeTimeProvider();
        var handler = new HangingHandler((_, token) =>
        {
            timeProvider.Advance(ConnectTimeout);
            token.ThrowIfCancellationRequested();
            return ThrowConnectTimeout();
        });
        var client = CreateQueryClient(handler, ProviderAThenB());
        var options = new QueryOptions();
        var request = new QueryRequest
        {
            Options = options,
            Statement = "SELECT 1",
            Timeout = TimeSpan.FromSeconds(25)
        };

        var ex = await Assert.ThrowsAsync<AmbiguousTimeoutException>(() =>
            CreateRetryOrchestrator(timeProvider).RetryAsync(
                token => client.QueryAsync<dynamic>(request.Statement, options, request, token), request)
                .WaitAsync(Deadline));

        // The client throws this exception for the cancelled attempt, and the retry logic adds the reasons of
        // the two failed attempts.
        Assert.Equal("The query was timed out via the Token.", ex.Message);
        Assert.IsType<TaskCanceledException>(ex.InnerException);
        Assert.Equal(new[] { RetryReason.ServiceNotAvailable, RetryReason.ServiceNotAvailable }, ex.RetryReasons);
        Assert.IsType<QueryErrorContext>(ex.Context);
        Assert.Equal(3, handler.Tokens.Count);
        Assert.Equal(new[] { RetryReason.ServiceNotAvailable, RetryReason.ServiceNotAvailable }, request.RetryReasons);
    }

    [Fact]
    public async Task Analytics_DeadlinePassesDuringARetriedConnect_CarriesTheRetryReasons()
    {
        var timeProvider = new FakeTimeProvider();
        var handler = new HangingHandler((_, token) => AdvanceThenThrowConnectTimeoutOrCancel(timeProvider, token));
        var client = CreateAnalyticsClient(handler);
        var options = new AnalyticsOptions().Timeout(TimeSpan.FromSeconds(15));
        var request = AnalyticsRequest.Create("SELECT 1", options);

        var ex = await Assert.ThrowsAsync<AmbiguousTimeoutException>(() =>
            CreateRetryOrchestrator(timeProvider).RetryAsync(
                token => client.QueryAsync<dynamic>("SELECT 1", options, request, token), request)
                .WaitAsync(Deadline));

        Assert.Equal("The query was timed out via the Token.", ex.Message);
        Assert.Equal(new[] { RetryReason.ServiceNotAvailable }, ex.RetryReasons);
    }

    [Fact]
    public async Task Search_DeadlinePassesDuringARetriedConnect_CarriesTheRetryReasons()
    {
        var timeProvider = new FakeTimeProvider();
        var handler = new HangingHandler((_, token) => AdvanceThenThrowConnectTimeoutOrCancel(timeProvider, token));
        var client = CreateSearchClient(handler);
        var request = new FtsSearchRequest { Index = "idx", Timeout = TimeSpan.FromSeconds(15) };

        var ex = await Assert.ThrowsAsync<AmbiguousTimeoutException>(() =>
            CreateRetryOrchestrator(timeProvider).RetryAsync(
                token => client.QueryAsync("idx", request, null, null, token), request)
                .WaitAsync(Deadline));

        Assert.Equal("The query was timed out via the Token.", ex.Message);
        Assert.Equal(new[] { RetryReason.ServiceNotAvailable }, ex.RetryReasons);
    }

    [Fact]
    public async Task Query_EveryNodeTimesOutOnConnect_DeadlinePassesBetweenAttempts()
    {
        var timeProvider = new FakeTimeProvider();
        var handler = new HangingHandler((_, _) => AdvanceThenThrowConnectTimeout(timeProvider));
        var client = CreateQueryClient(handler, ProviderAThenB());
        var options = new QueryOptions();
        var request = new QueryRequest
        {
            Options = options,
            Statement = "SELECT 1",
            Timeout = TimeSpan.FromSeconds(10.5)
        };
        var orchestrator = CreateRetryOrchestrator(timeProvider);
        orchestrator.Delay = (_, _) =>
        {
            timeProvider.Advance(TimeSpan.FromSeconds(1));
            return Task.CompletedTask;
        };

        var ex = await Assert.ThrowsAsync<AmbiguousTimeoutException>(() =>
            orchestrator.RetryAsync(
                token => client.QueryAsync<dynamic>(request.Statement, options, request, token), request)
                .WaitAsync(Deadline));

        // The retry logic throws this exception at the top of its loop, so the error that names the
        // connect limit is not in it.
        Assert.Equal("The request has timed out.", ex.Message);
        Assert.Null(ex.InnerException);
        Assert.Equal(new[] { RetryReason.ServiceNotAvailable }, ex.RetryReasons);
        Assert.Single(handler.Tokens);
    }

    [Fact]
    public async Task Query_EveryNodeTimesOutOnConnect_ShortLimit_EndsAtTheRetryCap()
    {
        var timeProvider = new FakeTimeProvider();
        var start = timeProvider.GetUtcNow();
        var handler = new HangingHandler((_, token) =>
        {
            timeProvider.Advance(TimeSpan.FromSeconds(2));
            token.ThrowIfCancellationRequested();
            return ThrowConnectTimeout();
        });
        var client = CreateQueryClient(handler, ProviderAThenB());
        var options = new QueryOptions();
        var request = new QueryRequest
        {
            Options = options,
            Statement = "SELECT 1",
            Timeout = TimeSpan.FromSeconds(75)
        };
        var orchestrator = CreateRetryOrchestrator(timeProvider);
        orchestrator.Delay = (delay, _) =>
        {
            timeProvider.Advance(delay);
            return Task.CompletedTask;
        };

        var ex = await Assert.ThrowsAsync<AmbiguousTimeoutException>(() =>
            orchestrator.RetryAsync(
                token => client.QueryAsync<dynamic>(request.Statement, options, request, token), request)
                .WaitAsync(Deadline));

        // The retry logic stops after 10 attempts, long before the 75 s timeout. That is 10 connects of
        // 2 s plus the default backoff of 1, 3, 7, 15, 31, 63, 127, 255, 500 and 500 ms.
        Assert.Equal(TimeSpan.FromMilliseconds(21_502), timeProvider.GetUtcNow() - start);
        Assert.Equal(10, handler.Tokens.Count);
        Assert.Equal(10u, request.Attempts);
        Assert.Equal("The request has timed out.", ex.Message);
        Assert.Equal(Enumerable.Repeat(RetryReason.ServiceNotAvailable, 10), ex.RetryReasons);
        var inner = Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Equal("Too many retries: 10.", inner.Message);
    }

    #endregion

    #region Callers with no retry logic

    [Fact]
    public async Task Query_NoRetryLogic_ConnectTimeout_Throws()
    {
        var client = CreateQueryClient(new HangingHandler((_, _) => ThrowConnectTimeout()), Provider());
        client.TimeProvider = new FakeTimeProvider();

        var ex = await Assert.ThrowsAsync<RequestCanceledException>(() =>
            client.QueryAsync<dynamic>("SELECT 1", new QueryOptions()).WaitAsync(Deadline));

        AssertNamesConnectTimeout(ex);
    }

    [Fact]
    public async Task Analytics_NoRetryLogic_ConnectTimeout_Throws()
    {
        var client = CreateAnalyticsClient(new HangingHandler((_, _) => ThrowConnectTimeout()));
        client.TimeProvider = new FakeTimeProvider();

        var ex = await Assert.ThrowsAsync<RequestCanceledException>(() =>
            client.QueryAsync<dynamic>("SELECT 1", new AnalyticsOptions()).WaitAsync(Deadline));

        AssertNamesConnectTimeout(ex);
    }

    [Fact]
    public async Task QueryIndexManager_GetAllIndexes_ConnectTimeout_Throws()
    {
        var client = CreateQueryClient(new HangingHandler((_, _) => ThrowConnectTimeout()), Provider());
        client.TimeProvider = new FakeTimeProvider();
        var manager = new QueryIndexManager(client, new Mock<ILogger<QueryIndexManager>>().Object,
            new Redactor(RedactionLevel.None));

        var ex = await Assert.ThrowsAsync<RequestCanceledException>(() =>
            manager.GetAllIndexesAsync("default").WaitAsync(Deadline));

        AssertNamesConnectTimeout(ex);
    }

    #endregion

#else

    [Fact]
    public async Task SendAsync_NoConnectLimitOnThisTarget_ConnectTimeoutShapeStaysACancel()
    {
        using var client = new HttpClient(new HangingHandler((_, _) =>
            throw new TaskCanceledException("canceled", new System.TimeoutException())))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        using var attempt = new CancellationTokenSource();

        // HttpClient on .NET Framework replaces the cancel of the handler with its own, so only the type is checked.
        await Assert.ThrowsAsync<TaskCanceledException>(() => Send(client, attempt.Token));
    }

#endif

    #region Helpers

    private static Task<HttpResponseMessage> Send(HttpClient client, CancellationToken attemptToken) =>
        HttpServiceBase.SendAsync(client, new HttpRequestMessage(HttpMethod.Post, NodeA),
            HttpCompletionOption.ResponseContentRead, attemptToken).WaitAsync(Deadline, CancellationToken.None);

    private static Task<HttpResponseMessage> ThrowConnectionRefused() =>
        throw new HttpRequestException("Connection refused", new SocketException((int)SocketError.ConnectionRefused));

    private static IClusterNode Node(Uri uri)
    {
        var node = new Mock<IClusterNode>();
        node.Setup(n => n.NodeUuid).Returns(uri.Host);
        node.Setup(n => n.QueryUri).Returns(uri);
        node.Setup(n => n.AnalyticsUri).Returns(uri);
        node.Setup(n => n.SearchUri).Returns(uri);
        node.Setup(n => n.NodesAdapter).Returns(new NodeAdapter { CanonicalHostname = uri.Host });
        return node.Object;
    }

    private static Mock<IServiceUriProvider> Provider()
    {
        var node = Node(NodeA);
        var provider = new Mock<IServiceUriProvider>();
        provider.Setup(p => p.GetRandomQueryNode(It.IsAny<IList<Uri>?>())).Returns(node);
        provider.Setup(p => p.GetRandomAnalyticsNode(It.IsAny<IList<Uri>?>())).Returns(node);
        provider.Setup(p => p.GetRandomSearchNode(It.IsAny<IList<Uri>?>())).Returns(node);
        return provider;
    }

    private static QueryClient CreateQueryClient(HangingHandler handler, Mock<IServiceUriProvider> provider) =>
        new(new RecordingHttpClientFactory(handler), provider.Object, DefaultSerializer.Instance,
            NullFallbackTypeSerializerProvider.Instance, new Mock<ILogger<QueryClient>>().Object,
            NoopRequestTracer.Instance, TestRedactor.None);

    private static AnalyticsClient CreateAnalyticsClient(HangingHandler handler) =>
        new(new RecordingHttpClientFactory(handler), Provider().Object, DefaultSerializer.Instance,
            new Mock<ILogger<AnalyticsClient>>().Object, NoopRequestTracer.Instance, TestRedactor.None);

    private static SearchClient CreateSearchClient(HangingHandler handler) =>
        new(new RecordingHttpClientFactory(handler), Provider().Object, new Mock<ILogger<SearchClient>>().Object,
            NoopRequestTracer.Instance, TestRedactor.None);

#if NETCOREAPP3_1_OR_GREATER
    private static HttpClient CreateHttpClient(Func<int, CancellationToken, Task<HttpResponseMessage>?> respond,
        TimeSpan timeout) =>
        new(new HangingHandler(respond)) { Timeout = timeout };

    // The shape the HTTP handler throws when a connect passes its limit.
    private static TaskCanceledException ConnectTimeoutShape(CancellationToken token = default) =>
        new("The operation was canceled.",
            new System.TimeoutException("A connection could not be established within the configured ConnectTimeout."),
            token);

    private static Task<HttpResponseMessage> ThrowConnectTimeout() => throw ConnectTimeoutShape();

    private static Task<HttpResponseMessage> AdvanceThenThrowConnectTimeout(FakeTimeProvider timeProvider)
    {
        timeProvider.Advance(ConnectTimeout);
        throw ConnectTimeoutShape();
    }

    // A connect of 10 s. When the deadline passes during it, the attempt ends with a plain cancel.
    private static Task<HttpResponseMessage> AdvanceThenThrowConnectTimeoutOrCancel(FakeTimeProvider timeProvider,
        CancellationToken token)
    {
        timeProvider.Advance(ConnectTimeout);
        token.ThrowIfCancellationRequested();
        throw ConnectTimeoutShape(CancellationToken.None);
    }

    private static Task<HttpResponseMessage> ThrowOtherCancel(string cancel, CancellationTokenSource attempt)
    {
        switch (cancel)
        {
            case "plain cancel":
                throw new TaskCanceledException();
            case "inner exception is not a timeout":
                throw new TaskCanceledException("The operation was canceled.", new IOException("reset"));
            default:
                // The connect limit and the deadline pass together. The cancel carries the attempt token,
                // so HttpClient passes the connect timeout shape through unchanged.
                attempt.Cancel();
                throw ConnectTimeoutShape(attempt.Token);
        }
    }

    private static HttpResponseMessage SuccessResponse() =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"requestID":"r-1","status":"success","results":[]}""")
        };

    private static void AssertNamesConnectTimeout(IServiceResult result) =>
        AssertNamesConnectTimeout(((IServiceResultExceptionInfo)result).NoRetryException);

    private static void AssertNamesConnectTimeout(Exception? ex)
    {
        var canceled = Assert.IsType<RequestCanceledException>(ex);
        Assert.Equal("The query was canceled.", canceled.Message);
        var connectTimeout = Assert.IsType<HttpConnectTimeoutException>(canceled.InnerException);
        Assert.Contains(nameof(ClusterOptions.HttpConnectTimeout), connectTimeout.Message);
        var cancel = Assert.IsType<TaskCanceledException>(connectTimeout.InnerException);
        Assert.IsType<System.TimeoutException>(cancel.InnerException);
    }

    private static void AssertClientTimeout(Couchbase.Core.Exceptions.TimeoutException ex, HangingHandler handler,
        RequestBase request)
    {
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
        Assert.Single(handler.Tokens);
        Assert.Null(request.ExcludedNodes);
    }

    private static RetryOrchestrator CreateRetryOrchestrator(FakeTimeProvider timeProvider) =>
        new(timeProvider, new Mock<ILogger<RetryOrchestrator>>().Object, TestRedactor.None)
        {
            Delay = (_, _) => Task.CompletedTask
        };

    // Like the cluster, gives node A until it is excluded, then node B, and falls back to any node when
    // both are excluded.
    private static Mock<IServiceUriProvider> ProviderAThenB()
    {
        var a = Node(NodeA);
        var b = Node(NodeB);
        var provider = new Mock<IServiceUriProvider>();
        provider.Setup(p => p.GetRandomQueryNode(It.IsAny<IList<Uri>?>()))
            .Returns<IList<Uri>?>(excluded => excluded?.Contains(NodeA) == true && !excluded.Contains(NodeB) ? b : a);
        return provider;
    }
#endif

    #endregion
}
