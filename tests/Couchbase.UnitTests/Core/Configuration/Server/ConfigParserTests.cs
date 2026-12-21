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
using Couchbase.UnitTests.Helpers;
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

    // Logs nothing, for the tests that do not check the config log.
    private static readonly ConfigReceiptLog NoLog = TestConfigReceiptLog.Create();

    private static readonly ConfigSource KvSource = new(new HostEndpointWithPort(OriginHost, 11210), ConfigSourceKind.KvFetch);

    private static readonly ConfigSource HttpSource = new(new HostEndpointWithPort(OriginHost, 8091), ConfigSourceKind.HttpStreaming);

    private static readonly ConfigSource HttpFetchSource = new(new HostEndpointWithPort(OriginHost, 8091), ConfigSourceKind.HttpFetch);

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
            NoopRequestSpan.Instance, Selector, NoLog, KvSource);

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
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource);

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
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public void ParseBucketConfig_SnappyBodyAndNoCompressor_Throws()
    {
        var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));
        using var compressed = new SnappierCompression().Compress(json);

        Assert.Throws<InvalidOperationException>(() => ConfigParser.ParseBucketConfig(compressed.Memory,
            DataType.Json | DataType.Snappy, OriginHost, Transcoder, null, NoopRequestSpan.Instance, Selector, NoLog, KvSource));
    }

    [Fact]
    public void ParseBucketConfig_EmptyBody_GivesNull()
    {
        Assert.Null(ConfigParser.ParseBucketConfig(ReadOnlyMemory<byte>.Empty, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, Selector, NoLog, KvSource));
    }

    [Fact]
    public void ParseBucketConfig_BodyIsNotJson_Throws()
    {
        var body = Encoding.UTF8.GetBytes("not a config");

        Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource));
    }

    [Fact]
    public void ParseBucketConfig_BodyWithNoNodesExt_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ConfigWithNoNodesExt);

        var e = Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource));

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
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource));
    }

    [Fact]
    public void ParseBucketConfig_JsonTextWithAHostPlaceholder_GivesTheOriginHost()
    {
        var config = ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(ConfigLocalhostPath), OriginHost, Selector, NoLog, HttpSource);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public void ParseBucketConfig_JsonTextWithHostNames_KeepsThem()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);

        var config = ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(ConfigPath), OriginHost, Selector, NoLog, HttpSource);

        Assert.Equal(expected, config);
    }

    [Fact]
    public void ParseBucketConfig_JsonTextNull_Throws()
    {
        Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig("null", OriginHost, Selector, NoLog, HttpSource));
    }

    [Fact]
    public void ParseBucketConfig_JsonTextWithNoNodesExt_Throws()
    {
        var e = Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(ConfigWithNoNodesExt, OriginHost, Selector, NoLog, HttpSource));

        Assert.Contains("nodesExt", e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ParseBucketConfig_JsonTextAndNoOriginHost_Throws(string originHost)
    {
        Assert.Throws<ArgumentException>(() => ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(ConfigPath), originHost, Selector, NoLog, HttpSource));
    }

    [Fact]
    public async Task ParseBucketConfigAsync_StreamWithAHostPlaceholder_GivesTheOriginHost()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigLocalhostPath)));

        var config = await ConfigParser.ParseBucketConfigAsync(stream, OriginHost, Selector, NoLog, HttpFetchSource, null,
            CancellationToken.None);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public async Task ParseBucketConfigAsync_StreamWithNoNodesExt_Throws()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ConfigWithNoNodesExt));

        var e = await Assert.ThrowsAsync<JsonException>(() => ConfigParser.ParseBucketConfigAsync(stream, OriginHost, Selector, NoLog, HttpFetchSource, null,
            CancellationToken.None));

        Assert.Contains("nodesExt", e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ParseBucketConfigAsync_NoOriginHost_Throws(string originHost)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath)));

        await Assert.ThrowsAsync<ArgumentException>(() => ConfigParser.ParseBucketConfigAsync(stream, originHost, Selector, NoLog, HttpFetchSource, null,
            CancellationToken.None));
    }

    [Fact]
    public void ParseClusterConfig_ClusterBody_FixesTheHostsAndMapsTheConfigOnTheNetworkOfTheSelector()
    {
        var body = Encoding.UTF8.GetBytes(ClusterConfigWithAPlaceholder);

        var config = ConfigParser.ParseClusterConfig(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, TestNetworkSelector.Create(NetworkResolution.External), NoLog, KvSource);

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
            Transcoder, Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource);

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
            NoopRequestSpan.Instance, Selector, NoLog, KvSource);

        Assert.IsType<ClusterConfig>(config);
        Assert.Equal(bucketConfig.ConfigVersion, config.ConfigVersion);
        Assert.Equal(bucketConfig.NodesExt.Select(nodeExt => nodeExt.Hostname),
            config.NodesExt.Select(nodeExt => nodeExt.Hostname));
    }

    [Fact]
    public void ParseClusterConfig_EmptyBody_GivesNull()
    {
        Assert.Null(ConfigParser.ParseClusterConfig(ReadOnlyMemory<byte>.Empty, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource));
    }

    [Fact]
    public void ParseClusterConfig_BodyWithNoNodesExt_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ConfigWithNoNodesExt);

        var e = Assert.Throws<JsonException>(() => ConfigParser.ParseClusterConfig(body, DataType.Json, OriginHost,
            Transcoder, Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource));

        Assert.Contains("nodesExt", e.Message);
    }

    [Fact]
    public void ParseClusterConfig_NoSelector_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ClusterConfigWithAPlaceholder);

        Assert.Throws<ArgumentNullException>(() => ConfigParser.ParseClusterConfig(body, DataType.Json, OriginHost,
            Transcoder, Compressor, NoopRequestSpan.Instance, null, NoLog, KvSource));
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
                Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource),
            ConfigParser.ParseBucketConfig(json, OriginHost, Selector, NoLog, HttpSource),
            await ConfigParser.ParseBucketConfigAsync(stream, OriginHost, Selector, NoLog,
                HttpFetchSource, null, CancellationToken.None)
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
            DataType.Json, OriginHost, Transcoder, Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource));
        var fromText = Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(json, OriginHost, Selector, NoLog, HttpSource));
        var fromStream = await Assert.ThrowsAsync<JsonException>(() =>
            ConfigParser.ParseBucketConfigAsync(stream, OriginHost, Selector, NoLog,
                HttpFetchSource, null, CancellationToken.None).WaitAsync(Deadline));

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
            Transcoder, Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource);
        var fromText = ConfigParser.ParseBucketConfig(json, OriginHost, Selector, NoLog, HttpSource);
        var fromStream = await ConfigParser.ParseBucketConfigAsync(stream, OriginHost, Selector, NoLog,
                HttpFetchSource, null, CancellationToken.None)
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
            NoopRequestSpan.Instance, TestNetworkSelector.Create(NetworkResolution.External), NoLog, KvSource);

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public void ParseBucketConfig_JsonText_MapsTheConfigOnTheNetworkOfTheSelector()
    {
        var config = ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(PrivateLinkPath), OriginHost, TestNetworkSelector.Create(NetworkResolution.External), NoLog, HttpSource);

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public async Task ParseBucketConfigAsync_Stream_MapsTheConfigOnTheNetworkOfTheSelector()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(PrivateLinkPath)));

        var config = await ConfigParser.ParseBucketConfigAsync(stream, OriginHost, TestNetworkSelector.Create(NetworkResolution.External), NoLog, HttpFetchSource, null,
            CancellationToken.None).WaitAsync(Deadline);

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public void ParseBucketConfig_BodyWithNoNodeOnThePickedNetwork_GivesNull()
    {
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        var config = ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, TestNetworkSelector.PickedExternal(), NoLog, KvSource);

        Assert.Null(config);
    }

    [Fact]
    public void ParseBucketConfig_JsonTextWithNoNodeOnThePickedNetwork_GivesNull()
    {
        var config = ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(ConfigPath), OriginHost, TestNetworkSelector.PickedExternal(), NoLog, HttpSource);

        Assert.Null(config);
    }

    [Fact]
    public async Task ParseBucketConfigAsync_StreamWithNoNodeOnThePickedNetwork_GivesNull()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath)));

        var config = await ConfigParser.ParseBucketConfigAsync(stream, OriginHost, TestNetworkSelector.PickedExternal(), NoLog, HttpFetchSource, null,
            CancellationToken.None).WaitAsync(Deadline);

        Assert.Null(config);
    }

    [Fact]
    public void ParseBucketConfig_BodyWithNoNodesExtAndAPickedNetwork_StillThrows()
    {
        var body = Encoding.UTF8.GetBytes(ConfigWithNoNodesExt);

        Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, TestNetworkSelector.PickedExternal(), NoLog, KvSource));
    }

    [Fact]
    public void ParseBucketConfig_NoSelector_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        Assert.Throws<ArgumentNullException>(() => ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, null, NoLog, KvSource));
        Assert.Throws<ArgumentNullException>(() => ConfigParser.ParseBucketConfig(ResourceHelper.ReadResource(ConfigPath),
            OriginHost, null, NoLog, HttpSource));
    }

    [Fact]
    public async Task Parse_NoReceiptLog_Throws()
    {
        var json = ResourceHelper.ReadResource(ConfigPath);

        Assert.Throws<ArgumentNullException>(() => ConfigParser.ParseBucketConfig(Encoding.UTF8.GetBytes(json), DataType.Json,
            OriginHost, Transcoder, Compressor, NoopRequestSpan.Instance, Selector, null, KvSource));
        Assert.Throws<ArgumentNullException>(() => ConfigParser.ParseBucketConfig(json, OriginHost, Selector, null, HttpSource));
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        await Assert.ThrowsAsync<ArgumentNullException>(() => ConfigParser.ParseBucketConfigAsync(stream, OriginHost, Selector,
            null, HttpFetchSource, null, CancellationToken.None));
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

    #region Receipt log (NCBC-4459, RFC 0087)


    // The log gives the JSON as the server sent it: with $HOST, before the parser replaces it.
    [Fact]
    public void Parse_KvBody_LogsTheJsonAsReceived()
    {
        var json = ResourceHelper.ReadResource(ConfigLocalhostPath);
        var logger = new ListLogger<ConfigReceiptLog>();

        var config = ConfigParser.ParseBucketConfig(Encoding.UTF8.GetBytes(json), DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector, ReceiptLog(logger), KvSource);

        Assert.NotNull(config);
        Assert.Contains("$HOST", json);
        Assert.Equal(
            $"Saw config for bucket [default] for the first time, at revision 0.59, from {OriginHost}:11210 (KV fetch): {json}",
            Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void Parse_SnappyBody_LogsTheDecompressedJson()
    {
        var json = ResourceHelper.ReadResource(ConfigLocalhostPath);
        using var compressed = new SnappierCompression().Compress(Encoding.UTF8.GetBytes(json));
        var logger = new ListLogger<ConfigReceiptLog>();

        ConfigParser.ParseBucketConfig(compressed.Memory, DataType.Json | DataType.Snappy, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, Selector, ReceiptLog(logger), KvSource);

        Assert.EndsWith($"(KV fetch): {json}", Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void Parse_HttpStreamingLine_Logs()
    {
        var json = ResourceHelper.ReadResource(ConfigLocalhostPath);
        var logger = new ListLogger<ConfigReceiptLog>();

        var config = ConfigParser.ParseBucketConfig(json, OriginHost, Selector, ReceiptLog(logger),
            HttpSource, "default");

        Assert.Equal(ConfigParser.ParseBucketConfig(json, OriginHost, Selector, NoLog, HttpSource), config);
        Assert.EndsWith($"from {OriginHost}:8091 (HTTP streaming): {json}", Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public async Task ParseAsync_HttpFetch_LogsAndGivesTheSameConfig()
    {
        var json = ResourceHelper.ReadResource(ConfigLocalhostPath);
        var logger = new ListLogger<ConfigReceiptLog>();
        using var logged = new MemoryStream(Encoding.UTF8.GetBytes(json));
        using var plain = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var config = await ConfigParser.ParseBucketConfigAsync(logged, OriginHost, Selector, ReceiptLog(logger),
            HttpFetchSource, "default", CancellationToken.None)
            .WaitAsync(Deadline);

        Assert.Equal(await ConfigParser.ParseBucketConfigAsync(plain, OriginHost, Selector, NoLog, HttpFetchSource, null,
            CancellationToken.None)
            .WaitAsync(Deadline), config);
        Assert.EndsWith($"(HTTP fetch): {json}", Assert.Single(logger.Entries).Message);
    }

    [Theory]
    [InlineData("{\"rev\":2,\"name\":\"default\",\"nodesExt\":[")]
    [InlineData(ConfigWithNoNodesExt)]
    public void Parse_ConfigTheSdkCannotRead_LogsAWarningAndStillThrows(string body)
    {
        var logger = new ListLogger<ConfigReceiptLog>();

        Assert.ThrowsAny<JsonException>(() => ConfigParser.ParseBucketConfig(Encoding.UTF8.GetBytes(body), DataType.Json,
            OriginHost, Transcoder, Compressor, NoopRequestSpan.Instance, Selector, ReceiptLog(logger),
            KvSource, bucketName: "default"));

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.StartsWith($"Ignored config for bucket [default] from {OriginHost}:11210 (KV fetch), as it could not be parsed (", entry.Message);
        Assert.EndsWith(body, entry.Message);
    }

    // The body is binary, so the line gives the start of it as base64.
    [Theory]
    [InlineData(5)]
    [InlineData(10_000)]
    public void Parse_SnappyBodyThatCannotBeDecompressed_LogsAWarningAndStillThrows(int length)
    {
        var body = Enumerable.Repeat((byte)0xFF, length).ToArray();
        var logger = new ListLogger<ConfigReceiptLog>();

        var error = Assert.ThrowsAny<Exception>(() => ConfigParser.ParseBucketConfig(body, DataType.Json | DataType.Snappy,
            OriginHost, Transcoder, Compressor, NoopRequestSpan.Instance, Selector, ReceiptLog(logger),
            KvSource, bucketName: "default"));

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.Equal(
            $"Ignored config for bucket [default] from {OriginHost}:11210 (KV fetch), as it could not be parsed ({error.Message}): " +
            $"Snappy body as base64: {Convert.ToBase64String(body.Take(3000).ToArray())}", entry.Message);
    }

    // RFC 0087 logs a config as early as possible, so a config that the network selector then ignores is still logged.
    [Fact]
    public void Parse_ConfigIgnoredForItsNetwork_IsStillLogged()
    {
        var json = ResourceHelper.ReadResource(ConfigLocalhostPath);
        var logger = new ListLogger<ConfigReceiptLog>();

        var config = ConfigParser.ParseBucketConfig(Encoding.UTF8.GetBytes(json), DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, TestNetworkSelector.PickedExternal(), ReceiptLog(logger),
            KvSource);

        Assert.Null(config);
        Assert.StartsWith("Saw config for bucket [default]", Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void Parse_HttpStreamingConfigIgnoredForItsNetwork_IsStillLogged()
    {
        var json = ResourceHelper.ReadResource(ConfigLocalhostPath);
        var logger = new ListLogger<ConfigReceiptLog>();

        Assert.Null(ConfigParser.ParseBucketConfig(json, OriginHost, TestNetworkSelector.PickedExternal(), ReceiptLog(logger),
            HttpSource, "default"));

        Assert.StartsWith("Saw config for bucket [default]", Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void Forget_NextConfigIsLoggedAsTheFirst()
    {
        var json = ResourceHelper.ReadResource(ConfigLocalhostPath);
        var logger = new ListLogger<ConfigReceiptLog>();
        var log = ReceiptLog(logger);
        ConfigParser.ParseBucketConfig(json, OriginHost, Selector, log, KvSource);

        log.Forget();
        ConfigParser.ParseBucketConfig(json, OriginHost, Selector, log, KvSource);

        Assert.Equal(2, logger.Entries.Count(e => e.Message.StartsWith("Saw config for bucket [default] for the first time")));
    }

    // A DNS SRV rebootstrap can lead to another cluster with lower revisions. The config on which the selector picks
    // the network again is logged as the first, even after a config of the old cluster at a higher revision.
    [Fact]
    public void Parse_PickNetworkAgain_LogsTheConfigAsTheFirst()
    {
        var json = ResourceHelper.ReadResource(ConfigLocalhostPath);
        var logger = new ListLogger<ConfigReceiptLog>();
        var log = ReceiptLog(logger);
        var higher = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        higher["rev"] = 1000;
        ConfigParser.ParseClusterConfig(Encoding.UTF8.GetBytes(higher.ToJsonString()), DataType.Json, OriginHost,
            Transcoder, Compressor, NoopRequestSpan.Instance, Selector, log, KvSource);
        logger.Clear();

        ConfigParser.ParseClusterConfig(Encoding.UTF8.GetBytes(json), DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, TestNetworkSelector.Create(), log, KvSource, pickNetworkAgain: true);

        Assert.StartsWith("Saw cluster-level config for the first time, at revision 0.59",
            Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void ParseClusterConfig_LogsTheClusterConfigAsReceived()
    {
        var logger = new ListLogger<ConfigReceiptLog>();

        ConfigParser.ParseClusterConfig(Encoding.UTF8.GetBytes(ClusterConfigWithAPlaceholder), DataType.Json,
            OriginHost, Transcoder, Compressor, NoopRequestSpan.Instance, Selector, ReceiptLog(logger), KvSource);

        Assert.Equal(
            $"Saw cluster-level config for the first time, at revision 1.3, from {OriginHost}:11210 (KV fetch): {ClusterConfigWithAPlaceholder}",
            Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void ParseClusterConfig_ConfigTheSdkCannotRead_LogsAWarningAndStillThrows()
    {
        var logger = new ListLogger<ConfigReceiptLog>();

        Assert.Throws<JsonException>(() => ConfigParser.ParseClusterConfig(Encoding.UTF8.GetBytes(ConfigWithNoNodesExt),
            DataType.Json, OriginHost, Transcoder, Compressor, NoopRequestSpan.Instance, Selector, ReceiptLog(logger),
            KvSource));

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.StartsWith($"Ignored config from {OriginHost}:11210 (KV fetch), as it could not be parsed (", entry.Message);
    }

    // A bucket config with no name is a parse error, so it is not logged as a cluster-level config.
    [Fact]
    public async Task ParseBucketConfig_NoBucketName_EachEntryLogsOnlyAWarning()
    {
        var json = WithName(ResourceHelper.ReadResource(ConfigPath), null);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var logger = new ListLogger<ConfigReceiptLog>();
        var log = ReceiptLog(logger);

        Assert.Throws<JsonException>(() => ConfigParser.ParseBucketConfig(Encoding.UTF8.GetBytes(json), DataType.Json,
            OriginHost, Transcoder, Compressor, NoopRequestSpan.Instance, Selector, log, KvSource, "default"));
        Assert.Throws<JsonException>(() =>
            ConfigParser.ParseBucketConfig(json, OriginHost, Selector, log, HttpSource, "default"));
        await Assert.ThrowsAsync<JsonException>(() => ConfigParser.ParseBucketConfigAsync(stream, OriginHost, Selector,
            log, HttpFetchSource, "default", CancellationToken.None).WaitAsync(Deadline));

        Assert.Equal(3, logger.Entries.Count);
        Assert.All(logger.Entries, e =>
        {
            Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, e.Level);
            Assert.StartsWith("Ignored config for bucket [default] from ", e.Message);
            Assert.Contains("no bucket name", e.Message);
        });
    }

    private static ConfigReceiptLog ReceiptLog(ListLogger<ConfigReceiptLog> logger) => new(logger, TestRedactor.None);

    #endregion
}
