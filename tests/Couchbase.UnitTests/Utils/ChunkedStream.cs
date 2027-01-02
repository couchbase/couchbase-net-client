#nullable enable
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Couchbase.UnitTests.Utils;

/// <summary>
/// A response body that gives at most one chunk per read and checks the token of each read, so a test
/// can see which token a reader uses at each point. A chunk larger than the read buffer is split over
/// several reads. With <c>hangAtEnd</c>, the read after the last chunk waits until its token is
/// cancelled, like a server that stops sending.
/// </summary>
internal sealed class ChunkedStream(bool hangAtEnd, params string[] chunks) : Stream
{
    private int _next;
    private int _offset;

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_next == chunks.Length)
        {
            if (hangAtEnd)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }

            return 0;
        }

        var bytes = Encoding.UTF8.GetBytes(chunks[_next]);
        var read = Math.Min(count, bytes.Length - _offset);
        Buffer.BlockCopy(bytes, _offset, buffer, offset, read);

        _offset += read;
        if (_offset == bytes.Length)
        {
            _next++;
            _offset = 0;
        }

        return read;
    }

#if NETCOREAPP2_1_OR_GREATER
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var array = new byte[buffer.Length];
        var read = await ReadAsync(array, 0, array.Length, cancellationToken).ConfigureAwait(false);
        array.AsMemory(0, read).CopyTo(buffer);
        return read;
    }
#endif

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
