using System.Buffers;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Operations;
using Xunit;

namespace Couchbase.UnitTests.Core.IO;

public class AsyncStateErrorResponseTests
{
    // The buffer is pooled, so it can hold the bytes of an old response.
    [Fact]
    public void BuildErrorResponse_OldBytesInThePool_AreNotInTheHeader()
    {
        using (var dirty = MemoryPool<byte>.Shared.Rent(24))
        {
            dirty.Memory.Span.Fill(0xFF);
        }

        using var response = AsyncState.BuildErrorResponse(7, ResponseStatus.TransportFailure);

        var header = OperationHeader.Read(response.Memory.Span);
        Assert.Equal(7u, header.Opaque);
        Assert.Equal(ResponseStatus.TransportFailure, header.Status);
        Assert.Equal(0, header.BodyLength);
        Assert.Equal(0, header.FramingExtrasLength);
        Assert.Equal(0, header.ExtrasLength);
    }
}
