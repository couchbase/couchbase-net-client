using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Couchbase.Compression.Snappier.Internal;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Converters;
using Couchbase.Core.IO.Operations;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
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

        [Fact]
        public void ClusterMapChangeNotification_WithASnappyBodyAndAHostPlaceholder_PublishesTheConfigWithTheNodeHost()
        {
            const string originHost = "10.0.0.5";
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published, new SnappierCompression());
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object, host: originHost);
            var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(@"Documents\Configs\config-localhost.json"));
            using var compressed = new SnappierCompression().Compress(json);

            clusterNode.HandleClusterMapChangeNotification(
                FullPush(DataType.Json | DataType.Snappy, compressed.Memory.ToArray()));

            var config = Assert.Single(published);
            Assert.Equal(59UL, config.Rev);
            Assert.Equal(originHost, config.NodesExt.Single().Hostname);
            Assert.Equal($"{originHost}:8091", config.Nodes.Single().Hostname);
            Assert.Equal(new[] { $"{originHost}:11210" }, config.VBucketServerMap.ServerList);
        }

        /// <summary>
        /// A push with the config in the body. The extras hold the epoch and the revision.
        /// </summary>
        private static SlicedMemoryOwner<byte> FullPush(DataType dataType, byte[] body)
        {
            const int extrasLength = 16;
            var frame = new byte[HeaderOffsets.HeaderLength + extrasLength + body.Length];
            frame[HeaderOffsets.Magic] = (byte)Magic.ServerRequest;
            frame[HeaderOffsets.Opcode] = (byte)OpCode.ClusterMapChangeNotification;
            frame[HeaderOffsets.ExtrasLength] = extrasLength;
            frame[HeaderOffsets.Datatype] = (byte)dataType;
            ByteConverter.FromInt32(extrasLength + body.Length, frame.AsSpan(HeaderOffsets.BodyLength));
            ByteConverter.FromUInt64(1UL, frame.AsSpan(HeaderOffsets.HeaderLength));
            ByteConverter.FromUInt64(59UL, frame.AsSpan(HeaderOffsets.HeaderLength + 8));
            body.CopyTo(frame.AsSpan(HeaderOffsets.HeaderLength + extrasLength));
            return new SlicedMemoryOwner<byte>(new FakeMemoryOwner<byte>(frame));
        }
    }
}
