#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.Analytics;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Retry.Query;
using Couchbase.Management.Buckets;
using Couchbase.Management.Eventing;
using Couchbase.Management.Query;
using Couchbase.Management.Users;
using Couchbase.Management.Views;
using Couchbase.Query;
using Couchbase.UnitTests.Helpers;
using Couchbase.Views;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.Diagnostics.PeriodicStats;

#pragma warning disable CS0618 // The view service is deprecated, but its errors still count.

/// <summary>
/// RFC 0087 "Periodic stats", for the HTTP errors that the retry orchestrator does not see: management requests,
/// which do not go through it, and errors that arrive while the application reads the rows.
/// </summary>
public class HttpErrorCountTests
{
    // Only bounds a test that hangs.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(10);

    private const string Rows = "{\"requestID\":\"a\",\"results\":[{\"a\":1},{\"a\":2}],";
    private readonly PeriodicStatsCollector _collector = new(new FakeTimeProvider());
    private readonly Redactor _redactor = new(RedactionLevel.None);
    private readonly Handler _handler = new();
    private readonly MockHttpClientFactory _factory;
    private readonly IServiceUriProvider _uris;

    public HttpErrorCountTests()
    {
        _factory = new MockHttpClientFactory(() => new HttpClient(_handler, disposeHandler: false)) { PeriodicStats = _collector };
        var node = new Mock<IClusterNode>();
        node.SetupGet(n => n.QueryUri).Returns(new Uri("http://localhost:8093/query"));
        node.SetupGet(n => n.AnalyticsUri).Returns(new Uri("http://localhost:8095/analytics"));
        node.SetupGet(n => n.ManagementUri).Returns(new Uri("http://localhost:8091"));
        node.SetupGet(n => n.ViewsUri).Returns(new Uri("http://localhost:8092"));
        node.SetupGet(n => n.EventingUri).Returns(new Uri("http://localhost:8096"));
        node.SetupGet(n => n.NodesAdapter).Returns(new Couchbase.Core.Configuration.Server.NodeAdapter());
        var uris = new Mock<IServiceUriProvider> { DefaultValue = DefaultValue.Mock };
        uris.Setup(u => u.GetRandomQueryNode(It.IsAny<IList<Uri>>())).Returns(node.Object);
        uris.Setup(u => u.GetRandomAnalyticsNode(It.IsAny<IList<Uri>>())).Returns(node.Object);
        uris.Setup(u => u.GetRandomManagementNode()).Returns(node.Object);
        uris.Setup(u => u.GetRandomManagementUri()).Returns(new Uri("http://localhost:8091"));
        uris.Setup(u => u.GetRandomViewsUri(It.IsAny<string>())).Returns(new Uri("http://localhost:8092"));
        uris.Setup(u => u.GetRandomEventingUri()).Returns(new Uri("http://localhost:8096"));
        uris.Setup(u => u.GetRandomEventingNode()).Returns(node.Object);
        _uris = uris.Object;
    }

    #region Management

    [Fact]
    public async Task ManagementRequestFails_IsOneErrorWithItsName()
    {
        _handler.Reply(HttpStatusCode.BadRequest, "Bucket with given name already exists");

        await Assert.ThrowsAsync<BucketExistsException>(() =>
            Buckets().CreateBucketAsync(new BucketSettings { Name = "b", RamQuotaMB = 100 }));

        Assert.Equal([(StatsService.Management, "BucketExists", 1L)], Errors());
    }

    [Fact]
    public async Task ManagementRequestSucceeds_IsNoError()
    {
        _handler.Reply(HttpStatusCode.OK, "[]");

        await Buckets().GetAllBucketsAsync();

        Assert.Empty(Errors());
    }

    [Fact]
    public async Task EventingRequestFails_IsAnEventingError()
    {
        _handler.Fail(new HttpRequestException("down"));

        await Assert.ThrowsAnyAsync<Exception>(() => Eventing().GetAllFunctionsAsync());

        Assert.Equal([(StatsService.Eventing, "HttpRequest", 1L)], Errors());
    }

