using System;
using System.Threading.Tasks;
using Couchbase.Core.IO.Connections;
using Couchbase.UnitTests.Helpers;
using Couchbase.Utils;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Couchbase.UnitTests.Core.Configuration.Server
{
    [Collection("ClusterNode")]
    public class ConfigPushHandlerTests : ClusterNodeTestBase
    {
        public ConfigPushHandlerTests(ITestOutputHelper outputHelper) : base(outputHelper) { }

        [Fact]
        public async Task ClusterMapChangeNotification_OnANodeNoBucketOwns_RefreshesTheClusterConfig()
        {
            // A brief push of version 1/1102.
            byte[] briefPush =
            {
                130, 1, 0, 0, 16, 0, 0, 0, 0, 0, 0, 16, 0, 0, 0, 0, 0, 0, 0, 0,
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 4, 78
            };
            using var context = CreateContextWithoutPolling();
            var fetched = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var globalNode = MockKvNode(owner: null, onFetch: () => fetched.TrySetResult(true));
            context.Topology.AddNode(globalNode.Object);
            context.GlobalConfigRefresher.Start();
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object);

            clusterNode.HandleClusterMapChangeNotification(
                new SlicedMemoryOwner<byte>(new FakeMemoryOwner<byte>(new Memory<byte>(briefPush))));

            await fetched.Task.WaitAsync(Deadline);
        }

        [Fact]
        public void ClusterMapChangeNotification_OnABucketNodeNoBucketOwnsYet_RefreshesNothing()
        {
            // A brief push of version 1/1102.
            byte[] briefPush =
            {
                130, 1, 0, 0, 16, 0, 0, 0, 0, 0, 0, 16, 0, 0, 0, 0, 0, 0, 0, 0,
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 4, 78
            };
            using var context = CreateContextWithoutPolling();
            using var bucketNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object, "travel-sample");
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object);

            bucketNode.HandleClusterMapChangeNotification(
                new SlicedMemoryOwner<byte>(new FakeMemoryOwner<byte>(new Memory<byte>(briefPush))));

            Assert.False(context.GlobalConfigRefresher.HasPendingWakeUp);

            // The same push on a cluster node wakes the cluster refresher, which shows the check above can fail.
            clusterNode.HandleClusterMapChangeNotification(
                new SlicedMemoryOwner<byte>(new FakeMemoryOwner<byte>(new Memory<byte>(briefPush))));

            Assert.True(context.GlobalConfigRefresher.HasPendingWakeUp);
        }
    }
}
