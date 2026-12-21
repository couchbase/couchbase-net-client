using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Test.Common.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Couchbase.UnitTests.Core
{
    /// <summary>
    /// The service URIs and KV end points of a node after each adapter it gets must be those of a new node that got
    /// the last adapter as its first one.
    /// </summary>
    [Collection("ClusterNode")]
    public class ClusterNodeAdapterTests : ClusterNodeTestBase
    {
        private static readonly HostEndpointWithPort NodeEndPoint = new("node1.example.com", 11210);

        public ClusterNodeAdapterTests(ITestOutputHelper outputHelper) : base(outputHelper) { }

        public static IEnumerable<object[]> Changes()
        {
            foreach (var tls in new[] { false, true })
            {
                foreach (var name in AdapterChanges.Keys)
                {
                    yield return new object[] { name, tls };
                }
            }
        }

        private static readonly Dictionary<string, Action<NodeAdapter>> AdapterChanges = new()
        {
            ["Hostname"] = a => a.Hostname = "node2.example.com",
            ["MgmtApi"] = a => a.MgmtApi = 9091,
            ["MgmtApiSsl"] = a => a.MgmtApiSsl = 19091,
            ["N1Ql"] = a => a.N1Ql = 9093,
            ["N1QlSsl"] = a => a.N1QlSsl = 19093,
            ["Fts"] = a => a.Fts = 9094,
            ["FtsSsl"] = a => a.FtsSsl = 19094,
            ["Analytics"] = a => a.Analytics = 9095,
            ["AnalyticsSsl"] = a => a.AnalyticsSsl = 19095,
            ["Eventing"] = a => a.Eventing = 9096,
            ["EventingSsl"] = a => a.EventingSsl = 19096,
            ["Views"] = a => a.Views = 9092,
            ["ViewsSsl"] = a => a.ViewsSsl = 19092,
            ["KeyValue"] = a => a.KeyValue = 12210,
            ["KeyValueSsl"] = a => a.KeyValueSsl = 12207,
            ["NoKeyValuePort"] = a => a.KeyValue = 0,
            ["NoKeyValueSslPort"] = a => a.KeyValueSsl = 0,
            ["NoQuery"] = a => { a.N1Ql = 0; a.N1QlSsl = 0; },
            ["NoSearch"] = a => { a.Fts = 0; a.FtsSsl = 0; },
            ["NoAnalytics"] = a => { a.Analytics = 0; a.AnalyticsSsl = 0; },
            ["NoEventing"] = a => { a.Eventing = 0; a.EventingSsl = 0; },
            ["NoManagement"] = a => { a.MgmtApi = 0; a.MgmtApiSsl = 0; },
            ["NoViews"] = a => { a.Views = 0; a.ViewsSsl = 0; },
            ["NotKvNode"] = a => typeof(NodeAdapter).GetProperty(nameof(NodeAdapter.IsKvNode))!.SetValue(a, false),
        };

        // Ports that no service URI or KV end point of a node reads, so a change of one needs no rebuild.
        private static readonly HashSet<string> NotNodeAddresses = new()
        {
            nameof(NodeAdapter.Moxi), nameof(NodeAdapter.Projector), nameof(NodeAdapter.IndexAdmin),
            nameof(NodeAdapter.IndexScan), nameof(NodeAdapter.IndexHttp), nameof(NodeAdapter.IndexStreamInit),
            nameof(NodeAdapter.IndexStreamCatchup), nameof(NodeAdapter.IndexStreamMaint),
        };

        [Fact]
        public void EveryPortOfTheAdapter_IsCheckedOrKnownToBeUnused()
        {
            // A port added to NodeAdapter must get a change above, which fails until ClusterNode.HasNewAddresses
            // compares it, or must be listed as not an address of the node.
            var missing = typeof(NodeAdapter).GetProperties()
                .Where(static p => p.PropertyType == typeof(int) && p.CanWrite)
                .Select(static p => p.Name)
                .Where(static p => !AdapterChanges.ContainsKey(p) && !NotNodeAddresses.Contains(p))
                .ToList();

            Assert.True(missing.Count == 0, $"Ports that no test checks: {string.Join(", ", missing)}.");
        }

        [Theory]
        [MemberData(nameof(Changes))]
        public void SetAdapter_OneInputChanges_NodeMatchesANewNodeWithThatAdapter(string change, bool tls)
        {
            using var context = CreateContext(tls);
            using var node = CreateNode(context, Adapter());

            var changed = Adapter(change);
            node.NodesAdapter = changed;

            Assert.Same(changed, node.NodesAdapter);
            using (var expected = CreateNode(context, Adapter(change)))
            {
                AssertSameView(expected, node);
            }

            var back = Adapter();
            node.NodesAdapter = back;

            Assert.Same(back, node.NodesAdapter);
            using (var expected = CreateNode(context, Adapter()))
            {
                AssertSameView(expected, node);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SetAdapter_FromNullToAnAdapterAndBack_NodeMatchesANewNodeWithThatAdapter(bool tls)
        {
            using var context = CreateContext(tls);
            using var node = CreateNode(context, null);
            using (var expected = CreateNode(context, null))
            {
                AssertSameView(expected, node);
            }

            node.NodesAdapter = Adapter();

            using (var expected = CreateNode(context, Adapter()))
            {
                AssertSameView(expected, node);
            }

            node.NodesAdapter = null;

            Assert.Null(node.NodesAdapter);
            using (var expected = CreateNode(context, null))
            {
                AssertSameView(expected, node);
            }

            node.NodesAdapter = Adapter("Hostname");

            using (var expected = CreateNode(context, Adapter("Hostname")))
            {
                AssertSameView(expected, node);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SetAdapter_EqualAdapter_KeepsTheUrisAndKeyEndPointsAndStoresTheNewAdapter(bool tls)
        {
            using var context = CreateContext(tls);
            using var node = CreateNode(context, Adapter());
            var uris = Uris(node);
            var keyEndPoints = node.KeyEndPoints.ToList();
            var changes = 0;
            node.KeyEndPointsChanged += (_, _) => changes++;

            var equal = Adapter();
            equal.ConfigVersion = new ConfigVersion(1, 2);
            node.NodesAdapter = equal;

            Assert.Same(equal, node.NodesAdapter);
            Assert.Equal(new ConfigVersion(1, 2), node.ConfigVersion);
            var after = Uris(node);
            for (var i = 0; i < uris.Length; i++)
            {
                Assert.Same(uris[i], after[i]);
            }

            Assert.Equal(keyEndPoints, node.KeyEndPoints);
            Assert.Equal(0, changes);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SetAdapter_EqualAdapterWithoutManagement_LogsNoServicePointError(bool tls)
        {
            // On .NET Framework a node with no management port has no management URI, and the service point options
            // are set again on each adapter with the same addresses.
            var logger = new Mock<ILogger<ClusterNode>>();
            using var context = CreateContext(tls);
            using var node = CreateNode(context, Adapter("NoManagement"), logger.Object);
            logger.Invocations.Clear();

            var equal = Adapter("NoManagement");
            equal.ConfigVersion = new ConfigVersion(1, 2);
            node.NodesAdapter = equal;

            logger.Verify(
                x => x.Log(
                    LogLevel.Information,
                    It.IsAny<EventId>(),
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception>(),
                    It.IsAny<Func<It.IsAnyType, Exception, string>>()),
                Times.Never);
        }

        private static NodeAdapter Adapter(string change = null)
        {
            var adapter = new NodeAdapter
            {
                Hostname = "node1.example.com",
                MgmtApi = 8091,
                MgmtApiSsl = 18091,
                KeyValue = 11210,
                KeyValueSsl = 11207,
                Views = 8092,
                ViewsSsl = 18092,
                N1Ql = 8093,
                N1QlSsl = 18093,
                Fts = 8094,
                FtsSsl = 18094,
                Analytics = 8095,
                AnalyticsSsl = 18095,
                Eventing = 8096,
                EventingSsl = 18096,
            };
            if (change is not null)
            {
                AdapterChanges[change](adapter);
            }

            return adapter;
        }

        private static ClusterContext CreateContext(bool tls)
        {
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.EnableConfigPolling = false;
            options.EnableTls = tls;
            return new ClusterContext(null, options);
        }

        private ClusterNode CreateNode(ClusterContext context, NodeAdapter nodeAdapter, ILogger<ClusterNode> logger = null)
        {
            var loggerFactory = new TestOutputLoggerFactory(outputHelper);
            var connectionPoolFactory = new Mock<IConnectionPoolFactory>();
            connectionPoolFactory.Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>()))
                .Returns(new Mock<IConnectionPool>().Object);
            return new ClusterNode(
                context: context,
                connectionPoolFactory: connectionPoolFactory.Object,
                logger: logger ?? new Logger<ClusterNode>(loggerFactory),
                operationBuilderPool: new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                circuitBreaker: new CircuitBreaker(new FakeTimeProvider(), new CircuitBreakerConfiguration { Enabled = false }),
                saslMechanismFactory: new Mock<ISaslMechanismFactory>().Object,
                redactor: new Redactor(RedactionLevel.None),
                endPoint: NodeEndPoint,
                nodeAdapter: nodeAdapter,
                tracer: NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new Logger<KvConnectionInitializer>(loggerFactory));
        }

        private static Uri[] Uris(ClusterNode node) =>
            new[] { node.QueryUri, node.SearchUri, node.AnalyticsUri, node.ViewsUri, node.ManagementUri, node.EventingUri };

        private static void AssertSameView(ClusterNode expected, ClusterNode actual)
        {
            Assert.Equal(Uris(expected).Select(static u => u?.ToString()), Uris(actual).Select(static u => u?.ToString()));
            Assert.Equal(Uris(expected), Uris(actual));

            // The order of the KV end points depends on the history of the node, so they compare as a set.
            Assert.Equal(expected.KeyEndPoints.Select(static e => e.ToString()).OrderBy(static e => e, StringComparer.Ordinal),
                actual.KeyEndPoints.Select(static e => e.ToString()).OrderBy(static e => e, StringComparer.Ordinal));
            Assert.Equal(expected.KeyEndPoints.Count, actual.KeyEndPoints.Count);
        }
    }
}
