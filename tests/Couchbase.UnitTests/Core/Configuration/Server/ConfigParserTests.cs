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

    private static readonly Flags ConfigFlags = new()
    {
        Compression = Couchbase.Core.IO.Operations.Compression.None,
        DataFormat = DataFormat.Json,
        TypeCode = TypeCode.Object
    };

    private static readonly IOperationCompressor Compressor =
        new OperationCompressor(new SnappierCompression(), new ClusterOptions(),
            NullLogger<OperationCompressor>.Instance);

    [Fact]
    public void Parse_UncompressedBody_GivesTheSameConfigAsTheFile()
    {
        var expected = ResourceHelper.ReadResource(ConfigPath, InternalSerializationContext.Default.BucketConfig);
        var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigPath));

        var config = ConfigParser.Parse(body, DataType.Json, Compressor, NoopRequestSpan.Instance, Transcoder,
            ConfigFlags, OpCode.GetClusterConfig);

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

        var config = ConfigParser.Parse(compressed.Memory, DataType.Json | DataType.Snappy, Compressor,
            NoopRequestSpan.Instance, Transcoder, ConfigFlags, OpCode.GetClusterConfig);

        Assert.NotNull(config);
        Assert.Equal("default", config.Name);
        Assert.Equal(expected, config);
    }

    [Fact]
    public void Parse_BodyIsNotJson_Throws()
    {
        var body = Encoding.UTF8.GetBytes("not a config");

        Assert.Throws<JsonException>(() => ConfigParser.Parse(body, DataType.Json, Compressor,
            NoopRequestSpan.Instance, Transcoder, ConfigFlags, OpCode.GetClusterConfig));
    }

    [Fact]
    public void ReplacePlaceholderWithBootstrapHost_ReplacesHostInNodesNodesExtAndServerList()
    {
        var config = ResourceHelper.ReadResource(@"Documents\Configs\config-localhost.json",
            InternalSerializationContext.Default.BucketConfig);
        Assert.Null(config.NodesExt.Single().Hostname);

        config.ReplacePlaceholderWithBootstrapHost("127.0.0.1");

        Assert.Equal("127.0.0.1:8091", config.Nodes.Single().Hostname);
        Assert.Equal("127.0.0.1", config.NodesExt.Single().Hostname);
        Assert.Equal(new[] { "127.0.0.1:11210" }, config.VBucketServerMap.ServerList);
    }
}
