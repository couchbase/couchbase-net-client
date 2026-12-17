using System;
using System.Collections.Generic;
using System.Threading;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Test.Common.Utils;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit.Abstractions;

namespace Couchbase.UnitTests.Core
{
    public abstract class ClusterNodeTestBase
    {
        // Bounds each wait, so a regression fails instead of hanging.
        protected static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        protected readonly ITestOutputHelper outputHelper;

        protected ClusterNodeTestBase(ITestOutputHelper outputHelper)
        {
            this.outputHelper = outputHelper;
        }

        private protected static ClusterContext CreateContextWithoutPolling()
        {
            // With no polling, only the event under test makes a refresher fetch.
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.EnableConfigPolling = false;
            return new ClusterContext(null, options);
        }

        /// <summary>
        /// A context with no polling that records each config it publishes.
        /// </summary>
        private protected static ClusterContext CreateContextThatRecordsConfigs(List<BucketConfig> published,
            string networkResolution = NetworkResolution.Auto, ILoggerFactory loggerFactory = null)
        {
            var configHandler = new Mock<IConfigHandler>();
            configHandler.Setup(x => x.PublishBucketConfig(It.IsAny<BucketConfig>())).Callback<BucketConfig>(published.Add);
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.EnableConfigPolling = false;
            options.NetworkResolution = networkResolution;
            options.AddClusterService(configHandler.Object);
            if (loggerFactory is not null)
            {
                options.WithLogging(loggerFactory);
            }

            return new ClusterContext(null, options);
        }

        private protected static Mock<IClusterNode> MockKvNode(IBucket owner, Action onFetch)
        {
            var node = new Mock<IClusterNode>();
            node.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort("node-0", 11210));
            node.SetupGet(x => x.HasKv).Returns(true);
            node.SetupGet(x => x.KeyEndPoints).Returns(new List<HostEndpointWithPort>());
            node.SetupProperty(x => x.Owner, owner);
            node.Setup(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Callback(onFetch)
                .ReturnsAsync((BucketConfig)null);
            node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Callback(onFetch)
                .ReturnsAsync((ClusterConfig)null);
            return node;
        }

        private protected ClusterNode CreateClusterNode(ClusterContext context, IConnectionPool connectionPool,
            string bucketName = null, string host = "localhost", ILogger<ClusterNode> logger = null)
        {
            var connectionPoolFactory = new Mock<IConnectionPoolFactory>();
            connectionPoolFactory.Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>())).Returns(connectionPool);

            return CreateClusterNode(context, connectionPoolFactory.Object, bucketName, host, logger);
        }

        private protected ClusterNode CreateClusterNode(ClusterContext context, IConnectionPoolFactory connectionPoolFactory,
            string bucketName = null, string host = "localhost", ILogger<ClusterNode> logger = null)
        {
            var loggerFactory = new TestOutputLoggerFactory(outputHelper);
            return new ClusterNode(
                context: context,
                connectionPoolFactory: connectionPoolFactory,
                logger: logger ?? new Logger<ClusterNode>(loggerFactory),
                operationBuilderPool: new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                circuitBreaker: new CircuitBreaker(new FakeTimeProvider(), new CircuitBreakerConfiguration { Enabled = false }),
                saslMechanismFactory: new Mock<ISaslMechanismFactory>().Object,
                redactor: new Redactor(RedactionLevel.None),
                endPoint: new HostEndpointWithPort(host, 11210),
                nodeAdapter: new NodeAdapter { Hostname = host },
                tracer: NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new Logger<KvConnectionInitializer>(loggerFactory),
                bucketName);
        }

        private protected ClusterNode MockClusterNode(string bucketName, string hostname = "localhost",
            ILogger<ClusterNode> logger = null, Mock<IConnectionPool> mockConnectionPool = null)
        {
            var pool = new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy());
            var loggerFactory = new TestOutputLoggerFactory(outputHelper);
            logger ??= new Logger<ClusterNode>(loggerFactory);
            mockConnectionPool ??= new Mock<IConnectionPool>();
            var owner = new Mock<IBucket>();
            owner.
                Setup(x => x.Name).
                Returns(bucketName);

            var mockConnectionPoolFactory = new Mock<IConnectionPoolFactory>();
            mockConnectionPoolFactory
                .Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>()))
                .Returns(mockConnectionPool.Object);

            var node1 = new ClusterNode(
                context: new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")),
                connectionPoolFactory: mockConnectionPoolFactory.Object,
                logger: logger,
                operationBuilderPool: pool,
                circuitBreaker: new CircuitBreaker(TimeProvider.System, new CircuitBreakerConfiguration { Enabled = true }),
                saslMechanismFactory: new Mock<Couchbase.Core.DI.ISaslMechanismFactory>().Object,
                redactor: new(Couchbase.Core.Logging.RedactionLevel.None),
                endPoint: new(hostname, 8091),
                nodeAdapter: new() { Hostname = hostname},
                tracer: new Couchbase.Core.Diagnostics.Tracing.NoopRequestTracer(),
                new Mock<IOperationConfigurator>().Object,
                new Logger<KvConnectionInitializer>(loggerFactory))
            {
                Owner = owner.Object,
            };

            return node1;
        }
    }
}
