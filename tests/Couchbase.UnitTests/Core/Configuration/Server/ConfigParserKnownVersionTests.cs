#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

/// <summary>
/// Tests the version read of a bucket config body and the drop of a body that is not newer than the version the
/// client has.
/// </summary>
public class ConfigParserKnownVersionTests
{
    private const string OriginHost = "10.0.0.5";

    private const string ConfigLocalhostPath = @"Documents\Configs\config-localhost.json";

    private static readonly ITypeTranscoder Transcoder =
        new JsonTranscoder(SystemTextJsonSerializer.Create(InternalSerializationContext.Default));

    private static readonly NetworkSelector Selector = TestNetworkSelector.Create();

    private static readonly ConfigReceiptLog NoLog = TestConfigReceiptLog.Create();

    private static readonly ConfigSource Source =
        new(new HostEndpointWithPort(OriginHost, 11210), ConfigSourceKind.NotMyVBucket);

    private static readonly IOperationCompressor Compressor =
        new OperationCompressor(new SnappierCompression(), new ClusterOptions(),
            NullLogger<OperationCompressor>.Instance);

    private static ConfigVersion FullParseVersion(string json) =>
        JsonSerializer.Deserialize(json, InternalSerializationContext.Default.BucketConfig)!.ConfigVersion;

    private static ConfigVersion ReadVersion(string json, string bucketName)
    {
        Assert.True(ConfigParser.TryReadVersion(Encoding.UTF8.GetBytes(json), bucketName, out var version));
        return version;
    }

    // The files that give false have no revEpoch, and the read meets their nodes or bucketCapabilities array first.
    [Theory]
    [InlineData(@"Documents\Configs\config-with-ffmaps.json", false)]
    [InlineData(@"Documents\Configs\private-link.json", true)]
    [InlineData(@"Documents\Configs\config-bigly-yuge-rev.json", false)]
    [InlineData(@"Documents\Configs\config-nodes-and-serverslist-out-of-order.json", false)]
    [InlineData(@"Documents\Configs\config-no-query-for-some-reason.json", true)]
    [InlineData(@"Documents\Configs\configWithReplicasAndServerGroups.json", false)]
    [InlineData(@"Documents\Configs\config_higher_rev_higher_epoch.json", true)]
    [InlineData(@"Documents\Configs\config_lower_rev_no_epoch.json", false)]
    [InlineData(@"Documents\Configs\revision-28958.json", false)]
    [InlineData(@"Documents\Configs\rev-36310-service-per-node.json", false)]
    public void TryReadVersion_ServerConfig_ReadsTheFilesWithTheVersionFirst(string path, bool readable)
    {
        var json = ResourceHelper.ReadResource(path);
        var config = JsonSerializer.Deserialize(json, InternalSerializationContext.Default.BucketConfig)!;

        var read = ConfigParser.TryReadVersion(Encoding.UTF8.GetBytes(json), config.Name, out var version);

        Assert.Equal(readable, read);
        if (readable)
        {
            Assert.Equal(config.ConfigVersion, version);
        }
    }

    [Fact]
    public void TryReadVersion_RevAndRevEpochAtTheEnd_GivesFalse()
    {
        var config = JsonNode.Parse(ResourceHelper.ReadResource(@"Documents\Configs\private-link.json"))!.AsObject();
        var rev = config["rev"]!.GetValue<ulong>();
        var revEpoch = config["revEpoch"]!.GetValue<ulong>();
        config.Remove("rev");
        config.Remove("revEpoch");
        config["rev"] = rev;
        config["revEpoch"] = revEpoch;
        var json = config.ToJsonString();

        Assert.Equal(new ConfigVersion(1, 554), FullParseVersion(json));
        Assert.False(ConfigParser.TryReadVersion(Encoding.UTF8.GetBytes(json), "travel-sample", out _));
    }

    [Fact]
    public void TryReadVersion_DuplicateRev_TakesTheFirstWhereTheFullParseTakesTheLast()
    {
        const string json = "{\"rev\":9,\"revEpoch\":1,\"name\":\"default\",\"nodesExt\":[],\"rev\":11}";

        Assert.Equal(new ConfigVersion(1, 9), ReadVersion(json, "default"));
        Assert.Equal(new ConfigVersion(1, 11), FullParseVersion(json));
    }

