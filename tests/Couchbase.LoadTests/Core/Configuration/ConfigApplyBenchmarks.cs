#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Sharding;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;

namespace Couchbase.LoadTests.Core.Configuration
{
    /// <summary>
    /// Builds bucket configs in the JSON shape a server sends, and parses them with the product parser.
    /// </summary>
    internal static class BucketConfigJson
    {
        internal const string BucketName = "default";
        internal const ulong Rev = 5886;
        internal const ulong RevEpoch = 1;
        private const int VBuckets = 1024;

        internal static string Host(int node) => $"10.0.0.{node + 1}";

        internal static NetworkSelector CreateSelector() => new(
            new ClusterOptions { ConnectionString = $"couchbase://{Host(0)}" },
            NullLogger<NetworkSelector>.Instance, new Redactor(RedactionLevel.None));

        // The log is off, as with the default log level of an application.
        internal static ConfigReceiptLog CreateReceiptLog() =>
            new(NullLogger<ConfigReceiptLog>.Instance, new Redactor(RedactionLevel.None));

        internal static BucketConfig Parse(string json, NetworkSelector selector) =>
            ConfigParser.ParseBucketConfig(json, Host(0), selector, CreateReceiptLog(),
                new ConfigSource(new HostEndpointWithPort(Host(0), 8091), ConfigSourceKind.HttpStreaming))
            ?? throw new InvalidOperationException("The parser ignored the config.");

