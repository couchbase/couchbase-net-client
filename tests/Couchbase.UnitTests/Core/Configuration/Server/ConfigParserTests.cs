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
            NoopRequestSpan.Instance, Selector);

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
            Compressor, NoopRequestSpan.Instance, Selector);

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
            Compressor, NoopRequestSpan.Instance, Selector);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public void Parse_SnappyBodyAndNoCompressor_Throws()
    {
        var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));
        using var compressed = new SnappierCompression().Compress(json);

        Assert.Throws<InvalidOperationException>(() => ConfigParser.Parse(compressed.Memory,
            DataType.Json | DataType.Snappy, OriginHost, Transcoder, null, NoopRequestSpan.Instance, Selector));
    }

    [Fact]
    public void Parse_EmptyBody_GivesNull()
    {
        Assert.Null(ConfigParser.Parse(ReadOnlyMemory<byte>.Empty, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, Selector));
    }

    [Fact]
    public void Parse_BodyIsNotJson_Throws()
    {
        var body = Encoding.UTF8.GetBytes("not a config");

        Assert.Throws<JsonException>(() => ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector));
    }

    [Fact]
    public void Parse_BodyWithNoNodesExt_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ConfigWithNoNodesExt);

        var e = Assert.Throws<JsonException>(() => ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, Selector));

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
            Compressor, NoopRequestSpan.Instance, Selector));
    }

    [Fact]
    public void Parse_JsonTextWithAHostPlaceholder_GivesTheOriginHost()
    {
        var config = ConfigParser.Parse(ResourceHelper.ReadResource(ConfigLocalhostPath), OriginHost, Selector);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public void Parse_JsonTextWithHostNames_KeepsThem()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);

        var config = ConfigParser.Parse(ResourceHelper.ReadResource(ConfigPath), OriginHost, Selector);

        Assert.Equal(expected, config);
    }

    [Fact]
    public void Parse_JsonTextNull_Throws()
    {
        Assert.Throws<JsonException>(() => ConfigParser.Parse("null", OriginHost, Selector));
    }

    [Fact]
    public void Parse_JsonTextWithNoNodesExt_Throws()
    {
        var e = Assert.Throws<JsonException>(() => ConfigParser.Parse(ConfigWithNoNodesExt, OriginHost, Selector));

        Assert.Contains("nodesExt", e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Parse_JsonTextAndNoOriginHost_Throws(string originHost)
    {
        Assert.Throws<ArgumentException>(() => ConfigParser.Parse(ResourceHelper.ReadResource(ConfigPath), originHost, Selector));
    }

    [Fact]
    public async Task ParseAsync_StreamWithAHostPlaceholder_GivesTheOriginHost()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigLocalhostPath)));

        var config = await ConfigParser.ParseAsync(stream, OriginHost, Selector, CancellationToken.None);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public async Task ParseAsync_StreamWithNoNodesExt_Throws()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ConfigWithNoNodesExt));

        var e = await Assert.ThrowsAsync<JsonException>(() => ConfigParser.ParseAsync(stream, OriginHost,
            Selector, CancellationToken.None));

        Assert.Contains("nodesExt", e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ParseAsync_NoOriginHost_Throws(string originHost)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath)));

        await Assert.ThrowsAsync<ArgumentException>(() => ConfigParser.ParseAsync(stream, originHost,
            Selector, CancellationToken.None));
    }

    #region Network

    [Fact]
    public void Parse_Body_MapsTheConfigOnTheNetworkOfTheSelector()
    {
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(PrivateLinkPath));

        var config = ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, TestNetworkSelector.Create(NetworkResolution.External));

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public void Parse_JsonText_MapsTheConfigOnTheNetworkOfTheSelector()
    {
        var config = ConfigParser.Parse(ResourceHelper.ReadResource(PrivateLinkPath), OriginHost,
            TestNetworkSelector.Create(NetworkResolution.External));

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public async Task ParseAsync_Stream_MapsTheConfigOnTheNetworkOfTheSelector()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(PrivateLinkPath)));

        var config = await ConfigParser.ParseAsync(stream, OriginHost,
            TestNetworkSelector.Create(NetworkResolution.External), CancellationToken.None).WaitAsync(Deadline);

        AssertOnPrivateLinkExternal(config);
    }

    [Fact]
    public void Parse_BodyWithNoNodeOnThePickedNetwork_GivesNull()
    {
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        var config = ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance, TestNetworkSelector.PickedExternal());

        Assert.Null(config);
    }

    [Fact]
    public void Parse_JsonTextWithNoNodeOnThePickedNetwork_GivesNull()
    {
        var config = ConfigParser.Parse(ResourceHelper.ReadResource(ConfigPath), OriginHost,
            TestNetworkSelector.PickedExternal());

        Assert.Null(config);
    }

    [Fact]
    public async Task ParseAsync_StreamWithNoNodeOnThePickedNetwork_GivesNull()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath)));

        var config = await ConfigParser.ParseAsync(stream, OriginHost, TestNetworkSelector.PickedExternal(),
            CancellationToken.None).WaitAsync(Deadline);

        Assert.Null(config);
    }

    [Fact]
    public void Parse_BodyWithNoNodesExtAndAPickedNetwork_StillThrows()
    {
        var body = Encoding.UTF8.GetBytes(ConfigWithNoNodesExt);

        Assert.Throws<JsonException>(() => ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, TestNetworkSelector.PickedExternal()));
    }

    [Fact]
    public void Parse_NoSelector_Throws()
    {
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        Assert.Throws<ArgumentNullException>(() => ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance, null));
        Assert.Throws<ArgumentNullException>(() => ConfigParser.Parse(ResourceHelper.ReadResource(ConfigPath),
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
