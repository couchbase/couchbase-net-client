using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Diagnostics.Tracing.ThresholdTracing;
using Couchbase.Core.IO.Operations;
using Couchbase.KeyValue;
using Couchbase.Test.Common.Utils;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Moq;
using Xunit;
using Xunit.Abstractions;
using TraceListener = Couchbase.Core.Diagnostics.Tracing.TraceListener;
using static Couchbase.UnitTests.Core.ClusterContextTestHelpers;

namespace Couchbase.UnitTests.Core
{
    [Collection("ClusterContext")]
    public class ClusterContextTests
    {
        private readonly ITestOutputHelper _output;

        public ClusterContextTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Theory]
        [InlineData(@"Documents\Configs\config-localhost-alt-addresses-8093.json", 8093)]
        [InlineData(@"Documents\Configs\config-localhost-alt-addresses-5555.json", 5555)]
        public void Use_Alternate_Address_Query_Port(string configPath, int expectedPort)
        {
            // Arrange

            var config = ResourceHelper.ReadResource(configPath, InternalSerializationContext.Default.BucketConfig);
            var options = new ClusterOptions
            {
                NetworkResolution = NetworkResolution.External
            };
            config.SetEffectiveNetworkResolution(options);

            var nodeAdapter = new NodeAdapter(null, config.NodesExt.First(), config);
            var clusterNode = CreateMockedNode("localhost", 11210, nodeAdapter);

            var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            context.Topology.AddNode(clusterNode);

            // Act

            var serviceUriProvider = new ServiceUriProvider(context);
            var uri = serviceUriProvider.GetRandomQueryUri();

            //Assert

            Assert.Equal(expectedPort, uri.Port);
        }

        #region Dispose

        /// <summary>
        /// A second Dispose() call does nothing, as ClusterLifetime.TryMarkDisposed returns true for the first call
        /// only. The test makes the calls one after the other. It does not run them in parallel, as a unit test
        /// cannot reproduce that race reliably. ClusterLifetimeTests checks the parallel calls.
        /// </summary>
        [Fact]
        public void Dispose_CalledMultipleTimes_DisposesConfigHandlerOnce()
        {
            var mockConfigHandler = new Mock<IConfigHandler>();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<IConfigHandler>(mockConfigHandler.Object);

            var context = new ClusterContext(null, new CancellationTokenSource(), options);

            context.Dispose();
            context.Dispose();

            mockConfigHandler.Verify(x => x.Dispose(), Times.Once);
        }

        /// <summary>
        /// Dispose() sets the disposed flag before any teardown runs, meaning a second Dispose() call returns at
        /// once. When Cancel() throws, for example from a callback that other code registered on the token, the
        /// rest of Dispose() must still run, as a later call cannot make up for the steps that were skipped.
        /// </summary>
        [Fact]
        public void Dispose_TokenCancellationCallbackThrows_StillDisposesTheRestOfTeardown()
        {
            var mockConfigHandler = new Mock<IConfigHandler>();
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.AddClusterService<IConfigHandler>(mockConfigHandler.Object);

            var tokenSource = new CancellationTokenSource();
            tokenSource.Token.Register(() => throw new InvalidOperationException("unrelated callback failure"));

            var context = new ClusterContext(tokenSource, options);

            var ex = Record.Exception(() => context.Dispose());

            Assert.Null(ex);
            mockConfigHandler.Verify(x => x.Dispose(), Times.Once);
        }

        #endregion

        #region Cluster-wide feature support

        /// <summary>
        /// SupportsPreserveTtl and SupportsBinaryXattr describe the cluster, but they used to be
        /// assigned from whichever node initialized last, at eight separate sites each overwriting
        /// the one before - so in a mixed-version cluster the answer depended on ordering. A feature
        /// is only safe to use if every node offers it.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_Requires_Every_Node()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            //The restrictive node is added first and the permissive one last, deliberately: under
            //the old last-write-wins rule the permissive node would win and this would read true.
            context.Topology.AddNode(NodeSupporting("host1", ServerFeatures.PreserveTtl));
            context.Topology.AddNode(NodeSupporting("host2", ServerFeatures.PreserveTtl, ServerFeatures.SubdocBinaryXattr));

