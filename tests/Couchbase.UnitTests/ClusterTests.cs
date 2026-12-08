using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Retry;
using Couchbase.Query;
using Couchbase.Stellar;
using Couchbase.Test.Common.Utils;
using Moq;
using Xunit;

namespace Couchbase.UnitTests
{
    public class ClusterTests
    {
        #region ctor

        [Fact]
        public void ctor_Throws_InvalidConfigurationException_When_Credentials_Not_Provided()
        {
            Assert.Throws<InvalidConfigurationException>(() => new Cluster(new ClusterOptions().WithConnectionString("couchbase://localhost")));
        }

        #endregion

        #region Extensions

        [Theory]
        [InlineData(null, "couchbase://user1@localhost", "user1", null)]
        [InlineData("user1", "couchbase://localhost", "user1", "user1")]
        [InlineData("user1", "couchbase://user2@localhost", "user2", "user1")]
        [InlineData(null, "couchbase://localhost", null, null)]
        [InlineData("", "couchbase://localhost", "", "")]
        [InlineData(" ", "couchbase://bob@localhost", "bob", " ")]
        [InlineData(null, "couchbase://\t@localhost", null, null)]
        public void WithConnectionString_Sets_Username_Unless_Provided(string username, string connectionString, string expectedUserNamePreSet, string expectedUserNamePostSet)
        {
#pragma warning disable CS0618 // Type or member is obsolete
            var clusterOptionsPreSet = new ClusterOptions() {UserName = username}.WithConnectionString(connectionString);
            Assert.Equal(expectedUserNamePreSet, clusterOptionsPreSet.UserName);

            var clusterOptionsPostSet = new ClusterOptions().WithConnectionString(connectionString);

            clusterOptionsPostSet.UserName = username;
            Assert.Equal(expectedUserNamePostSet, clusterOptionsPostSet.UserName);
#pragma warning restore CS0618 // Type or member is obsolete
        }

        #endregion

        #region WaitUntilReady

        [Fact]
        public async Task WaitUntilReady_Throws_NotSupportedException_If_GC3P_Not_Supported()
        {
            var dnsResolver = new Mock<IDnsResolver>();
            var mockNode = new Mock<Couchbase.Core.IClusterNode>();
            var errorContext = new Couchbase.Core.Exceptions.KeyValue.KeyValueErrorContext()
            {
                Status = Couchbase.Core.IO.Operations.ResponseStatus.BucketNotConnected
            };

            mockNode.Setup(n => n.GetClusterMap(null, null, It.IsAny<CancellationToken>())).Throws(() => new CouchbaseException(errorContext));
            var nodeFactory = new Mock<Couchbase.Core.DI.IClusterNodeFactory>();
            // The bootstrap makes two connects to each seed. The first gets the node, and the second a spare.
            var connects = 0;
            nodeFactory.Setup(nf => nf.CreateAndConnectAsync(It.IsAny<HostEndpointWithPort>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(connects++ % 2 == 0 ? mockNode.Object : Mock.Of<Couchbase.Core.IClusterNode>()));

#pragma warning disable CS0618 // Type or member is obsolete
            using var cluster = new Cluster(ClusterOptions.Default
                .WithCredentials("Administrator", "password")
                .WithConnectionString("couchbases://HostThatDoesNotExist.NoSuchDomain")
#pragma warning restore CS0618 // Type or member is obsolete
                .WithDnsResolver(dnsResolver.Object)
                .AddClusterService(nodeFactory.Object)
                );
            await ((Couchbase.Core.Bootstrapping.IBootstrappable)cluster).BootStrapAsync();
            await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await cluster.WaitUntilReadyAsync(TimeSpan.FromSeconds(1)));
        }

        #endregion

        #region QueryAsync

        [Fact]
        public async Task QueryAsync_WithObject_Success()
        {
            // Arrange

            var queryResult = new Mock<IQueryResult<TestClass>>();
            queryResult
                .SetupGet(m => m.MetaData)
                .Returns(new QueryMetaData()
                {
                    Status = QueryStatus.Success
                });
            queryResult
                .SetupGet(m => m.RetryReason)
                .Returns(RetryReason.NoRetry);

            var queryClient = new Mock<IQueryClient>();
            queryClient
                .Setup(m => m.QueryAsync<TestClass>(It.IsAny<string>(), It.IsAny<QueryOptions>(), It.IsAny<IRequest>()))
                .ReturnsAsync(queryResult.Object);

#pragma warning disable CS0618 // Type or member is obsolete
            var options = new ClusterOptions().WithCredentials("u", "p")
                .WithConnectionString("couchbase://localhost");
#pragma warning restore CS0618 // Type or member is obsolete

            var cluster = new Mock<Cluster>(options)
            {
                CallBase = true
            };
            using var clusterObject = cluster.Object; // CallBase starts a real ClusterContext
            cluster
                .Setup(m => m.EnsureBootstrapped())
                .Returns(Task.CompletedTask);
            cluster.Object.LazyQueryClient = LazyServiceShimFactory.Create(queryClient.Object);

            // Act

            var result = await cluster.Object.QueryAsync<TestClass>("SELECT * FROM `default`");

            // Assert

            Assert.Equal(queryResult.Object, result);
        }

        #endregion

        #region AnalyticsQueryAsync

        [Fact]
        public async Task AnalyticsQueryAsync_WithObject_Success()
        {
            // Arrange

            var analyticsResult = new Mock<IAnalyticsResult<TestClass>>();
            analyticsResult
                .SetupGet(m => m.MetaData)
                .Returns(new AnalyticsMetaData
                {
                    Status = AnalyticsStatus.Success
                });
            analyticsResult
                .SetupGet(m => m.RetryReason)
                .Returns(RetryReason.NoRetry);

            var analyticsClient = new Mock<IAnalyticsClient>();
            analyticsClient
                .Setup(m => m.QueryAsync<TestClass>(It.IsAny<string>(), It.IsAny<AnalyticsOptions>(), It.IsAny<IRequest>()))
                .ReturnsAsync(analyticsResult.Object);

#pragma warning disable CS0618 // Type or member is obsolete
            var options = new ClusterOptions().WithCredentials("u", "p")
                .WithConnectionString("couchbase://localhost");
#pragma warning restore CS0618 // Type or member is obsolete

            var cluster = new Mock<Cluster>(options)
            {
                CallBase = true
            };
            using var clusterObject = cluster.Object; // CallBase starts a real ClusterContext
            cluster
                .Setup(m => m.EnsureBootstrapped())
                .Returns(Task.CompletedTask);
            cluster.Object.LazyAnalyticsClient = LazyServiceShimFactory.Create(analyticsClient.Object);

            // Act

            var result = await cluster.Object.AnalyticsQueryAsync<TestClass>("SELECT * FROM `default`");

            // Assert

            Assert.Equal(analyticsResult.Object, result);
        }

        #endregion

        #region Helpers

        public class TestClass
        {
            public string Name { get; set; }
        }

        #endregion
    }
}
