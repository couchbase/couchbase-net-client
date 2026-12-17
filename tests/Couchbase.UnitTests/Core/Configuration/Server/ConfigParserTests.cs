using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Compression.Snappier.Internal;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Couchbase.UnitTests.Core.Configuration.Server;

public class ConfigParserTests
{
    private const string ConfigPath = @"Documents\Configs\config-with-ffmaps.json";

    private static readonly ITypeTranscoder Transcoder =
        new JsonTranscoder(SystemTextJsonSerializer.Create(InternalSerializationContext.Default));

    private const string ConfigLocalhostPath = @"Documents\Configs\config-localhost.json";

    private const string OriginHost = "10.0.0.5";

    private const string ConfigWithNoNodesExt = "{\"rev\":2,\"name\":\"default\"}";

    // A cluster config. The first node names itself $HOST and the second has no host name. Both have an external
    // address.
    private const string ClusterConfigWithAPlaceholder =
        "{\"rev\":3,\"revEpoch\":1,\"nodesExt\":[" +
        "{\"hostname\":\"$HOST\",\"services\":{\"mgmt\":8091,\"kv\":11210}," +
        "\"alternateAddresses\":{\"external\":{\"hostname\":\"ext-0\",\"ports\":{\"mgmt\":28091,\"kv\":21210}}}}," +
        "{\"services\":{\"mgmt\":8091,\"kv\":11210}," +
        "\"alternateAddresses\":{\"external\":{\"hostname\":\"ext-1\",\"ports\":{\"mgmt\":28091,\"kv\":21210}}}}]}";

    private const string PrivateLinkPath = @"Documents\Configs\private-link.json";

    private const string PrivateLinkHost = "private-endpoint.ui0cn1dkh45zmrb.cloud.couchbase.com";

    private static readonly NetworkSelector Selector = TestNetworkSelector.Create();

    // Bounds each wait on a parse, so a regression fails instead of hanging.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private static readonly IOperationCompressor Compressor =
        new OperationCompressor(new SnappierCompression(), new ClusterOptions(),
            NullLogger<OperationCompressor>.Instance);