            Assert.True(context.SupportsPreserveTtl);
            Assert.False(context.SupportsBinaryXattr);
        }

        [Fact]
        public void Cluster_Feature_Support_When_Every_Node_Agrees()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            context.Topology.AddNode(NodeSupporting("host1", ServerFeatures.PreserveTtl, ServerFeatures.SubdocBinaryXattr));
            context.Topology.AddNode(NodeSupporting("host2", ServerFeatures.PreserveTtl, ServerFeatures.SubdocBinaryXattr));

            Assert.True(context.SupportsPreserveTtl);
            Assert.True(context.SupportsBinaryXattr);
        }

        /// <summary>
        /// Nothing is known before a node has negotiated, so nothing is claimed.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_With_No_Nodes()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            Assert.False(context.SupportsPreserveTtl);
            Assert.False(context.SupportsBinaryXattr);
        }

        /// <summary>
        /// A node that has been added but has not negotiated yet is skipped rather than counted as
        /// unsupporting, so the flags do not flap to false while a node is coming up.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_Ignores_Nodes_That_Have_Not_Negotiated()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            context.Topology.AddNode(NodeSupporting("host1", ServerFeatures.PreserveTtl));
            context.Topology.AddNode(Mock.Of<IClusterNode>(node =>
                node.ServerFeatures == null &&
                node.EndPoint == new HostEndpointWithPort("host2", 11210)));

            Assert.True(context.SupportsPreserveTtl);
        }

        /// <summary>
        /// And a lagging node leaving restores what the remaining cluster offers.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_Recovers_When_A_Lagging_Node_Leaves()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            //Lagging node first, so the permissive node is the one last-write-wins would have
            //picked - the assertion below only means something with it in this order.
            var lagging = Mock.Of<IClusterNode>(node =>
                node.ServerFeatures == new ServerFeatureSet(Array.Empty<ServerFeatures>()) &&
                node.EndPoint == new HostEndpointWithPort("host1", 11210));
            context.Topology.AddNode(lagging);
            context.Topology.AddNode(NodeSupporting("host2", ServerFeatures.PreserveTtl));

            Assert.False(context.SupportsPreserveTtl);

            context.Topology.RemoveNode(lagging);

            Assert.True(context.SupportsPreserveTtl);
        }

        /// <summary>
        /// Cluster teardown clears the node list in bulk rather than removing nodes one at a time, so
        /// it has to recompute as well - otherwise the flags keep describing a cluster that is gone.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_Is_Cleared_When_All_Nodes_Are_Removed()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            context.Topology.AddNode(NodeSupporting("host1", ServerFeatures.PreserveTtl));
            Assert.True(context.SupportsPreserveTtl);

            context.RemoveAllNodes();

            Assert.False(context.SupportsPreserveTtl);
        }

        /// <summary>
        /// Closing a bucket removes its nodes and leaves the cluster nodes, so the flags are recomputed from the
        /// cluster nodes.
        /// </summary>
        [Fact]
        public void Cluster_Feature_Support_Recomputes_When_A_Bucket_Closes()
        {
            using var context = new ClusterContext(null,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));
            context.Topology.AddNode(NodeSupporting("host2", ServerFeatures.PreserveTtl));
            var bucket = new LateBucket("restrictive", context, Task.CompletedTask, new AsyncCounter());
            bucket.Nodes.Add(NodeSupporting("host1"));
            context.RegisterBucket(bucket);

            Assert.False(context.SupportsPreserveTtl);

            bucket.Dispose();

            Assert.True(context.SupportsPreserveTtl);
            Assert.Single(context.Nodes);
        }

        private static IClusterNode NodeSupporting(string host, params ServerFeatures[] features) =>
            Mock.Of<IClusterNode>(node =>
                node.ServerFeatures == new ServerFeatureSet(features) &&
                node.EndPoint == new HostEndpointWithPort(host, 11210) &&
                node.KeyEndPoints == new List<HostEndpointWithPort> { new(host, 11210) });

        #endregion

        // Query reads the cluster nodes, so a host counts once whatever the open buckets.
        [Fact]
        public void GetRandomNodeForService_Query_PicksClusterNodesWhateverTheOpenBuckets()
        {
            using var context = new ClusterContext(new CancellationTokenSource(),
                new ClusterOptions().WithPasswordAuthentication("username", "password"));
            var clusterNodes = new[] { QueryNode("host0"), QueryNode("host1") };
            foreach (var node in clusterNodes)
            {
                context.Topology.AddNode(node);
            }

            foreach (var name in new[] { "a", "b", "c" })
            {
                var bucket = new LateBucket(name, context, Task.CompletedTask, new AsyncCounter());
                bucket.Nodes.Add(QueryNode("host0"));
                context.RegisterBucket(bucket);
            }

            var picks = Enumerable.Range(0, 1000).Select(_ => context.GetRandomNodeForService(ServiceType.Query)).ToList();

            Assert.All(picks, pick => Assert.Contains(clusterNodes, node => ReferenceEquals(node, pick)));
            Assert.InRange(picks.Count(pick => ReferenceEquals(pick, clusterNodes[0])), 350, 650);
        }

        private static IClusterNode QueryNode(string host)
        {
            var endPoint = new HostEndpointWithPort(host, 11210);
            return Mock.Of<IClusterNode>(node => node.EndPoint == endPoint && node.HasQuery &&
                node.KeyEndPoints == new List<HostEndpointWithPort> { endPoint });
        }

        #region Tracing

        [Fact]
        public void When_Tracing_Disabled_Custom_To_CustomTraceListener()
        {
            using var listener = new CustomTraceListener();

            var options = new ClusterOptions { TracingOptions = { Enabled = false } };
            options.WithThresholdTracing(new ThresholdOptions
            {
                Enabled = false,
                ThresholdListener = listener
            }).WithOrphanTracing(options => options.Enabled = false);

            var services = options.BuildServiceProvider();
            var noopRequestTracer = services.GetService(typeof(IRequestTracer));

            Assert.IsAssignableFrom<NoopRequestTracer>(noopRequestTracer);
        }

        [Fact]
        public void When_Tracing_Enabled_Custom_To_CustomTraceListener()
        {
            using var listener = new CustomTraceListener();

            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.WithThresholdTracing(new ThresholdOptions
            {
                Enabled = true,
                ThresholdListener = listener
            });

            using var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);
            context.Start();

            var tracer = context.ServiceProvider.GetRequiredService<IRequestTracer>();
            var span = tracer.RequestSpan("works");
            span.Dispose();

            var activities = listener.GetActivities().Where(x => x.OperationName == "works").ToArray();

            foreach (var activity in activities)
            {
                _output.WriteLine($"The name of the activity is '{activity.DisplayName}'");
            }
            Assert.Single(activities);
        }

        [Fact]
        public void When_Tracing_Enabled_Custom_To_CustomTraceListener_Not_Disposed()
        {
            using var listener = new CustomTraceListener();

            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.WithThresholdTracing(new ThresholdOptions
            {
                Enabled = true,
                ThresholdListener = listener
            });

            using (var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options))
            {
                context.Start();

                var tracer = context.ServiceProvider.GetRequiredService<IRequestTracer>();
                var span = tracer.RequestSpan("works");
                span.Dispose();
            }

            Assert.False(listener.Disposed);
        }

        public class CustomTraceListener : TraceListener
        {
            public bool Disposed { get; private set; }

            public CustomTraceListener()
            {
                Start();
            }

            // Due to thread sync issues, a listener may receive the same activity more than once.
            // We use a hash set to avoid tracking it multiple times and breaking tests.
            private HashSet<Activity> _activities = new();

            public sealed override void Start()
            {
                Listener.ActivityStopped = activity =>
                {
                    // We may be receiving activities from other tests, so lock
                    lock (_activities)
                    {
                        _activities.Add(activity);
                    }
                };
                Listener.SampleUsingParentId = (ref ActivityCreationOptions<string> activityOptions) =>
                    ActivitySamplingResult.AllData;
                Listener.Sample = (ref ActivityCreationOptions<ActivityContext> activityOptions) =>
                    ActivitySamplingResult.AllData;
                Listener.ShouldListenTo = s => true;
            }

            public Activity[] GetActivities()
            {
                lock (_activities)
                {
                    return _activities.ToArray();
                }
            }

            public override void Dispose()
            {
                base.Dispose();
                Disposed = true;
            }
        }

        #endregion
    }
}
