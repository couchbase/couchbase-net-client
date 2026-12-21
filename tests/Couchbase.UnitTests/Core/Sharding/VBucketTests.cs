using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Sharding;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace Couchbase.UnitTests.Core.Sharding
{
    public class VBucketTests
    {
        private readonly IVBucket _vBucket;
        private readonly ICollection<HostEndpointWithPort> _servers;
        private readonly VBucketServerMap _vBucketServerMap;

        public  VBucketTests()
        {
            var bucketConfig = ResourceHelper.ReadResource("bootstrap-config.json",
                InternalSerializationContext.Default.BucketConfig);

            var vBucketServerMap = GetServerMap(bucketConfig.VBucketServerMap);
            _vBucketServerMap = vBucketServerMap;

            _servers = new List<HostEndpointWithPort>();
            foreach (var node in bucketConfig.GetNodes())
            {
                _servers.Add(new HostEndpointWithPort(node.Hostname, node.KeyValue));
            }

            var vBucketMap = _vBucketServerMap.VBucketMap.First();
            var primary = vBucketMap[0];
            var replicas = new []{vBucketMap[1]};
            _vBucket = new VBucket(_servers, 0, primary, replicas, bucketConfig.Rev, _vBucketServerMap, "default",
                new Mock<ILogger<VBucket>>().Object, new ConfigVersion());
        }

        [Fact]
        public void TestLocatePrimary()
        {
            var primary = _vBucket.LocatePrimary();

            var expected = _servers.First();
            Assert.Equal(expected, primary);
        }

        [Fact]
        public void TestLocateReplica()
        {
            const int replicaIndex = 0;
            var replica = _vBucket.LocateReplica(replicaIndex);
            Assert.NotNull(replica);

            var expected = _vBucketServerMap.EndPoints[replicaIndex];
            Assert.Equal(expected, replica);
        }

        [Fact]
        public void When_BucketConfig_Has_Replicas_VBucketKeyMapper_Replica_Count_Is_Equal()
        {
            var bucketConfig = ResourceHelper.ReadResource(@"Data\Configuration\config-with-replicas-complete.json",
                InternalSerializationContext.Default.BucketConfig);

            var vBucketServerMap = GetServerMap(bucketConfig.VBucketServerMap);

            var mapper = new VBucketKeyMapper(bucketConfig, vBucketServerMap,
                new VBucketFactory(new Mock<ILogger<VBucket>>().Object));
            var vBucket = (IVBucket)mapper.MapKey("somekey");

            const int expected = 3;
            Assert.Equal(expected, vBucket.Replicas.Count());
        }

        [Fact]
        public void When_BucketConfig_Has_Replicas_VBucketKeyMapper_Replicas_Are_Equal()
        {
            var bucketConfig = ResourceHelper.ReadResource(@"Data\Configuration\config-with-replicas-complete.json",
                InternalSerializationContext.Default.BucketConfig);

            var vBucketServerMap = GetServerMap(bucketConfig.VBucketServerMap);

            var mapper = new VBucketKeyMapper(bucketConfig, vBucketServerMap,
                new VBucketFactory(new Mock<ILogger<VBucket>>().Object));
            var vBucket = (IVBucket)mapper.MapKey("somekey");

            var index = mapper.GetIndex("somekey");
            var expected = bucketConfig.VBucketServerMap.VBucketMap[index];
            for (var i = 0; i < vBucket.Replicas.Length; i++)
            {
                Assert.Equal(vBucket.Replicas[i], expected[i+1]);
            }
        }

        [Fact]
        public void When_BucketConfig_Has_Replicas_VBucketKeyMapper_LocateReplica_Returns_Correct_Server()
        {
            var bucketConfig = ResourceHelper.ReadResource(@"Data\Configuration\config-with-replicas-complete.json",
                InternalSerializationContext.Default.BucketConfig);

            var vBucketServerMap = GetServerMap(bucketConfig.VBucketServerMap);

            var mapper = new VBucketKeyMapper(bucketConfig, vBucketServerMap,
                new VBucketFactory(new Mock<ILogger<VBucket>>().Object));
            var vBucket = (IVBucket)mapper.MapKey("somekey");

            foreach (var index in vBucket.Replicas)
            {
                var server = vBucket.LocateReplica(index);
                Assert.NotNull(server);

                var expected = bucketConfig.VBucketServerMap.ServerList[index];
                Assert.Equal(server.Value.Host, expected.Split(':').First());
            }
        }

        [Fact]
        public void When_Primary_Is_Negative_Random_Server_Returned()
        {
            var bucketConfig = ResourceHelper.ReadResource(@"Data\Configuration\config-with-negative-one-primary.json",
                InternalSerializationContext.Default.BucketConfig);

            var vBucketServerMap = GetServerMap(bucketConfig.VBucketServerMap);

            var mapper = new VBucketKeyMapper(bucketConfig, vBucketServerMap,
                new VBucketFactory(new Mock<ILogger<VBucket>>().Object));

            //maps to -1 primary
            const string key = "somekey0";
            var vBucket = (IVBucket)mapper.MapKey(key);
            Assert.Equal(-1, vBucket.Primary);

            var primary = vBucket.LocatePrimary();
            Assert.NotNull(primary);
        }

        [Fact]
        public void When_Primary_Index_Is_Greater_Than_Cluster_Count_Random_Server_Returned()
        {
            var bucketConfig = ResourceHelper.ReadResource(@"Data\Configuration\config-with-negative-one-primary.json",
                InternalSerializationContext.Default.BucketConfig);

            //remove one server
            bucketConfig.NodesExt.Remove(bucketConfig.NodesExt.First());
            bucketConfig.Nodes.Remove(bucketConfig.Nodes.First());

            var vBucketServerMap = GetServerMap(bucketConfig.VBucketServerMap);

            var mapper = new VBucketKeyMapper(bucketConfig, vBucketServerMap,
                new VBucketFactory(new Mock<ILogger<VBucket>>().Object));

            //maps to -1 primary
            const string key = "somekey23";
            var vBucket = (IVBucket)mapper.MapKey(key);

            var primary = vBucket.LocatePrimary();
            Assert.NotNull(primary);
        }

        [Fact]
        public void When_Replica_Index_OOR_LocatePrimary_Returns_Random_Server()
        {
            var vBucketServerMap = GetServerMap("127.0.0.1:10210");

            var vBucket = new VBucket(vBucketServerMap.EndPoints, 100, -1, new short[] {2}, 0,
                vBucketServerMap, "default", new Mock<ILogger<VBucket>>().Object, new ConfigVersion());
            var found = vBucket.LocatePrimary();
            Assert.NotNull(found);
        }

        [Fact]
        public void When_Replica_Index_1_LocatePrimary_Returns_Random_Server()
        {
            var vBucketServerMap = GetServerMap();

            var vBucket = new VBucket(vBucketServerMap.EndPoints, 100, -1, new short[] { 0 }, 0,
                vBucketServerMap, "default", new Mock<ILogger<VBucket>>().Object, new ConfigVersion());
            var found = vBucket.LocatePrimary();
            Assert.Null(found);//should be null
        }

        [Fact]
        public void When_Replica_Index_Negative_LocatePrimary_Returns_Random_Server()
        {
            var vBucketServerMap = GetServerMap("127.0.0.1:10210");

            var vBucket = new VBucket(vBucketServerMap.EndPoints, 100, -1, new short[] { -1 }, 0,
                vBucketServerMap, "default", new Mock<ILogger<VBucket>>().Object, new ConfigVersion());
            var found = vBucket.LocatePrimary();
            Assert.NotNull(found);
        }

        [Fact]
        public void When_Replica_Index_Positive_LocatePrimary_Returns_It()
        {
            var vBucketServerMap = GetServerMap("127.0.0.1:10210", "127.0.0.2:10210");

            var vBucket = new VBucket(vBucketServerMap.EndPoints, 100, -1, new short[] { 0 }, 0,
                vBucketServerMap, "default", new Mock<ILogger<VBucket>>().Object, new ConfigVersion());
            var found = vBucket.LocatePrimary();
            Assert.NotNull(found);
        }

        [Theory]
        [InlineData((short)0, 0ul, 0ul, "0-0.0")]
        [InlineData((short)0, 0ul, 1ul, "0-0.1")]
        [InlineData((short)1, 1ul, 2ul, "1-1.2")]
        [InlineData((short)512, 0ul, 4096ul, "512-0.4096")]
        [InlineData((short)1023, 1717171717171ul, 9876543210ul, "1023-1717171717171.9876543210")]
        [InlineData(short.MaxValue, ulong.MaxValue, ulong.MaxValue, "32767-18446744073709551615.18446744073709551615")]
        public void ToString_IsTheIndexThenTheConfigVersion(short index, ulong epoch, ulong revision, string expected)
        {
            var vBucket = new VBucket(_servers, index, 0, new short[] { -1 }, revision, _vBucketServerMap, "default",
                new Mock<ILogger<VBucket>>().Object, new ConfigVersion(epoch, revision));

            Assert.Equal(expected, vBucket.ToString());
            Assert.Equal(expected, vBucket.ToString());
            Assert.Equal(expected, $"{vBucket}");
        }

        #region Helpers

        private static VBucketServerMap GetServerMap(
            params string[] servers)
        {
            var vBucketServerMapDto = new VBucketServerMapDto
            {
                ServerList = servers.ToArray()
            };

            return new VBucketServerMap(vBucketServerMapDto);
        }

        private static VBucketServerMap GetServerMap(
            VBucketServerMapDto vBucketServerMapDto)
        {
            return new VBucketServerMap(vBucketServerMapDto);
        }

        #endregion

        [Fact]
        public void ToString_UsesInvariantCultureForIndex_AndIsBuiltOnce()
        {
            var custom = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            custom.NumberFormat.NegativeSign = "NEG";
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = custom;
                var vBucket = new VBucket(_servers, -1, 0, new short[] { -1 }, 2, _vBucketServerMap, "default",
                    new Mock<ILogger<VBucket>>().Object, new ConfigVersion(1, 2));

                Assert.Equal("-1-1.2", vBucket.ToString());
                Assert.Same(vBucket.ToString(), vBucket.ToString());
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }
    }
}
