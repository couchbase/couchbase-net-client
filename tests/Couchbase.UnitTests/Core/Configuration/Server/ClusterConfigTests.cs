using System.Linq;
using System.Text.Json;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Xunit;

namespace Couchbase.UnitTests.Core.Configuration.Server;

public class ClusterConfigTests
{
    private static readonly ITypeTranscoder Transcoder =
        new JsonTranscoder(SystemTextJsonSerializer.Create(InternalSerializationContext.Default));

    private static readonly Flags JsonFlags = new()
    {
        Compression = Couchbase.Core.IO.Operations.Compression.None,
        DataFormat = DataFormat.Json,
        TypeCode = System.TypeCode.Object
    };

    [Fact]
    public void GetNodes_KeepsTheKvPortsOfEveryNodesExtEntry()
    {
        var config = Config(rev: 1, ("node-0", 11210), ("node-1", 11210), ("node-2", 0));

        var nodes = config.GetNodes();

        Assert.Equal(new[] { ("node-0", 11210), ("node-1", 11210), ("node-2", 0) },
            nodes.Select(node => (node.Hostname, node.KeyValue)));
        Assert.Equal(nodes.Select(node => (node.Hostname, node.KeyValue)),
            config.GetClusterNodes().Select(node => (node.Hostname, node.KeyValue)));
    }

    [Fact]
    public void GetNodes_EmptyNodesExt_Throws()
    {
        var config = Config(rev: 1);

        Assert.Throws<ServiceMissingException>(() => config.GetNodes());
        Assert.Throws<ServiceMissingException>(() => config.GetClusterNodes());
    }

    // GetClusterNodes runs on each reconcile, which skips a node with no address on the network of the config.
    [Fact]
    public void GetClusterNodes_NoEntryOnTheNetworkOfTheConfig_GivesAnEmptyList()
    {
        var config = Config(rev: 1, ("node-0", 11210));
        config.ApplyNetwork(NetworkResolution.External);

        Assert.Empty(config.GetClusterNodes());
        Assert.Throws<ServiceMissingException>(() => config.GetNodes());
    }

    [Fact]
    public void Equals_TwoClusterConfigsWithTheSameMembers_AreEqual()
    {
        var config = Config(rev: 2, ("node-0", 11210));
        var other = Config(rev: 2, ("node-0", 11210));

        Assert.True(config.Equals(other));
        Assert.True(config.Equals((object)other));
        Assert.False(config.Equals(Config(rev: 3, ("node-0", 11210))));
    }

    [Fact]
    public void Equals_ABucketConfigWithTheSameClusterMembers_IsNotEqual()
    {
        var config = Config(rev: 2, ("node-0", 11210));
        var bucketConfig = new BucketConfig { Rev = 2, NodesExt = config.NodesExt };
        bucketConfig.OnDeserialized();

        Assert.False(config.Equals((object)bucketConfig));
        Assert.False(bucketConfig.Equals((object)config));
    }

    [Fact]
    public void JsonRoundTrip_BothKinds_SetTheConfigVersion()
    {
        var clusterConfig = Config(rev: 7, ("node-0", 11210));
        clusterConfig.RevEpoch = 2;
        var bucketConfig = new BucketConfig { Name = "default", RevEpoch = 2, Rev = 8, NodesExt = clusterConfig.NodesExt };

        var clusterJson = JsonSerializer.SerializeToUtf8Bytes(clusterConfig, InternalSerializationContext.Default.ClusterConfig);
        var bucketJson = JsonSerializer.SerializeToUtf8Bytes(bucketConfig, InternalSerializationContext.Default.BucketConfig);
        var parsedCluster = Transcoder.Decode<ClusterConfig>(clusterJson, JsonFlags, OpCode.GetClusterConfig);
        var parsedBucket = Transcoder.Decode<BucketConfig>(bucketJson, JsonFlags, OpCode.GetClusterConfig);

        Assert.IsType<ClusterConfig>(parsedCluster);
        Assert.Equal(new ConfigVersion(2, 7), parsedCluster.ConfigVersion);
        Assert.Equal("node-0", Assert.Single(parsedCluster.NodesExt).Hostname);
        Assert.IsType<BucketConfig>(parsedBucket);
        Assert.Equal(new ConfigVersion(2, 8), parsedBucket.ConfigVersion);
        Assert.Equal("default", parsedBucket.Name);
    }

    private static ClusterConfig Config(ulong rev, params (string Host, int Kv)[] nodes)
    {
        var config = new ClusterConfig
        {
            Rev = rev,
            NodesExt = nodes.Select(node => new NodesExt
            {
                Hostname = node.Host,
                Services = new Services { Mgmt = 8091, Kv = node.Kv }
            }).ToList()
        };
        config.OnDeserialized();
        return config;
    }
}
