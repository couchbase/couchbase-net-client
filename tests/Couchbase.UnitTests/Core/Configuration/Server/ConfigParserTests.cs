using System;
using System.Linq;
using System.Text;
using System.Text.Json;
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

    private static readonly IOperationCompressor Compressor =
        new OperationCompressor(new SnappierCompression(), new ClusterOptions(),
            NullLogger<OperationCompressor>.Instance);

    [Fact]
    public void Parse_UncompressedBody_GivesTheSameConfigAsTheFile()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        var config = ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance);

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
            Compressor, NoopRequestSpan.Instance);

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
            Compressor, NoopRequestSpan.Instance);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public void Parse_SnappyBodyAndNoCompressor_Throws()
    {
        var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));
        using var compressed = new SnappierCompression().Compress(json);

        Assert.Throws<InvalidOperationException>(() => ConfigParser.Parse(compressed.Memory,
            DataType.Json | DataType.Snappy, OriginHost, Transcoder, null, NoopRequestSpan.Instance));
    }

    [Fact]
    public void Parse_EmptyBody_GivesNull()
    {
        Assert.Null(ConfigParser.Parse(ReadOnlyMemory<byte>.Empty, DataType.Json, OriginHost, Transcoder, Compressor,
            NoopRequestSpan.Instance));
    }

    [Fact]
    public void Parse_BodyIsNotJson_Throws()
    {
        var body = Encoding.UTF8.GetBytes("not a config");

        Assert.Throws<JsonException>(() => ConfigParser.Parse(body, DataType.Json, OriginHost, Transcoder,
            Compressor, NoopRequestSpan.Instance));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Parse_NoOriginHost_Throws(string originHost)
    {
        // A config with no placeholder needs the origin host too, as the check comes before the parse.
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        Assert.Throws<ArgumentException>(() => ConfigParser.Parse(body, DataType.Json, originHost, Transcoder,
            Compressor, NoopRequestSpan.Instance));
    }

    [Fact]
    public void FixHostNames_HostPlaceholder_GivesTheOriginHostInNodesNodesExtAndServerList()
    {
        var config = ResourceHelper.ReadResource(ConfigLocalhostPath, InternalSerializationContext.Default.BucketConfig);
        Assert.Null(config.NodesExt.Single().Hostname);

        config.FixHostNames(OriginHost);

        AssertHostsAreTheOriginHost(config);
    }

    [Fact]
    public void FixHostNames_HostNamesWithNoPlaceholder_KeepsThem()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);
        var config = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);

        config.FixHostNames(OriginHost);

        Assert.Equal(expected.Nodes.Select(n => n.Hostname), config.Nodes.Select(n => n.Hostname));
        Assert.Equal(expected.VBucketServerMap.ServerList, config.VBucketServerMap.ServerList);
    }

    private static void AssertHostsAreTheOriginHost(BucketConfig config)
    {
        Assert.NotNull(config);
        Assert.Equal($"{OriginHost}:8091", config.Nodes.Single().Hostname);
        Assert.Equal(OriginHost, config.NodesExt.Single().Hostname);
        Assert.Equal(new[] { $"{OriginHost}:11210" }, config.VBucketServerMap.ServerList);
    }
}
