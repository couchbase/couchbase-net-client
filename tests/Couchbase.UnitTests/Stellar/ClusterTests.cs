#if NETCOREAPP3_1_OR_GREATER
using System;
using System.Net.Http;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core.Diagnostics;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.Retry;
using Couchbase.Management.Buckets;
using Couchbase.Management.Query;
using Couchbase.Management.Search;
using Couchbase.Protostellar.Query.V1;
using Couchbase.Query;
using Couchbase.Search.Queries.Simple;
using Couchbase.Stellar;
using Couchbase.Stellar.Core;
using Couchbase.Stellar.Search;
using Couchbase.Stellar.Util;
using Microsoft.Extensions.DependencyInjection;
using Couchbase.UnitTests.Utils;
using Grpc.Core;
using Grpc.Net.Client;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Stellar;

public class ClusterTests
{
      #region Stellar

      [Fact]
      public async Task Throw_FeatureNotAvailableException_Diagnostics()
      {
          await using var cluster = await CreateCluster();
          await Assert.ThrowsAsync<FeatureNotAvailableException>(async () => await cluster.DiagnosticsAsync());
      }

      [Fact]
      public async Task Throw_FeatureNotAvailableException_Ping()
      {
          await using var cluster = await CreateCluster();
          await Assert.ThrowsAsync<FeatureNotAvailableException>(async () => await cluster.PingAsync());
      }

      [Fact]
      public async Task Throw_FeatureNotAvailableException_Users()
      {
          await using var cluster = await CreateCluster();
          Assert.Throws<FeatureNotAvailableException>(() => cluster.Users);
      }

      [Fact]
      public async Task Throw_FeatureNotAvailableException_EventingFunctions()
      {
          await using var cluster = await CreateCluster();
          Assert.Throws<FeatureNotAvailableException>(() => cluster.EventingFunctions);
      }


      [Fact]
      public async Task WaitUntilReadyAsync_ZeroTimeout_ThrowsUnambiguousTimeout()
      {
          // NCBC-4269 / RFC 77 CNG-1: WaitUntilReady is now implemented (no longer FeatureNotAvailable).
          // A non-positive timeout has already elapsed, matching the classic cluster contract. The
          // serving/retry/delegation behavior is covered in StellarWaitUntilReadyTests.
          await using var cluster = await CreateCluster();
          await Assert.ThrowsAsync<UnambiguousTimeoutException>(async () => await cluster.WaitUntilReadyAsync(TimeSpan.Zero));
      }

      [Fact]
      public async Task Throw_FeatureNotAvailableException_AnalyticsIndexes()
      {
          await using var cluster = await CreateCluster();
          Assert.Throws<FeatureNotAvailableException>(() => cluster.AnalyticsIndexes);
      }

      [Fact]
      public async Task Throw_FeatureNotAvailableException_ConversationalQuery()
      {
          await using var cluster = await CreateCluster();
          Assert.Throws<FeatureNotAvailableException>(() => cluster.ConversationalQuery);
      }

      [Fact]
      public async Task ClusterServices_Returns_Valid_ServiceProvider()
      {
          await using var cluster = await CreateCluster();
          var serviceProvider = cluster.ClusterServices;
          Assert.NotNull(serviceProvider);
          Assert.NotNull(serviceProvider.GetService(typeof(IRequestTracer)));
      }

      [Fact]
      public async Task Throw_CouchbaseException_On_Cluster_QueryAsync_If_ConnectAsync_Fails()
      {
          await using var cluster = await CreateCluster();
          await Assert.ThrowsAnyAsync<CouchbaseException>(async () => await cluster.QueryAsync<dynamic>("SELECT d.* from default2 as d;"));
      }

      [Fact]
      public async Task Throw_CouchbaseException_On_Cluster_AnalyticsQueryAsync_If_ConnectAsync_Fails()
      {
          await using var cluster = await CreateCluster();
          await Assert.ThrowsAnyAsync<Exception>(async () =>
          {
              var result = await cluster.AnalyticsQueryAsync<dynamic>("SELECT 1;");
              await foreach (var _ in result.Rows) { }
          });
      }

      [Theory]
      [InlineData("couchbase://127.0.0.1:1", typeof(Cluster))]
      [InlineData("couchbases://127.0.0.1:1", typeof(Cluster))]
#if NETCOREAPP3_1_OR_GREATER
      [InlineData("couchbase2://127.0.0.1:1", typeof(Couchbase.Stellar.StellarCluster))]
#endif
      public async Task Test_Schema_Delivers_The_Correct_ICluster_Impl(string connectionString, Type type)
      {
#pragma warning disable CS0618 // Type or member is obsolete
          var options = new ClusterOptions().WithCredentials("Administrator", "password");
#pragma warning restore CS0618 // Type or member is obsolete
          // Classic schemes do DNS SRV lookup during bootstrap which adds several seconds
          // before bootstrap gives up against the unreachable host. The host is an IP address,
          // not a name, so that no case depends on the machine's DNS resolver.
          options.WithFastFailTimeouts(FastFailServices.DisableDnsSrv);
          await using var cluster = await Cluster.ConnectAsync(connectionString,options);

          Assert.IsType(type, cluster);
      }

