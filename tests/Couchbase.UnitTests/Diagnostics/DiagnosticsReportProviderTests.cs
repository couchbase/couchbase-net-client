using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.View;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Sharding;
using Couchbase.Diagnostics;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Couchbase.Utils;
using Couchbase.Views;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Diagnostics
{
    public class DiagnosticsReportProviderTests
    {
        // Only bounds a test that hangs.
        private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(10);

        [Theory]
        [InlineData("http://node1:8093/query/service", "/admin/ping", "http://node1:8093/admin/ping")]
        [InlineData("http://node1:8095/analytics/service", "/admin/ping", "http://node1:8095/admin/ping")]
        [InlineData("http://node1:8094/", "/api/ping", "http://node1:8094/api/ping")]
        [InlineData("https://node1:18093/query/service", "/admin/ping", "https://node1:18093/admin/ping")]
        public void BuildPingUri_Keeps_The_Node_Host_And_Port(string serviceUri, string pingPath, string expected)
        {
            //act

            var uri = DiagnosticsReportProvider.BuildPingUri(new Uri(serviceUri), pingPath);

            //assert

            Assert.Equal(expected, uri.ToString());
        }

        [Fact]
        public void BuildPingUri_Is_Null_Without_A_Service_Uri()
        {
            Assert.Null(DiagnosticsReportProvider.BuildPingUri(null, DiagnosticsReportProvider.AdminPingPath));
        }

        [Fact]
        public async Task PingHttpServiceAsync_Requests_The_Given_Uri()
        {
            //arrange

            Uri requested = null;
            var factory = CreateFactory(request =>
            {
                requested = request.RequestUri;
                return new HttpResponseMessage(HttpStatusCode.OK);
            });

            //act

            await DiagnosticsReportProvider.PingHttpServiceAsync(factory, new Uri("http://node1:8093/admin/ping"),
                TimeSpan.FromSeconds(10), CancellationToken.None);

            //assert

            Assert.Equal("http://node1:8093/admin/ping", requested.ToString());
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.NotFound)]
        [InlineData(HttpStatusCode.InternalServerError)]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        public async Task PingHttpServiceAsync_Throws_On_A_Failure_Status(HttpStatusCode statusCode)
        {
            //arrange

            var factory = CreateFactory(_ => new HttpResponseMessage(statusCode));

            //act, assert

            await Assert.ThrowsAsync<HttpRequestException>(() =>
                DiagnosticsReportProvider.PingHttpServiceAsync(factory, new Uri("http://node1:8093/admin/ping"),
                    TimeSpan.FromSeconds(10), CancellationToken.None));
        }

        [Fact]
        public async Task PingHttpServiceAsync_Honours_The_Supplied_Token()
        {
            //arrange

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var factory = CreateFactory(_ => new HttpResponseMessage(HttpStatusCode.OK));

            //act, assert

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                DiagnosticsReportProvider.PingHttpServiceAsync(factory, new Uri("http://node1:8093/admin/ping"),
                    TimeSpan.FromMinutes(1), cts.Token));
        }

        [Fact]
        public async Task PingHttpServiceAsync_Without_A_Token_Uses_The_Service_Timeout()
        {
            //arrange

            var factory = CreateFactory(_ => new HttpResponseMessage(HttpStatusCode.OK));

            //act, assert

            // A generous timeout must not cancel a healthy ping.
            await DiagnosticsReportProvider.PingHttpServiceAsync(factory, new Uri("http://node1:8093/admin/ping"),
                TimeSpan.FromMinutes(1), CancellationToken.None);
        }

        [Fact]
        public async Task PingHttpServiceAsync_Ignores_The_Client_Default_Timeout()
        {
            //arrange

            var factory = new MockHttpClientFactory(() =>
                new HttpClient(new DelayingHttpMessageHandler(TimeSpan.FromMilliseconds(200)))
                {
                    Timeout = TimeSpan.FromMilliseconds(20)
                });

            //act, assert

            await DiagnosticsReportProvider.PingHttpServiceAsync(factory, new Uri("http://node1:8093/admin/ping"),
                TimeSpan.FromMinutes(1), CancellationToken.None);
        }

        [Fact]
        public async Task PingHttpServiceAsync_Applies_The_Service_Timeout_To_A_Live_Token()
        {
            //arrange

            using var external = new CancellationTokenSource();
            var factory = new MockHttpClientFactory(() =>
                new HttpClient(new DelayingHttpMessageHandler(TimeSpan.FromMinutes(1))));

            //act, assert

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                DiagnosticsReportProvider.PingHttpServiceAsync(factory, new Uri("http://node1:8093/admin/ping"),
                    TimeSpan.FromMilliseconds(50), external.Token));

            Assert.False(external.IsCancellationRequested);
        }

        // RFC 0087: pings count in the periodic stats, so a ping that fails is an error of the service pinged.
        [Fact]
        public async Task PingHttpServiceAsync_FailureStatus_IsOneError()
        {
            var factory = CreateFactory(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            factory.PeriodicStats = new PeriodicStatsCollector(new FakeTimeProvider());

            await Assert.ThrowsAsync<HttpRequestException>(() => PingQuery(factory, TimeSpan.FromMinutes(1)).WaitAsync(Backstop));

            Assert.Equal("HttpRequest=1", QueryErrors(factory));
        }

        [Fact]
        public async Task PingHttpServiceAsync_Success_IsNoError()
        {
            var factory = CreateFactory(_ => new HttpResponseMessage(HttpStatusCode.OK));
            factory.PeriodicStats = new PeriodicStatsCollector(new FakeTimeProvider());

            await PingQuery(factory, TimeSpan.FromMinutes(1)).WaitAsync(Backstop);

            Assert.Equal("", QueryErrors(factory));
        }

        // The timeout of the service and a cancel by the caller both come as an OperationCanceledException.
        [Theory]
        [InlineData(false, "UnambiguousTimeout=1")]
        [InlineData(true, "RequestCanceled=1")]
        public async Task PingHttpServiceAsync_CountsATimeoutApartFromACancel(bool callerCancels, string expected)
        {
            using var caller = new CancellationTokenSource();
            var factory = new MockHttpClientFactory(() =>
                new HttpClient(new DelayingHttpMessageHandler(Timeout.InfiniteTimeSpan)))
            {
                PeriodicStats = new PeriodicStatsCollector(new FakeTimeProvider()),
            };
            if (callerCancels)
            {
                caller.Cancel();
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                PingQuery(factory, callerCancels ? TimeSpan.FromMinutes(1) : TimeSpan.Zero, caller.Token).WaitAsync(Backstop));

            Assert.Equal(expected, QueryErrors(factory));
        }

        [Theory]
        [InlineData(false, "UnambiguousTimeout=1")]
        [InlineData(true, "RequestCanceled=1")]
        public async Task CreatePingReportAsync_FailedKvPing_IsOneError(bool callerCancels, string expected)
        {
            using var caller = new CancellationTokenSource();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<TimeProvider>(new FakeTimeProvider());
            using var context = new ClusterContext(null, options);
            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.EndPoint).Returns(new IPEndPoint(IPAddress.Loopback, 11210));
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.GetConnections()).Returns(new[] { connection.Object });
            var node = new Mock<IClusterNode>();
            node.SetupGet(n => n.HasKv).Returns(true);
            node.SetupGet(n => n.EndPoint).Returns(new HostEndpointWithPort("node1", 11210));
            node.SetupGet(n => n.ConnectionPool).Returns(pool.Object);
            node.Setup(n => n.ExecuteOp(connection.Object, It.IsAny<IOperation>(), It.IsAny<CancellationTokenPair>()))
                .Returns(() =>
                {
                    if (callerCancels)
                    {
                        caller.Cancel();
                    }

                    return Task.FromException<ResponseStatus>(new OperationCanceledException());
                });
            context.Topology.AddNode(node.Object);

            var report = await DiagnosticsReportProvider.CreatePingReportAsync(context, null, null,
                new PingOptions { ServiceTypesValue = new[] { ServiceType.KeyValue }, Token = caller.Token })
                .WaitAsync(Backstop);

            Assert.Equal(ServiceState.Error, Assert.Single(report.Services["kv"]).State);
            Assert.Equal(expected, Errors(context.PeriodicStats, StatsService.Kv));
        }

