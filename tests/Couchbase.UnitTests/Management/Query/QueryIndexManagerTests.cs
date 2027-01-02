using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Management.Query;
using Couchbase.Query;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using Xunit;

#pragma warning disable CS8632

namespace Couchbase.UnitTests.Management.Query
{
    public class QueryIndexManagerTests
    {

        [Fact]
        public void When_NotConnected_QueryIndexManager_Throws_NodeUnavailableException()
        {
            var clusterContext = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            var serviceUriProvider = new ServiceUriProvider(clusterContext);
            Assert.Throws<ServiceNotAvailableException>(() => serviceUriProvider.GetRandomQueryUri());
        }

        [Fact]
        public async Task Test_GetAllIndexesAsync()
        {
#if NET8_0_OR_GREATER
            await using var response =
                ResourceHelper.ReadResourceAsStream(
                    @"Documents\Query\Management\query-index-partition-response.json");
#else
            using var response =
                ResourceHelper.ReadResourceAsStream(
                    @"Documents\Query\Management\query-index-partition-response.json");
#endif

            var buffer = new byte[response.Length];
            await response.ReadExactlyAsync(buffer, 0, buffer.Length);

            var client = CreateQueryClient(buffer);

            var manager = new QueryIndexManager(client, new Mock<ILogger<QueryIndexManager>>().Object,
                new Redactor(RedactionLevel.None));

            var result =  await manager.GetAllIndexesAsync("default");

            var queryIndices = result as QueryIndex[] ?? result.ToArray();
            var rowWithPartition = queryIndices.FirstOrDefault(x => x.Partition == "HASH(`_type`)");
            Assert.NotNull(rowWithPartition);

            var rowWithCondition = queryIndices.FirstOrDefault(x => x.Condition == "(`_type` = \"User\")");
            Assert.NotNull(rowWithCondition);

            var rowWithIndexKey = queryIndices.FirstOrDefault(x=>x.IndexKey.Contains("`airportname`"));
            Assert.Equal("`airportname`", rowWithIndexKey.IndexKey.First());
        }