    // The timeout of the SDK and a cancel by the application both come as a TaskCanceledException.
    [Theory]
    [InlineData(false, true, "UnambiguousTimeout")]
    [InlineData(false, false, "AmbiguousTimeout")]
    [InlineData(true, true, "RequestCanceled")]
    [InlineData(true, false, "RequestCanceled")]
    public async Task ManagementRequestIsCanceled_CountsATimeoutApartFromACancel(bool callerCancels, bool readOnly, string expected)
    {
        _handler.Hang();
        var token = new CancellationToken(canceled: callerCancels);
        var users = new UserManager(_uris, _factory, NullLogger<UserManager>.Instance, _redactor, NoopRequestTracer.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readOnly
            ? users.GetUserAsync("u", new GetUserOptions().Timeout(TimeSpan.Zero).CancellationToken(token))
            : users.DropUserAsync("u", new DropUserOptions().Timeout(TimeSpan.Zero).CancellationToken(token))).WaitAsync(Backstop);

        Assert.Equal([(StatsService.Management, expected, 1L)], Errors());
    }

    [Theory]
    [InlineData(false, true, "UnambiguousTimeout")]
    [InlineData(false, false, "AmbiguousTimeout")]
    [InlineData(true, true, "RequestCanceled")]
    public async Task EventingRequestIsCanceled_CountsATimeoutApartFromACancel(bool callerCancels, bool readOnly, string expected)
    {
        _handler.Hang();
        var token = new CancellationToken(canceled: callerCancels);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readOnly
            ? Eventing().GetAllFunctionsAsync(new GetAllFunctionOptions { Timeout = TimeSpan.Zero, Token = token })
            : Eventing().PauseFunctionAsync("f", new PauseFunctionOptions { Timeout = TimeSpan.Zero, Token = token })).WaitAsync(Backstop);

