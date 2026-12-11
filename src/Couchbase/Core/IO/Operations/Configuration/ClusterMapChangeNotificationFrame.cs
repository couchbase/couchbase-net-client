#nullable enable
using System;
using System.Buffers.Binary;
using Couchbase.Core.Configuration.Server;

namespace Couchbase.Core.IO.Operations.Configuration;

/// <summary>
/// The header of a clustermap change notification, the request the server sends on a KV connection when a
/// config changes. The key is the bucket name for a bucket config and empty for the cluster config.
/// </summary>
internal readonly ref struct ClusterMapChangeNotificationFrame
{
    /// <summary>
    /// The opcode on the wire. <see cref="OpCode.ClusterMapChangeNotification"/> has another value.
    /// </summary>
    internal const byte WireOpCode = 0x01;

    private const int EpochAndRevisionLength = 16;
    private const int RevisionLength = 4;

    private readonly long _epoch;
    private readonly long _revision;
    private readonly bool _hasVersion;

    private ClusterMapChangeNotificationFrame(ReadOnlySpan<byte> key, long epoch, long revision, bool hasVersion)
    {
        Key = key;
        _epoch = epoch;
        _revision = revision;
        _hasVersion = hasVersion;
    }

    /// <summary>
    /// The UTF-8 bucket name, or empty for the cluster config.
    /// </summary>
    public ReadOnlySpan<byte> Key { get; }

    /// <summary>
    /// Gets the version the server announced. A push without a version still means the config changed.
    /// </summary>
    public bool TryGetVersion(out ConfigVersion version)
    {
        // Built here and not in TryRead, as a version builds its text when it is created.
        version = _hasVersion ? new ConfigVersion((ulong)_epoch, (ulong)_revision) : default;
        return _hasVersion;
    }

    /// <summary>
    /// Reads a clustermap change notification from its header. Returns false for another request or for a frame
    /// shorter than its header says. Any body is ignored.
    /// </summary>
    public static bool TryRead(ReadOnlySpan<byte> frame, out ClusterMapChangeNotificationFrame notification)
    {
        notification = default;
        if (frame.Length < HeaderOffsets.HeaderLength
            || frame[HeaderOffsets.Magic] != (byte)Magic.ServerRequest
            || frame[HeaderOffsets.Opcode] != WireOpCode)
        {
            return false;
        }

        int keyLength = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(HeaderOffsets.KeyLength));
        int extrasLength = frame[HeaderOffsets.ExtrasLength];
        long bodyLength = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(HeaderOffsets.BodyLength));
        if (bodyLength < extrasLength + keyLength || bodyLength > frame.Length - HeaderOffsets.HeaderLength)
        {
            return false;
        }

        var extras = frame.Slice(HeaderOffsets.HeaderLength, extrasLength);
        var key = frame.Slice(HeaderOffsets.HeaderLength + extrasLength, keyLength);

        // The server writes signed values. A negative epoch counts as no epoch, and a negative revision is no
        // version at all.
        long epoch = 0;
        long revision;
        switch (extrasLength)
        {
            case EpochAndRevisionLength:
                epoch = Math.Max(0, BinaryPrimitives.ReadInt64BigEndian(extras));
                revision = BinaryPrimitives.ReadInt64BigEndian(extras.Slice(8));
                break;
            case RevisionLength:
                revision = BinaryPrimitives.ReadInt32BigEndian(extras);
                break;
            default:
                revision = -1;
                break;
        }

        notification = new ClusterMapChangeNotificationFrame(key, epoch, revision, hasVersion: revision >= 0);
        return true;
    }
}

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2026 Couchbase, Inc.
 *
 *    Licensed under the Apache License, Version 2.0 (the "License");
 *    you may not use this file except in compliance with the License.
 *    You may obtain a copy of the License at
 *
 *        http://www.apache.org/licenses/LICENSE-2.0
 *
 *    Unless required by applicable law or agreed to in writing, software
 *    distributed under the License is distributed on an "AS IS" BASIS,
 *    WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 *    See the License for the specific language governing permissions and
 *    limitations under the License.
 *
 * ************************************************************/