    [Fact]
    public void ParseBucketConfig_UncompressedBody_GivesTheSameConfigAsTheFile()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        var config = ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, Selector);

        Assert.NotNull(config);
        Assert.Equal("default", config.Name);
        Assert.Equal(expected, config);
    }

    [Fact]
    public void ParseBucketConfig_SnappyBody_GivesTheSameConfigAsTheFile()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);
        var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));
        using var compressed = new SnappierCompression().Compress(json);

        var config = ConfigParser.ParseBucketConfig(compressed.Memory, DataType.Json | DataType.Snappy, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector);

        Assert.NotNull(config);
        Assert.Equal("default", config.Name);
        Assert.Equal(expected, config);
    }

    [Fact]
    public void ParseBucketConfig_SnappyBodyWithAHostPlaceholder_GivesTheOriginHost()
    {
        var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigLocalhostPath));
        using var compressed = new SnappierCompression().Compress(json);

        var config = ConfigParser.ParseBucketConfig(compressed.Memory, DataType.Json | DataType.Snappy, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public void ParseBucketConfig_SnappyBodyAndNoCompressor_Throws()
    {
        var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));
        using var compressed = new SnappierCompression().Compress(json);

        Assert.Throws<InvalidOperationException>(() => ConfigParser.ParseBucketConfig(compressed.Memory,
            DataType.Json | DataType.Snappy, OriginHost, Transcoder, null, NoopRequestSpan.Instance, Selector));
    }

    [Fact]
    public void ParseBucketConfig_EmptyBody_GivesNull()
    {
        Assert.Null(ConfigParser.ParseBucketConfig(ReadOnlyMemory<byte>.Empty, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, Selector));
    }

    [Fact]
    public void ParseBucketConfig_BodyIsNotJson_Throws()
    {
        var body = Encoding.UTF8.GetBytes("not a config");

        Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector));
    }

    [Fact]
    public void ParseBucketConfig_BodyWithNoNodesExt_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ConfigWithNoNodesExt);

        var e = Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector));

        Assert.Contains("nodesExt", e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ParseBucketConfig_NoOriginHost_Throws(string originHost)
    {
        // A config with no placeholder needs the origin host too, as the check comes before the parse.
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        Assert.Throws<ArgumentException>(() => ConfigParser.ParseBucketConfig(body, DataType.Json, originHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector));
    }

    [Fact]
    public void ParseBucketConfig_JsonTextWithAHostPlaceholder_GivesTheOriginHost()
    {
        var config = ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(ConfigLocalhostPath), OriginHost, Selector);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public void ParseBucketConfig_JsonTextWithHostNames_KeepsThem()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);

        var config = ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(ConfigPath), OriginHost, Selector);

        Assert.Equal(expected, config);
    }

    [Fact]
    public void ParseBucketConfig_JsonTextNull_Throws()
    {
        Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig("null", OriginHost, Selector));
    }

    [Fact]
    public void ParseBucketConfig_JsonTextWithNoNodesExt_Throws()
    {
        var e = Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(ConfigWithNoNodesExt, OriginHost, Selector));

        Assert.Contains("nodesExt", e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ParseBucketConfig_JsonTextAndNoOriginHost_Throws(string originHost)
    {
        Assert.Throws<ArgumentException>(() => ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(ConfigPath), originHost, Selector));
    }

    [Fact]
    public async Task ParseBucketConfigAsync_StreamWithAHostPlaceholder_GivesTheOriginHost()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigLocalhostPath)));

        var config = await ConfigParser.ParseBucketConfigAsync(stream, OriginHost, Selector, CancellationToken.None);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public async Task ParseBucketConfigAsync_StreamWithNoNodesExt_Throws()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ConfigWithNoNodesExt));

        var e = await Assert.ThrowsAsync<JsonException>(() => ConfigParser.ParseBucketConfigAsync(stream, OriginHost,
            Selector, CancellationToken.None));

        Assert.Contains("nodesExt", e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ParseBucketConfigAsync_NoOriginHost_Throws(string originHost)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath)));

        await Assert.ThrowsAsync<ArgumentException>(() => ConfigParser.ParseBucketConfigAsync(stream, originHost,
            Selector, CancellationToken.None));
    }

    [Fact]
    public void ParseClusterConfig_ClusterBody_FixesTheHostsAndMapsTheConfigOnTheNetworkOfTheSelector()
    {
        var body = Encoding.UTF8.GetBytes(ClusterConfigWithAPlaceholder);

        var config = ConfigParser.ParseClusterConfig(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, TestNetworkSelector.Create(NetworkResolution.External));

        Assert.IsType<ClusterConfig>(config);
        Assert.Equal(new ConfigVersion(1, 3), config.ConfigVersion);
        Assert.All(config.NodesExt, nodeExt => Assert.Equal(OriginHost, nodeExt.Hostname));
        Assert.Equal(NetworkResolution.External, config.NetworkResolution);
        Assert.Equal(new[] { ("ext-0", 21210), ("ext-1", 21210) },
            config.GetNodes().Select(node => (node.Hostname, node.KeyValue)));
    }

    [Fact]
    public void ParseClusterConfig_SnappyClusterBody_GivesTheConfig()
    {
        using var compressed = new SnappierCompression().Compress(Encoding.UTF8.GetBytes(ClusterConfigWithAPlaceholder));

        var config = ConfigParser.ParseClusterConfig(compressed.Memory, DataType.Json | DataType.Snappy, OriginHost,
            Transcoder, Compressor, NoopRequestSpan.Instance, Selector);

        Assert.NotNull(config);
        Assert.Equal(new ConfigVersion(1, 3), config.ConfigVersion);
        Assert.Equal(NetworkResolution.Default, config.NetworkResolution);
    }

    // A node with no bucket that returns the config of a bucket gives a cluster config with the bucket fields skipped.
    [Fact]
    public void ParseClusterConfig_BucketBody_GivesAClusterConfig()
    {
        var bucketConfig = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        var config = ConfigParser.ParseClusterConfig(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, Selector);

        Assert.IsType<ClusterConfig>(config);
        Assert.Equal(bucketConfig.ConfigVersion, config.ConfigVersion);
        Assert.Equal(bucketConfig.NodesExt.Select(nodeExt => nodeExt.Hostname),
            config.NodesExt.Select(nodeExt => nodeExt.Hostname));
    }

    [Fact]
    public void ParseClusterConfig_EmptyBody_GivesNull()
    {
        Assert.Null(ConfigParser.ParseClusterConfig(ReadOnlyMemory<byte>.Empty, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector));
    }

    [Fact]
    public void ParseClusterConfig_BodyWithNoNodesExt_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ConfigWithNoNodesExt);

        var e = Assert.Throws<JsonException>(() => ConfigParser.ParseClusterConfig(body, DataType.Json, OriginHost,
            Transcoder, Compressor, NoopRequestSpan.Instance, Selector));

        Assert.Contains("nodesExt", e.Message);
    }

    [Fact]
    public void ParseClusterConfig_NoSelector_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ClusterConfigWithAPlaceholder);

        Assert.Throws<ArgumentNullException>(() => ConfigParser.ParseClusterConfig(body, DataType.Json, OriginHost,
            Transcoder, Compressor, NoopRequestSpan.Instance, null));
    }

    // A bucket can be named CLUSTER. Each bucket entry reads it as that bucket.
    [Fact]
    public async Task ParseBucketConfig_BucketNamedCluster_EachEntryGivesThatBucket()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);
        var json = WithName(ResourceHelper.ReadResource(ConfigPath), "CLUSTER");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var configs = new[]
        {
            ConfigParser.ParseBucketConfig(Encoding.UTF8.GetBytes(json), DataType.Json, OriginHost, Transcoder,
                Compressor, NoopRequestSpan.Instance, Selector),
            ConfigParser.ParseBucketConfig(json, OriginHost, Selector),
            await ConfigParser.ParseBucketConfigAsync(stream, OriginHost, Selector, CancellationToken.None)
                .WaitAsync(Deadline)
        };

        Assert.All(configs, config =>
        {
            Assert.IsType<BucketConfig>(config);
            Assert.Equal("CLUSTER", config.Name);
            Assert.Equal(expected.Nodes.Select(node => node.Hostname), config.Nodes.Select(node => node.Hostname));
            Assert.Equal(expected.VBucketServerMap.ServerList, config.VBucketServerMap.ServerList);
            Assert.Equal(expected.VBucketServerMap.VBucketMap, config.VBucketServerMap.VBucketMap);
        });
    }

    // A null name means the JSON has no name field. The cluster entry reads JSON with no name, see
    // ParseClusterConfig_ClusterBody_FixesTheHostsAndMapsTheConfigOnTheNetworkOfTheSelector.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ParseBucketConfig_NoBucketName_EachEntryThrows(string name)
    {
        var json = WithName(ResourceHelper.ReadResource(ConfigPath), name);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var fromBody = Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(Encoding.UTF8.GetBytes(json),
            DataType.Json, OriginHost, Transcoder, Compressor, NoopRequestSpan.Instance, Selector));
        var fromText = Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(json, OriginHost, Selector));
        var fromStream = await Assert.ThrowsAsync<JsonException>(() =>
            ConfigParser.ParseBucketConfigAsync(stream, OriginHost, Selector, CancellationToken.None).WaitAsync(Deadline));

        Assert.All(new[] { fromBody, fromText, fromStream }, e => Assert.Contains("no bucket name", e.Message));
    }

    /// <summary>
    /// The config in <paramref name="json"/> with its name set to <paramref name="name"/>, or with no name field
    /// when <paramref name="name"/> is null.
    /// </summary>
    private static string WithName(string json, string name)
    {
        var config = JsonNode.Parse(json)!.AsObject();
        Assert.True(config.Remove("name"));
        if (name is not null)
        {
            config["name"] = name;
        }

        return config.ToJsonString();
    }

    [Fact]
    public async Task ParseBucketConfig_EachEntry_GivesAnEqualConfig()
    {
        var json = ResourceHelper.ReadResource(ConfigPath);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var fromBody = ConfigParser.ParseBucketConfig(Encoding.UTF8.GetBytes(json), DataType.Json, OriginHost,
            Transcoder, Compressor, NoopRequestSpan.Instance, Selector);
        var fromText = ConfigParser.ParseBucketConfig(json, OriginHost, Selector);
        var fromStream = await ConfigParser.ParseBucketConfigAsync(stream, OriginHost, Selector, CancellationToken.None)
            .WaitAsync(Deadline);

        Assert.NotNull(fromBody);
        Assert.Equal(fromBody, fromText);
        Assert.Equal(fromBody, fromStream);
    }

    #region Network

    [Fact]
    public void ParseBucketConfig_Body_MapsTheConfigOnTheNetworkOfTheSelector()
    {
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(PrivateLinkPath));

        var config = ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, TestNetworkSelector.Create(NetworkResolution.External));

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public void ParseBucketConfig_JsonText_MapsTheConfigOnTheNetworkOfTheSelector()
    {
        var config = ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(PrivateLinkPath), OriginHost,
            TestNetworkSelector.Create(NetworkResolution.External));

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public async Task ParseBucketConfigAsync_Stream_MapsTheConfigOnTheNetworkOfTheSelector()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(PrivateLinkPath)));

        var config = await ConfigParser.ParseBucketConfigAsync(stream, OriginHost,
            TestNetworkSelector.Create(NetworkResolution.External), CancellationToken.None).WaitAsync(Deadline);

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public void ParseBucketConfig_BodyWithNoNodeOnThePickedNetwork_GivesNull()
    {
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        var config = ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, TestNetworkSelector.PickedExternal());

        Assert.Null(config);
    }

    [Fact]
    public void ParseBucketConfig_JsonTextWithNoNodeOnThePickedNetwork_GivesNull()
    {
        var config = ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(ConfigPath), OriginHost,
            TestNetworkSelector.PickedExternal());

        Assert.Null(config);
    }

    [Fact]
    public async Task ParseBucketConfigAsync_StreamWithNoNodeOnThePickedNetwork_GivesNull()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath)));

        var config = await ConfigParser.ParseBucketConfigAsync(stream, OriginHost, TestNetworkSelector.PickedExternal(),
            CancellationToken.None).WaitAsync(Deadline);

        Assert.Null(config);
    }

    [Fact]
    public void ParseBucketConfig_BodyWithNoNodesExtAndAPickedNetwork_StillThrows()
    {
        var body = Encoding.UTF8.GetBytes(ConfigWithNoNodesExt);

        Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, TestNetworkSelector.PickedExternal()));
    }

    [Fact]
    public void ParseBucketConfig_NoSelector_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        Assert.Throws<ArgumentNullException>(() => ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, null));
        Assert.Throws<ArgumentNullException>(() => ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(ConfigPath),
            OriginHost, null));
    }

    private static void AssertOnPrivateLinkExternal(BucketConfig config)
    {
        Assert.NotNull(config);
        Assert.Equal(NetworkResolution.External, config.NetworkResolution);
        Assert.Equal(new[] { $"{PrivateLinkHost}:11209", $"{PrivateLinkHost}:11210", $"{PrivateLinkHost}:11208" },
            config.VBucketServerMap.ServerList);
    }

    #endregion

    private static void AssertHostsAreTheOriginHost(BucketConfig config)
    {
        Assert.NotNull(config);
        Assert.Equal($"{OriginHost}:8091", config.Nodes.Single().Hostname);
        Assert.Equal(OriginHost, config.NodesExt.Single().Hostname);
        Assert.Equal(new[] { $"{OriginHost}:11210" }, config.VBucketServerMap.ServerList);
        Assert.Equal(OriginHost, config.GetNodes().Single().Hostname);
    }
}