#pragma warning disable CS0618 // The view service is deprecated, but it is still pinged.
        // The ping asks for a view that does not exist, so "not found" is the answer of a healthy node.
        [Theory]
        [InlineData(true, ServiceState.Ok, "")]
        [InlineData(false, ServiceState.Error, "InvalidArgument=1")]
        public async Task CreatePingReportAsync_ViewPing_CountsOnlyARealError(bool notFound, ServiceState state, string expected)
        {
            var viewClient = new Mock<IViewClient>();
            viewClient.Setup(c => c.ExecuteAsync<object, object>(It.IsAny<IViewQuery>()))
                .ThrowsAsync(notFound ? new ViewNotFoundException("x") : new InvalidArgumentException("x"));
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<TimeProvider>(new FakeTimeProvider());
            options.AddClusterService(viewClient.Object);
            using var context = new ClusterContext(null, options);
            var bucket = new CouchbaseBucket("default", context, Mock.Of<IScopeFactory>(),
                context.ServiceProvider.GetRequiredService<IRetryOrchestrator>(), Mock.Of<IVBucketKeyMapperFactory>(),
                NullLogger<CouchbaseBucket>.Instance, new Redactor(RedactionLevel.None), NoopRequestTracer.Instance,
                Mock.Of<IOperationConfigurator>(), new BestEffortRetryStrategy(), new BucketConfig(),
                context.ServiceProvider.GetRequiredService<IConfigRefresherFactory>());
            var node = new Mock<IClusterNode>();
            node.SetupGet(n => n.HasViews).Returns(true);
            node.SetupGet(n => n.Owner).Returns(bucket);
            node.SetupGet(n => n.KeyEndPoints).Returns(new ReadOnlyObservableCollection<HostEndpointWithPort>(
                new ObservableCollection<HostEndpointWithPort>()));
            node.SetupGet(n => n.EndPoint).Returns(new HostEndpointWithPort("node1", 11210));
            node.SetupGet(n => n.ViewsUri).Returns(new Uri("http://node1:8092"));
            bucket.Nodes.Add(node.Object);
            context.RegisterBucket(bucket);

            var report = await DiagnosticsReportProvider.CreatePingReportAsync(context, null, null,
                new PingOptions { ServiceTypesValue = new[] { ServiceType.Views } }).WaitAsync(Backstop);

            Assert.Equal(state, Assert.Single(report.Services["view"]).State);
            Assert.Equal(expected, Errors(context.PeriodicStats, StatsService.Views));
        }
