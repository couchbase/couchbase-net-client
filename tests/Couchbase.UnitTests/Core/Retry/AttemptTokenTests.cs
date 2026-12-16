#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Serializers.SystemTextJson;
using Couchbase.Core.Retry;
using Couchbase.Core.Retry.Query;
using Couchbase.Core.Retry.Search;
using Couchbase.Query;
using Couchbase.Search;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.Retry
{
    /// <summary>
    /// Query, Analytics and Search requests end at the token that the retry logic gives each attempt,
    /// not at a timer of their own or at <see cref="HttpClient.Timeout"/>.
    /// </summary>
    public class AttemptTokenTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        private const string RetryableQueryError =
            """{"requestID":"r-1","errors":[{"code":5010,"msg":"Try again","retry":true}],"status":"fatal"}""";

        #region Each client

        [Fact]
        public async Task Query_EndsWhenAttemptTokenIsCancelled()
        {
            var handler = new HangingHandler();
            var factory = new RecordingHttpClientFactory(handler);
            var client = CreateQueryClient(factory, DefaultSerializer.Instance);
            using var attempt = new CancellationTokenSource();

            var query = client.QueryAsync<dynamic>("SELECT 1", new QueryOptions(), null, attempt.Token);
            await handler.Calls.WaitForAsync(1).WaitAsync(Deadline);

            Assert.False(handler.Tokens[0].IsCancellationRequested);
            attempt.Cancel();
            Assert.True(handler.Tokens[0].IsCancellationRequested);

            await Assert.ThrowsAsync<AmbiguousTimeoutException>(() => query.WaitAsync(Deadline));
            Assert.Equal(Timeout.InfiniteTimeSpan, Assert.Single(factory.Clients).Timeout);
        }

        [Fact]
        public async Task Analytics_EndsWhenAttemptTokenIsCancelled()
        {
            var handler = new HangingHandler();
            var factory = new RecordingHttpClientFactory(handler);
            var client = CreateAnalyticsClient(factory);
            using var attempt = new CancellationTokenSource();

            var query = client.QueryAsync<dynamic>("SELECT 1", new AnalyticsOptions(), null, attempt.Token);
            await handler.Calls.WaitForAsync(1).WaitAsync(Deadline);

            Assert.False(handler.Tokens[0].IsCancellationRequested);
            attempt.Cancel();
            Assert.True(handler.Tokens[0].IsCancellationRequested);

            await Assert.ThrowsAsync<AmbiguousTimeoutException>(() => query.WaitAsync(Deadline));
            Assert.Equal(Timeout.InfiniteTimeSpan, Assert.Single(factory.Clients).Timeout);
        }

        [Fact]
        public async Task Search_EndsWhenAttemptTokenIsCancelled()
        {
            var handler = new HangingHandler();
            var factory = new RecordingHttpClientFactory(handler);
            var client = CreateSearchClient(factory);
            using var attempt = new CancellationTokenSource();

            var search = client.QueryAsync("idx", new FtsSearchRequest { Index = "idx" }, null, null, attempt.Token);
            await handler.Calls.WaitForAsync(1).WaitAsync(Deadline);

            Assert.False(handler.Tokens[0].IsCancellationRequested);
            attempt.Cancel();
            Assert.True(handler.Tokens[0].IsCancellationRequested);

            await Assert.ThrowsAsync<AmbiguousTimeoutException>(() => search.WaitAsync(Deadline));
            Assert.Equal(Timeout.InfiniteTimeSpan, Assert.Single(factory.Clients).Timeout);
        }

        [Fact]
        public async Task Query_FirstRowHangs_AttemptTokenEndsIt()
        {
            // The header and the start of the rows arrive, then the server stops before the first row. The
            // padding fills the read buffer, so the reader reaches the rows before it waits on the stream.
            var handler = new HangingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ChunkedStream(hangAtEnd: true,
                    """{"requestID":"r-1","signature":{"*":"*"},"results":[""" + new string(' ', 100_000))),
            }));
            var client = CreateQueryClient(new RecordingHttpClientFactory(handler),
                SystemTextJsonSerializer.Create(new JsonSerializerOptions()));
            using var attempt = new CancellationTokenSource();

            var query = client.QueryAsync<dynamic>("SELECT 1", new QueryOptions().StreamResults(true).Readonly(true),
                null, attempt.Token);
            await handler.Calls.WaitForAsync(1).WaitAsync(Deadline);

            Assert.False(query.IsCompleted);
            attempt.Cancel();

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => query.WaitAsync(Deadline));
        }

        #endregion

        #region One deadline per request

        [Fact]
        public async Task Search_TimeoutOver100Seconds_EndsAtItsTimeout()
        {
            // NCBC-4408
            var timeProvider = new FakeTimeProvider();
            var orchestrator = CreateRetryOrchestrator(timeProvider);
            var handler = new HangingHandler();
            var client = CreateSearchClient(new RecordingHttpClientFactory(handler));
            var request = new FtsSearchRequest { Index = "idx", Timeout = TimeSpan.FromSeconds(200) };

            var search = orchestrator.RetryAsync(
                token => client.QueryAsync(request.Index, request, null, null, token), request);
            await handler.Calls.WaitForAsync(1).WaitAsync(Deadline);

            timeProvider.Advance(TimeSpan.FromSeconds(150));
            Assert.False(search.IsCompleted);

            timeProvider.Advance(TimeSpan.FromSeconds(50));
            await Assert.ThrowsAsync<AmbiguousTimeoutException>(() => search.WaitAsync(Deadline));
        }

        [Fact]
        public async Task Query_Retried_EndsAtOriginalDeadline()
        {
            var timeProvider = new FakeTimeProvider();
            var orchestrator = CreateRetryOrchestrator(timeProvider);
            var firstReply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new HangingHandler((call, _) => call == 1 ? firstReply.Task : null);
            var client = CreateQueryClient(new RecordingHttpClientFactory(handler), DefaultSerializer.Instance);
            var options = new QueryOptions().Readonly(true).Timeout(TimeSpan.FromSeconds(60));
            var request = new QueryRequest
            {
                Options = options,
                Statement = "SELECT 1",
                Timeout = TimeSpan.FromSeconds(60)
            };

            var query = orchestrator.RetryAsync(
                token => client.QueryAsync<dynamic>(request.Statement, options, request, token), request);
            await handler.Calls.WaitForAsync(1).WaitAsync(Deadline);

            timeProvider.Advance(TimeSpan.FromSeconds(30));
            firstReply.SetResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(RetryableQueryError)
            });
            await handler.Calls.WaitForAsync(2).WaitAsync(Deadline);

            timeProvider.Advance(TimeSpan.FromSeconds(29));
            Assert.False(query.IsCompleted);

            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => query.WaitAsync(Deadline));
        }

        #endregion

        #region Callers with no retry logic

        [Fact]
        public async Task Query_NoAttemptToken_EndsAtOptionsTimeout()
        {
            var timeProvider = new FakeTimeProvider();
            var handler = new HangingHandler();
            var client = CreateQueryClient(new RecordingHttpClientFactory(handler), DefaultSerializer.Instance);
            client.TimeProvider = timeProvider;

            var query = client.QueryAsync<dynamic>("SELECT 1", new QueryOptions().Timeout(TimeSpan.FromSeconds(10)));
            await handler.Calls.WaitForAsync(1).WaitAsync(Deadline);

            timeProvider.Advance(TimeSpan.FromSeconds(9));
            Assert.False(query.IsCompleted);

            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAsync<AmbiguousTimeoutException>(() => query.WaitAsync(Deadline));
        }

        [Fact]
        public async Task Analytics_NoAttemptToken_EndsAtOptionsTimeout()
        {
            var timeProvider = new FakeTimeProvider();
            var handler = new HangingHandler();
            var client = CreateAnalyticsClient(new RecordingHttpClientFactory(handler));
            client.TimeProvider = timeProvider;

            var query = client.QueryAsync<dynamic>("SELECT 1",
                new AnalyticsOptions().Timeout(TimeSpan.FromSeconds(10)));
            await handler.Calls.WaitForAsync(1).WaitAsync(Deadline);

            timeProvider.Advance(TimeSpan.FromSeconds(9));
            Assert.False(query.IsCompleted);

            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAsync<AmbiguousTimeoutException>(() => query.WaitAsync(Deadline));
        }

        [Fact]
        public async Task Query_NoAttemptToken_EndsWhenCallerTokenIsCancelled()
        {
            var handler = new HangingHandler();
            var client = CreateQueryClient(new RecordingHttpClientFactory(handler), DefaultSerializer.Instance);
            client.TimeProvider = new FakeTimeProvider();
            using var caller = new CancellationTokenSource();

            var query = client.QueryAsync<dynamic>("SELECT 1", new QueryOptions().CancellationToken(caller.Token));
            await handler.Calls.WaitForAsync(1).WaitAsync(Deadline);

            caller.Cancel();
            await Assert.ThrowsAsync<AmbiguousTimeoutException>(() => query.WaitAsync(Deadline));
        }

        #endregion

        #region Helpers

        private static RetryOrchestrator CreateRetryOrchestrator(FakeTimeProvider timeProvider) =>
            new(timeProvider, new Mock<ILogger<RetryOrchestrator>>().Object, TestRedactor.None)
            {
                Delay = (_, _) => Task.CompletedTask
            };

        private static IClusterNode Node(Uri uri)
        {
            var node = new Mock<IClusterNode>();
            node.Setup(n => n.QueryUri).Returns(uri);
            node.Setup(n => n.AnalyticsUri).Returns(uri);
            node.Setup(n => n.SearchUri).Returns(uri);
            node.Setup(n => n.NodesAdapter).Returns(new Mock<NodeAdapter> { Object = { CanonicalHostname = "localhost" } }.Object);
            return node.Object;
        }

        private static Mock<IServiceUriProvider> Provider()
        {
            var node = Node(new Uri("http://localhost:8093"));
            var provider = new Mock<IServiceUriProvider>();
            provider.Setup(p => p.GetRandomQueryNode(It.IsAny<IList<Uri>?>())).Returns(node);
            provider.Setup(p => p.GetRandomAnalyticsNode(It.IsAny<IList<Uri>?>())).Returns(node);
            provider.Setup(p => p.GetRandomSearchNode(It.IsAny<IList<Uri>?>())).Returns(node);
            return provider;
        }

        private static QueryClient CreateQueryClient(RecordingHttpClientFactory factory, ITypeSerializer serializer) =>
            new(factory, Provider().Object, serializer, NullFallbackTypeSerializerProvider.Instance,
                new Mock<ILogger<QueryClient>>().Object, NoopRequestTracer.Instance, TestRedactor.None);

        private static AnalyticsClient CreateAnalyticsClient(RecordingHttpClientFactory factory) =>
            new(factory, Provider().Object, DefaultSerializer.Instance,
                new Mock<ILogger<AnalyticsClient>>().Object, NoopRequestTracer.Instance, TestRedactor.None);

        private static SearchClient CreateSearchClient(RecordingHttpClientFactory factory) =>
            new(factory, Provider().Object, new Mock<ILogger<SearchClient>>().Object,
                NoopRequestTracer.Instance, TestRedactor.None);

        /// <summary>
        /// Records each call's token. A call that <c>respond</c> does not answer waits until its token is
        /// cancelled.
        /// </summary>
        private sealed class HangingHandler(
            Func<int, CancellationToken, Task<HttpResponseMessage>?>? respond = null) : HttpMessageHandler
        {
            private readonly List<CancellationToken> _tokens = new();

            public AsyncCounter Calls { get; } = new();

            public IReadOnlyList<CancellationToken> Tokens
            {
                get
                {
                    lock (_tokens)
                    {
                        return _tokens.ToArray();
                    }
                }
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                int call;
                lock (_tokens)
                {
                    _tokens.Add(cancellationToken);
                    call = _tokens.Count;
                }

                Calls.Increment();

                var reply = respond?.Invoke(call, cancellationToken);
                if (reply is not null)
                {
                    return await reply.ConfigureAwait(false);
                }

                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("Not reached.");
            }
        }

        private sealed class RecordingHttpClientFactory(HttpMessageHandler handler) : ICouchbaseHttpClientFactory
        {
            private readonly List<HttpClient> _clients = new();

            public IReadOnlyList<HttpClient> Clients
            {
                get
                {
                    lock (_clients)
                    {
                        return _clients.ToArray();
                    }
                }
            }

            public HttpClient Create()
            {
                var client = new HttpClient(handler, disposeHandler: false);
                lock (_clients)
                {
                    _clients.Add(client);
                }

                return client;
            }

            public HttpCompletionOption DefaultCompletionOption => HttpCompletionOption.ResponseContentRead;
            public HttpMessageHandler Handler => handler;
        }

        #endregion
    }
}