        /// <summary>
        /// A config with 1024 vBuckets and 1 replica. Each node runs every service. With a forward map, each
        /// vBucket moves to the next node, as in a rebalance.
        /// </summary>
        internal static string Create(int nodes, bool withForwardMap)
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream))
            {
                w.WriteStartObject();
                w.WriteNumber("rev", Rev);
                w.WriteNumber("revEpoch", RevEpoch);
                w.WriteString("name", BucketName);
                w.WriteString("nodeLocator", "vbucket");
                w.WriteString("bucketType", "membase");
                w.WriteString("uuid", "25b03c246a83cb2d000b3fb3daa6e44f");
                w.WriteNumber("numVBuckets", VBuckets);
                w.WriteString("bucketCapabilitiesVer", "");
                w.WriteStartArray("bucketCapabilities");
                foreach (var capability in new[]
                         {
                             "collections", "durableWrite", "tombstonedUserXAttrs", "couchapi",
                             "subdoc.ReplaceBodyWithXattr", "subdoc.DocumentMacroSupport", "subdoc.ReviveDocument",
                             "dcp.IgnorePurgedTombstones", "preserveExpiry", "querySystemCollection",
                             "mobileSystemCollection", "subdoc.ReplicaRead", "subdoc.BinaryXattr",
                             "subdoc.AccessDeleted", "rangeScan", "dcp", "cbhello", "touch", "cccp",
                             "xdcrCheckpointing", "nodesExt", "xattr"
                         })
                {
                    w.WriteStringValue(capability);
                }
                w.WriteEndArray();

                w.WriteStartObject("vBucketServerMap");
                w.WriteString("hashAlgorithm", "CRC");
                w.WriteNumber("numReplicas", 1);
                w.WriteStartArray("serverList");
                for (var i = 0; i < nodes; i++)
                {
                    w.WriteStringValue($"{Host(i)}:11210");
                }
                w.WriteEndArray();
                WriteMap(w, "vBucketMap", nodes, 0);
                if (withForwardMap)
                {
                    WriteMap(w, "vBucketMapForward", nodes, 1);
                }
                w.WriteEndObject();

                w.WriteStartArray("nodes");
                for (var i = 0; i < nodes; i++)
                {
                    w.WriteStartObject();
                    w.WriteString("couchApiBase", $"http://{Host(i)}:8092/default%2B25b03c246a83cb2d000b3fb3daa6e44f");
                    w.WriteString("hostname", $"{Host(i)}:8091");
                    w.WriteStartObject("ports");
                    w.WriteNumber("direct", 11210);
                    w.WriteEndObject();
                    w.WriteEndObject();
                }
                w.WriteEndArray();

                w.WriteStartArray("nodesExt");
                for (var i = 0; i < nodes; i++)
                {
                    w.WriteStartObject();
                    w.WriteString("nodeUUID", $"{i:x32}");
                    w.WriteStartObject("services");
                    w.WriteNumber("capi", 8092);
                    w.WriteNumber("capiSSL", 18092);
                    w.WriteNumber("kv", 11210);
                    w.WriteNumber("kvSSL", 11207);
                    w.WriteNumber("mgmt", 8091);
                    w.WriteNumber("mgmtSSL", 18091);
                    w.WriteNumber("n1ql", 8093);
                    w.WriteNumber("n1qlSSL", 18093);
                    w.WriteNumber("fts", 8094);
                    w.WriteNumber("ftsSSL", 18094);
                    w.WriteNumber("cbas", 8095);
                    w.WriteNumber("cbasSSL", 18095);
                    w.WriteNumber("eventingAdminPort", 8096);
                    w.WriteNumber("eventingSSL", 18096);
                    w.WriteNumber("projector", 9999);
                    w.WriteEndObject();
                    if (i == 0)
                    {
                        w.WriteBoolean("thisNode", true);
                    }
                    w.WriteString("hostname", Host(i));
                    w.WriteString("serverGroup", "Group 1");
                    w.WriteEndObject();
                }
                w.WriteEndArray();

                w.WriteStartArray("clusterCapabilitiesVer");
                w.WriteNumberValue(1);
                w.WriteNumberValue(0);
                w.WriteEndArray();
                w.WriteStartObject("clusterCapabilities");
                w.WriteStartArray("n1ql");
                foreach (var capability in new[]
                         {
                             "costBasedOptimizer", "indexAdvisor", "javaScriptFunctions", "inlineFunctions",
                             "enhancedPreparedStatements", "readFromReplica"
                         })
                {
                    w.WriteStringValue(capability);
                }
                w.WriteEndArray();
                w.WriteStartArray("search");
                w.WriteStringValue("vectorSearch");
                w.WriteStringValue("scopedSearchIndex");
                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }

        // Each chain is the active node, then the replica on the next node. A shift moves every chain by that many nodes.
        private static void WriteMap(Utf8JsonWriter w, string name, int nodes, int shift)
        {
            w.WriteStartArray(name);
            for (var i = 0; i < VBuckets; i++)
            {
                var primary = (i + shift) % nodes;
                w.WriteStartArray();
                w.WriteNumberValue(primary);
                w.WriteNumberValue((primary + 1) % nodes);
                w.WriteEndArray();
            }
            w.WriteEndArray();
        }
    }

    /// <summary>
    /// The steps that each applied bucket config runs: build the key mapper, build the config version and give
    /// each bucket node the adapter of its entry in the new config.
    /// </summary>
    [MemoryDiagnoser]
    public class ConfigApplyBenchmarks
    {
        private BucketConfig _config = null!;
        private BucketConfig _configWithForwardMap = null!;
        private VBucketKeyMapperFactory _keyMapperFactory = null!;
        private ulong _epoch;
        private ulong _revision;
        private ClusterContext _context = null!;
        private ClusterNode[] _nodes = [];
        private NodeAdapter[] _adaptersA = [];
        private NodeAdapter[] _adaptersB = [];
        private bool _useB;
        private ConfigVersion _version;

        [Params(3, 10, 30)]
        public int Nodes { get; set; }

        [GlobalSetup]
        public void Setup()
        {
            var selector = BucketConfigJson.CreateSelector();
            var json = BucketConfigJson.Create(Nodes, withForwardMap: false);
            _config = BucketConfigJson.Parse(json, selector);
            _configWithForwardMap = BucketConfigJson.Parse(BucketConfigJson.Create(Nodes, withForwardMap: true), selector);
            _keyMapperFactory = new VBucketKeyMapperFactory(new VBucketFactory(NullLogger<VBucket>.Instance));

            _epoch = BucketConfigJson.RevEpoch;
            _revision = BucketConfigJson.Rev;

            // Two parses of the same JSON give adapters with equal content and the same version, as when a new
            // config changes no address or port.
            var options = new ClusterOptions { ConnectionString = $"couchbase://{BucketConfigJson.Host(0)}" }
                .WithPasswordAuthentication("username", "password");

            // Off, so its sampler timer does not run during the measurement.
            options.PeriodicStats.Mode = PeriodicStatsMode.Disabled;
            _context = new ClusterContext(null, new System.Threading.CancellationTokenSource(), options);
            var adaptersA = _config.GetNodes();
            var adaptersB = BucketConfigJson.Parse(json, selector).GetNodes();
            var endPoints = NodeMatch.GetEndPoints(adaptersA, options);
            _adaptersA = adaptersA.ToArray();
            _adaptersB = adaptersB.ToArray();
            _nodes = new ClusterNode[_adaptersA.Length];
            for (var i = 0; i < _nodes.Length; i++)
            {
                _nodes[i] = CreateNode(_context, endPoints[i], _adaptersA[i]);
            }
        }

        [GlobalCleanup]
        public void Cleanup() => _context.Dispose();

        // The services and arguments that ClusterNodeFactory uses, with no connection pool.
        private static ClusterNode CreateNode(ClusterContext context, HostEndpointWithPort endPoint, NodeAdapter adapter)
        {
            var services = context.ServiceProvider;
            return new ClusterNode(context, new NoConnectionPoolFactory(), NullLogger<ClusterNode>.Instance,
                services.GetRequiredService<ObjectPool<OperationBuilder>>(),
                services.GetRequiredService<ICircuitBreaker>(),
                services.GetRequiredService<ISaslMechanismFactory>(),
                new Redactor(RedactionLevel.None), endPoint, adapter, NoopRequestTracer.Instance,
                operationConfigurator: null, NullLogger<KvConnectionInitializer>.Instance, BucketConfigJson.BucketName);
        }

        [Benchmark]
        public object CreateKeyMapper() => _keyMapperFactory.Create(_config);

        [Benchmark]
        public object CreateKeyMapperWithForwardMap() => _keyMapperFactory.Create(_configWithForwardMap);

        // The version is stored in a field, so the whole struct is built as for a version read from a config push.
        [Benchmark]
        public ulong NewConfigVersion()
        {
            _version = new ConfigVersion(_epoch, _revision);
            return _version.Revision;
        }

        // Each call swaps the two adapter sets, so every node gets another adapter object with equal content.
        [Benchmark]
        public int SetNodesAdapter()
        {
            var adapters = (_useB = !_useB) ? _adaptersB : _adaptersA;
            var nodes = _nodes;
            for (var i = 0; i < nodes.Length; i++)
            {
                nodes[i].NodesAdapter = adapters[i];
            }
            return nodes.Length;
        }

        private sealed class NoConnectionPoolFactory : IConnectionPoolFactory
        {
            public IConnectionPool Create(IConnectionInitializer connectionInitializer, string? bucketName) => null!;
        }
    }
}
