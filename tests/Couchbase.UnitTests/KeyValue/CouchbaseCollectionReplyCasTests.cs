using System;
using System.Buffers.Binary;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.KeyValue;
using Couchbase.UnitTests.Helpers;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.KeyValue
{
    /// <summary>
    /// The CAS of a result is the CAS of the reply, not the CAS that the caller sent.
    /// </summary>
    public class CouchbaseCollectionReplyCasTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        private const ulong CallerCas = 0x1122334455667788;
        private const ulong ReplyCas = 0x0A0B0C0D0E0F1011;

        [Fact]
        public async Task ReplaceAsync_GivesTheReplyCas()
        {
            var collection = CreateCollection(Reply(OpCode.Replace));

            var result = await collection.ReplaceAsync("key", "value",
                new ReplaceOptions().Cas(CallerCas)).WaitAsync(Deadline);

            Assert.Equal(ReplyCas, result.Cas);
        }

        [Fact]
        public async Task GetAsync_GivesTheReplyCas()
        {
            var collection = CreateCollection(Reply(OpCode.Get, extras: new byte[4], body: new[] { (byte) '{', (byte) '}' }));

            using var result = await collection.GetAsync("key").WaitAsync(Deadline);

            Assert.Equal(ReplyCas, result.Cas);
        }

        [Fact]
        public async Task ExistsAsync_GivesTheReplyCas()
        {
            var collection = CreateCollection(Reply(OpCode.GetMeta, extras: new byte[21]));

            var result = await collection.ExistsAsync("key").WaitAsync(Deadline);

            Assert.True(result.Exists);
            Assert.Equal(ReplyCas, result.Cas);
        }

        [Fact]
        public async Task IncrementAsync_GivesTheReplyCas()
        {
            var collection = CreateCollection(Reply(OpCode.Increment, body: new byte[8]));

            var result = await collection.IncrementAsync("key").WaitAsync(Deadline);

            Assert.Equal(ReplyCas, result.Cas);
        }

        [Fact]
        public async Task LookupInAsync_GivesTheReplyCas()
        {
            // One spec result with a status of success, a value length of 2 and the value {}.
            var body = new byte[2 + 4 + 2];
            BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(2), 2);
            body[6] = (byte) '{';
            body[7] = (byte) '}';
            var collection = CreateCollection(Reply(OpCode.MultiLookup, body: body));

            using var result = await collection.LookupInAsync("key",
                specs => specs.Get("path")).WaitAsync(Deadline);

            Assert.Equal(ReplyCas, result.Cas);
        }

        [Fact]
        public async Task MutateInAsync_GivesTheReplyCas()
        {
            var collection = CreateCollection(Reply(OpCode.SubMultiMutation));

            using var result = await collection.MutateInAsync("key",
                specs => specs.Upsert("path", 1),
                new MutateInOptions().Cas(CallerCas)).WaitAsync(Deadline);

            Assert.Equal(ReplyCas, result.Cas);
        }

        private static CouchbaseCollection CreateCollection(byte[] reply)
        {
            var bucket = new Mock<CouchbaseCollectionTests.FakeBucket>();
            bucket
                .Setup(b => b.MockableRetryAsync(It.IsAny<IOperation>(), It.IsAny<CancellationTokenPair>()))
                .Returns((IOperation op, CancellationTokenPair _) =>
                {
                    ((OperationBase) op).Read(new SlicedMemoryOwner<byte>(new FakeMemoryOwner<byte>(reply)));
                    return Task.FromResult(ResponseStatus.Success);
                });

            return new CouchbaseCollection(bucket.Object,
                new OperationConfigurator(new JsonTranscoder(),
                    Mock.Of<IOperationCompressor>(),
                    new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                    new BestEffortRetryStrategy()),
                new Mock<ILogger<CouchbaseCollection>>().Object,
                new Mock<ILogger<GetResult>>().Object,
                new Redactor(RedactionLevel.None),
                CouchbaseCollection.DefaultCollectionName,
                Mock.Of<IScope>(scope => scope.IsDefaultScope == true && scope.Name == Scope.DefaultScopeName),
                new NoopRequestTracer(),
                NullFallbackTypeSerializerProvider.Instance,
                Mock.Of<IServiceProvider>());
        }

        private static byte[] Reply(OpCode opCode, byte[] extras = null, byte[] body = null)
        {
            extras ??= Array.Empty<byte>();
            body ??= Array.Empty<byte>();

            var frame = new byte[OperationHeader.Length + extras.Length + body.Length];
            frame[HeaderOffsets.Magic] = (byte) Magic.ClientResponse;
            frame[HeaderOffsets.Opcode] = (byte) opCode;
            frame[HeaderOffsets.ExtrasLength] = (byte) extras.Length;
            frame[HeaderOffsets.Datatype] = (byte) (body.Length > 0 ? DataType.Json : DataType.None);
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(HeaderOffsets.BodyLength), extras.Length + body.Length);
            BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(HeaderOffsets.Cas), ReplyCas);
            extras.CopyTo(frame.AsSpan(OperationHeader.Length));
            body.CopyTo(frame.AsSpan(OperationHeader.Length + extras.Length));
            return frame;
        }
    }
}
