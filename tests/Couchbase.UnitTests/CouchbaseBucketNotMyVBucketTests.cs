using System.Threading.Tasks;
using Couchbase.Core.IO.Operations;
using Xunit;

namespace Couchbase.UnitTests
{
    public class CouchbaseBucketNotMyVBucketTests
    {
        private const ResponseStatus NotMyVBucket = ResponseStatus.VBucketBelongsToAnotherServer;

        [Fact]
        public async Task Refused_Op_Follows_The_Forward_Map_Until_A_Newer_Config()
        {
            var bucket = new CouchbaseBucketGetReplicaTests.TestBucket();
            await bucket.ApplyVBucketMapAsync([0, 1], numReplicas: 1, forwardMapRow: [2, 1]);
            bucket.ReplyWith(serverIndex: 0, NotMyVBucket);
            bucket.ReplyWith(serverIndex: 2, NotMyVBucket);
            using var op = new Get<byte[]> { Key = "key" };

            Assert.Equal(NotMyVBucket, await bucket.SendAsync(op, default));
            op.Reset();
            Assert.Equal(NotMyVBucket, await bucket.SendAsync(op, default));

            // The newer config has a forward map too, meaning only its version sends the op back to the current map.
            await bucket.ApplyVBucketMapAsync([3, 1], numReplicas: 1, forwardMapRow: [2, 1]);
            op.Reset();
            Assert.Equal(ResponseStatus.Success, await bucket.SendAsync(op, default));

            Assert.Equal([0, 2, 3], bucket.ServersThatReceivedOps);
        }

        [Fact]
        public async Task Refused_Replica_Read_Follows_The_Forward_Map_On_The_Same_Config()
        {
            var bucket = new CouchbaseBucketGetReplicaTests.TestBucket();
            await bucket.ApplyVBucketMapAsync([1, 0], numReplicas: 1, forwardMapRow: [1, 2]);
            bucket.ReplyWith(serverIndex: 0, NotMyVBucket);
            using var op = new ReplicaRead<byte[]>("key", replicaNumber: 0);

            Assert.Equal(NotMyVBucket, await bucket.SendAsync(op, default));
            op.Reset();
            Assert.Equal(ResponseStatus.Success, await bucket.SendAsync(op, default));

            Assert.Equal([0, 2], bucket.ServersThatReceivedOps);
        }
    }
}