        private static QueryClient CreateQueryClient(byte[] buffer)
        {
            var handlerMock = new Mock<HttpMessageHandler>();
            handlerMock.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()).ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new ByteArrayContent(buffer)
            });

            var httpClient = new HttpClient(handlerMock.Object)
            {
                BaseAddress = new Uri("http://localhost:8091")
            };
            var httpClientFactory = new MockHttpClientFactory(httpClient);

            var nodeMock = new Mock<IClusterNode>();
            nodeMock
                .Setup(n => n.QueryUri)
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
            var client = new QueryClient(httpClientFactory, mockServiceUriProvider.Object, serializer,
                NullFallbackTypeSerializerProvider.Instance, new Mock<ILogger<QueryClient>>().Object, NoopRequestTracer.Instance, TestRedactor.None);

            return client;
        }

        // RFC 67: query index manager spans carry the query service.
        [Fact]
        public async Task GetAllIndexesAsync_Span_Has_Query_Service()
        {
            var span = new Mock<IRequestSpan> { DefaultValue = DefaultValue.Mock };
            span.Setup(x => x.CanWrite).Returns(true);
            span.Setup(x => x.SetAttribute(It.IsAny<string>(), It.IsAny<string>())).Returns(span.Object);
            span.Setup(x => x.SetAttribute(It.IsAny<string>(), It.IsAny<bool>())).Returns(span.Object);
            span.Setup(x => x.SetAttribute(It.IsAny<string>(), It.IsAny<uint>())).Returns(span.Object);
            var tracer = new Mock<IRequestTracer>();
            tracer.Setup(t => t.RequestSpan(It.IsAny<string>(), It.IsAny<IRequestSpan>())).Returns(span.Object);

            var manager = new QueryIndexManager(CreateQueryClient(System.Text.Encoding.UTF8.GetBytes("{\"results\":[]}")),
                new Mock<ILogger<QueryIndexManager>>().Object, new Redactor(RedactionLevel.None), tracer.Object);

            await manager.GetAllIndexesAsync("default");

            span.Verify(x => x.SetAttribute(OuterRequestSpans.Attributes.Service, "query"), Times.Once());
        }

        [Fact]
        public async Task CreateIndexAsync_IgnoreIfExists_False_Do_Not_Throw_IndexExistsException()
        {
            var manager = CreateManager();
            await manager.CreateIndexAsync("default", "index1", new List<string> {"field"}, CreateQueryIndexOptions.Default.IgnoreIfExists(true));
        }

        [Fact]
        public async Task CreateIndexAsync_IgnoreIfExists_True_Throw_IndexExistsException()
        {
            var manager = CreateManager();
            await Assert.ThrowsAsync<IndexExistsException>(async () => await manager.CreateIndexAsync("default", "index1", new List<string> { "field" }, CreateQueryIndexOptions.Default.IgnoreIfExists(false)));
        }

        [Fact]
        public async Task CreateIndexAsync_indexName_Null_Throw_ArgumentNullException()
        {
            var manager = CreateManager();
            await Assert.ThrowsAsync<ArgumentNullException>(async () => await manager.CreateIndexAsync("default", null, new List<string>(), CreateQueryIndexOptions.Default.IgnoreIfExists(false)));
        }

        [Fact]
        public async Task CreateIndexAsync_bucketName_Null_Throw_ArgumentNullException()
        {
            var manager = CreateManager();
            await Assert.ThrowsAsync<ArgumentNullException>(async () => await manager.CreateIndexAsync(null, "index1", new List<string>(), CreateQueryIndexOptions.Default.IgnoreIfExists(false)));
        }

        [Fact]
        public async Task CreatePrimaryIndexAsync_IgnoreIfExists_False_Do_Not_Throw_IndexExistsException()
        {
            var manager = CreateManager();
            await manager.CreatePrimaryIndexAsync("default", CreatePrimaryQueryIndexOptions.Default.IgnoreIfExists(true));
        }

        [Fact]
        public async Task CreatePrimaryIndexAsync_BucketName_Null_Throw_ArgumentNullException()
        {
            var manager = CreateManager();
            await Assert.ThrowsAsync<ArgumentNullException>(async () => await manager.CreatePrimaryIndexAsync(null, CreatePrimaryQueryIndexOptions.Default.IgnoreIfExists(true)));
        }

        [Fact]
        public async Task CreatePrimaryIndexAsync_IgnoreIfExists_True_Throw_IndexExistsException()
        {
            var manager = CreateManager();
            await Assert.ThrowsAsync<IndexExistsException>(async ()=>await manager.CreatePrimaryIndexAsync("default", CreatePrimaryQueryIndexOptions.Default.IgnoreIfExists(false)));
        }

        [Fact]
        public async Task CreatePrimaryIndexAsync_CollectionName_Null_Throw_ArgumentNullException()
        {
            var manager = CreateManager();
            await Assert.ThrowsAsync<ArgumentNullException>(
                async () =>
                {
                    var options = CreatePrimaryQueryIndexOptions.Default;
                    options.CollectionNameValue = "collectionName";
                    await manager.CreatePrimaryIndexAsync("default", options);
                });
        }

        [Fact]
        public async Task CreatePrimaryIndexAsync_ScopeName_Null_Throw_ArgumentNullException()
        {
            var manager = CreateManager();
            await Assert.ThrowsAsync<ArgumentNullException>(
                async () =>
                {
                    var options = CreateQueryIndexOptions.Default;
                    options.CollectionNameValue = "collectionName";
                    await manager.CreateIndexAsync("default", "index1", new[] { "field1" }, options);
                });
        }

        [Fact]
        public async Task CreateIndexAsync_CollectionName_Null_Throw_ArgumentNullException()
        {
            var manager = CreateManager();
            await Assert.ThrowsAsync<ArgumentNullException>(
                async () =>
                {
                    var options = CreateQueryIndexOptions.Default;
                    options.ScopeNameValue = "scopeName";
                    await manager.CreateIndexAsync("default", "index1", new[] { "field1" }, options);
                });
        }

        [Fact]
        public async Task CreateIndexAsync_ScopeName_Null_Throw_ArgumentNullException()
        {
            var manager = CreateManager();
            await Assert.ThrowsAsync<ArgumentNullException>(
                async () =>
                {
                    var options = CreatePrimaryQueryIndexOptions.Default;
                    options.CollectionNameValue = "collectionName";
                    await manager.CreatePrimaryIndexAsync("default", options);
                });
        }

        private const string IndexNotFoundResponse = @"Documents\Query\Management\query-drop-index-not-found-12004.json";
        private const string IndexExistsResponse = @"Documents\Query\Management\query-create-primary-index-exists-5000.json";

        [Fact]
        public async Task DropPrimaryIndexAsync_IgnoreIfNotExists_True_Does_Not_Throw_IndexNotFoundException()
        {
            var manager = CreateManager(IndexNotFoundResponse);
            await manager.DropPrimaryIndexAsync("default", DropPrimaryQueryIndexOptions.Default.IgnoreIfNotExists(true));
        }

        [Fact]
        public async Task DropPrimaryIndexAsync_IgnoreIfNotExists_False_Throws_IndexNotFoundException()
        {
            var manager = CreateManager(IndexNotFoundResponse);
            await Assert.ThrowsAsync<IndexNotFoundException>(async () => await manager.DropPrimaryIndexAsync("default", DropPrimaryQueryIndexOptions.Default.IgnoreIfNotExists(false)));
        }

        [Fact]
        public async Task DropIndexAsync_IgnoreIfNotExists_True_Does_Not_Throw_IndexNotFoundException()
        {
            var manager = CreateManager(IndexNotFoundResponse);
            await manager.DropIndexAsync("default", "index1", DropQueryIndexOptions.Default.IgnoreIfNotExists(true));
        }

        [Fact]
        public async Task DropIndexAsync_IgnoreIfNotExists_False_Throws_IndexNotFoundException()
        {
            var manager = CreateManager(IndexNotFoundResponse);
            await Assert.ThrowsAsync<IndexNotFoundException>(async () => await manager.DropIndexAsync("default", "index1", DropQueryIndexOptions.Default.IgnoreIfNotExists(false)));
        }

        [Fact]
        public async Task DropIndexAsync_IgnoreIfNotExists_True_Does_Not_Hide_Other_Errors()
        {
            var manager = CreateManager(IndexExistsResponse);
            await Assert.ThrowsAsync<IndexExistsException>(async () => await manager.DropIndexAsync("default", "index1", DropQueryIndexOptions.Default.IgnoreIfNotExists(true)));
        }