    [Fact]
    public void TryReadVersion_NoRevEpochAndNoNestedValue_GivesEpochZero()
    {
        const string json = "{\"name\":\"default\",\"rev\":7,\"uuid\":\"a1\",\"numVBuckets\":1024,\"x\":true,\"y\":false,\"z\":null}";

        Assert.Equal(new ConfigVersion(0, 7), ReadVersion(json, "default"));
        Assert.Equal(FullParseVersion(json), ReadVersion(json, "default"));
    }

    // With no revEpoch, the read gives up at the first nested value as it cannot know whether a revEpoch follows.
    [Fact]
    public void TryReadVersion_NoRevEpochAndANestedValue_GivesFalse()
    {
        const string json = "{\"name\":\"default\",\"rev\":7,\"nodesExt\":[]}";

        Assert.Equal(new ConfigVersion(0, 7), FullParseVersion(json));
        Assert.False(ConfigParser.TryReadVersion(Encoding.UTF8.GetBytes(json), "default", out _));
    }

    [Fact]
    public void TryReadVersion_NestedRevBeforeTheTopLevelRev_GivesFalse()
    {
        const string json =
            "{\"extra\":{\"rev\":99,\"revEpoch\":9,\"name\":\"other\",\"map\":[[0,1],[1,0]]}," +
            "\"list\":[{\"rev\":98,\"ports\":{\"rev\":97}},[{\"revEpoch\":96}],\"rev\"]," +
            "\"ddocs\":{\"uri\":\"/rev\"},\"name\":\"default\",\"revEpoch\":3,\"rev\":12}";

        Assert.Equal(new ConfigVersion(3, 12), FullParseVersion(json));
        Assert.False(ConfigParser.TryReadVersion(Encoding.UTF8.GetBytes(json), "default", out _));
    }

    // A read that walked the padding would find the version after it and give true.
    [Fact]
    public void TryReadVersion_LargeNestedValueBeforeTheRev_GivesFalse()
    {
        var padding = new JsonArray();
        for (var i = 0; i < 20_000; i++)
        {
            padding.Add(new JsonObject { ["rev"] = i, ["revEpoch"] = i, ["hostname"] = $"10.0.{i / 256}.{i % 256}" });
        }

        var config = new JsonObject
        {
            ["padding"] = padding,
            ["name"] = "default",
            ["rev"] = 5886,
            ["revEpoch"] = 2
        };
        var json = config.ToJsonString();

        Assert.True(json.Length > 85_000);
        Assert.Equal(new ConfigVersion(2, 5886), FullParseVersion(json));
        Assert.False(ConfigParser.TryReadVersion(Encoding.UTF8.GetBytes(json), "default", out _));
    }

    [Fact]
    public void TryReadVersion_EscapedPropertyNames_GivesTheVersionOfTheFullParse()
    {
        const string json = "{\"n\\u0061me\":\"def\\u0061ult\",\"r\\u0065v\":4,\"revEp\\u006fch\":1}";

        Assert.Equal(new ConfigVersion(1, 4), ReadVersion(json, "default"));
        Assert.Equal(FullParseVersion(json), ReadVersion(json, "default"));
    }

