using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Converters;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.SubDocument;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.KeyValue;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Operations
{
    public class OperationResendTests
    {
        // Bounds each wait, so a regression fails instead of hanging.
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        private const ulong CallerCas = 0x1122334455667788;
        private const ulong ReplyCas = 0x0A0B0C0D0E0F1011;
        private const ushort EncodedServerDuration = 20;

        private static readonly byte[] ConfigBody =
            Encoding.UTF8.GetBytes("{\"rev\":2,\"name\":\"default\",\"nodesExt\":[]}");

        [Theory]
        [InlineData(OpCode.Set, 0u)]
        [InlineData(OpCode.Set, 600u)]
        [InlineData(OpCode.Add, 0u)]
        [InlineData(OpCode.Add, 600u)]
        [InlineData(OpCode.Replace, 0u)]
        [InlineData(OpCode.Replace, 600u)]
        [InlineData(OpCode.Increment, 0u)]
        [InlineData(OpCode.Increment, 600u)]
        [InlineData(OpCode.Decrement, 0u)]
        [InlineData(OpCode.Decrement, 600u)]
        public async Task Resend_AfterNotMyVBucketWithConfig_KeepsTheCallerExpiry(OpCode opCode, uint expiry)
        {
            using var op = CreateOp(opCode);
            op.Expires = expiry;

            op.Read(Owner(Reply(opCode, ResponseStatus.VBucketBelongsToAnotherServer, ReplyCas, body: ConfigBody)));
            op.Reset();
            var request = await SendAndCaptureAsync(op);

            Assert.Equal(expiry, RequestExpiry(request));
        }

        [Theory]
        [InlineData(OpCode.Replace, true, ReplyCas)]
        [InlineData(OpCode.Replace, false, ReplyCas)]
        [InlineData(OpCode.Replace, true, 0ul)]
        [InlineData(OpCode.Delete, true, ReplyCas)]
        [InlineData(OpCode.Delete, false, ReplyCas)]
        [InlineData(OpCode.Delete, true, 0ul)]
        [InlineData(OpCode.SubMultiMutation, true, ReplyCas)]
        [InlineData(OpCode.SubMultiMutation, false, ReplyCas)]
        [InlineData(OpCode.SubMultiMutation, true, 0ul)]
        [InlineData(OpCode.Unlock, true, ReplyCas)]
        [InlineData(OpCode.Unlock, false, ReplyCas)]
        [InlineData(OpCode.Unlock, true, 0ul)]
        public async Task Resend_AfterNotMyVBucket_KeepsTheCallerCas(OpCode opCode, bool withConfig, ulong replyCas)
        {
            using var op = CreateOp(opCode, CallerCas);

            op.Read(Owner(Reply(opCode, ResponseStatus.VBucketBelongsToAnotherServer, replyCas,
                body: withConfig ? ConfigBody : null)));
            op.Reset();
            var request = await SendAndCaptureAsync(op);

            Assert.Equal(CallerCas, ByteConverter.ToUInt64(request.AsSpan(HeaderOffsets.Cas)));
        }

        [Theory]
        [InlineData(ResponseStatus.TemporaryFailure)]
        [InlineData(ResponseStatus.Locked)]
        [InlineData(ResponseStatus.SyncWriteInProgress)]
        [InlineData(ResponseStatus.SyncWriteReCommitInProgress)]
        [InlineData(ResponseStatus.OutOfMemory)]
        [InlineData(ResponseStatus.Busy)]
        [InlineData(ResponseStatus.NotInitialized)]
        [InlineData(ResponseStatus.EConfigOnly)]
        [InlineData(ResponseStatus.BucketNotConnected)]
        [InlineData(ResponseStatus.UnknownCollection)]
        [InlineData(ResponseStatus.UnknownScope)]
        public async Task Resend_AfterRetriedErrorReply_KeepsTheCallerCasAndExpiry(ResponseStatus status)
        {
            using var op = CreateOp(OpCode.Replace, CallerCas);

            op.Expires = 600;

            op.HandleOperationCompleted(Owner(Reply(OpCode.Replace, status, 0)));
            op.Reset();
            var request = await SendAndCaptureAsync(op);

            Assert.Equal(CallerCas, ByteConverter.ToUInt64(request.AsSpan(HeaderOffsets.Cas)));
            Assert.Equal(600u, RequestExpiry(request));
        }

        [Fact]
        public void Read_SuccessWithMutationToken_LeavesExpiresUnchanged()
        {
            using var op = (Set<string>) CreateOp(OpCode.Set);
            op.Expires = 600;

            op.Read(Owner(Reply(OpCode.Set, ResponseStatus.Success, ReplyCas, extras: MutationTokenExtras())));

            Assert.Equal(600u, op.Expires);
        }

        [Fact]
        public void Read_NotMyVBucketWithConfig_KeepsTheConfigAndServerDuration()
        {
            using var op = CreateOp(OpCode.Replace);
            var transcoder = new JsonTranscoder(SystemTextJsonSerializer.Create(InternalSerializationContext.Default));

            op.Read(Owner(Reply(OpCode.Replace, ResponseStatus.VBucketBelongsToAnotherServer, ReplyCas, body: ConfigBody)));

            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer, op.Header.Status);
            Assert.Equal(2ul, op.ReadConfig(transcoder, "10.0.0.5", TestNetworkSelector.Create(),
                TestConfigReceiptLog.Create(),
                new ConfigSource(new HostEndpointWithPort("10.0.0.5", 11210), ConfigSourceKind.NotMyVBucket),
                knownVersion: null, out _).Rev);
            Assert.NotNull(op.LastServerDuration);
        }

        [Fact]
        public void Read_SetSuccess_GivesTheReplyCasAndMutationToken()
        {
            using var op = CreateOp(OpCode.Set, CallerCas);

            op.Read(Owner(Reply(OpCode.Set, ResponseStatus.Success, ReplyCas, extras: MutationTokenExtras())));

            Assert.Equal(ReplyCas, op.ReplyCas);
            Assert.Equal(CallerCas, op.Cas);
            Assert.NotNull(op.MutationToken);
            Assert.Equal(0x0102030405060708, op.MutationToken.VBucketUuid);
            Assert.Equal(42, op.MutationToken.SequenceNumber);
        }

        [Theory]
        [InlineData(OpCode.Replace)]
        [InlineData(OpCode.Delete)]
        [InlineData(OpCode.SubMultiMutation)]
        [InlineData(OpCode.MultiLookup)]
        [InlineData(OpCode.Get)]
        [InlineData(OpCode.Unlock)]
        public void Read_Success_GivesTheReplyCasAndKeepsTheCallerCas(OpCode opCode)
        {
            using var op = CreateOp(opCode, CallerCas);
            var extras = opCode is OpCode.Replace or OpCode.Delete or OpCode.SubMultiMutation
                ? MutationTokenExtras()
                : null;

            op.Read(Owner(Reply(opCode, ResponseStatus.Success, ReplyCas, extras: extras)));

            Assert.Equal(ReplyCas, op.ReplyCas);
            Assert.Equal(CallerCas, op.Cas);
        }

        [Fact]
        public void Read_GetSuccess_GivesTheFlagsAndContent()
        {
            using var op = new Get<string>
            {
                Key = "key",
                Transcoder = new JsonTranscoder()
            };
            var flags = new byte[4];
            new Flags { DataFormat = DataFormat.Json, TypeCode = TypeCode.Object }.Write(flags);

            op.Read(Owner(Reply(OpCode.Get, ResponseStatus.Success, ReplyCas, extras: flags,
                body: Encoding.UTF8.GetBytes("\"hello\""), dataType: DataType.Json)));

            Assert.Equal(DataFormat.Json, op.Flags.DataFormat);
            Assert.Equal("hello", op.GetValue());
        }

        [Theory]
        [InlineData(ResponseStatus.VBucketBelongsToAnotherServer, ReplyCas)]
        [InlineData(ResponseStatus.TemporaryFailure, 0ul)]
        [InlineData(ResponseStatus.Locked, 0ul)]
        public async Task RetryAsync_AfterRetriedReply_ResendsTheSameCasAndExpiry(ResponseStatus firstStatus,
            ulong firstReplyCas)
        {
            using var op = CreateOp(OpCode.Replace, CallerCas);
            op.Expires = 600;

            var requests = new List<byte[]>();
            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> buffer, IOperation sent, CancellationToken _) =>
                {
                    // The builder buffer goes back to a pool after the send, so keep a copy.
                    requests.Add(buffer.ToArray());
                    var reply = requests.Count == 1
                        ? Reply(OpCode.Replace, firstStatus, firstReplyCas,
                            body: firstStatus == ResponseStatus.VBucketBelongsToAnotherServer ? ConfigBody : null)
                        : Reply(OpCode.Replace, ResponseStatus.Success, ReplyCas, extras: MutationTokenExtras());
                    sent.HandleOperationCompleted(Owner(reply));
                    return default;
                });

            var orchestrator = new RetryOrchestrator(new FakeTimeProvider(), NullLogger<RetryOrchestrator>.Instance,
                new Redactor(RedactionLevel.None))
            {
                Delay = static (_, _) => Task.CompletedTask
            };
            var bucket = new Mock<BucketBase>("default",
                new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")),
                new Mock<Couchbase.Core.DI.IScopeFactory>().Object, orchestrator, new Mock<ILogger>().Object,
                new Redactor(RedactionLevel.None), NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object, new BestEffortRetryStrategy(), new BucketConfig());
            bucket
                .Setup(b => b.SendAsync(op, It.IsAny<CancellationTokenPair>()))
                .Returns(async (IOperation sent, CancellationTokenPair _) =>
                {
                    await sent.SendAsync(connection.Object);
                    return await sent.Completed;
                });

            var status = await orchestrator.RetryAsync(bucket.Object, op).WaitAsync(Deadline);

            Assert.Equal(ResponseStatus.Success, status);
            Assert.Equal(2, requests.Count);
            Assert.Equal(CallerCas, ByteConverter.ToUInt64(requests[0].AsSpan(HeaderOffsets.Cas)));
            Assert.Equal(CallerCas, ByteConverter.ToUInt64(requests[1].AsSpan(HeaderOffsets.Cas)));
            Assert.Equal(600u, RequestExpiry(requests[0]));
            Assert.Equal(600u, RequestExpiry(requests[1]));
        }

        private static OperationBase CreateOp(OpCode opCode, ulong cas = 0)
        {
            OperationBase op = opCode switch
            {
                OpCode.Set => new Set<string>("default", "key") { Content = "value", Cas = cas },
                OpCode.Add => new Add<string>("default", "key") { Content = "value", Cas = cas },
                OpCode.Replace => new Replace<string>("default", "key") { Content = "value", Cas = cas },
                OpCode.Increment => new Increment("default", "key") { Initial = 1, Cas = cas },
                OpCode.Decrement => new Decrement("default", "key") { Initial = 1, Cas = cas },
                OpCode.Delete => new Delete { Key = "key", Cas = cas },
                OpCode.Unlock => new Unlock { Key = "key", Cas = cas },
                OpCode.Get => new Get<string> { Key = "key", Cas = cas },
                OpCode.MultiLookup => new MultiLookup<byte[]>("key",
                    new LookupInSpecBuilder().Get("path").Specs) { Cas = cas },
                OpCode.SubMultiMutation => new MultiMutation<object>("key",
                    new MutateInSpecBuilder().Upsert("path", 1).Specs) { Cas = cas },
                _ => throw new ArgumentOutOfRangeException(nameof(opCode))
            };
            op.VBucketId = 5;
            op.Transcoder = new JsonTranscoder();
            op.OperationBuilderPool = new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy());
            return op;
        }

        /// <summary>
        /// Builds a reply frame with 3 bytes of framing extras that hold the server duration, as a server
        /// that negotiated tracing sends it.
        /// </summary>
        private static byte[] Reply(OpCode opCode, ResponseStatus status, ulong cas, byte[] extras = null,
            byte[] body = null, DataType dataType = DataType.Json)
        {
            extras ??= Array.Empty<byte>();
            body ??= Array.Empty<byte>();
            const int framingLength = 3;

            var frame = new byte[OperationHeader.Length + framingLength + extras.Length + body.Length];
            frame[HeaderOffsets.Magic] = (byte) Magic.AltResponse;
            frame[HeaderOffsets.Opcode] = (byte) opCode;
            frame[HeaderOffsets.FramingExtras] = framingLength;
            frame[HeaderOffsets.ExtrasLength] = (byte) extras.Length;
            frame[HeaderOffsets.Datatype] = (byte) (body.Length > 0 ? dataType : DataType.None);
            ByteConverter.FromInt16((short) status, frame.AsSpan(HeaderOffsets.Status));
            ByteConverter.FromInt32(framingLength + extras.Length + body.Length, frame.AsSpan(HeaderOffsets.BodyLength));
            ByteConverter.FromUInt64(cas, frame.AsSpan(HeaderOffsets.Cas));

            frame[OperationHeader.Length] = 0x02; // server duration, 2 bytes
            ByteConverter.FromUInt16(EncodedServerDuration, frame.AsSpan(OperationHeader.Length + 1));
            extras.CopyTo(frame.AsSpan(OperationHeader.Length + framingLength));
            body.CopyTo(frame.AsSpan(OperationHeader.Length + framingLength + extras.Length));
            return frame;
        }

        private static byte[] MutationTokenExtras()
        {
            var extras = new byte[16];
            ByteConverter.FromInt64(0x0102030405060708, extras);
            ByteConverter.FromInt64(42, extras.AsSpan(8));
            return extras;
        }

        private static SlicedMemoryOwner<byte> Owner(byte[] frame) =>
            new(new FakeMemoryOwner<byte>(frame));

        private static async Task<byte[]> SendAndCaptureAsync(OperationBase op)
        {
            byte[] request = null;
            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> buffer, IOperation _, CancellationToken _) =>
                {
                    request = buffer.ToArray();
                    return default;
                });

            await op.SendAsync(connection.Object).WaitAsync(Deadline);
            return request;
        }

        // The expiry is the last 4 bytes of the extras for every operation that sends one.
        private static uint RequestExpiry(byte[] request)
        {
            var framingLength = request[HeaderOffsets.Magic] == (byte) Magic.AltRequest ? request[HeaderOffsets.FramingExtras] : 0;
            var extrasLength = request[HeaderOffsets.ExtrasLength];
            return ByteConverter.ToUInt32(request.AsSpan(OperationHeader.Length + framingLength + extrasLength - 4));
        }
    }
}
