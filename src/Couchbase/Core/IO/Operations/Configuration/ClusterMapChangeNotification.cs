using System;
using System.Runtime.ExceptionServices;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.IO.Converters;

namespace Couchbase.Core.IO.Operations.Configuration;

internal sealed class ClusterMapChangeNotification : OperationBase<BucketConfig>
{
    /// <inheritdoc />
    // a server push, no document key.
    internal override bool RequiresCollectionId => false;

    public override OpCode OpCode => OpCode.ClusterMapChangeNotification;

    /// <summary>
    /// The host of the node that sent the push.
    /// </summary>
    internal string OriginHost { get; init; }

    protected override void ReadExtras(ReadOnlySpan<byte> buffer)
    {
        Epoch =  ByteConverter.ToUInt64(buffer.Slice(Header.ExtrasOffset, 8));
        Revision = ByteConverter.ToUInt64(buffer.Slice(Header.ExtrasOffset + 8, 8));
    }

    public override BucketConfig GetValue()
    {
        BucketConfig bucketConfig = null;
        if (GetSuccess() && Data.Length > 0)
        {
            try
            {
                var buffer = Data;
                ReadExtras(buffer.Span);
                var offset = Header.BodyOffset;
                var length = Header.TotalLength - Header.BodyOffset;
                bucketConfig = ConfigParser.Parse(buffer.Slice(offset, length), Header.DataType, OriginHost,
                    Transcoder, OperationCompressor, Span);
            }
            catch (Exception e)
            {
                Exception = ExceptionDispatchInfo.Capture(e);
                HandleClientError(e.Message, ResponseStatus.ClientFailure);
            }
        }

        return bucketConfig;
    }

    public bool HasExtras => Header.DataType == DataType.None;

    private ulong Revision { get; set; }

    private ulong Epoch { get; set; }

    public ConfigVersion GetConfigVersion => new(Epoch, Revision);
}
