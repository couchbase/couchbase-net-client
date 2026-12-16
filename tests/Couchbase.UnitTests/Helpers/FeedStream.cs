using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Couchbase.UnitTests.Helpers
{
    /// <summary>
    /// A stream whose reads return the packets the test feeds, and which signals when it is disposed.
    /// </summary>
    internal sealed class FeedStream : Stream
    {
        private readonly Channel<byte[]> _packets = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource<bool> _disposed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Disposed => _disposed.Task;

        public void Feed(byte[] packet) => _packets.Writer.TryWrite(packet);

        /// <summary>
        /// Ends the stream, as when the server closes the connection: the next read returns 0.
        /// </summary>
        public void End() => _packets.Writer.TryComplete();

        /// <summary>
        /// Makes the next read throw the error, as when the network resets the connection.
        /// </summary>
        public void FailReads(Exception error)
        {
            _readError = error;
            _packets.Writer.TryComplete();
        }

        /// <summary>
        /// When set, writes throw this error.
        /// </summary>
        public Exception WriteError { get; set; }

        /// <summary>
        /// When set, called at each write, before the write throws <see cref="WriteError"/>. A test can make the
        /// server's reply to a request depend on the request being sent.
        /// </summary>
        public Action OnWrite { get; set; }

        private volatile Exception _readError;

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            byte[] packet;
            try
            {
                packet = await _packets.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                if (_readError is { } error)
                {
                    throw error;
                }

                return 0;
            }

            // Tests feed bare headers, far smaller than any read buffer the connection uses.
            Buffer.BlockCopy(packet, 0, buffer, offset, packet.Length);
            return packet.Length;
        }

#if !NETFRAMEWORK
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            byte[] packet;
            try
            {
                packet = await _packets.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                if (_readError is { } error)
                {
                    throw error;
                }

                return 0;
            }

            packet.CopyTo(buffer);
            return packet.Length;
        }
#endif

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _packets.Writer.TryComplete();
                _disposed.TrySetResult(true);
            }

            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count)
        {
            OnWrite?.Invoke();
            if (WriteError is { } error)
            {
                throw error;
            }
        }
    }
}