        Assert.Equal([(StatsService.Eventing, expected, 1L)], Errors());
    }

    // Publish first gets the document, which counts its own error.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishDesignDocument_CountsTheFailedRequestOnce(bool getSucceeds)
    {
        if (getSucceeds)
        {
            _handler.Reply(HttpStatusCode.OK, "{\"views\":{}}");
        }

        _handler.Fail(new HttpRequestException("down"));
        var manager = new ViewIndexManager("default", _uris, _factory, NullLogger<ViewIndexManager>.Instance, _redactor);

        await Assert.ThrowsAnyAsync<Exception>(() => manager.PublishDesignDocumentAsync("doc"));

        Assert.Equal([(StatsService.Views, "HttpRequest", 1L)], Errors());
        Assert.Equal(getSucceeds ? 2 : 1, _handler.Sent);
    }

    // Index management sends with the query client, without the retry orchestrator.
    [Fact]
    public async Task QueryIndexRequestFails_IsAQueryError()
    {
        _handler.Fail(new HttpRequestException("down"));
        var manager = new QueryIndexManager(Query(), NullLogger<QueryIndexManager>.Instance, _redactor);

        await Assert.ThrowsAsync<RequestCanceledException>(() => manager.CreateIndexAsync("default", "i", ["f"]));

        Assert.Equal([(StatsService.Query, "RequestCanceled", 1L)], Errors());
    }

    #endregion

    #region Query and analytics clients

    [Fact]
    public async Task QueryThroughTheOrchestrator_IsNotCountedByTheClient()
    {
        _handler.Fail(new HttpRequestException("down"));

        await Assert.ThrowsAsync<RequestCanceledException>(() =>
            Query().QueryAsync<object>("SELECT 1", new QueryOptions(), new QueryRequest()));

        Assert.Empty(Errors());
    }

    // The client gives back a result to retry, and index management has nothing that retries it.
    [Fact]
    public async Task RetryableFailureWithoutTheOrchestrator_IsOneError()
    {
        var error = "{\"requestID\":\"a\",\"errors\":[{\"code\":5000,\"msg\":\"x\",\"retry\":true}],\"status\":\"fatal\"}";
        _handler.Reply(HttpStatusCode.InternalServerError, error);
        _handler.Reply(HttpStatusCode.InternalServerError, error);

        using var counted = await Query().QueryAsync<object>("SELECT 1", new QueryOptions());
        using var notCounted = await Query().QueryAsync<object>("SELECT 1", new QueryOptions(), new QueryRequest());

        Assert.Single(Errors());
        Assert.Equal(1L, Errors().Single().Count);
    }

    // The query fails at once, and index management has nothing that retries it.
    [Fact]
    public async Task AnalyticsErrorWithHttp200AndNoRowsWithoutTheOrchestrator_IsOneError()
    {
        const string error = "{\"requestID\":\"a\",\"errors\":[{\"code\":24000,\"msg\":\"x\"}],\"status\":\"fatal\"}";
        _handler.Reply(HttpStatusCode.OK, error);
        _handler.Reply(HttpStatusCode.OK, error);

        await Assert.ThrowsAsync<ParsingFailureException>(() =>
            Analytics().QueryAsync<object>("SELECT 1", AnalyticsOptions()));
        await Assert.ThrowsAsync<ParsingFailureException>(() =>
            Analytics().QueryAsync<object>("SELECT 1", AnalyticsOptions(), AnalyticsRequest()));

        Assert.Equal([(StatsService.Analytics, "ParsingFailure", 1L)], Errors());
    }

    #endregion

    #region Rows

    [Fact]
    public async Task QueryErrorAfterTheRows_IsOneError()
    {
        _handler.Reply(HttpStatusCode.OK, Rows + "\"errors\":[{\"code\":1080,\"msg\":\"Timeout\"}],\"status\":\"timeout\"}");

        using var result = await Query().QueryAsync<object>("SELECT 1", new QueryOptions(), new QueryRequest());
        Assert.Empty(Errors());
        var thrown = await Assert.ThrowsAnyAsync<CouchbaseException>(() => Read(result));

        Assert.Equal([(StatsService.Query, PeriodicStatsCollector.ErrorName(StatsService.Query, thrown.GetType())!, 1L)], Errors());
    }

    [Fact]
    public async Task AnalyticsErrorAfterTheRows_IsOneError()
    {
        _handler.Reply(HttpStatusCode.OK, Rows + "\"errors\":[{\"code\":24000,\"msg\":\"x\"}],\"status\":\"fatal\"}");

        using var result = await Analytics().QueryAsync<object>("SELECT 1", AnalyticsOptions(), AnalyticsRequest());
        Assert.Empty(Errors());
        await Assert.ThrowsAsync<ParsingFailureException>(() => Read(result));

        Assert.Equal([(StatsService.Analytics, "ParsingFailure", 1L)], Errors());
    }

    [Fact]
    public async Task ViewConnectionLostInTheRows_IsOneError()
    {
        _factory.DefaultCompletionOption = HttpCompletionOption.ResponseHeadersRead;
        _handler.Reply(new BrokenStream("{\"total_rows\":2,\"rows\":[{\"id\":\"1\",\"key\":1,\"value\":1},"));
        var client = new ViewClient(_factory, DefaultSerializer.Instance, NullLogger<ViewClient>.Instance, _redactor,
            NoopRequestTracer.Instance);

        using var result = await client.ExecuteAsync<object, object>(
            new ViewQuery("default", "doc", "view"));
        Assert.Empty(Errors());
        await Assert.ThrowsAsync<IOException>(() => Read(result));

        Assert.Equal([(StatsService.Views, "IO", 1L)], Errors());
    }

    [Fact]
    public async Task RowsReadToTheEndOrNotAtAll_IsNoError()
    {
        const string body = Rows + "\"status\":\"success\"}";
        _handler.Reply(HttpStatusCode.OK, body);
        _handler.Reply(HttpStatusCode.OK, body);
        _handler.Reply(HttpStatusCode.OK, body);

        using var all = await Query().QueryAsync<object>("SELECT 1", new QueryOptions(), new QueryRequest());
        Assert.Equal(2, await Read(all));

        using var first = await Query().QueryAsync<object>("SELECT 1", new QueryOptions(), new QueryRequest());
        await foreach (var _ in first)
        {
            break;
        }

        (await Query().QueryAsync<object>("SELECT 1", new QueryOptions(), new QueryRequest())).Dispose();

        Assert.Empty(Errors());
    }

    // Each read that waits uses the same pooled state machine again, so a row must not get the result of another.
    [Fact]
    public async Task RowsThatArriveOneByOne_AreReadInOrderAndTheErrorCounts()
    {
        const int count = 100;
        var read = new List<int>();
        var rows = new ErrorCountingEnumerator<int>(SlowRows(count), _factory, StatsService.Query);

        await Assert.ThrowsAsync<IOException>(async () =>
        {
            while (await rows.MoveNextAsync())
            {
                read.Add(rows.Current);
            }
        });

        Assert.Equal(Enumerable.Range(0, count), read);
        Assert.Equal([(StatsService.Query, "IO", 1L)], Errors());

        static async IAsyncEnumerator<int> SlowRows(int count)
        {
            for (var i = 0; i < count; i++)
            {
                await Task.Yield();
                yield return i;
            }

            await Task.Yield();
            throw new IOException("lost");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rows_AreWrappedOnlyWhenTheStatsAreOn(bool statsOn)
    {
        _factory.PeriodicStats = statsOn ? _collector : null;
        _handler.Reply(HttpStatusCode.OK, Rows + "\"status\":\"success\"}");
        var views = new ViewClient(_factory, DefaultSerializer.Instance, NullLogger<ViewClient>.Instance, _redactor,
            NoopRequestTracer.Instance);

        using var query = await Query().QueryAsync<object>("SELECT 1", new QueryOptions(), new QueryRequest());
        using var analytics = await Analytics().QueryAsync<object>("SELECT 1", AnalyticsOptions(), AnalyticsRequest());
        using var view = await views.ExecuteAsync<object, object>(new ViewQuery("default", "doc", "view"));

        Assert.Equal(statsOn, query.GetAsyncEnumerator() is ErrorCountingEnumerator<object>);
        Assert.Equal(statsOn, analytics.GetAsyncEnumerator() is ErrorCountingEnumerator<object>);
        Assert.Equal(statsOn, view.GetAsyncEnumerator() is ErrorCountingEnumerator<IViewRow<object, object>>);
    }

    // That is an error of the application.
    [Fact]
    public async Task RowsReadTwice_IsNoError()
    {
        _handler.Reply(HttpStatusCode.OK, Rows + "\"status\":\"success\"}");

        using var result = await Query().QueryAsync<object>("SELECT 1", new QueryOptions(), new QueryRequest());
        await Read(result);
        await Assert.ThrowsAsync<StreamAlreadyReadException>(() => Read(result));

        Assert.Empty(Errors());
    }

    #endregion

    private static IRequest AnalyticsRequest() => Couchbase.Analytics.AnalyticsRequest.Create("SELECT 1", AnalyticsOptions());

    private static AnalyticsOptions AnalyticsOptions() => new AnalyticsOptions().Timeout(TimeSpan.FromSeconds(75));

    private static async Task<int> Read<T>(IAsyncEnumerable<T> rows)
    {
        var count = 0;
        await foreach (var _ in rows)
        {
            count++;
        }

        return count;
    }

    private BucketManager Buckets() =>
        new(_uris, _factory, _redactor, NullLogger<BucketManager>.Instance, NoopRequestTracer.Instance);

    private EventingFunctionManager Eventing() =>
        new(new EventingFunctionService(_factory, _uris, NullLogger<EventingFunctionService>.Instance, _redactor),
            NullLogger<EventingFunctionManager>.Instance, _redactor, NoopRequestTracer.Instance, _uris);

    private QueryClient Query() => new(_factory, _uris, DefaultSerializer.Instance,
        NullFallbackTypeSerializerProvider.Instance, NullLogger<QueryClient>.Instance, NoopRequestTracer.Instance, _redactor);

    private AnalyticsClient Analytics() => new(_factory, _uris, DefaultSerializer.Instance,
        NullLogger<AnalyticsClient>.Instance, NoopRequestTracer.Instance, _redactor);

    private readonly List<(StatsService Service, string Name, long Count)> _errors = [];

    // Collect gives only what is new, so keep what it gave.
    private List<(StatsService Service, string Name, long Count)> Errors()
    {
        _errors.AddRange(_collector.Collect().Services.SelectMany(s => s.Errors.Select(e => (s.Service, e.Key, e.Value))));
        return _errors;
    }

    /// <summary>Gives the replies in order. The last one repeats.</summary>
    private sealed class Handler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _replies = new();

        private bool _hang;

        public int Sent { get; private set; }

        public void Reply(HttpStatusCode status, string body) =>
            _replies.Enqueue(() => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

        public void Reply(Stream body) =>
            _replies.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });

        public void Fail(Exception e) => _replies.Enqueue(() => throw e);

        /// <summary>
        /// Never replies, so a request ends only when its token is canceled. On .NET Framework a zero timeout cancels
        /// on a timer, after the request started.
        /// </summary>
        public void Hang() => _hang = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent++;
            if (_hang)
            {
                return HangAsync(cancellationToken);
            }

            try
            {
                return Task.FromResult((_replies.Count > 1 ? _replies.Dequeue() : _replies.Peek())());
            }
            catch (Exception e)
            {
                return Task.FromException<HttpResponseMessage>(e);
            }
        }

        private static async Task<HttpResponseMessage> HangAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Not reached.");
        }
    }

    /// <summary>Gives its text and then fails, as a connection that is lost.</summary>
    private sealed class BrokenStream(string text) : Stream
    {
        private readonly MemoryStream _inner = new(Encoding.UTF8.GetBytes(text));

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            return read > 0 ? read : throw new IOException("lost");
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