#pragma warning disable CS0618 // IgnoreIfExists is the obsolete name of IgnoreIfNotExists
        [Fact]
        public async Task DropIndexAsync_Obsolete_IgnoreIfExists_Ignores_A_Missing_Index()
        {
            var manager = CreateManager(IndexNotFoundResponse);
            await manager.DropIndexAsync("default", "index1", DropQueryIndexOptions.Default.IgnoreIfExists(true));
        }

        [Fact]
        public async Task DropPrimaryIndexAsync_Obsolete_IgnoreIfExists_Ignores_A_Missing_Index()
        {
            var manager = CreateManager(IndexNotFoundResponse);
            await manager.DropPrimaryIndexAsync("default", DropPrimaryQueryIndexOptions.Default.IgnoreIfExists(true));
        }
#pragma warning restore CS0618

        [Fact]
        public async Task DropIndexAsync_Throws_ArgumentNullException_BucketName_Null()
        {
            var manager = CreateManager();
            await Assert.ThrowsAsync<ArgumentNullException>(async () => await manager.DropIndexAsync(null, "index1", DropQueryIndexOptions.Default.IgnoreIfNotExists(false)));
        }

        [Fact]
        public async Task DropIndexAsync_Throws_ArgumentNullException_IndexName_Null()
        {
            var manager = CreateManager();
            await Assert.ThrowsAsync<ArgumentNullException>(async () => await manager.DropIndexAsync("default", null, DropQueryIndexOptions.Default.IgnoreIfNotExists(false)));
        }

        private QueryIndexManager CreateManager(string resource = IndexExistsResponse)
        {
            using var response = ResourceHelper.ReadResourceAsStream(resource);

            var buffer = new byte[response.Length];
            response.ReadExactly(buffer, 0, buffer.Length);

            var handlerMock = new Mock<HttpMessageHandler>();
            handlerMock.Protected().Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()).ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.InternalServerError,
                Content = new ByteArrayContent(buffer)
            });

            var httpClient = new HttpClient(handlerMock.Object)
            {
                BaseAddress = new Uri("http://localhost:8093")
            };
            var httpClientFactory = new MockHttpClientFactory(httpClient);

            var nodeMock = new Mock<IClusterNode>();
            nodeMock
                .Setup(n => n.QueryUri)
                .Returns(new Uri("http://localhost:8094"));

            var mockServiceUriProvider = new Mock<IServiceUriProvider>();
            mockServiceUriProvider
                .Setup(m => m.GetRandomQueryUri())
                .Returns(new Uri("http://localhost:8093"));
            mockServiceUriProvider
                .Setup(m => m.GetRandomQueryNode(It.IsAny<System.Collections.Generic.IList<System.Uri>>()))
                .Returns(nodeMock.Object);

            var serializer = new DefaultSerializer();
            var client = new QueryClient(httpClientFactory, mockServiceUriProvider.Object, serializer,
                NullFallbackTypeSerializerProvider.Instance, new Mock<ILogger<QueryClient>>().Object, NoopRequestTracer.Instance, TestRedactor.None);

            return new QueryIndexManager(client, new Mock<ILogger<QueryIndexManager>>().Object,
                new Redactor(RedactionLevel.None));
        }

        //Check that query_context is not present in QueryIndexManager
        [Fact]
        private async Task Test_BuildDeferredIndexesAsync_QueryContext()
        {
            var client = new FakeQueryClient();
            var manager = new QueryIndexManager(client, new Mock<ILogger<QueryIndexManager>>().Object,
                new Redactor(RedactionLevel.None));

           await manager.BuildDeferredIndexesAsync("travel-sample");

           Assert.Throws<System.Collections.Generic.KeyNotFoundException>(() => { var qc = client.FormValues["query_context"]; });
        }

        [Fact]
        private async Task Test_CreateIndexAsync_QueryContext()
        {
            var client = new FakeQueryClient();
            var manager = new QueryIndexManager(client, new Mock<ILogger<QueryIndexManager>>().Object,
                new Redactor(RedactionLevel.None));

            await manager.CreateIndexAsync("travel-sample", "index1", new[] { "field1" });

            Assert.Throws<System.Collections.Generic.KeyNotFoundException>(() => { var qc = client.FormValues["query_context"]; });
        }

        [Fact]
        private async Task Test_DropIndexAsync_QueryContext()
        {
            var client = new FakeQueryClient();
            var manager = new QueryIndexManager(client, new Mock<ILogger<QueryIndexManager>>().Object,
                new Redactor(RedactionLevel.None));

            await manager.DropIndexAsync("travel-sample", "index1");

            Assert.Throws<System.Collections.Generic.KeyNotFoundException>(() => { var qc = client.FormValues["query_context"]; });
        }

        [Fact]
        private async Task Test_CreatePrimaryIndexAsync_QueryContext()
        {
            var client = new FakeQueryClient();
            var manager = new QueryIndexManager(client, new Mock<ILogger<QueryIndexManager>>().Object,
                new Redactor(RedactionLevel.None));

            await manager.CreatePrimaryIndexAsync("travel-sample");

            Assert.Throws<System.Collections.Generic.KeyNotFoundException>(() => { var qc = client.FormValues["query_context"]; });
        }

        [Fact]
        private async Task Test_DropPrimaryIndexAsync_QueryContext()
        {
            var client = new FakeQueryClient();
            var manager = new QueryIndexManager(client, new Mock<ILogger<QueryIndexManager>>().Object,
                new Redactor(RedactionLevel.None));

            await manager.DropPrimaryIndexAsync("travel-sample");

            Assert.Throws<System.Collections.Generic.KeyNotFoundException>(() => { var qc = client.FormValues["query_context"]; });
        }


        [Fact]
        private async Task Test_WatchIndexesAsync_QueryContext()
        {
            var client = new FakeQueryClient();
            var manager = new QueryIndexManager(client, new Mock<ILogger<QueryIndexManager>>().Object,
                new Redactor(RedactionLevel.None));

            try
            {
                await manager.WatchIndexesAsync("travel-sample", new[] { "field1" });
            }
            catch
            {
                Assert.Throws<System.Collections.Generic.KeyNotFoundException>(() => { var qc = client.FormValues["query_context"]; });
            }
        }


        [Fact]
        private async Task Test_GetAllIndexesAsync_QueryContext()
        {
            var client = new FakeQueryClient();
            var manager = new QueryIndexManager(client, new Mock<ILogger<QueryIndexManager>>().Object,
                new Redactor(RedactionLevel.None));

            await manager.GetAllIndexesAsync("travel-sample");

            Assert.Throws<System.Collections.Generic.KeyNotFoundException>(() => { var qc = client.FormValues["query_context"]; });
        }

        private class FakeQueryClient : IQueryClient
        {
            public int InvalidateQueryCache()
            {
                throw new NotImplementedException();
            }

            public DateTime? LastActivity { get; }
            public Task<IQueryResult<T>> QueryAsync<T>(string statement, QueryOptions options, IRequest? request = null,
                CancellationToken attemptToken = default)
            {
                options.Statement("SELECT 1;");
                FormValues = options.GetFormValues();
                return Task.FromResult((IQueryResult<T>) new FakeQueryResult<T>());
            }

            public void UpdateClusterCapabilities(ClusterCapabilities clusterCapabilities)
            {
            }

            public IDictionary<string, object?> FormValues { get; private set; }
        }

        private class FakeQueryResult<T> : IQueryResult<T>
        {
            private IEnumerable<T>? _rows = Enumerable.Empty<T>();
            public void Dispose()
            {
            }

            public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = new CancellationToken())
            {
                return _rows.ToAsyncEnumerable().GetAsyncEnumerator(cancellationToken);
            }
            public RetryReason RetryReason { get; }
            public IAsyncEnumerable<T> Rows => this;
            public QueryMetaData MetaData { get; }
            public List<Error> Errors { get; }
        }
    }
}
