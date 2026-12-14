using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Diagnostics;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Microsoft.Extensions.Logging;
using Moq;
using Couchbase.Management.Collections;
using Xunit;
using Couchbase.Core.Configuration.Server;
using Couchbase.UnitTests.Helpers;

namespace Couchbase.UnitTests
{
    public class CouchbaseBucketTests
    {
        [Fact]
        public async Task Scope_DoesNotThrow_ScopeNoteFoundException()
        {
            var bucket = new CouchbaseBucket("default",
                new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")),
                new Mock<IScopeFactory>().Object,
                new Mock<IRetryOrchestrator>().Object,
                new Mock<IVBucketKeyMapperFactory>().Object,
                new Mock<ILogger<CouchbaseBucket>>().Object,
                new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                new BucketConfig(),
                new Mock<IConfigRefresherFactory>().Object);

            bucket.Scope("doesnotexist");
            await bucket.ScopeAsync("doesnotexist");
        }

        // NCBC-4446. A scope name is metadata, so the scope lookup log tags it for redaction as metadata.
        [Fact]
        public void Scope_TagsTheScopeNameAsMetadata()
        {
            var logger = new ListLogger<CouchbaseBucket>();
            var bucket = new CouchbaseBucket("default",
                new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")),
                new Mock<IScopeFactory>().Object,
                new Mock<IRetryOrchestrator>().Object,
                new Mock<IVBucketKeyMapperFactory>().Object,
                logger,
                new Redactor(RedactionLevel.Full),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                new BucketConfig(),
                new Mock<IConfigRefresherFactory>().Object);

            bucket.Scope("inventory");

            Assert.Contains("Fetching scope <md>inventory</md>", logger.Messages);
        }

        [Fact]
        public async Task WaitUntilReadyAsync_Offline_DesiredState_Throws_InvalidArgumentException()
        {
            var bucket = CreateBucket();

            await Assert.ThrowsAsync<InvalidArgumentException>(() => bucket.WaitUntilReadyAsync(TimeSpan.FromSeconds(1),
                new WaitUntilReadyOptions().DesiredState(ClusterState.Offline)));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public async Task WaitUntilReadyAsync_NonPositive_Timeout_Throws_UnambiguousTimeoutException(int seconds)
        {
            var bucket = CreateBucket();

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() =>
                bucket.WaitUntilReadyAsync(TimeSpan.FromSeconds(seconds)));
        }

        [Fact]
        public async Task WaitUntilReadyAsync_Without_A_Config_Or_Nodes_Times_Out()
        {
            var bucket = CreateBucket(config: null);

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() =>
                bucket.WaitUntilReadyAsync(TimeSpan.FromMilliseconds(100)));
        }

        [Fact]
        public async Task ForceConfigUpdateAsync_WhenTheFetchFails_DoesNotThrow()
        {
            // Best effort, so the operation that asked for it goes on to its retry.
            var bucket = CreateBucket();
            var node = new Mock<IClusterNode>();
            node.SetupGet(x => x.HasKv).Returns(true);
            node.SetupGet(x => x.KeyEndPoints).Returns(new List<HostEndpointWithPort>());
            node.SetupGet(x => x.ConnectionPool).Returns(new Mock<IConnectionPool>().Object);
            node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TemporaryFailureException());
            bucket.Nodes.Add(node.Object);

            await bucket.ForceConfigUpdateAsync();

            node.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()));
        }

        private static CouchbaseBucket CreateBucket() => CreateBucket(new BucketConfig());

        private static CouchbaseBucket CreateBucket(BucketConfig config) =>
            new("default",
                new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")),
                new Mock<IScopeFactory>().Object,
                new Mock<IRetryOrchestrator>().Object,
                new Mock<IVBucketKeyMapperFactory>().Object,
                new Mock<ILogger<CouchbaseBucket>>().Object,
                new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                config,
                new Mock<IConfigRefresherFactory>().Object);
    }
}
