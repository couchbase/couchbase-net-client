#nullable enable
using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using BenchmarkDotNet.Attributes;
using Couchbase.Compression.Snappier.Internal;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Microsoft.Extensions.Logging.Abstractions;

namespace Couchbase.LoadTests.Core.Configuration
{
    /// <summary>
    /// Reads the config in the body of a not-my-vbucket reply when the body is not newer than the config the bucket
    /// applied, as most bodies are during a rebalance, and when it is newer. With the version at the end, the version
    /// read gives up and every body gets the full parse.
    /// </summary>
    [MemoryDiagnoser]
    public class NotMyVBucketConfigBenchmarks
    {
        private static readonly ConfigVersion AppliedVersion = new(BucketConfigJson.RevEpoch, BucketConfigJson.Rev);
        private static readonly ConfigVersion OlderAppliedVersion = new(BucketConfigJson.RevEpoch, BucketConfigJson.Rev - 1);

        private readonly ITypeTranscoder _transcoder =
            new JsonTranscoder(SystemTextJsonSerializer.Create(InternalSerializationContext.Default));

        private IOperationCompressor _compressor = null!;
        private NetworkSelector _selector = null!;
        private ConfigReceiptLog _receiptLog = null!;
        private ConfigSource _source;
        private ReadOnlyMemory<byte> _body;
        private DataType _dataType;
        private string _host = null!;

        [Params(3, 10, 30)]
        public int Nodes { get; set; }

        [Params(false, true)]
        public bool Snappy { get; set; }

        /// <summary>
        /// When true, rev, revEpoch and name are the last properties of the body. The version read gives up at the
        /// first nested value, and a body that is not newer then gets the full parse too.
        /// </summary>
        [Params(false, true)]
        public bool VersionAtTheEnd { get; set; }

        [GlobalSetup]
        public void Setup()
        {
            _compressor = new OperationCompressor(new SnappierCompression(), new ClusterOptions(),
                NullLogger<OperationCompressor>.Instance);
            _selector = BucketConfigJson.CreateSelector();
            _receiptLog = BucketConfigJson.CreateReceiptLog();
            _host = BucketConfigJson.Host(0);
            _source = new ConfigSource(new HostEndpointWithPort(_host, 11210), ConfigSourceKind.NotMyVBucket);

            var text = BucketConfigJson.Create(Nodes, withForwardMap: false);
            if (VersionAtTheEnd)
            {
                var config = JsonNode.Parse(text)!.AsObject();
                foreach (var name in new[] { "rev", "revEpoch", "name" })
                {
                    var value = config[name]!.DeepClone();
                    config.Remove(name);
                    config[name] = value;
                }

                text = config.ToJsonString();
                if (config.Last().Key != "name")
                {
                    throw new InvalidOperationException("The version is not at the end of the body.");
                }
            }

            var json = Encoding.UTF8.GetBytes(text);
            if (Snappy)
            {
                using var compressed = new SnappierCompression().Compress(json);
                _body = compressed.Memory.ToArray();
                _dataType = DataType.Json | DataType.Snappy;
            }
            else
            {
                _body = json;
                _dataType = DataType.Json;
            }

            var dropped = DropNotNewer() is null;
            if (dropped == VersionAtTheEnd)
            {
                throw new InvalidOperationException(VersionAtTheEnd
                    ? "The body with the version at the end was dropped."
                    : "The body was not dropped.");
            }

            if (ParseNewer() is null)
            {
                throw new InvalidOperationException("The newer body was not parsed.");
            }
        }

        // With no applied version, the body gets the full parse.
        [Benchmark(Baseline = true)]
        public object? FullParse() =>
            ConfigParser.ParseBucketConfig(_body, _dataType, _host, _transcoder, _compressor,
                NoopRequestSpan.Instance, _selector, _receiptLog, _source, bucketName: null, knownVersion: null,
                out _);

        [Benchmark]
        public object? DropNotNewer() =>
            ConfigParser.ParseBucketConfig(_body, _dataType, _host, _transcoder, _compressor,
                NoopRequestSpan.Instance, _selector, _receiptLog, _source, BucketConfigJson.BucketName,
                AppliedVersion, out _);

        // A body that is newer than the applied config pays the version read and then the full parse.
        [Benchmark]
        public object? ParseNewer() =>
            ConfigParser.ParseBucketConfig(_body, _dataType, _host, _transcoder, _compressor,
                NoopRequestSpan.Instance, _selector, _receiptLog, _source, BucketConfigJson.BucketName,
                OlderAppliedVersion, out _);
    }
}
