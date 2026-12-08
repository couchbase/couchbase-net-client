using System;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Sharding;
using Couchbase.KeyValue;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

#nullable enable

namespace Couchbase.UnitTests.Core.Sharding
{
    public class NotMyVBucketRetryTests
    {
        private static readonly ConfigVersion Refused = new(1, 10);
        private static readonly ConfigVersion Newer = new(1, 11);

        // Four servers and one replica.
        private static readonly VBucketServerMap ServerMap = new(ResourceHelper.ReadResource(
            @"Documents\configs\config-with-ffmaps.json", InternalSerializationContext.Default.BucketConfig).VBucketServerMap);

        private static VBucket Create(short primary, params short[] replicas) =>
            new(ServerMap.EndPoints, 5, primary, replicas, 10, ServerMap, "default", NullLogger<VBucket>.Instance, Refused);

        [Fact]
        public void Select_OnTheConfigThatRefused_ReturnsForward()
        {
            var current = Create(0, 1);
            var forward = Create(2, 3);

            Assert.Same(forward, NotMyVBucketRetry.Select(current, forward, Refused, Refused, null, null));
        }

        [Fact]
        public void Select_OnANewerConfig_ReturnsCurrent()
        {
            var current = Create(0, 1);

            Assert.Same(current, NotMyVBucketRetry.Select(current, Create(2, 3), Refused, Newer, null, null));
        }

        [Fact]
        public void Select_WithNoForwardMap_ReturnsCurrent()
        {
            var current = Create(0, 1);

            Assert.Same(current, NotMyVBucketRetry.Select(current, null, Refused, Refused, null, null));
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(4)]
        public void Select_WithForwardActiveOutsideServerList_ReturnsCurrent(short forwardPrimary)
        {
            var current = Create(0, 1);

            Assert.Same(current, NotMyVBucketRetry.Select(current, Create(forwardPrimary, 3), Refused, Refused, null, null));
        }

        [Fact]
        public void Select_ForReplicaRead_WithReadableForwardReplica_ReturnsForward()
        {
            var current = Create(0, 1);
            var forward = Create(-1, 3);

            Assert.Same(forward, NotMyVBucketRetry.Select(current, forward, Refused, Refused,
                GetReplicaStrategy.FromIndex(ReplicaIndex.First), null));
        }

        [Fact]
        public void Select_ForReplicaRead_WithNoReadableForwardReplica_ReturnsCurrent()
        {
            var current = Create(0, 1);

            Assert.Same(current, NotMyVBucketRetry.Select(current, Create(2, -1), Refused, Refused,
                GetReplicaStrategy.FromIndex(ReplicaIndex.First), null));
        }

        [Fact]
        public void Select_ForReplicaNumber_WithForwardNodeAtThatPosition_ReturnsForward()
        {
            var current = Create(0, 1);
            var forward = Create(-1, 3);

            Assert.Same(forward, NotMyVBucketRetry.Select(current, forward, Refused, Refused, null, 0));
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(4)]
        public void Select_ForReplicaNumber_WithNoForwardNodeAtThatPosition_ReturnsCurrent(short forwardReplica)
        {
            var current = Create(0, 1);

            Assert.Same(current, NotMyVBucketRetry.Select(current, Create(2, forwardReplica), Refused, Refused, null, 0));
        }

        [Fact]
        public void Select_ForReplicaNumberPastTheChain_ReturnsCurrent()
        {
            var current = Create(0, 1);

            Assert.Same(current, NotMyVBucketRetry.Select(current, Create(2, 3), Refused, Refused, null, 1));
        }

        [Fact]
        public void Select_ForReplicaNumber_OnANewerConfig_ReturnsCurrent()
        {
            var current = Create(0, 1);

            Assert.Same(current, NotMyVBucketRetry.Select(current, Create(2, 3), Refused, Newer, null, 0));
        }

        [Fact]
        public void Reset_KeepsTheRefusedConfigVersion()
        {
            using var op = new Get<object> { Key = "key" };
            op.NotMyVBucketConfigVersion = Refused;

            op.Reset();

            Assert.Equal(Refused, op.NotMyVBucketConfigVersion);
        }
    }
}
