using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.Logging;
using Couchbase.Query;
using Couchbase.Search;
using Couchbase.UnitTests.Helpers;
using Couchbase.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;

#pragma warning disable CS0618 // Type or member is obsolete

namespace Couchbase.UnitTests.Utils
{
    internal static class MockedHttpClients
    {
        public static IQueryClient QueryClient([NotNull] Queue<Task<HttpResponseMessage>> responses,
            bool enableEnhancedPreparedStatements, Redactor redactor = null, Action<HttpRequestMessage> onSend = null)
        {
            var handlerMock = new Mock<HttpMessageHandler>();
            handlerMock.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()).Returns((HttpRequestMessage message, CancellationToken _) =>
                {
                    onSend?.Invoke(message);
                    return responses.Dequeue();
                });

            var httpClientFactory = new MockHttpClientFactory(() => new HttpClient(handlerMock.Object, false)
            {
                BaseAddress = new Uri("http://localhost:8091")
            });

            IServiceCollection serviceCollection = new ServiceCollection();
            serviceCollection.AddLogging(builder => builder
                .AddFilter(level => level >= LogLevel.Debug)
            );
            var loggerFactory = serviceCollection.BuildServiceProvider().GetService<ILoggerFactory>();
            loggerFactory.AddFile("Logs/myapp-{Date}.txt", LogLevel.Debug);

            var nodeMock = new Mock<IClusterNode>();
            nodeMock
                .Setup(x => x.QueryUri)
                .Returns(new Uri("http://localhost:8093"));

            var nodeAdapterMock = new Mock<NodeAdapter>();
            nodeAdapterMock.Object.CanonicalHostname = "localhost";

            nodeMock.Setup(n => n.NodesAdapter)
                .Returns(nodeAdapterMock.Object);

            var mockServiceUriProvider = new Mock<IServiceUriProvider>();
            mockServiceUriProvider
                .Setup(m => m.GetRandomQueryUri())
                .Returns(new Uri("http://localhost:8093"));
            mockServiceUriProvider
                .Setup(m => m.GetRandomQueryNode(It.IsAny<System.Collections.Generic.IList<System.Uri>>()))
                .Returns(nodeMock.Object);

            var serializer = new DefaultSerializer();
            return new QueryClient(httpClientFactory, mockServiceUriProvider.Object, serializer,
                NullFallbackTypeSerializerProvider.Instance, new Mock<ILogger<QueryClient>>().Object,
                NoopRequestTracer.Instance, redactor ?? TestRedactor.None)
            {
                EnhancedPreparedStatementsEnabled = enableEnhancedPreparedStatements
            };
        }

        internal static IAnalyticsClient AnalyticsClient([NotNull] Queue<Task<HttpResponseMessage>> responses,
            Redactor redactor = null, Action<HttpRequestMessage> onSend = null)
        {
            var handlerMock = new Mock<HttpMessageHandler>();
            handlerMock.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()).Returns((HttpRequestMessage message, CancellationToken _) =>
                {
                    onSend?.Invoke(message);
                    return responses.Dequeue();
                });

            var httpClientFactory = new MockHttpClientFactory(() => new HttpClient(handlerMock.Object, false)
            {
                BaseAddress = new Uri("http://localhost:8091")
            });

            IServiceCollection serviceCollection = new ServiceCollection();
            serviceCollection.AddLogging(builder => builder
                .AddFilter(level => level >= LogLevel.Debug)
            );
            var loggerFactory = serviceCollection.BuildServiceProvider().GetService<ILoggerFactory>();
            loggerFactory.AddFile("Logs/myapp-{Date}.txt", LogLevel.Debug);

            var nodeMock = new Mock<IClusterNode>();
            nodeMock.Setup(n => n.AnalyticsUri)
                .Returns(new Uri("http://localhost:8095"));

            var nodeAdapterMock = new Mock<NodeAdapter>();
            nodeAdapterMock.Object.CanonicalHostname = "localhost";

            nodeMock.Setup(n => n.NodesAdapter)
                .Returns(nodeAdapterMock.Object);