    [Fact]
    public void TryReadVersion_BodyWithAByteOrderMark_GivesTheVersion()
    {
        var body = new byte[] { 0xEF, 0xBB, 0xBF }
            .Concat(Encoding.UTF8.GetBytes("{\"rev\":4,\"revEpoch\":1,\"name\":\"default\"}")).ToArray();

        Assert.True(ConfigParser.TryReadVersion(body, "default", out var version));
        Assert.Equal(new ConfigVersion(1, 4), version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a config")]
    [InlineData("[]")]
    [InlineData("5")]
    [InlineData("{}")]
    [InlineData("{\"name\":\"default\"}")]
    [InlineData("{\"name\":\"default\",\"revEpoch\":1}")]
    [InlineData("{\"rev\":1}")]
    [InlineData("{\"rev\":1,\"revEpoch\":0}")]
    [InlineData("{\"rev\":1,\"name\":\"other\"}")]
    [InlineData("{\"rev\":1,\"name\":\"Default\"}")]
    [InlineData("{\"rev\":1,\"name\":5}")]
    [InlineData("{\"rev\":1,\"name\":null}")]
    [InlineData("{\"Rev\":1,\"name\":\"default\"}")]
    [InlineData("{\"rev\":\"1\",\"name\":\"default\"}")]
    [InlineData("{\"rev\":null,\"name\":\"default\"}")]
    [InlineData("{\"rev\":-1,\"name\":\"default\"}")]
    [InlineData("{\"rev\":1.5,\"name\":\"default\"}")]
    [InlineData("{\"rev\":1e2,\"name\":\"default\"}")]
    [InlineData("{\"rev\":1.0,\"name\":\"default\"}")]
    [InlineData("{\"rev\":-0,\"name\":\"default\"}")]
    [InlineData("{\"rev\":18446744073709551616,\"name\":\"default\"}")]
    [InlineData("{\"rev\":1,\"revEpoch\":\"1\",\"name\":\"default\"}")]
    [InlineData("{\"rev\":1,\"revEpoch\":-1,\"name\":\"default\"}")]
    [InlineData("{\"rev\":{},\"name\":\"default\"}")]
    [InlineData("{\"rev\":1,\"name\":\"default\",\"nodes\":[")]
    [InlineData("{\"rev\":1,\"name\":\"default\",\"nodes\":[}")]
    [InlineData("{\"rev\":1,\"name\":\"default\"")]
    [InlineData("{\"nodes\":[1,2,],\"rev\":1,\"revEpoch\":0,\"name\":\"default\"}")]
    [InlineData("{\"uuid\":tru,\"rev\":1,\"revEpoch\":0,\"name\":\"default\"}")]
    [InlineData("{\"uuid\":\"a1")]
    [InlineData("{\"rev\":1,\"name\":\"default\",\"uuid\":")]
    [InlineData("{\"rev\":1,\"name\":\"default\",\"uuid\":\"a1\",}")]
    [InlineData("{\"nodes\":{},\"rev\":1,\"revEpoch\":0,\"name\":\"default\"}")]
    [InlineData("{/* comment */\"rev\":1,\"revEpoch\":0,\"name\":\"default\"}")]
    [InlineData("{\"rev\":9,\"revEpoch\":1,\"name\":\"def\\uD800ult\",\"nodesExt\":[]}")]
    [InlineData("{\"rev\":9,\"revEpoch\":1,\"name\":\"def\\uDC00ult\",\"nodesExt\":[]}")]
    [InlineData("{\"\\uD800\":1,\"rev\":9,\"revEpoch\":1,\"name\":\"default\",\"nodesExt\":[]}")]
    public void TryReadVersion_BodyWithNoReadableVersion_GivesFalse(string json)
    {
        Assert.False(ConfigParser.TryReadVersion(Encoding.UTF8.GetBytes(json), "default", out _));
    }

    // Every version pair, with the same answer as the check the bucket runs before it applies a config.
    public static IEnumerable<object[]> VersionPairs()
    {
        ulong[] epochs = [0, 1, 2];
        ulong[] revs = [0, 1, 2, ulong.MaxValue];
        foreach (var snappy in new[] { false, true })
        foreach (var bodyEpoch in epochs)
        foreach (var bodyRev in revs)
        foreach (var knownEpoch in epochs)
        foreach (var knownRev in revs)
        {
            yield return [snappy, bodyEpoch, bodyRev, knownEpoch, knownRev];
        }
    }

    [Theory]
    [MemberData(nameof(VersionPairs))]
    public void ParseBucketConfig_KnownVersion_DropsTheBodyWhenTheBucketWouldDropIt(bool snappy, ulong bodyEpoch,
        ulong bodyRev, ulong knownEpoch, ulong knownRev)
    {
        var json = LocalhostConfig(bodyEpoch, bodyRev);
        var known = new BucketConfig { Name = "default", RevEpoch = knownEpoch, Rev = knownRev };
        var expected = ParseWithNoKnownVersion(json);
        var bucketWouldApply = expected.IsNewerThan(known);

        var config = Parse(json, snappy, "default", new ConfigVersion(knownEpoch, knownRev), out var dropped);

        if (bucketWouldApply)
        {
            Assert.Null(dropped);
            Assert.Equal(expected, config);
        }
        else
        {
            Assert.Null(config);
            Assert.Equal(new ConfigVersion(bodyEpoch, bodyRev), dropped);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParseBucketConfig_NewerBody_GivesTheSameConfigAsWithNoKnownVersion(bool snappy)
    {
        var json = LocalhostConfig(1, 10);
        var expected = ParseWithNoKnownVersion(json);

        var config = Parse(json, snappy, "default", new ConfigVersion(1, 9), out var dropped);

        Assert.Null(dropped);
        Assert.NotNull(config);
        Assert.Equal(expected, config);
        Assert.Equal(expected.ConfigVersion, config.ConfigVersion);
        Assert.Equal(expected.NetworkResolution, config.NetworkResolution);
        Assert.Equal(expected.VBucketServerMap.ServerList, config.VBucketServerMap.ServerList);
        Assert.Equal(OriginHost, config.NodesExt.Single().Hostname);
    }

    [Theory]
    [InlineData(9ul)]
    [InlineData(10ul)]
    public void ParseBucketConfig_SnappyBodyThatIsNotNewer_DecompressesOnceAndDropsIt(ulong bodyRev)
    {
        var compressor = new CountingCompressor(Compressor);
        using var compressed = new SnappierCompression().Compress(Encoding.UTF8.GetBytes(LocalhostConfig(1, bodyRev)));

        var config = ConfigParser.ParseBucketConfig(compressed.Memory, DataType.Json | DataType.Snappy, OriginHost,
            Transcoder, compressor, NoopRequestSpan.Instance, Selector, NoLog, Source, "default",
            new ConfigVersion(1, 10), out var dropped);

        Assert.Null(config);
        Assert.Equal(new ConfigVersion(1, bodyRev), dropped);
        Assert.Equal(1, compressor.Decompressions);
    }

    [Fact]
    public void ParseBucketConfig_SnappyBodyThatIsNewer_DecompressesOnceAndParsesIt()
    {
        var compressor = new CountingCompressor(Compressor);
        using var compressed = new SnappierCompression().Compress(Encoding.UTF8.GetBytes(LocalhostConfig(1, 11)));

        var config = ConfigParser.ParseBucketConfig(compressed.Memory, DataType.Json | DataType.Snappy, OriginHost,
            Transcoder, compressor, NoopRequestSpan.Instance, Selector, NoLog, Source, "default",
            new ConfigVersion(1, 10), out var dropped);

        Assert.Null(dropped);
        Assert.Equal(new ConfigVersion(1, 11), config!.ConfigVersion);
        Assert.Equal(1, compressor.Decompressions);
    }

    [Fact]
    public void ParseBucketConfig_NoKnownVersion_ParsesAnOlderBody()
    {
        var config = Parse(LocalhostConfig(1, 5), snappy: false, "default", knownVersion: null, out var dropped);

        Assert.Null(dropped);
        Assert.Equal(new ConfigVersion(1, 5), config!.ConfigVersion);
    }

    [Fact]
    public void ParseBucketConfig_NoBucketName_ParsesAnOlderBody()
    {
        var config = Parse(LocalhostConfig(1, 5), snappy: false, bucketName: null, new ConfigVersion(1, 10),
            out var dropped);

        Assert.Null(dropped);
        Assert.Equal(new ConfigVersion(1, 5), config!.ConfigVersion);
    }

    // The version read gives up on this body, and the full parse gives the config the bucket then drops.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParseBucketConfig_OlderBodyWithTheVersionAtTheEnd_GivesTheFullParse(bool snappy)
    {
        var json = LocalhostConfig(1, 5, versionAtTheEnd: true);
        var expected = ParseWithNoKnownVersion(json);

        var config = Parse(json, snappy, "default", new ConfigVersion(1, 10), out var dropped);

        Assert.Null(dropped);
        Assert.NotNull(config);
        Assert.Equal(expected, config);
        Assert.Equal(new ConfigVersion(1, 5), config.ConfigVersion);
    }

    [Fact]
    public void ParseBucketConfig_OlderBodyWithANestedRevFirst_GivesTheFullParse()
    {
        var source = JsonNode.Parse(LocalhostConfig(1, 5))!.AsObject();
        var json = new JsonObject { ["extra"] = new JsonObject { ["rev"] = 99, ["revEpoch"] = 9 } };
        foreach (var property in source.ToList())
        {
            source.Remove(property.Key);
            json[property.Key] = property.Value;
        }

        var body = json.ToJsonString();
        var expected = ParseWithNoKnownVersion(body);

        var config = Parse(body, snappy: false, "default", new ConfigVersion(1, 10), out var dropped);

        Assert.Null(dropped);
        Assert.NotNull(config);
        Assert.Equal(expected, config);
        Assert.Equal(new ConfigVersion(1, 5), config.ConfigVersion);
    }

    [Fact]
    public void ParseBucketConfig_OlderBodyWithNoRevEpoch_GivesTheFullParse()
    {
        var json = JsonNode.Parse(LocalhostConfig(0, 5))!.AsObject();
        json.Remove("revEpoch");
        var body = json.ToJsonString();
        var expected = ParseWithNoKnownVersion(body);

        var config = Parse(body, snappy: false, "default", new ConfigVersion(0, 10), out var dropped);

        Assert.Null(dropped);
        Assert.NotNull(config);
        Assert.Equal(expected, config);
        Assert.Equal(new ConfigVersion(0, 5), config.ConfigVersion);
    }

    [Fact]
    public void ParseBucketConfig_OlderBodyOfAnotherBucket_ParsesIt()
    {
        var config = Parse(LocalhostConfig(1, 5), snappy: false, "other", new ConfigVersion(1, 10), out var dropped);

        Assert.Null(dropped);
        Assert.Equal("default", config!.Name);
    }

    [Theory]
    [InlineData("not a config")]
    [InlineData("{\"rev\":\"1\",\"name\":\"default\",\"nodesExt\":[]}")]
    [InlineData("{\"rev\":1,\"name\":\"default\",\"nodesExt\":[")]
    public void ParseBucketConfig_UnreadableBodyAndAKnownVersion_StillThrows(string json)
    {
        Assert.ThrowsAny<JsonException>(() =>
            Parse(json, snappy: false, "default", new ConfigVersion(1, 10), out _));
    }

    [Fact]
    public void ParseBucketConfig_EmptyBucketNameAndAKnownVersion_ThrowsJsonException()
    {
        const string json = "{\"rev\":9,\"revEpoch\":1,\"name\":\"\",\"nodesExt\":[]}";
        var logger = new ListLogger<ConfigReceiptLog>();
        var receiptLog = new ConfigReceiptLog(logger, TestRedactor.None);

        Assert.ThrowsAny<JsonException>(() =>
            Parse(json, snappy: false, bucketName: string.Empty, new ConfigVersion(1, 10), out _, receiptLog));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, Assert.Single(logger.Entries).Level);
    }

    // A lone surrogate escape makes the version read throw InvalidOperationException. The body then goes to the full
    // parse, which logs it as unparseable.
    [Theory]
    [InlineData("{\"rev\":9,\"revEpoch\":1,\"name\":\"def\\uD800ult\",\"nodesExt\":[]}")]
    [InlineData("{\"\\uD800\":1,\"rev\":9,\"revEpoch\":1,\"name\":\"default\",\"nodesExt\":[]}")]
    public void ParseBucketConfig_LoneSurrogateAndAKnownVersion_LogsWarningAndThrowsJsonException(string json)
    {
        var logger = new ListLogger<ConfigReceiptLog>();
        var receiptLog = new ConfigReceiptLog(logger, TestRedactor.None);

        Assert.ThrowsAny<JsonException>(() =>
            Parse(json, snappy: false, "default", new ConfigVersion(1, 10), out _, receiptLog));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, Assert.Single(logger.Entries).Level);
    }

    // The config log has seen 1.10. A dropped body below it gives the line that the full parse gives.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParseBucketConfig_DroppedBodyOlderThanTheLatestOfTheLog_LogsItAsOlder(bool snappy)
    {
        var logger = new ListLogger<ConfigReceiptLog>();
        var receiptLog = new ConfigReceiptLog(logger, TestRedactor.None);
        Assert.NotNull(Parse(LocalhostConfig(1, 10), snappy, "default", knownVersion: null, out _, receiptLog));
        logger.Clear();

        var config = Parse(LocalhostConfig(1, 9), snappy, "default", new ConfigVersion(1, 10), out var dropped,
            receiptLog);

        Assert.Null(config);
        Assert.Equal(new ConfigVersion(1, 9), dropped);
        Assert.Equal(
            $"Ignored config for bucket [default] from {OriginHost}:11210 (not-my-vbucket): revision 1.9 is older than current 1.10",
            Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void ParseBucketConfig_DroppedBodyAtTheLatestOfTheLog_LogsNothing()
    {
        var logger = new ListLogger<ConfigReceiptLog>();
        var receiptLog = new ConfigReceiptLog(logger, TestRedactor.None);
        Assert.NotNull(Parse(LocalhostConfig(1, 10), snappy: false, "default", knownVersion: null, out _,
            receiptLog));
        logger.Clear();

        var config = Parse(LocalhostConfig(1, 10), snappy: false, "default", new ConfigVersion(1, 10),
            out var dropped, receiptLog);

        Assert.Null(config);
        Assert.Equal(new ConfigVersion(1, 10), dropped);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void ParseClusterConfig_OlderBody_IsStillParsed()
    {
        var body = Encoding.UTF8.GetBytes(LocalhostConfig(1, 5));

        var config = ConfigParser.ParseClusterConfig(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, Selector, NoLog, Source);

        Assert.Equal(new ConfigVersion(1, 5), config!.ConfigVersion);
    }

    // The localhost config at the version, with rev and revEpoch at the end when asked.
    private static string LocalhostConfig(ulong revEpoch, ulong rev, bool versionAtTheEnd = false)
    {
        var config = JsonNode.Parse(ResourceHelper.ReadResource(ConfigLocalhostPath))!.AsObject();
        config.Remove("rev");
        config.Remove("revEpoch");
        if (!versionAtTheEnd)
        {
            var rest = config.ToList();
            config.Clear();
            config["rev"] = rev;
            config["revEpoch"] = revEpoch;
            foreach (var property in rest)
            {
                config[property.Key] = property.Value;
            }

            return config.ToJsonString();
        }

        config["rev"] = rev;
        config["revEpoch"] = revEpoch;
        return config.ToJsonString();
    }

    private static BucketConfig ParseWithNoKnownVersion(string json) =>
        ConfigParser.ParseBucketConfig(Encoding.UTF8.GetBytes(json), DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector, NoLog, Source)!;

    private static BucketConfig? Parse(string json, bool snappy, string? bucketName, ConfigVersion? knownVersion,
        out ConfigVersion? dropped, ConfigReceiptLog? receiptLog = null)
    {
        var body = Encoding.UTF8.GetBytes(json);
        if (!snappy)
        {
            return ConfigParser.ParseBucketConfig(body, DataType.Json, OriginHost, Transcoder, Compressor,
                NoopRequestSpan.Instance, Selector, receiptLog ?? NoLog, Source, bucketName, knownVersion,
                out dropped);
        }

        using var compressed = new SnappierCompression().Compress(body);
        return ConfigParser.ParseBucketConfig(compressed.Memory, DataType.Json | DataType.Snappy, OriginHost,
            Transcoder, Compressor, NoopRequestSpan.Instance, Selector, receiptLog ?? NoLog, Source, bucketName,
            knownVersion, out dropped);
    }

    private sealed class CountingCompressor(IOperationCompressor inner) : IOperationCompressor
    {
        public int Decompressions { get; private set; }

        public IMemoryOwner<byte>? Compress(ReadOnlyMemory<byte> input, IRequestSpan parentSpan) =>
            inner.Compress(input, parentSpan);

        public IMemoryOwner<byte> Decompress(ReadOnlyMemory<byte> input, IRequestSpan parentSpan)
        {
            Decompressions++;
            return inner.Decompress(input, parentSpan);
        }
    }
}
