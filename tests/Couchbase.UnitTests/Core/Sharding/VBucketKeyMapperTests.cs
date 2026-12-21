using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Sharding;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.Sharding
{
    public class VBucketKeyMapperTests
    {
        private const string Key = "XXXXX";

        [Theory]
        [InlineData(545, "thekey0")]
        [InlineData(294, "thekey1")]
        [InlineData(47, "thekey2")]
        [InlineData(808, "thekey3")]
        [InlineData(332, "thekey4")]
        [InlineData(587, "thekey5")]
        [InlineData(834, "thekey6")]
        [InlineData(69, "thekey7")]
        [InlineData(250, "thekey8")]
        [InlineData(1021, "thekey9")]
        [InlineData(230, "thekey10")]
        [InlineData(993, "thekey11")]
        [InlineData(495, "thekey13")]
        [InlineData(907, "thekey14")]
        [InlineData(140, "thekey15")]
        [InlineData(389, "thekey16")]
        [InlineData(642, "thekey17")]
        [InlineData(573, "thekey18")]
        [InlineData(314, "thekey19")]
        [InlineData(971, "thekey20")]
        [InlineData(204, "thekey21")]
        [InlineData(453, "thekey22")]
        [InlineData(706, "thekey23")]
        [InlineData(166, "thekey24")]
        [InlineData(929, "thekey25")]
        [InlineData(680, "thekey26")]
        [InlineData(431, "thekey27")]
        [InlineData(272, "thekey28")]
        [InlineData(535, "thekey29")]
        [InlineData(720, "thekey30")]
        [InlineData(471, "thekey31")]
        [InlineData(222, "thekey32")]
        [InlineData(985, "thekey33")]
        [InlineData(445, "thekey34")]
        [InlineData(698, "thekey35")]
        [InlineData(947, "thekey36")]
        [InlineData(180, "thekey37")]
        [InlineData(11, "thekey38")]
        [InlineData(780, "thekey39")]
        [InlineData(401, "thekey40")]
        [InlineData(662, "thekey41")]
        [InlineData(927, "thekey42")]
        [InlineData(152, "thekey43")]
        [InlineData(764, "thekey44")]
        [InlineData(507, "thekey45")]
        [InlineData(242, "thekey46")]
        [InlineData(1013, "thekey47")]
        [InlineData(842, "thekey48")]
        [InlineData(77, "thekey49")]
        [InlineData(138, "thekey50")]
        [InlineData(909, "thekey51")]
        [InlineData(644, "thekey52")]
        [InlineData(387, "thekey53")]
        [InlineData(999, "thekey54")]
        [InlineData(224, "thekey55")]
        [InlineData(489, "thekey56")]
        [InlineData(750, "thekey57")]
        [InlineData(593, "thekey58")]
        [InlineData(342, "thekey59")]
        [InlineData(935, "thekey60")]
        [InlineData(160, "thekey61")]
        [InlineData(425, "thekey62")]
        [InlineData(686, "thekey63")]
        [InlineData(202, "thekey64")]
        [InlineData(973, "thekey65")]
        [InlineData(708, "thekey66")]
        [InlineData(451, "thekey67")]
        [InlineData(380, "thekey68")]
        [InlineData(635, "thekey69")]
        [InlineData(700, "thekey70")]
        [InlineData(443, "thekey71")]
        [InlineData(178, "thekey72")]
        [InlineData(949, "thekey73")]
        [InlineData(465, "thekey74")]
        [InlineData(726, "thekey75")]
        [InlineData(991, "thekey76")]
        [InlineData(216, "thekey77")]
        [InlineData(103, "thekey78")]
        [InlineData(864, "thekey79")]
        [InlineData(292, "thekey80")]
        [InlineData(547, "thekey81")]
        [InlineData(810, "thekey82")]
        [InlineData(45, "thekey83")]
        [InlineData(585, "thekey84")]
        [InlineData(334, "thekey85")]
        [InlineData(71, "thekey86")]
        [InlineData(832, "thekey87")]
        [InlineData(1023, "thekey88")]
        [InlineData(248, "thekey89")]
        [InlineData(63, "thekey90")]
        [InlineData(824, "thekey91")]
        [InlineData(561, "thekey92")]
        [InlineData(310, "thekey93")]
        [InlineData(850, "thekey94")]
        [InlineData(85, "thekey95")]
        [InlineData(348, "thekey96")]
        [InlineData(603, "thekey97")]
        [InlineData(740, "thekey98")]
        [InlineData(483, "thekey99")]
        [InlineData(38, "thekey100")]
        public void TestMapKey(int index, string key)
        {
            var config = ResourceHelper.ReadResource(@"Documents\config.json",
                InternalSerializationContext.Default.BucketConfig);

            var vBucketServerMap = new VBucketServerMap(config.VBucketServerMap);

            IKeyMapper mapper = new VBucketKeyMapper(config, vBucketServerMap,
                new VBucketFactory(new Mock<ILogger<VBucket>>().Object));
            var vBucket = (VBucket) mapper.MapKey(key);
            Assert.Equal(index, vBucket.Index);
        }

        [Fact]
        public void Test_That_Key_XXXXX_Maps_To_VBucket_389()
        {
            const int expected = 389;
            var config = ResourceHelper.ReadResource(@"Documents\config.json",
                InternalSerializationContext.Default.BucketConfig);

            var vBucketServerMap = new VBucketServerMap(config.VBucketServerMap);

            IKeyMapper mapper = new VBucketKeyMapper(config, vBucketServerMap,
                new VBucketFactory(new Mock<ILogger<VBucket>>().Object));
            var vBucket = (IVBucket) mapper.MapKey(Key);
            Assert.Equal(expected, vBucket.Index);
        }

        [Fact]
        public void VBucket_HasCorrectBucketname()
        {
            var expected = "default";

            var config = ResourceHelper.ReadResource(@"Documents\config.json",
                InternalSerializationContext.Default.BucketConfig);

            var vBucketServerMap = new VBucketServerMap(config.VBucketServerMap);

            IKeyMapper mapper = new VBucketKeyMapper(config, vBucketServerMap,
                new VBucketFactory(new Mock<ILogger<VBucket>>().Object));
            var vBucket = (IVBucket) mapper.MapKey(Key);

            Assert.Equal(expected, vBucket.BucketName);
        }

        [Fact]
        public void VBucket_Supports_LocalHost()
        {
            var expected = "default";

            var config = ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(@"Documents\configs\config-localhost.json"),
                "127.0.0.1", TestNetworkSelector.Create(), TestConfigReceiptLog.Create(),
                new ConfigSource(new HostEndpointWithPort("127.0.0.1", 8091), ConfigSourceKind.HttpStreaming));

            var vBucketServerMap = new VBucketServerMap(config.VBucketServerMap);

            IKeyMapper mapper = new VBucketKeyMapper(config, vBucketServerMap,
                new VBucketFactory(new Mock<ILogger<VBucket>>().Object));
            var vBucket = (IVBucket) mapper.MapKey(Key);

            Assert.Equal(expected, vBucket.BucketName);
        }

        [Fact]
        public void ForwardMap_GivesEachVBucketOneReplicaEntryPerReplicaInItsChain()
        {
            var config = ResourceHelper.ReadResource(@"Documents\configs\config-with-ffmaps.json",
                InternalSerializationContext.Default.BucketConfig);
            var vBucketServerMap = new VBucketServerMap(config.VBucketServerMap);

            var mapper = new VBucketKeyMapper(config, vBucketServerMap,
                new VBucketFactory(new Mock<ILogger<VBucket>>().Object));

            var forward = mapper.GetVBucketsForwards();
            Assert.Equal(vBucketServerMap.VBucketMapForward.Length, forward.Length);
            for (var i = 0; i < forward.Length; i++)
            {
                var chain = vBucketServerMap.VBucketMapForward[i];
                Assert.Equal(chain.AsSpan(1).ToArray(), ((VBucket)forward[i]).Replicas);
            }
        }

        private const int ServerCount = 3;

        public static TheoryData<int, int> CountsAndReplicas()
        {
            var data = new TheoryData<int, int>();
            // 100 is not a power of two. The mapper accepts it, and the hash never gives an id over the mask.
            foreach (var count in new[] { 1, 64, 100, 128, 1024 })
            {
                for (var replicas = 0; replicas <= 2; replicas++)
                {
                    data.Add(count, replicas);
                }
            }
            return data;
        }

        [Theory]
        [MemberData(nameof(CountsAndReplicas))]
        public void EveryId_GivesTheVBucketOfItsChain(int count, int replicas)
        {
            var map = Chains(count, replicas, shift: 0);
            var forwardMap = Chains(count, replicas, shift: 1);
            var mapper = CreateMapper(map, forwardMap);

            for (short id = 0; id < count; id++)
            {
                AssertMatchesChain(id, map[id], mapper[id]);

                Assert.True(mapper.TryGetForwardVBucket(id, out var forward));
                AssertMatchesChain(id, forwardMap[id], forward);
            }
        }

        [Theory]
        [MemberData(nameof(CountsAndReplicas))]
        public void MapKey_GivesTheVBucketOfTheKeyIndex(int count, int replicas)
        {
            var mapper = CreateMapper(Chains(count, replicas, shift: 0));
            var mask = VBucketMapper.GetMask(count);

            foreach (var key in Keys())
            {
                var bytes = Encoding.UTF8.GetBytes(key);
                var index = mapper.GetIndex(key);
                Assert.Equal(index, mapper.GetIndex(bytes));
                Assert.Equal(VBucketMapper.GetVBucketId(key, mask), index);

                var fromString = (VBucket)mapper.MapKey(key);
                var fromBytes = (VBucket)mapper.MapKey(bytes);
                Assert.Equal(index, fromString.Index);
                Assert.Same(mapper[index], fromString);
                Assert.Same(fromString, fromBytes);
            }
        }

        [Fact]
        public void MapKey_CountNotAPowerOfTwo_GivesOnlyIdsInTheMask()
        {
            var mapper = CreateMapper(Chains(3, 0, shift: 0));

            var ids = Keys().Select(key => ((VBucket)mapper.MapKey(key)).Index).Distinct().OrderBy(id => id);

            Assert.Equal(new short[] { 0, 2 }, ids);
        }

        [Fact]
        public void TryGetForwardVBucket_NoForwardMap_ReturnsFalse()
        {
            var withEmpty = CreateMapper(Chains(64, 1, shift: 0), []);
            var withNull = CreateMapper(Chains(64, 1, shift: 0), null);

            foreach (var mapper in new[] { withEmpty, withNull })
            {
                for (short id = 0; id < 64; id++)
                {
                    Assert.False(mapper.TryGetForwardVBucket(id, out var forward));
                    Assert.Null(forward);
                }
            }

            Assert.Same(Array.Empty<IVBucket>(), withEmpty.GetVBucketsForwards());
            Assert.Same(Array.Empty<IVBucket>(), withNull.GetVBucketsForwards());
        }

        [Fact]
        public void TryGetForwardVBucket_ShorterForwardMap_ReturnsFalsePastItsEnd()
        {
            var forwardMap = Chains(32, 1, shift: 1);
            var mapper = CreateMapper(Chains(64, 1, shift: 0), forwardMap);

            for (short id = 0; id < 32; id++)
            {
                Assert.True(mapper.TryGetForwardVBucket(id, out var forward));
                AssertMatchesChain(id, forwardMap[id], forward);
            }
            for (short id = 32; id < 64; id++)
            {
                Assert.False(mapper.TryGetForwardVBucket(id, out var forward));
                Assert.Null(forward);
            }
        }

        [Fact]
        public void TryGetForwardVBucket_LongerForwardMap_GivesEveryForwardChain()
        {
            var forwardMap = Chains(128, 1, shift: 1);
            var mapper = CreateMapper(Chains(64, 1, shift: 0), forwardMap);

            for (short id = 0; id < 128; id++)
            {
                Assert.True(mapper.TryGetForwardVBucket(id, out var forward));
                AssertMatchesChain(id, forwardMap[id], forward);
            }
            Assert.False(mapper.TryGetForwardVBucket(128, out _));
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(64)]
        [InlineData(short.MaxValue)]
        [InlineData(short.MinValue)]
        public void TryGetForwardVBucket_IndexOutOfRange_ReturnsFalse(short index)
        {
            var mapper = CreateMapper(Chains(64, 1, shift: 0), Chains(64, 1, shift: 1));

            Assert.False(mapper.TryGetForwardVBucket(index, out var forward));
            Assert.Null(forward);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(64)]
        [InlineData(short.MaxValue)]
        [InlineData(short.MinValue)]
        public void Indexer_IndexOutOfRange_ThrowsKeyNotFound(short index)
        {
            var mapper = CreateMapper(Chains(64, 1, shift: 0));

            Assert.Throws<KeyNotFoundException>(() => mapper[index]);
        }

        // The buckets drop a config with no vBucket map before they create a key mapper.
        [Fact]
        public void Constructor_EmptyMap_ThrowsArgumentOutOfRange()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => CreateMapper([]));
        }

        private static void AssertMatchesChain(short id, short[] chain, IVBucket vBucket)
        {
            Assert.Equal(id, vBucket.Index);
            Assert.Equal(chain[0], vBucket.Primary);
            Assert.Equal(chain.AsSpan(1).ToArray(), vBucket.Replicas);
        }

        private static short[][] Chains(int count, int replicas, int shift)
        {
            var chains = new short[count][];
            for (var i = 0; i < count; i++)
            {
                var chain = new short[replicas + 1];
                for (var j = 0; j < chain.Length; j++)
                {
                    chain[j] = (short)((i + j + shift) % ServerCount);
                }
                chains[i] = chain;
            }
            return chains;
        }

        private static VBucketKeyMapper CreateMapper(short[][] map, short[][] forwardMap = null)
        {
            var config = new BucketConfig
            {
                Name = "default",
                Rev = 1,
                VBucketServerMap = new VBucketServerMapDto
                {
                    ServerList = ["node-0:11210", "node-1:11210", "node-2:11210"],
                    VBucketMap = map,
                    VBucketMapForward = forwardMap
                }
            };
            return new VBucketKeyMapper(config, new VBucketServerMap(config.VBucketServerMap),
                new VBucketFactory(new Mock<ILogger<VBucket>>().Object));
        }

        private static IEnumerable<string> Keys()
        {
            for (var i = 0; i < 2000; i++)
            {
                yield return "key-" + i;
            }
            yield return "";
            yield return Key;
            yield return "clé-ünïcode-日本";
            yield return new string('k', 250);
        }
    }
}
