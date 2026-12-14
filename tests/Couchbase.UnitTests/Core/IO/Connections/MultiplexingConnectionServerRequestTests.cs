using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.UnitTests.Helpers;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Connections
{
    // The connection owns the buffer of a request the server sends, and an error of its handler must not
    // close the connection.
    public class MultiplexingConnectionServerRequestTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        [Fact]
        public void ServerRequest_WithNoHandler_IsDisposedOnce()
        {
            using var stream = new FeedStream();
            var connection = CreateConnection(stream);
            var owner = new CountingMemoryOwner(ServerPush());

            connection.HandleServerRequest(new SlicedMemoryOwner<byte>(owner));

            Assert.Equal(1, owner.Disposals);
            connection.Dispose();
        }

        [Fact]
        public void ServerRequest_WithAHandler_IsDisposedOnceAfterTheHandlerReturns()
        {
            using var stream = new FeedStream();
            var connection = CreateConnection(stream);
            var owner = new CountingMemoryOwner(ServerPush());
            var disposalsSeenByTheHandler = -1;
            byte seenOpcode = 0;
            connection.OnServerRequest = frame =>
            {
                disposalsSeenByTheHandler = owner.Disposals;
                seenOpcode = frame.Span[HeaderOffsets.Opcode];
            };

            connection.HandleServerRequest(new SlicedMemoryOwner<byte>(owner));

            Assert.Equal(0, disposalsSeenByTheHandler);
            Assert.Equal(0x01, seenOpcode);
            Assert.Equal(1, owner.Disposals);
            connection.Dispose();
        }

        [Fact]
        public void ServerRequest_WhenTheHandlerThrows_IsDisposedOnceAndThrowsNothing()
        {
            using var stream = new FeedStream();
            var connection = CreateConnection(stream);
            var owner = new CountingMemoryOwner(ServerPush());
            connection.OnServerRequest = _ => throw new InvalidOperationException("handler failed");

            connection.HandleServerRequest(new SlicedMemoryOwner<byte>(owner));

            Assert.Equal(1, owner.Disposals);
            connection.Dispose();
        }

        [Fact]
        public async Task ServerRequest_WhenTheHandlerThrows_KeepsTheConnectionAndCompletesTheNextResponse()
        {
            // Arrange

            using var stream = new FeedStream();
            var connection = CreateConnection(stream);
            var handled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.OnServerRequest = _ =>
            {
                handled.TrySetResult(true);
                throw new InvalidOperationException("handler failed");
            };
            var operation = new Noop();
            await connection.SendAsync(new byte[HeaderOffsets.HeaderLength], operation).AsTask().WaitAsync(Deadline);

            // Act

            stream.Feed(ServerPush());
            await handled.Task.WaitAsync(Deadline);
            stream.Feed(Response(operation.Opaque));

            // Assert

            Assert.Equal(ResponseStatus.Success, await operation.Completed.AsTask().WaitAsync(Deadline));
            Assert.False(connection.IsDead);
            Assert.False(stream.Disposed.IsCompleted);
            connection.Dispose();
        }

        private static MultiplexingConnection CreateConnection(Stream stream) =>
            new(stream, 8, new IPEndPoint(0, 0), new IPEndPoint(0, 0),
                new Logger<MultiplexingConnection>(new LoggerFactory()));

        // A brief config push with no extras and no key.
        private static byte[] ServerPush()
        {
            var packet = new byte[HeaderOffsets.HeaderLength];
            packet[HeaderOffsets.Magic] = (byte) Magic.ServerRequest;
            packet[HeaderOffsets.Opcode] = 0x01;
            return packet;
        }

        private static byte[] Response(uint opaque)
        {
            var packet = new byte[HeaderOffsets.HeaderLength];
            packet[HeaderOffsets.Magic] = (byte) Magic.ClientResponse;
            packet[HeaderOffsets.Opcode] = (byte) OpCode.NoOp;
            // The SDK writes the opaque little-endian and the server echoes it unchanged.
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderOffsets.Opaque), opaque);
            return packet;
        }

        private sealed class CountingMemoryOwner(byte[] buffer) : IMemoryOwner<byte>
        {
            public int Disposals { get; private set; }

            public Memory<byte> Memory => buffer;

            public void Dispose() => Disposals++;
        }
    }
}
