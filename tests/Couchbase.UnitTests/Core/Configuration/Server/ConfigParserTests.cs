using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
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
    public void Parse_UncompressedBody_GivesTheSameConfigAsTheFile()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        var config = ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, Selector, NoLog, KvSource);

        Assert.NotNull(config);
        Assert.Equal("default", config.Name);
        Assert.Equal(expected, config);
    }

    [Fact]
    public void Parse_SnappyBody_GivesTheSameConfigAsTheFile()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);
        var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));
        using var compressed = new SnappierCompression().Compress(json);

        var config = ConfigParser.Parse(compressed.Memory, DataType.Json | DataType.Snappy, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource);

        Assert.NotNull(config);
        Assert.Equal("default", config.Name);
        Assert.Equal(expected, config);
    }

    [Fact]
    public void Parse_SnappyBodyWithAHostPlaceholder_GivesTheOriginHost()
    {
        var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigLocalhostPath));
        using var compressed = new SnappierCompression().Compress(json);

        var config = ConfigParser.Parse(compressed.Memory, DataType.Json | DataType.Snappy, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public void Parse_SnappyBodyAndNoCompressor_Throws()
    {
        var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));
        using var compressed = new SnappierCompression().Compress(json);

        Assert.Throws<InvalidOperationException>(() => ConfigParser.Parse(compressed.Memory,
            DataType.Json | DataType.Snappy, OriginHost, Transcoder, null, NoopRequestSpan.Instance, Selector, NoLog, KvSource));
    }

    [Fact]
    public void Parse_EmptyBody_GivesNull()
    {
        Assert.Null(ConfigParser.Parse(ReadOnlyMemory<byte>.Empty, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, Selector, NoLog, KvSource));
    }

    [Fact]
    public void Parse_BodyIsNotJson_Throws()
    {
        var body = Encoding.UTF8.GetBytes("not a config");

        Assert.Throws<JsonException>(() => ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource));
    }

    [Fact]
    public void Parse_BodyWithNoNodesExt_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ConfigWithNoNodesExt);

        var e = Assert.Throws<JsonException>(() => ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource));

        Assert.Contains("nodesExt", e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Parse_NoOriginHost_Throws(string originHost)
    {
        // A config with no placeholder needs the origin host too, as the check comes before the parse.
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        Assert.Throws<ArgumentException>(() => ConfigParser.Parse(body, DataType.Json, originHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, KvSource));
    }

    [Fact]
    public void Parse_JsonTextWithAHostPlaceholder_GivesTheOriginHost()
    {
        var config = ConfigParser.Parse(ResourceHelper.ReadResource(ConfigLocalhostPath), OriginHost, Selector, NoLog, HttpSource);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public void Parse_JsonTextWithHostNames_KeepsThem()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);

        var config = ConfigParser.Parse(ResourceHelper.ReadResource(ConfigPath), OriginHost, Selector, NoLog, HttpSource);

        Assert.Equal(expected, config);
    }

    [Fact]
    public void Parse_JsonTextNull_Throws()
    {
        Assert.Throws<JsonException>(() => ConfigParser.Parse("null", OriginHost, Selector, NoLog, HttpSource));
    }

    [Fact]
    public void Parse_JsonTextWithNoNodesExt_Throws()
    {
        var e = Assert.Throws<JsonException>(() => ConfigParser.Parse(ConfigWithNoNodesExt, OriginHost, Selector, NoLog, HttpSource));

        Assert.Contains("nodesExt", e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Parse_JsonTextAndNoOriginHost_Throws(string originHost)
    {
        Assert.Throws<ArgumentException>(() => ConfigParser.Parse(ResourceHelper.ReadResource(ConfigPath), originHost, Selector, NoLog, HttpSource));
    }

    [Fact]
    public async Task ParseAsync_StreamWithAHostPlaceholder_GivesTheOriginHost()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigLocalhostPath)));

        var config = await ConfigParser.ParseAsync(stream, OriginHost, Selector, NoLog, HttpFetchSource, null,
            CancellationToken.None);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public async Task ParseAsync_StreamWithNoNodesExt_Throws()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ConfigWithNoNodesExt));

        var e = await Assert.ThrowsAsync<JsonException>(() => ConfigParser.ParseAsync(stream, OriginHost, Selector, NoLog, HttpFetchSource, null,
            CancellationToken.None));

        Assert.Contains("nodesExt", e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ParseAsync_NoOriginHost_Throws(string originHost)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath)));

        await Assert.ThrowsAsync<ArgumentException>(() => ConfigParser.ParseAsync(stream, originHost, Selector, NoLog, HttpFetchSource, null,
            CancellationToken.None));
    }

    #region Network

    [Fact]
    public void Parse_Body_MapsTheConfigOnTheNetworkOfTheSelector()
    {
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(PrivateLinkPath));

        var config = ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, TestNetworkSelector.Create(NetworkResolution.External), NoLog, KvSource);

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public void Parse_JsonText_MapsTheConfigOnTheNetworkOfTheSelector()
    {
        var config = ConfigParser.Parse(ResourceHelper.ReadResource(PrivateLinkPath), OriginHost, TestNetworkSelector.Create(NetworkResolution.External), NoLog, HttpSource);

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public async Task ParseAsync_Stream_MapsTheConfigOnTheNetworkOfTheSelector()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(PrivateLinkPath)));

        var config = await ConfigParser.ParseAsync(stream, OriginHost, TestNetworkSelector.Create(NetworkResolution.External), NoLog, HttpFetchSource, null,
            CancellationToken.None).WaitAsync(Deadline);

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public void Parse_BodyWithNoNodeOnThePickedNetwork_GivesNull()
    {
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        var config = ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, TestNetworkSelector.PickedExternal(), NoLog, KvSource);

        Assert.Null(config);
    }

    [Fact]
    public void Parse_JsonTextWithNoNodeOnThePickedNetwork_GivesNull()
    {
        var config = ConfigParser.Parse(ResourceHelper.ReadResource(ConfigPath), OriginHost, TestNetworkSelector.PickedExternal(), NoLog, HttpSource);

        Assert.Null(config);
    }

    [Fact]
    public async Task ParseAsync_StreamWithNoNodeOnThePickedNetwork_GivesNull()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath)));

        var config = await ConfigParser.ParseAsync(stream, OriginHost, TestNetworkSelector.PickedExternal(), NoLog, HttpFetchSource, null,
            CancellationToken.None).WaitAsync(Deadline);

        Assert.Null(config);
    }

    [Fact]
    public void Parse_BodyWithNoNodesExtAndAPickedNetwork_StillThrows()
    {
        var body = Encoding.UTF8.GetBytes(ConfigWithNoNodesExt);

        Assert.Throws<JsonException>(() => ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, TestNetworkSelector.PickedExternal(), NoLog, KvSource));
    }

    [Fact]
    public void Parse_NoSelector_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        Assert.Throws<ArgumentNullException>(() => ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, null, NoLog, KvSource));
        Assert.Throws<ArgumentNullException>(() => ConfigParser.Parse(ResourceHelper.ReadResource(ConfigPath),
            OriginHost, null, NoLog, HttpSource));
    }

    [Fact]
    public async Task Parse_NoReceiptLog_Throws()
    {
        var json = ResourceHelper.ReadResource(ConfigPath);

        Assert.Throws<ArgumentNullException>(() => ConfigParser.Parse(Encoding.UTF8.GetBytes(json), DataType.Json,
            OriginHost, Transcoder, Compressor, NoopRequestSpan.Instance, Selector, null, KvSource));
        Assert.Throws<ArgumentNullException>(() => ConfigParser.Parse(json, OriginHost, Selector, null, HttpSource));
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        await Assert.ThrowsAsync<ArgumentNullException>(() => ConfigParser.ParseAsync(stream, OriginHost, Selector,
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

        var config = ConfigParser.Parse(Encoding.UTF8.GetBytes(json), DataType.Json, OriginHost, Transcoder,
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

        ConfigParser.Parse(compressed.Memory, DataType.Json | DataType.Snappy, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, Selector, ReceiptLog(logger), KvSource);

        Assert.EndsWith($"(KV fetch): {json}", Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void Parse_HttpStreamingLine_Logs()
    {
        var json = ResourceHelper.ReadResource(ConfigLocalhostPath);
        var logger = new ListLogger<ConfigReceiptLog>();

        var config = ConfigParser.Parse(json, OriginHost, Selector, ReceiptLog(logger),
            HttpSource, "default");

        Assert.Equal(ConfigParser.Parse(json, OriginHost, Selector, NoLog, HttpSource), config);
        Assert.EndsWith($"from {OriginHost}:8091 (HTTP streaming): {json}", Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public async Task ParseAsync_HttpFetch_LogsAndGivesTheSameConfig()
    {
        var json = ResourceHelper.ReadResource(ConfigLocalhostPath);
        var logger = new ListLogger<ConfigReceiptLog>();
        using var logged = new MemoryStream(Encoding.UTF8.GetBytes(json));
        using var plain = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var config = await ConfigParser.ParseAsync(logged, OriginHost, Selector, ReceiptLog(logger),
            HttpFetchSource, "default", CancellationToken.None)
            .WaitAsync(Deadline);

        Assert.Equal(await ConfigParser.ParseAsync(plain, OriginHost, Selector, NoLog, HttpFetchSource, null,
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

        Assert.ThrowsAny<JsonException>(() => ConfigParser.Parse(Encoding.UTF8.GetBytes(body), DataType.Json,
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

        var error = Assert.ThrowsAny<Exception>(() => ConfigParser.Parse(body, DataType.Json | DataType.Snappy,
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

        var config = ConfigParser.Parse(Encoding.UTF8.GetBytes(json), DataType.Json, OriginHost, Transcoder,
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

        Assert.Null(ConfigParser.Parse(json, OriginHost, TestNetworkSelector.PickedExternal(), ReceiptLog(logger),
            HttpSource, "default"));

        Assert.StartsWith("Saw config for bucket [default]", Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void Forget_NextConfigIsLoggedAsTheFirst()
    {
        var json = ResourceHelper.ReadResource(ConfigLocalhostPath);
        var logger = new ListLogger<ConfigReceiptLog>();
        var log = ReceiptLog(logger);
        ConfigParser.Parse(json, OriginHost, Selector, log, KvSource);

        log.Forget();
        ConfigParser.Parse(json, OriginHost, Selector, log, KvSource);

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
        ConfigParser.Parse(higher.ToJsonString(), OriginHost, Selector, log, KvSource);
        logger.Clear();

        ConfigParser.Parse(Encoding.UTF8.GetBytes(json), DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, TestNetworkSelector.Create(), log, KvSource, pickNetworkAgain: true);

        Assert.StartsWith("Saw config for bucket [default] for the first time, at revision 0.59",
            Assert.Single(logger.Entries).Message);
    }

    private static ConfigReceiptLog ReceiptLog(ListLogger<ConfigReceiptLog> logger) => new(logger, TestRedactor.None);

    #endregion
}
