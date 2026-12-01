using System.Linq;
using System.Threading.Tasks;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Operations.SubDocument;
using Couchbase.KeyValue;
using Xunit;

namespace Couchbase.UnitTests.KeyValue
{
    /// <summary>
    /// The server sets the maximum number of specs in a LookupIn or MutateIn. It is 16 by default,
    /// and from Couchbase Server 8.5 an administrator can raise it. Per RFC 0053 the SDK must not
    /// check the count itself: it sends every spec and lets the server reject too many with
    /// SUBDOC_INVALID_COMBO, which maps to InvalidArgumentException (NCBC-4432).
    /// </summary>
    public class CouchbaseCollectionSubdocSpecLimitTests
    {
        private const string DocId = "thekey";

        // 17 was rejected by the client before NCBC-4432; 33 is above any limit the FIT tests set.
        public static TheoryData<int> SpecCounts => new() { 17, 33 };

        private static LookupInSpec[] LookupSpecs(int count) =>
            Enumerable.Range(0, count).Select(i => LookupInSpec.Get($"field{i}")).ToArray();

        [Theory]
        [MemberData(nameof(SpecCounts))]
        public async Task LookupIn_Sends_Every_Spec(int specCount)
        {
            var (collection, bucket) = CouchbaseCollectionGetAllReplicasStreamTests.CreateCollection(preferredServerGroup: null);

            var lookup = collection.LookupInAsync(DocId, LookupSpecs(specCount));

            var sent = Assert.IsType<MultiLookup<byte[]>>(bucket.Operation(null));
            Assert.Equal(specCount, sent.LookupCommands.Count);

            // The fake server fails the read, so the caller sees its error and not a client-side one.
            bucket.Fail(null);
            await Assert.ThrowsAsync<TemporaryFailureException>(() => lookup);
        }

        [Theory]
        [MemberData(nameof(SpecCounts))]
        public async Task LookupInAllReplicas_Sends_Every_Spec_To_Every_Node(int specCount)
        {
            var (collection, bucket) = CouchbaseCollectionGetAllReplicasStreamTests.CreateCollection(preferredServerGroup: null);

            await using var stream = collection.LookupInAllReplicasAsync(DocId, LookupSpecs(specCount))
                .GetAsyncEnumerator();
            var moved = stream.MoveNextAsync();

            var nodes = new short?[] { null, 0, 2, 3 };
            Assert.Equal(nodes, bucket.DispatchedReplicaIndexes);
            foreach (var node in nodes)
            {
                var sent = Assert.IsType<MultiLookup<byte[]>>(bucket.Operation(node));
                Assert.Equal(specCount, sent.LookupCommands.Count);
            }

            // When the server rejects every lookup, as it does with too many specs, the stream is
            // empty rather than faulted.
            foreach (var node in nodes)
            {
                bucket.Fail(node);
            }

            Assert.False(await moved);
        }

        [Theory]
        [MemberData(nameof(SpecCounts))]
        public async Task MutateIn_Sends_Every_Spec(int specCount)
        {
            var (collection, bucket) = CouchbaseCollectionGetAllReplicasStreamTests.CreateCollection(preferredServerGroup: null);
            var specs = Enumerable.Range(0, specCount)
                .Select(i => MutateInSpec.Upsert($"field{i}", $"value{i}"))
                .ToArray();

            var mutation = collection.MutateInAsync(DocId, specs);

            var sent = Assert.IsType<MultiMutation<byte[]>>(bucket.Operation(null));
            Assert.Equal(specCount, sent.MutateCommands.Count);

            bucket.Fail(null);
            await Assert.ThrowsAsync<TemporaryFailureException>(() => mutation);
        }
    }
}
