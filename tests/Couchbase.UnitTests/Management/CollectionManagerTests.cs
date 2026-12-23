using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Logging;
using Couchbase.Management.Collections;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.KeyValue;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Management
{
    public class CollectionManagerTests
    {
        private readonly string ScopeName = "MyScope";
        private readonly string CollectionName = "MyCollection";
        private static readonly Uri BaseUri = new Uri("http://localhost:8094/");
        private static readonly string BucketName = "default";
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
        private readonly CollectionManager _collectionManager;

        public CollectionManagerTests()
        {
            using var handler = FakeHttpMessageHandler.Create(req => new HttpResponseMessage
            {
                Content = new StreamContent(new MemoryStream())
            });
            var httpClient = new HttpClient(handler);
            var httpClientFactory = new MockHttpClientFactory(httpClient);
            var logger = new Mock<ILogger<CollectionManager>>().Object;
            var redactor = new Redactor(RedactionLevel.None);

            var nodeMock = new Mock<IClusterNode>();
            nodeMock.Setup(n => n.ManagementUri).Returns(BaseUri);
            var serviceUriProviderMock = new Mock<IServiceUriProvider>();
            serviceUriProviderMock.Setup(x => x.GetRandomManagementUri()).Returns(BaseUri);
            serviceUriProviderMock.Setup(x => x.GetRandomManagementNode()).Returns(nodeMock.Object);
            var serviceProvider = serviceUriProviderMock.Object;

            _collectionManager = new CollectionManager(CreateBucket(), serviceProvider, httpClientFactory, logger, redactor);
        }

        #region History capability

        [Fact]
        public async Task CreateCollectionAsync_History_AfterConfigAddsCapability_SendsRequest()
        {
            var bucket = CreateBucket();
            var requests = new List<HttpRequestMessage>();
            var manager = CreateManager(bucket, requests);

            ReplaceConfig(bucket, BucketCapabilities.NON_DEDUPED_HISTORY);

            await manager.CreateCollectionAsync(ScopeName, CollectionName, new CreateCollectionSettings(history: true),
                CreateCollectionOptions.Default).WaitAsync(Deadline);

            var request = Assert.Single(requests);
            Assert.Equal(HttpMethod.Post, request.Method);
        }

        [Fact]
        public async Task UpdateCollectionAsync_History_AfterConfigAddsCapability_SendsRequest()
        {
            var bucket = CreateBucket();
            var requests = new List<HttpRequestMessage>();
            var manager = CreateManager(bucket, requests);

            ReplaceConfig(bucket, BucketCapabilities.NON_DEDUPED_HISTORY);

            await manager.UpdateCollectionAsync(ScopeName, CollectionName, new UpdateCollectionSettings(history: true))
                .WaitAsync(Deadline);

            var request = Assert.Single(requests);
            Assert.Equal("PATCH", request.Method.Method);
        }

        [Fact]
        public async Task CreateCollectionAsync_History_WithoutCapability_ThrowsAndSendsNothing()
        {
            var requests = new List<HttpRequestMessage>();
            var manager = CreateManager(CreateBucket(), requests);

            await Assert.ThrowsAsync<FeatureNotAvailableException>(() => manager
                .CreateCollectionAsync(ScopeName, CollectionName, new CreateCollectionSettings(history: true),
                    CreateCollectionOptions.Default).WaitAsync(Deadline));

            Assert.Empty(requests);
        }

        private static CouchbaseCollectionZoneAwareTests.ZoneAwareFakeBucket CreateBucket() =>
            new(LoadConfig(), preferredServerGroup: null);

        private static BucketConfig LoadConfig(params string[] capabilities)
        {
            var config = ResourceHelper.ReadResource(@"Documents\Configs\configWithReplicasAndServerGroups.json",
                InternalSerializationContext.Default.BucketConfig);
            config.Name = BucketName;
            config.BucketCapabilities = [..config.BucketCapabilities, ..capabilities];
            return config;
        }

        // NCBC-4346. Scope names are metadata, so the drop scope logs tag them for redaction as metadata.
        [Fact]
        public async Task DropScopeAsync_Error_TagsTheScopeNameAsMetadata()
        {
            var handler = FakeHttpMessageHandler.Create(_ => throw new HttpRequestException("connection refused"));
            var nodeAdapter = new Mock<NodeAdapter>().Object;
            nodeAdapter.CanonicalHostname = "localhost";
            var node = new Mock<IClusterNode>();
            node.Setup(n => n.ManagementUri).Returns(BaseUri);
            node.Setup(n => n.NodesAdapter).Returns(nodeAdapter);
            var serviceUriProvider = new Mock<IServiceUriProvider>();
            serviceUriProvider.Setup(x => x.GetRandomManagementNode()).Returns(node.Object);
            var logger = new ListLogger<CollectionManager>();
            var manager = new CollectionManager(CreateBucket(), serviceUriProvider.Object,
                new MockHttpClientFactory(() => new HttpClient(handler, disposeHandler: false)),
                logger, new Redactor(RedactionLevel.Full));

            await Assert.ThrowsAnyAsync<Exception>(() => manager.DropScopeAsync("payroll"));

            Assert.Contains(logger.Messages, m => m.StartsWith("Attempting drop scope <md>payroll</md> - "));
            Assert.Contains(logger.Messages, m => m.StartsWith("Failed to drop scope <md>payroll</md> - "));
        }

        private static void ReplaceConfig(CouchbaseCollectionZoneAwareTests.ZoneAwareFakeBucket bucket,
            params string[] capabilities)
        {
            var config = LoadConfig(capabilities);
            bucket.ReplaceConfigSnapshot(new ConfigSnapshot(config,
                CouchbaseCollectionZoneAwareTests.ZoneAwareFakeBucket.CreateKeyMapper(config)));
        }

        /// <summary>
        /// A manager whose HTTP handler records each request and answers 200 OK.
        /// </summary>
        private static CollectionManager CreateManager(BucketBase bucket, List<HttpRequestMessage> requests)
        {
            var handler = FakeHttpMessageHandler.Create(req =>
            {
                requests.Add(req);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            });

            var nodeAdapter = new Mock<NodeAdapter>().Object;
            nodeAdapter.CanonicalHostname = "localhost";
            var node = new Mock<IClusterNode>();
            node.Setup(n => n.ManagementUri).Returns(BaseUri);
            node.Setup(n => n.NodesAdapter).Returns(nodeAdapter);
            var serviceUriProvider = new Mock<IServiceUriProvider>();
            serviceUriProvider.Setup(x => x.GetRandomManagementNode()).Returns(node.Object);

            return new CollectionManager(bucket, serviceUriProvider.Object,
                new MockHttpClientFactory(() => new HttpClient(handler, disposeHandler: false)),
                new Mock<ILogger<CollectionManager>>().Object, new Redactor(RedactionLevel.None));
        }

        #endregion

        #region Uris

        [Fact]
        public void When_NotConnected_CollectionManager_Throws_NodeUnavailableException()
        {
            var clusterContext = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            var serviceUriProvider = new ServiceUriProvider(clusterContext);
            Assert.Throws<ServiceNotAvailableException>(() => serviceUriProvider.GetRandomManagementUri());
        }

        [Fact]
        public void Test_Retrieve_Scope_And_Manifest_For_Bucket()
        {
            var expected = new Uri(BaseUri + $"pools/default/buckets/{BucketName}/scopes");

            var (_, actual) =  _collectionManager.GetUri(CollectionManager.RestApi.GetScopes(BucketName));

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void Test_Create_Scope()
        {
            var expected = new Uri(BaseUri + $"pools/default/buckets/{BucketName}/scopes");

            var (_, actual) = _collectionManager.GetUri(CollectionManager.RestApi.CreateScope(BucketName));

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void Test_Delete_Scope()
        {
            var expected = new Uri(BaseUri + $"pools/default/buckets/{BucketName}/scopes/{ScopeName}");

            var (_, actual) = _collectionManager.GetUri(CollectionManager.RestApi.DeleteScope(BucketName, ScopeName));

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void Test_Create_Collection()
        {
            var expected = new Uri(BaseUri +
                                   $"pools/default/buckets/{BucketName}/scopes/{ScopeName}/collections");

            var (_, actual) = _collectionManager.GetUri(CollectionManager.RestApi.CreateCollections(BucketName, ScopeName));

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void Test_Delete_Collection()
        {
            var expected = new Uri(BaseUri +
                                   $"pools/default/buckets/{BucketName}/scopes/{ScopeName}/collections/{CollectionName}");

            var (_, actual) = _collectionManager.GetUri(CollectionManager.RestApi.DeleteCollections(BucketName, ScopeName, CollectionName));

            Assert.Equal(expected, actual);
        }

        #endregion
    }
}