            var mockServiceUriProvider = new Mock<IServiceUriProvider>();
            mockServiceUriProvider
                .Setup(m => m.GetRandomAnalyticsUri())
                .Returns(new Uri("http://localhost:8095"));
            mockServiceUriProvider
                .Setup(m => m.GetRandomAnalyticsNode(It.IsAny<System.Collections.Generic.IList<System.Uri>>()))
                .Returns(nodeMock.Object);

            var serializer = new DefaultSerializer();
            return new AnalyticsClient(httpClientFactory, mockServiceUriProvider.Object, serializer,
                new Mock<ILogger<AnalyticsClient>>().Object, NoopRequestTracer.Instance, redactor ?? TestRedactor.None);
        }

        internal static ISearchClient SearchClient([NotNull] Queue<Task<HttpResponseMessage>> responses,
            Redactor redactor = null, Action<HttpRequestMessage> onSend = null)
        {
            var handlerMock = new Mock<HttpMessageHandler>();
            handlerMock.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()).Returns((HttpRequestMessage message, CancellationToken _) =>
                {
                    onSend?.Invoke(message);
                    return responses.Dequeue();
                });

            var httpClientFactory = new MockHttpClientFactory(() => new HttpClient(handlerMock.Object, false)
            {
                BaseAddress = new Uri("http://localhost:8091")
            });

            IServiceCollection serviceCollection = new ServiceCollection();
            serviceCollection.AddLogging(builder => builder
                .AddFilter(level => level >= LogLevel.Debug)
            );
            var loggerFactory = serviceCollection.BuildServiceProvider().GetService<ILoggerFactory>();
            loggerFactory.AddFile("Logs/myapp-{Date}.txt", LogLevel.Debug);

            var nodeMock = new Mock<IClusterNode>();
            nodeMock
                .Setup(n => n.SearchUri)
                .Returns(new Uri("http://localhost:8094"));

            var nodeAdapterMock = new Mock<NodeAdapter>();
            nodeAdapterMock.Object.CanonicalHostname = "localhost";

            nodeMock.Setup(n => n.NodesAdapter)
                .Returns(nodeAdapterMock.Object);

            var mockServiceUriProvider = new Mock<IServiceUriProvider>();
            mockServiceUriProvider
                .Setup(m => m.GetRandomSearchUri())
                .Returns(new Uri("http://localhost:8094"));
            mockServiceUriProvider
                .Setup(m => m.GetRandomSearchNode(It.IsAny<System.Collections.Generic.IList<System.Uri>>()))
                .Returns(nodeMock.Object);

            return new SearchClient(httpClientFactory, mockServiceUriProvider.Object,
                new Mock<ILogger<SearchClient>>().Object, NoopRequestTracer.Instance, redactor ?? TestRedactor.None);
        }

        internal static IViewClient ViewClient([NotNull] Queue<Task<HttpResponseMessage>> responses,
            Redactor redactor = null, Action<HttpRequestMessage> onSend = null)
        {
            var handlerMock = new Mock<HttpMessageHandler>();
            handlerMock.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()).Returns((HttpRequestMessage message, CancellationToken _) =>
                {
                    onSend?.Invoke(message);
                    return responses.Dequeue();
                });

            var httpClientFactory = new MockHttpClientFactory(() => new HttpClient(handlerMock.Object, false)
            {
                BaseAddress = new Uri("http://localhost:8091")
            });

            IServiceCollection serviceCollection = new ServiceCollection();
            serviceCollection.AddLogging(builder => builder
                .AddFilter(level => level >= LogLevel.Debug)
            );
            var loggerFactory = serviceCollection.BuildServiceProvider().GetService<ILoggerFactory>();
            loggerFactory.AddFile("Logs/myapp-{Date}.txt", LogLevel.Debug);

            var serializer = new DefaultSerializer();
            return new ViewClient(httpClientFactory, serializer, new Mock<ILogger<ViewClient>>().Object,
                redactor ?? TestRedactor.None, NoopRequestTracer.Instance);
        }
    }
}
