using System;
using System.Collections.Generic;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;
using Couchbase.UnitTests.Utils;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.Configuration.Server
{
    public class NodeAdapterTests
    {
        [Fact]
        public void When_NetworkResolution_External_Services_Are_True()
        {
            var config = ResourceHelper.ReadResource(@"Documents\Configs\private-link.json",
                InternalSerializationContext.Default.BucketConfig);
            config.ApplyNetwork(NetworkResolution.External);

            var nodes = config.GetNodes();
            Assert.True(nodes[0].IsQueryNode);
            Assert.True(nodes[0].IsKvNode);
            Assert.True(nodes[0].IsSearchNode);
            Assert.True(nodes[1].IsQueryNode);
            Assert.True(nodes[1].IsKvNode);
            Assert.True(nodes[1].IsSearchNode);
            Assert.True(nodes[2].IsQueryNode);
            Assert.True(nodes[2].IsKvNode);
            Assert.True(nodes[2].IsSearchNode);
        }

        [Fact]
        public void Test_Config_Has_Query_But_HasQuery_Is_True()
        {
            var config = ResourceHelper.ReadResource("config-no-query-for-some-reason.json",
                InternalSerializationContext.Default.BucketConfig);

            var nodeAdapters = config.GetNodes();
            Assert.NotNull(nodeAdapters);
            Assert.True(nodeAdapters[2].IsQueryNode);
        }

        [Fact]
        public void Test_GlobalConfigWithAltAddresses()
        {
            var config = ResourceHelper.ReadResource("global-config-with-alt-addresses.json",
                InternalSerializationContext.Default.ClusterConfig);
            config.ApplyNetwork(NetworkResolution.External);

            var nodeAdapters = config.GetNodes();
            Assert.NotNull(nodeAdapters);
        }

        [Fact]
        public void IsAnalyticsNode_Is_True_When_Port_Is_Provided()
        {
            var node = new Node();
            var nodeExt = new NodesExt
            {
                Hostname = "localhost",
                Services = {Cbas = 8095}
            };

            var bucketConfig = new BucketConfig();
            var adapter = new NodeAdapter(node, nodeExt, bucketConfig, NodeAdapterKv.Default);

            Assert.Equal(8095, adapter.Analytics);
            Assert.True(adapter.IsAnalyticsNode);
        }

        [Fact]
        public void IsAnalyticsNodeSsl_Is_True_When_Port_Is_Provided()
        {
            var node = new Node();
            var nodeExt = new NodesExt
            {
                Hostname = "localhost",
                Services = {CbasSsl = 18095}
            };

            var bucketConfig = new BucketConfig();
            var adapter = new NodeAdapter(node, nodeExt, bucketConfig, NodeAdapterKv.Default);

            Assert.Equal(18095, adapter.AnalyticsSsl);
            Assert.True(adapter.IsAnalyticsNode);
        }

        [Fact]
        public void When_IPv6_NodeAdapter_Does_Not_Fail()
        {
            //arrange
            var serverConfig = ResourceHelper.ReadResource("config-with-ipv6.json",
                InternalSerializationContext.Default.BucketConfig);
            var bucketConfig = new BucketConfig();

            //act
            var adapter = new NodeAdapter(serverConfig.Nodes[0], serverConfig.NodesExt[0], bucketConfig, NodeAdapterKv.Default);

            //assert
            Assert.NotNull(adapter);
        }

        // The parser replaces $HOST with the origin host before an adapter exists, so the adapter keeps the text.
        [Theory]
        [InlineData("$HOST", "$HOST")]
        [InlineData("$HOST:8091", "$HOST")]
        [InlineData("192.168.1.1", "192.168.1.1")]
        [InlineData("192.168.1.1:8091", "192.168.1.1")]
        [InlineData("cb1.somewhere.org", "cb1.somewhere.org")]
        [InlineData("cb1.somewhere.org:8091", "cb1.somewhere.org")]
        [InlineData("::1", "::1")]
        [InlineData("[::1]", "[::1]")]
        [InlineData("[::1]:8091", "[::1]")]
        [InlineData("fd63:6f75:6368:2068", "fd63:6f75:6368:2068")]
        [InlineData("[fd63:6f75:6368:2068]", "[fd63:6f75:6368:2068]")]
        [InlineData("[fd63:6f75:6368:2068]:8091", "[fd63:6f75:6368:2068]")]
        [InlineData("fd63:6f75:6368:2068:1471:75ff:fe25:a8be", "fd63:6f75:6368:2068:1471:75ff:fe25:a8be")]
        [InlineData("[fd63:6f75:6368:2068:1471:75ff:fe25:a8be]", "[fd63:6f75:6368:2068:1471:75ff:fe25:a8be]")]
        [InlineData("[fd63:6f75:6368:2068:1471:75ff:fe25:a8be]:8091", "[fd63:6f75:6368:2068:1471:75ff:fe25:a8be]")]
        public void When_NodeExt_Hostname_Is_Null_NodeAdapter_Can_Parse_Hostname_and_Port_From_Node(string hostname, string expectedHostname)
        {
            var node = new Node
            {
                Hostname = hostname
            };
            var nodeExt = new NodesExt();
            var bucketConfig = new BucketConfig();

            var adapter = new NodeAdapter(node, nodeExt, bucketConfig, NodeAdapterKv.Default);
            Assert.Equal(expectedHostname, adapter.Hostname);
        }

        [Fact]
        public void When_Node_is_null_Kv_service_should_Not_be_disabled()
        {
            const string expected = "localhost";
            var nodeExt = new NodesExt
            {
                Hostname = expected,
                Services = new Couchbase.Core.Configuration.Server.Services
                {
                    Kv = 11210 // nodeEXt has KV port, but node is null
                }
            };

            var adapter = new NodeAdapter(null, nodeExt, new BucketConfig(), NodeAdapterKv.Keep);
            Assert.Equal(expected, adapter.Hostname);

            Assert.True(adapter.IsKvNode);
        }

        // NCBC-4446. The network mapping log has a constant template, and tags each host name as system data.
        [Theory]
        [InlineData(NetworkResolution.External, "using alternate mapping <sd>internal</sd> to <sd>external</sd>")]
        [InlineData(NetworkResolution.Default, "using default <sd>internal</sd>")]
        public void LogNetworkMapping_TagsHostsAsSystemData(string networkResolution, string expected)
        {
            var nodeExt = new NodesExt
            {
                Hostname = "internal",
                Services = new Couchbase.Core.Configuration.Server.Services { Mgmt = 8091, Kv = 11210 },
                AlternateAddresses = new Dictionary<string, ExternalAddressesConfig>
                {
                    ["external"] = new() { Hostname = "external" }
                }
            };
            var bucketConfig = new BucketConfig { Name = "default", NodesExt = [nodeExt] };
            bucketConfig.ApplyNetwork(networkResolution);
            var adapter = new NodeAdapter(new Node { Hostname = "internal:8091" }, nodeExt, bucketConfig, NodeAdapterKv.Default);
            var logger = new ListLogger();

            adapter.LogNetworkMapping(logger, new Redactor(RedactionLevel.Full));

            var entry = Assert.Single(logger.Entries);
            Assert.Contains(expected, entry.Message);
            Assert.StartsWith("NetworkResolution [{networkResolution}]", entry.Template);
        }

        private sealed class ListLogger : ILogger
        {
            public List<(string Message, string Template)> Entries { get; } = new();

            public bool IsEnabled(LogLevel logLevel) => true;

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
            {
                var template = state is IReadOnlyList<KeyValuePair<string, object>> values && values.Count > 0
                    ? values[values.Count - 1].Value as string
                    : null;
                Entries.Add((formatter(state, exception), template));
            }
        }

        // A published config is shared, so the adapter drops KV for the bucket in its own view only.
        [Fact]
        public void BucketEntryWithNoNode_AdapterHasNoKv_AndTheEntryIsUnchanged()
        {
            var services = new Couchbase.Core.Configuration.Server.Services { Mgmt = 8091, Kv = 11210, KvSsl = 11207 };
            var nodeExt = new NodesExt { Hostname = "localhost", Services = services };
            var bucketConfig = new BucketConfig { Name = "default", NodesExt = [nodeExt] };

            var adapter = new NodeAdapter(null, nodeExt, bucketConfig, NodeAdapterKv.Default);

            Assert.False(adapter.IsKvNode);
            Assert.Equal(0, adapter.KeyValue);
            Assert.Equal(0, adapter.KeyValueSsl);
            Assert.Same(services, nodeExt.Services);
            Assert.Equal(11210, nodeExt.Services.Kv);
            Assert.Equal(11207, nodeExt.Services.KvSsl);
        }

        [Fact]
        public void BucketEntryWithNoNode_ClusterAdapterKeepsKv()
        {
            var nodeExt = new NodesExt
            {
                Hostname = "localhost",
                Services = new Couchbase.Core.Configuration.Server.Services { Mgmt = 8091, Kv = 11210, KvSsl = 11207 }
            };
            var bucketConfig = new BucketConfig { Name = "default", NodesExt = [nodeExt] };

            var adapter = new NodeAdapter(null, nodeExt, bucketConfig, NodeAdapterKv.Keep);

            Assert.True(adapter.IsKvNode);
            Assert.Equal(11210, adapter.KeyValue);
            Assert.Equal(11207, adapter.KeyValueSsl);
        }

        [Theory]
        [InlineData(NetworkResolution.External, "external")]
        [InlineData(NetworkResolution.Default, "default")]
        public void When_NodeExt_Has_Alternate_Network_Configured_Use_External_Hostname(string networkType, string expected)
        {
            var node = new Node();
            var nodeExt = new NodesExt
            {
                Hostname = "default",
                AlternateAddresses = new Dictionary<string, ExternalAddressesConfig>
                {
                    {
                        "external", new ExternalAddressesConfig
                        {
                            Hostname = "external"
                        }
                    }
                }
            };

            var bucketConfig = new BucketConfig();
            bucketConfig.ApplyNetwork(networkType);

            var adapter = new NodeAdapter(node, nodeExt, bucketConfig, NodeAdapterKv.Default);

            Assert.Equal(expected, adapter.Hostname);
        }

        [Theory]
        [InlineData(NetworkResolution.External, "external")]
        [InlineData(NetworkResolution.Default, "default")]
        public void When_NodeExt_Has_Alternate_Network_With_Ports_Configured_Use_External_Ports(string networkType, string expected)
        {
            var defaultServices = new Couchbase.Core.Configuration.Server.Services
            {
                Cbas = 1,
                CbasSsl = 2,
                Capi = 3,
                CapiSsl = 4,
                Fts = 5,
                FtsSsl = 6,
                Kv = 1,
                KvSsl = 2,
                N1Ql = 9,
                N1QlSsl = 10
            };
            var externalServices = new Couchbase.Core.Configuration.Server.Services
            {
                Cbas = 10,
                CbasSsl = 20,
                Capi = 30,
                CapiSsl = 40,
                Fts = 50,
                FtsSsl = 60,
                Kv = 10,
                KvSsl = 20,
                N1Ql = 90,
                N1QlSsl = 100
            };

            var node = new Node();
            var nodeExt = new NodesExt
            {
                Hostname = "default",
                Services = defaultServices,
                AlternateAddresses = new Dictionary<string, ExternalAddressesConfig>
                {
                    {
                        "external", new ExternalAddressesConfig
                        {
                            Hostname = "external",
                            Ports = externalServices
                        }
                    }
                }
            };

            var bucketConfig = new BucketConfig();
            bucketConfig.ApplyNetwork(networkType);

            var adapter = new NodeAdapter(node, nodeExt, bucketConfig, NodeAdapterKv.Default);
            VerifyServices(expected == "external" ? externalServices : defaultServices, adapter);
        }

        [Fact]
        public void TryCreate_External_NodeWithNoAlternateAddress_GivesNoAdapter()
        {
            var nodeExt = new NodesExt { Hostname = "node-1", Services = { Kv = 11210, Mgmt = 8091 } };
            var bucketConfig = new BucketConfig();
            bucketConfig.ApplyNetwork(NetworkResolution.External);

            Assert.False(NodeAdapter.TryCreate(new Node(), nodeExt, bucketConfig, NodeAdapterKv.Default,
                out var adapter));
            Assert.Null(adapter);
        }

        [Fact]
        public void Constructor_NodeWithNoAddressOnTheNetwork_Throws()
        {
            var nodeExt = new NodesExt
            {
                Hostname = "node-1",
                Services = { Kv = 11210, Mgmt = 8091 },
                AlternateAddresses = new Dictionary<string, ExternalAddressesConfig>
                {
                    ["other"] = new() { Hostname = "203.0.113.1" }
                }
            };
            var bucketConfig = new BucketConfig();
            bucketConfig.ApplyNetwork(NetworkResolution.External);

            Assert.Throws<ArgumentException>(() => new NodeAdapter(new Node(), nodeExt, bucketConfig, NodeAdapterKv.Default));
        }

        [Fact]
        public void External_AlternateAddressWithNoPorts_UsesTheDefaultPorts()
        {
            var nodeExt = new NodesExt
            {
                Hostname = "node-0",
                Services = { Kv = 11210, KvSsl = 11207, Mgmt = 8091, N1Ql = 8093 },
                AlternateAddresses = new Dictionary<string, ExternalAddressesConfig>
                {
                    [NetworkResolution.External] = new() { Hostname = "203.0.113.10" }
                }
            };
            var bucketConfig = new BucketConfig();
            bucketConfig.ApplyNetwork(NetworkResolution.External);

            var adapter = new NodeAdapter(new Node(), nodeExt, bucketConfig, NodeAdapterKv.Default);

            Assert.Equal("203.0.113.10", adapter.Hostname);
            Assert.Equal("203.0.113.10", adapter.AlternateHostname);
            Assert.Equal(11210, adapter.KeyValue);
            Assert.Equal(11207, adapter.KeyValueSsl);
            Assert.Equal(8093, adapter.N1Ql);
        }

        [Fact]
        public void CustomNetwork_UsesTheAlternateAddressOfThatNetwork()
        {
            var nodeExt = new NodesExt
            {
                Hostname = "node-0",
                Services = { Kv = 11210, Mgmt = 8091 },
                AlternateAddresses = new Dictionary<string, ExternalAddressesConfig>
                {
                    [NetworkResolution.External] = new() { Hostname = "203.0.113.10" },
                    ["dmz"] = new() { Hostname = "198.51.100.10", Ports = new Couchbase.Core.Configuration.Server.Services { Kv = 32210 } }
                }
            };
            var bucketConfig = new BucketConfig();
            bucketConfig.ApplyNetwork("dmz");

            var adapter = new NodeAdapter(new Node(), nodeExt, bucketConfig, NodeAdapterKv.Default);

            Assert.Equal("198.51.100.10", adapter.Hostname);
            Assert.Equal(32210, adapter.KeyValue);
            Assert.Equal("node-0", adapter.CanonicalHostname);
        }

        private void VerifyServices(Couchbase.Core.Configuration.Server.Services services, NodeAdapter adapter)
        {
            Assert.Equal(services.Cbas, adapter.Analytics);
            Assert.Equal(services.CbasSsl, adapter.AnalyticsSsl);
            Assert.Equal(services.Capi, adapter.Views);
            Assert.Equal(services.CapiSsl, adapter.ViewsSsl);
            Assert.Equal(services.Fts, adapter.Fts);
            Assert.Equal(services.FtsSsl, adapter.FtsSsl);
            Assert.Equal(services.Kv, adapter.KeyValue);
            Assert.Equal(services.KvSsl, adapter.KeyValueSsl);
            Assert.Equal(services.N1Ql, adapter.N1Ql);
            Assert.Equal(services.N1QlSsl, adapter.N1QlSsl);
        }
    }
}