      public async Task<ICluster> CreateCluster()
      {
          // An unreachable IP address and port rather than a host name, so no run depends on DNS.
          var connectionString = "couchbase2://127.0.0.1:1";

#pragma warning disable CS0618 // Type or member is obsolete
          var options = new ClusterOptions().WithCredentials("Administrator", "password");
          // Tests using this helper exercise Query/Analytics; shorten those so the failing op
          // surfaces a CouchbaseException quickly instead of waiting the default 75s.
          options.WithFastFailTimeouts(FastFailServices.Query | FastFailServices.Analytics);
          options.HttpIgnoreRemoteCertificateMismatch = true;
          options.KvIgnoreRemoteCertificateNameMismatch = true;
#pragma warning restore CS0618 // Type or member is obsolete

          return await Cluster.ConnectAsync(connectionString,options);
      }

      [Fact]
      public async Task Dispose_Disposes_Owned_HttpHandler()
      {
#pragma warning disable CS0618 // Type or member is obsolete
          var options = new ClusterOptions().WithCredentials("Administrator", "password");
#pragma warning restore CS0618 // Type or member is obsolete

          // Real-connect path: the cluster builds and owns the SocketsHttpHandler behind the channel.
          var cluster = (StellarCluster)await Cluster.ConnectAsync("couchbase2://127.0.0.1:1", options);
          var handler = cluster.OwnedHttpHandler;
          Assert.NotNull(handler);

          await cluster.DisposeAsync();

          // A disposed SocketsHttpHandler throws ObjectDisposedException when used, proving the
          // cluster released the transport (and its keep-alive timers) rather than leaking it.
          using var client = new HttpClient(handler!, disposeHandler: false);
          await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetAsync("http://localhost/"));
      }
      #endregion

      #region RequestTracer

      [Theory]
      [InlineData(ObservabilitySemanticConvention.Legacy)]
      [InlineData(ObservabilitySemanticConvention.Modern)]
      [InlineData(ObservabilitySemanticConvention.Both)]
      public void RequestTracerWrapper_Create_Wraps_Tracer_With_Configured_Convention(ObservabilitySemanticConvention convention)
      {
          var inner = new Mock<IRequestTracer>().Object;
          var options = new ClusterOptions { ObservabilitySemanticConvention = convention };
          options.TracingOptions.RequestTracer = inner;

          var tracer = RequestTracerWrapper.Create(options);

          var wrapper = Assert.IsType<RequestTracerWrapper>(tracer);
          Assert.Same(inner, wrapper.InnerTracer);
          Assert.Equal(convention, wrapper.Convention);
      }

      [Fact]
      public void ServiceProvider_Tracer_Has_Configured_Convention()
      {
          // StellarCluster takes its tracer from this provider, so there is only one wrapper.
          var options = new ClusterOptions { ObservabilitySemanticConvention = ObservabilitySemanticConvention.Modern };
          options.TracingOptions.RequestTracer = new Mock<IRequestTracer>().Object;

          var tracer = options.BuildServiceProvider().GetRequiredService<IRequestTracer>();

          Assert.Equal(ObservabilitySemanticConvention.Modern, Assert.IsType<RequestTracerWrapper>(tracer).Convention);
      }

      [Fact]
      public void RequestTracerWrapper_Create_Returns_Noop_When_Tracing_Disabled()
      {
          var options = new ClusterOptions();
          options.TracingOptions.RequestTracer = new Mock<IRequestTracer>().Object;
          options.TracingOptions.Enabled = false;

          Assert.Same(NoopRequestTracer.Instance, RequestTracerWrapper.Create(options));
      }

      [Fact]
      public void RequestTracerWrapper_Create_Returns_Noop_For_Noop_Tracer()
      {
          var options = new ClusterOptions();
          options.TracingOptions.RequestTracer = NoopRequestTracer.Instance;

          Assert.Same(NoopRequestTracer.Instance, RequestTracerWrapper.Create(options));
      }

      [Fact]
      public void RequestTracerWrapper_Create_Modern_Span_Gets_Db_System_Name()
      {
          // The FIT driver asserts db.system.name = couchbase on couchbase2 spans when the
          // stable convention is selected (NCBC-4429).
          var attributes = new System.Collections.Generic.Dictionary<string, string>();
          var innerSpan = new Mock<IRequestSpan>();
          innerSpan.Setup(s => s.SetAttribute(It.IsAny<string>(), It.IsAny<string>()))
              .Callback<string, string>((k, v) => attributes[k] = v)
              .Returns(innerSpan.Object);
          var inner = new Mock<IRequestTracer>();
          inner.Setup(t => t.RequestSpan(It.IsAny<string>(), It.IsAny<IRequestSpan>())).Returns(innerSpan.Object);
          var options = new ClusterOptions { ObservabilitySemanticConvention = ObservabilitySemanticConvention.Modern };
          options.TracingOptions.RequestTracer = inner.Object;

          var span = RequestTracerWrapper.Create(options).RequestSpan("replace");
          span.SetAttribute(OuterRequestSpans.Attributes.System.Key, OuterRequestSpans.Attributes.System.Value);

          Assert.Equal("couchbase", attributes["db.system.name"]);
          Assert.False(attributes.ContainsKey("db.system"));
      }

      #endregion

      [Fact]
      public async Task Buckets_Are_Cached()
      {
          var cluster = CreateClusterFromMocks();
          var bucket1 = await cluster.BucketAsync("default");
          var bucket2 = await cluster.BucketAsync("default");

          Assert.Equal(bucket1.GetHashCode(), bucket2.GetHashCode());
      }

      [Fact]
      public async Task Disposed_Buckets_Are_Removed_From_Cache()
      {
          var cluster = CreateClusterFromMocks();
          var bucket1 = await cluster.BucketAsync("default");

          bucket1.Dispose();

          var clusterExt = (IClusterExtended)cluster;
          Assert.False(clusterExt.BucketExists("default"));
      }

      [Fact]
      public async Task Dispose_Removes_All_Buckets()
      {
          var cluster = CreateClusterFromMocks();
          var bucket1 = await cluster.BucketAsync("default");
          var bucket2 = await cluster.BucketAsync("default1");

          cluster.Dispose();

          var clusterExt = (IClusterExtended)cluster;
          Assert.False(clusterExt.BucketExists("default"));
          Assert.False(clusterExt.BucketExists("default1"));
      }

      [Fact]
      public void Cluster_Can_Be_Mocked()
      {
          var cluster = CreateClusterFromMocks();

          Assert.NotNull(cluster);
      }

      [Fact]
      public void Dispose_Is_Idempotent()
      {
          var cluster = CreateClusterFromMocks();

          cluster.Dispose();
          cluster.Dispose();//no side effect
      }

      [Fact]
      public async Task Throw_ODE_When_BucketAsync_Called_After_Being_Disposed()
      {
          var cluster = CreateClusterFromMocks();

          cluster.Dispose();

         await Assert.ThrowsAsync<ObjectDisposedException>(async ()=> await cluster.BucketAsync("default"));
      }

      [Fact]
      public async Task Throw_ODE_When_QueryAsync_Called_After_Being_Disposed()
      {
          var cluster = CreateClusterFromMocks();

          cluster.Dispose();

          await Assert.ThrowsAsync<ObjectDisposedException>(async ()=> await cluster.QueryAsync<dynamic>("SELECT 1;"));
      }

      [Fact]
      public async Task Throw_ODE_When_SearchQueryAsync_Called_After_Being_Disposed()
      {
          var cluster = CreateClusterFromMocks();
          cluster.Dispose();

          await Assert.ThrowsAsync<ObjectDisposedException>(async ()=> await cluster.SearchQueryAsync("indexname", new TermQuery("term")));
      }

      [Fact]
      public async Task Throw_ODE_When_AnalyticsQueryAsync_Called_After_Being_Disposed()
      {
          var cluster = CreateClusterFromMocks();

          cluster.Dispose();

          await Assert.ThrowsAsync<ObjectDisposedException>(async ()=> await cluster.AnalyticsQueryAsync<dynamic>("SELECT 1;"));
      }

      [Fact]
      public void Throw_ODE_When_SearchIndexes_Called_After_Being_Disposed()
      {
          var cluster = CreateClusterFromMocks();

          cluster.Dispose();

          Assert.Throws<ObjectDisposedException>(()=> cluster.SearchIndexes);
      }

      [Fact]
      public void Throw_ODE_When_QueryIndexes_Called_After_Being_Disposed()
      {
          var cluster = CreateClusterFromMocks();

          cluster.Dispose();

          Assert.Throws<ObjectDisposedException>(()=> cluster.QueryIndexes);
      }

      [Fact]
      public void Throw_ODE_When_Buckets_Called_After_Being_Disposed()
      {
          var cluster = CreateClusterFromMocks();

          cluster.Dispose();

          Assert.Throws<ObjectDisposedException>(()=> cluster.Buckets);
      }

      internal StellarCluster CreateClusterFromMocks()
      {
          var channel = GrpcChannel.ForAddress(new Uri("https://xxx"));
          var bucketManager = new Mock<IBucketManager>();
          var searchIndexManager = new Mock<ISearchIndexManager>();
          var queryServiceClient = new Mock<IQueryClient>();
          var analyticsClient = new Mock<IAnalyticsClient>();
          var searchClient = new Mock<IStellarSearchClient>();
          var queryIndexManager = new Mock<IQueryIndexManager>();
          var metaData = new Metadata();
          var requestTracer = new Mock<IRequestTracer>();
          var typeSerializer = new Mock<ITypeSerializer>();
          var clusterOptions = new ClusterOptions();
           var requestOrchestrator = new Mock<IRetryOrchestrator>();
           var compressor = new Mock<IOperationCompressor>();

           return new StellarCluster(bucketManager.Object, searchIndexManager.Object, queryIndexManager.Object,
               queryServiceClient.Object, analyticsClient.Object, searchClient.Object, metaData,
               requestTracer.Object, channel, typeSerializer.Object, requestOrchestrator.Object, clusterOptions, compressor.Object);
      }
}
#endif
