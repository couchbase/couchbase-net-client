using System;
using System.Buffers.Binary;
using System.Text;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.Configuration;
using Couchbase.UnitTests.Core.Configuration.Server;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Operations
{
    public class ClusterMapChangeNotificationFrameTests
    {
        [Fact]
        public void TryRead_With16ByteExtras_ReadsEpochAndRevision()
        {
            var frame = ConfigPushHandlerTests.Push("travel-sample", Extras(2, 5907));

            Assert.True(ClusterMapChangeNotificationFrame.TryRead(frame, out var push));

            Assert.Equal("travel-sample", Encoding.UTF8.GetString(push.Key.ToArray()));
            Assert.True(push.TryGetVersion(out var version));
            Assert.Equal(new ConfigVersion(2, 5907), version);
        }

        [Fact]
        public void TryRead_With4ByteExtras_ReadsTheRevisionWithEpochZero()
        {
            var extras = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(extras, 5544);

            Assert.True(ClusterMapChangeNotificationFrame.TryRead(ConfigPushHandlerTests.Push("", extras), out var push));

            Assert.True(push.Key.IsEmpty);
            Assert.True(push.TryGetVersion(out var version));
            Assert.Equal(new ConfigVersion(0, 5544), version);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(8)]
        [InlineData(12)]
        public void TryRead_WithExtrasOfAnotherLength_HasNoVersion(int extrasLength)
        {
            var frame = ConfigPushHandlerTests.Push("travel-sample", new byte[extrasLength]);

            Assert.True(ClusterMapChangeNotificationFrame.TryRead(frame, out var push));

            Assert.Equal("travel-sample", Encoding.UTF8.GetString(push.Key.ToArray()));
            Assert.False(push.TryGetVersion(out _));
        }

        [Fact]
        public void TryRead_WithANegativeEpoch_ReadsEpochZero()
        {
            Assert.True(ClusterMapChangeNotificationFrame.TryRead(ConfigPushHandlerTests.Push("", Extras(-1, 12)),
                out var push));

            Assert.True(push.TryGetVersion(out var version));
            Assert.Equal(new ConfigVersion(0, 12), version);
        }

        [Fact]
        public void TryRead_WithANegativeRevision_HasNoVersion()
        {
            Assert.True(ClusterMapChangeNotificationFrame.TryRead(ConfigPushHandlerTests.Push("", Extras(1, -1)),
                out var push));

            Assert.False(push.TryGetVersion(out _));
        }

        [Fact]
        public void TryRead_WithANegative4ByteRevision_HasNoVersion()
        {
            var extras = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(extras, -1);

            Assert.True(ClusterMapChangeNotificationFrame.TryRead(ConfigPushHandlerTests.Push("", extras), out var push));

            Assert.False(push.TryGetVersion(out _));
        }

        [Fact]
        public void TryRead_WithABody_IgnoresTheBody()
        {
            var frame = ConfigPushHandlerTests.Push("travel-sample", Extras(1, 59), DataType.Json,
                Encoding.UTF8.GetBytes("{\"rev\":60}"));

            Assert.True(ClusterMapChangeNotificationFrame.TryRead(frame, out var push));

            Assert.Equal("travel-sample", Encoding.UTF8.GetString(push.Key.ToArray()));
            Assert.True(push.TryGetVersion(out var version));
            Assert.Equal(new ConfigVersion(1, 59), version);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(10)]
        [InlineData(HeaderOffsets.HeaderLength)]
        [InlineData(HeaderOffsets.HeaderLength + 20)]
        public void TryRead_WithATruncatedFrame_ReturnsFalse(int length)
        {
            var frame = ConfigPushHandlerTests.Push("travel-sample", Extras(1, 59));

            Assert.False(ClusterMapChangeNotificationFrame.TryRead(frame.AsSpan(0, length), out _));
        }

        [Fact]
        public void TryRead_WithKeyAndExtrasLongerThanTheBody_ReturnsFalse()
        {
            var frame = ConfigPushHandlerTests.Push("travel-sample", Extras(1, 59));
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(HeaderOffsets.BodyLength), 16);

            Assert.False(ClusterMapChangeNotificationFrame.TryRead(frame, out _));
        }

        [Fact]
        public void TryRead_WithAnotherOpcode_ReturnsFalse()
        {
            var frame = ConfigPushHandlerTests.Push("", Extras(1, 59), opcode: 0x02);

            Assert.False(ClusterMapChangeNotificationFrame.TryRead(frame, out _));
        }

        [Fact]
        public void TryRead_WithAResponseMagic_ReturnsFalse()
        {
            var frame = ConfigPushHandlerTests.Push("", Extras(1, 59));
            frame[HeaderOffsets.Magic] = (byte)Magic.ClientResponse;

            Assert.False(ClusterMapChangeNotificationFrame.TryRead(frame, out _));
        }

        private static byte[] Extras(long epoch, long revision)
        {
            var extras = new byte[16];
            BinaryPrimitives.WriteInt64BigEndian(extras, epoch);
            BinaryPrimitives.WriteInt64BigEndian(extras.AsSpan(8), revision);
            return extras;
        }
    }
}