#pragma warning restore CS0618

        private static Task PingQuery(MockHttpClientFactory factory, TimeSpan timeout, CancellationToken token = default) =>
            DiagnosticsReportProvider.PingHttpServiceAsync(factory, new Uri("http://node1:8093/admin/ping"), timeout,
                token, StatsService.Query);

        private static string QueryErrors(MockHttpClientFactory factory) =>
            Errors(factory.PeriodicStats, StatsService.Query);

        private static string Errors(PeriodicStatsCollector stats, StatsService service) =>
            string.Join(" ", stats.Collect().Services.Where(s => s.Service == service)
                .SelectMany(s => s.Errors).Select(e => e.Key + "=" + e.Value));

        [Fact]
        public async Task CreatePingReportAsync_Reports_Host_And_Port_As_The_Remote()
        {
            //arrange

            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<ICouchbaseHttpClientFactory, MockHttpClientFactory>(
                CreateFactory(_ => new HttpResponseMessage(HttpStatusCode.OK)));

            var context = new ClusterContext(null, options);
            var node = new Mock<IClusterNode>();
            node.SetupGet(x => x.HasQuery).Returns(true);
            node.SetupGet(x => x.QueryUri).Returns(new Uri("http://node1:8093/query/service"));
            node.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort("node1", 8093));
            context.Topology.AddNode(node.Object);

            //act

            var report = await DiagnosticsReportProvider.CreatePingReportAsync(context, null, bucketName: null,
                new PingOptions { ServiceTypesValue = new[] { ServiceType.Query } });

            //assert

            var entry = Assert.Single(report.Services["n1ql"]);
            Assert.Equal("node1:8093", entry.Remote);
        }

        [Fact]
        public async Task CreatePingReportAsync_Pings_A_Host_Once_When_Several_Buckets_Own_It()
        {
            //arrange

            var pings = 0;
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<ICouchbaseHttpClientFactory, MockHttpClientFactory>(
                CreateFactory(_ =>
                {
                    Interlocked.Increment(ref pings);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }));

            var context = new ClusterContext(null, options);
            foreach (var bucketName in new[] { "bucket1", "bucket2" })
            {
                var node = new Mock<IClusterNode>();
                node.SetupGet(x => x.HasQuery).Returns(true);
                node.SetupGet(x => x.QueryUri).Returns(new Uri("http://node1:8093/query/service"));
                node.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort("node1", 11210));
                node.SetupGet(x => x.BucketName).Returns(bucketName);
                context.Topology.AddNode(node.Object);
            }

            //act

            var report = await DiagnosticsReportProvider.CreatePingReportAsync(context, null, bucketName: null,
                new PingOptions { ServiceTypesValue = new[] { ServiceType.Query } });

            //assert

            var entry = Assert.Single(report.Services["n1ql"]);
            Assert.Equal(ServiceState.Ok, entry.State);
            Assert.Equal(1, pings);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void NewestPerNode_Keeps_The_Copy_With_The_Newest_Config(bool staleFirst)
        {
            //arrange

            var stale = CreateNode("node1", hasQuery: false, revision: 1);
            var fresh = CreateNode("node1", hasQuery: true, revision: 2);
            var other = CreateNode("node2", hasQuery: true, revision: 1);
            var nodes = staleFirst ? new[] { stale, fresh, other } : new[] { fresh, stale, other };

            //act

            var kept = DiagnosticsReportProvider.NewestPerNode(nodes).Select(x => x.Node).ToList();

            //assert

            Assert.Equal(2, kept.Count);
            Assert.Contains(fresh, kept);
            Assert.Contains(other, kept);
        }

        [Fact]
        public void NewestPerNode_Keeps_The_Latest_Activity_Across_Copies()
        {
            //arrange

            var recent = new DateTime(2026, 9, 15, 12, 0, 0, DateTimeKind.Utc);
            var stale = CreateNode("node1", hasQuery: true, revision: 1, lastQueryActivity: recent);
            var fresh = CreateNode("node1", hasQuery: true, revision: 2, lastQueryActivity: null);

            //act

            var host = Assert.Single(DiagnosticsReportProvider.NewestPerNode(new[] { fresh, stale }));

            //assert

            Assert.Same(fresh, host.Node);
            Assert.Equal(recent, host.LastQueryActivity);
            Assert.Null(host.LastSearchActivity);
        }

        [Fact]
        public void NewestPerNode_Keeps_Nodes_With_No_KV_That_Share_A_Host()
        {
            //arrange

            // On a local Docker cluster every node has the external host localhost, so nodes with no K/V share localhost:0.
            var query = CreateNode("localhost", hasQuery: true, revision: 1, port: 0, nodeId: new HostEndpointWithPort("172.18.0.4", 8091));
            var search = CreateNode("localhost", hasQuery: false, revision: 1, port: 0, nodeId: new HostEndpointWithPort("172.18.0.5", 8091));

            //act

            var kept = DiagnosticsReportProvider.NewestPerNode(new[] { query, search }).Select(x => x.Node).ToList();

            //assert

            Assert.Equal(2, kept.Count);
            Assert.Contains(query, kept);
            Assert.Contains(search, kept);
        }

        private static IClusterNode CreateNode(string host, bool hasQuery, ulong revision, DateTime? lastQueryActivity = null,
            int port = 11210, HostEndpointWithPort? nodeId = null)
        {
            var node = new Mock<IClusterNode>();
            node.SetupGet(x => x.HasQuery).Returns(hasQuery);
            node.SetupGet(x => x.EndPoint).Returns(new HostEndpointWithPort(host, port));
            node.SetupGet(x => x.NodesAdapter).Returns(new NodeAdapter { ConfigVersion = new ConfigVersion(0, revision), NodeId = nodeId });
            node.SetupGet(x => x.LastQueryActivity).Returns(lastQueryActivity);
            return node.Object;
        }

        // NCBC-3616. A KV endpoint's id is the connection ID sent to the server in HELLO, as the logs show it.
        [Fact]
        public void CreateEndpointHealth_KvConnection_IdIsTheHelloConnectionId()
        {
            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ConnectionId).Returns(0xa1b2c3d4UL);
            connection.SetupGet(c => c.ContextId).Returns("00000f0c1a2b3c4d/00000000a1b2c3d4");
            connection.SetupGet(c => c.EndPoint).Returns(new IPEndPoint(IPAddress.Loopback, 11210));

            var health = DiagnosticsReportProvider.CreateEndpointHealth("default", DateTime.UtcNow, connection.Object, ping: true);

            Assert.Equal("00000f0c1a2b3c4d/00000000a1b2c3d4", health.Id);
        }

        private static MockHttpClientFactory CreateFactory(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
            new(() => new HttpClient(FakeHttpMessageHandler.Create(handler)));

        /// <summary>
        /// Stands in for a node that accepts the connection and never answers.
        /// </summary>
        private sealed class DelayingHttpMessageHandler : HttpMessageHandler
        {
            private readonly TimeSpan _delay;

            public DelayingHttpMessageHandler(TimeSpan delay)
            {
                _delay = delay;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                await Task.Delay(_delay, cancellationToken).ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        }
    }
}
