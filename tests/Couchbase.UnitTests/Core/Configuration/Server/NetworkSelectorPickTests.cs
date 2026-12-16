using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

#nullable enable

namespace Couchbase.UnitTests.Core.Configuration.Server;

public class NetworkSelectorPickTests
{
    private const string Custom = "custom";
    private const string PrivateEndpoint = "private-endpoint.example.com";

    #region Pick

    [Fact]
    public void Pick_SeedEqualsDefaultAddress_GivesDefault()
    {
        var config = CreateConfig(
            Node("node-0.example.com", External("203.0.113.10")),
            Node("node-1.example.com", External("203.0.113.11")));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("couchbase://node-1.example.com"), false,
            out var seedMatched);

        Assert.Equal(NetworkResolution.Default, picked);
        Assert.True(seedMatched);
    }

    [Fact]
    public void Pick_SeedEqualsExternalAddress_GivesExternal()
    {
        var config = CreateConfig(
            Node("node-0.example.com", External("203.0.113.10")),
            Node("node-1.example.com", External("203.0.113.11")));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("couchbase://203.0.113.11"), false,
            out var seedMatched);

        Assert.Equal(NetworkResolution.External, picked);
        Assert.True(seedMatched);
    }

    [Fact]
    public void Pick_NoMatchWithExternalAddresses_GivesExternal()
    {
        var config = CreateConfig(
            Node("node-0.example.com", External("203.0.113.10")),
            Node("node-1.example.com", External("203.0.113.11")));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("couchbase://lb.example.com"), false,
            out var seedMatched);

        Assert.Equal(NetworkResolution.External, picked);
        Assert.False(seedMatched);
    }

    [Fact]
    public void Pick_NoMatchAndNoExternalAddress_GivesDefault()
    {
        var config = CreateConfig(Node("node-0.example.com"), Node("node-1.example.com"));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("couchbase://lb.example.com"), false,
            out var seedMatched);

        Assert.Equal(NetworkResolution.Default, picked);
        Assert.False(seedMatched);
    }

    [Fact]
    public void Pick_NoMatchAndOnlyLaterNodeHasExternalAddress_GivesExternal()
    {
        var config = CreateConfig(
            Node("node-0.example.com"),
            Node("node-1.example.com", External("203.0.113.11")));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("couchbase://lb.example.com"), false);

        Assert.Equal(NetworkResolution.External, picked);
    }

    [Fact]
    public void Pick_ExplicitExternalAndOnlyLaterNodeHasIt_GivesExternal()
    {
        var config = CreateConfig(
            Node("node-0.example.com"),
            Node("node-1.example.com", External("203.0.113.11")));

        var picked = NetworkSelector.Pick(config, NetworkResolution.External, [], false);

        Assert.Equal(NetworkResolution.External, picked);
    }

    [Fact]
    public void Pick_ExplicitNetworkThatNoNodeHas_GivesNull()
    {
        var config = CreateConfig(
            Node("node-0.example.com", External("203.0.113.10")),
            Node("node-1.example.com"));

        Assert.Null(NetworkSelector.Pick(config, Custom, [], false));
    }

    [Fact]
    public void Pick_ExplicitDefault_GivesDefault()
    {
        var config = CreateConfig(Node("node-0.example.com", External("203.0.113.10")));

        Assert.Equal(NetworkResolution.Default,
            NetworkSelector.Pick(config, NetworkResolution.Default, Seeds("couchbase://203.0.113.10"), false));
    }

    [Fact]
    public void Pick_ExplicitCustomNetworkThatANodeHas_GivesIt()
    {
        var config = CreateConfig(
            Node("node-0.example.com"),
            Node("node-1.example.com", (Custom, Alternate("custom-1.example.com"))));

        Assert.Equal(Custom, NetworkSelector.Pick(config, Custom, [], false));
    }

    [Fact]
    public void Pick_AutoSeedEqualsCustomNetworkAddress_GivesCustom()
    {
        var config = CreateConfig(
            Node("node-0.example.com", External("203.0.113.10"), (Custom, Alternate("custom-0.example.com"))));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("couchbase://custom-0.example.com"),
            false, out var seedMatched);

        Assert.Equal(Custom, picked);
        Assert.True(seedMatched);
    }

    [Theory]
    [InlineData(NetworkResolution.Auto)]
    [InlineData(NetworkResolution.External)]
    [InlineData(NetworkResolution.Default)]
    public void Pick_EmptyNodesExt_DoesNotThrow(string requested)
    {
        var config = new BucketConfig { NodesExt = [] };

        var picked = NetworkSelector.Pick(config, requested, Seeds("couchbase://node-0.example.com"), false);

        Assert.Equal(requested == NetworkResolution.External ? null : NetworkResolution.Default, picked);
    }

    [Theory]
    [InlineData(NetworkResolution.Auto)]
    [InlineData(NetworkResolution.External)]
    [InlineData(NetworkResolution.Default)]
    public void Pick_NullNodesExt_DoesNotThrow(string requested)
    {
        var config = new BucketConfig { NodesExt = null };

        var picked = NetworkSelector.Pick(config, requested, Seeds("couchbase://node-0.example.com"), false);

        Assert.Equal(requested == NetworkResolution.External ? null : NetworkResolution.Default, picked);
    }

    [Fact]
    public void Pick_HostWithAnotherLetterCase_Matches()
    {
        // With no match the fallback gives external, so default proves the match.
        var config = CreateConfig(Node("node-0.example.com", External("203.0.113.10")));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("couchbase://NODE-0.Example.COM"),
            false, out var seedMatched);

        Assert.Equal(NetworkResolution.Default, picked);
        Assert.True(seedMatched);
    }

    [Fact]
    public void Pick_SeedWithKvPortOfAlternateAddress_GivesThatNetwork()
    {
        // The seed host is the default host of node 0 and the custom host of node 1. Only the port tells
        // them apart. With no external address the fallback gives default, so custom proves the match.
        var config = CreateConfig(
            Node("shared.example.com", (Custom, Alternate("203.0.113.10", kv: 31000))),
            Node("node-1.example.com", (Custom, Alternate("shared.example.com", kv: 31001))));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("couchbase://shared.example.com:31001"),
            false, out var seedMatched);

        Assert.Equal(Custom, picked);
        Assert.True(seedMatched);
    }

    [Fact]
    public void Pick_SeedWithKvPortOfNoAddress_DoesNotMatch()
    {
        var config = CreateConfig(Node("node-0.example.com"));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("couchbase://node-0.example.com:8091"),
            false, out var seedMatched);

        Assert.Equal(NetworkResolution.Default, picked);
        Assert.False(seedMatched);
    }

    [Fact]
    public void Pick_SeedPortZero_DoesNotMatchMissingConfigPort()
    {
        var node = Node("node-0.example.com", External("203.0.113.10"));
        node.Services = new Services { KvSsl = 11207, MgmtSsl = 18091 };
        var config = CreateConfig(node);

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto,
            [new NetworkSeed("node-0.example.com", 0, null)], false, out var seedMatched);

        Assert.Equal(NetworkResolution.External, picked);
        Assert.False(seedMatched);
    }

    [Fact]
    public void Pick_HttpSeedWithManagerPort_MatchesOnManagerPort()
    {
        // Default with external addresses on every node proves the match, as the fallback gives external.
        var config = CreateConfig(
            Node("node-0.example.com", External("203.0.113.10")),
            Node("node-1.example.com", External("203.0.113.11")));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("http://node-1.example.com:8091"),
            false, out var seedMatched);

        Assert.Equal(NetworkResolution.Default, picked);
        Assert.True(seedMatched);
    }

    [Fact]
    public void Pick_HttpSeedWithKvPort_DoesNotMatch()
    {
        var config = CreateConfig(Node("node-0.example.com", External("203.0.113.10")));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("http://node-0.example.com:11210"),
            false, out var seedMatched);

        Assert.Equal(NetworkResolution.External, picked);
        Assert.False(seedMatched);
    }

    [Theory]
    [InlineData("couchbase://[fd63:6f75:6368:2068:1471:75ff:fe25:a8be]")]
    [InlineData("couchbase://[FD63:6F75:6368:2068:1471:75FF:FE25:A8BE]:11210")]
    public void Pick_Ipv6Seed_MatchesBareConfigHost(string connectionString)
    {
        // The connection string keeps the brackets and the config host has none.
        var config = CreateConfig(Node("fd63:6f75:6368:2068:1471:75ff:fe25:a8be", External("203.0.113.10")));

        var seeds = Seeds(connectionString);
        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, seeds, false, out var seedMatched);

        Assert.Equal(NetworkResolution.Default, picked);
        Assert.True(seedMatched);
        Assert.DoesNotContain("[", seeds[0].Host);
    }

    [Fact]
    public void Pick_Ipv6ConfigHostInBrackets_Matches()
    {
        var config = CreateConfig(Node("[fd63::1]", External("203.0.113.10")));

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds("couchbase://[fd63::1]"), false,
            out var seedMatched);

        Assert.Equal(NetworkResolution.Default, picked);
        Assert.True(seedMatched);
    }

    [Fact]
    public void Pick_TlsSeed_ComparesTlsPorts()
    {
        // The seed port is the plain KV port, which only matches without TLS.
        var config = CreateConfig(Node("node-0.example.com", External("203.0.113.10")));
        var seeds = Seeds("couchbase://node-0.example.com:11210");

        Assert.Equal(NetworkResolution.Default, NetworkSelector.Pick(config, NetworkResolution.Auto, seeds, false));
        Assert.Equal(NetworkResolution.External, NetworkSelector.Pick(config, NetworkResolution.Auto, seeds, true));
    }

    #endregion

    #region Seeds

    [Fact]
    public void FromConnectionString_NoPort_GetsDefaultPortsForTlsMode()
    {
        var plain = Seeds("couchbase://node-0.example.com", false)[0];
        var tls = Seeds("couchbases://node-0.example.com", true)[0];

        Assert.Equal((11210, 8091), (plain.KvPort, plain.ManagerPort));
        Assert.Equal((11207, 18091), (tls.KvPort, tls.ManagerPort));
    }

    [Fact]
    public void FromConnectionString_Port_IsKvPortOrManagerPortWithHttp()
    {
        var couchbase = Seeds("couchbase://node-0.example.com:12000")[0];
        var http = Seeds("http://node-0.example.com:9000")[0];

        Assert.Equal((12000, (int?)null), (couchbase.KvPort, couchbase.ManagerPort));
        Assert.Equal(((int?)null, 9000), (http.KvPort, http.ManagerPort));
    }

    [Fact]
    public void FromConnectionString_Null_GivesNoSeeds()
    {
        Assert.Empty(NetworkSeed.FromConnectionString(null, false));
    }

    #endregion

    #region Capella shapes

    [Fact]
    public void Pick_CapellaPublic_GivesDefault()
    {
        var config = CreateConfig(
            Node("node-0.example.com"),
            Node("node-1.example.com"),
            Node("node-2.example.com"));

        var seeds = Seeds("couchbases://node-0.example.com,node-1.example.com,node-2.example.com", true);
        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, seeds, true, out var seedMatched);

        Assert.Equal(NetworkResolution.Default, picked);
        Assert.True(seedMatched);
    }

    [Fact]
    public void Pick_CapellaPrivateLink_MatchesExternalOnManagerPort()
    {
        var config = CreatePrivateLinkConfig(withManagerPorts: true);

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds($"couchbases://{PrivateEndpoint}", true),
            true, out var seedMatched);

        Assert.Equal(NetworkResolution.External, picked);
        Assert.True(seedMatched);
    }

    [Fact]
    public void Pick_CapellaPrivateLinkWithNoManagerPorts_GivesExternalThroughFallback()
    {
        var config = CreatePrivateLinkConfig(withManagerPorts: false);

        var picked = NetworkSelector.Pick(config, NetworkResolution.Auto, Seeds($"couchbases://{PrivateEndpoint}", true),
            true, out var seedMatched);

        Assert.Equal(NetworkResolution.External, picked);
        Assert.False(seedMatched);
    }

    private static ClusterConfig CreatePrivateLinkConfig(bool withManagerPorts)
    {
        var kvPorts = new[] { 11210, 11209, 11208 };
        return CreateConfig(kvPorts.Select((kvPort, i) => Node($"node-{i}.example.com",
            (NetworkResolution.External, new ExternalAddressesConfig
            {
                Hostname = PrivateEndpoint,
                Ports = new Services { KvSsl = kvPort, MgmtSsl = withManagerPorts ? 18091 : 0 }
            }))).ToArray());
    }

    #endregion

    #region Select

    [Fact]
    public void Select_AutoNoPick_StoresPick()
    {
        var selector = CreateSelector(NetworkResolution.Auto, "couchbase://203.0.113.10");
        var config = CreateConfig(Node("node-0.example.com", External("203.0.113.10")));

        Assert.Null(selector.Selected);
        Assert.Equal(NetworkResolution.External, selector.Select(config));
        Assert.Equal(NetworkResolution.External, selector.Selected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Select_BlankRequested_CountsAsAuto(string? requested)
    {
        var selector = CreateSelector(requested, "couchbase://203.0.113.10");
        var config = CreateConfig(Node("node-0.example.com", External("203.0.113.10")));

        Assert.Equal(NetworkResolution.External, selector.Select(config));
    }

    [Fact]
    public void Select_DefaultNoPick_StoresDefault()
    {
        var selector = CreateSelector(NetworkResolution.Default, "couchbase://203.0.113.10");
        var config = CreateConfig(Node("node-0.example.com", External("203.0.113.10")));

        Assert.Equal(NetworkResolution.Default, selector.Select(config));
        Assert.Equal(NetworkResolution.Default, selector.Selected);
    }

    [Fact]
    public void Select_ExplicitNoPickAndNoNodeHasIt_GivesDefaultAndStoresNothing()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com", logger);

        Assert.Equal(NetworkResolution.Default, selector.Select(CreateConfig(Node("node-0.example.com"))));
        Assert.Null(selector.Selected);
        Assert.Equal(1, logger.Count(LogLevel.Warning));
    }

    [Fact]
    public void Select_ExplicitNoPickAndANodeHasIt_StoresIt()
    {
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com");
        var config = CreateConfig(Node("node-0.example.com"), Node("node-1.example.com", External("203.0.113.11")));

        Assert.Equal(NetworkResolution.External, selector.Select(config));
        Assert.Equal(NetworkResolution.External, selector.Selected);
    }

    [Fact]
    public void Select_PickIsDefault_GivesDefaultForAnyConfig()
    {
        var selector = CreateSelector(NetworkResolution.Auto, "couchbase://node-0.example.com");
        Assert.Equal(NetworkResolution.Default, selector.Select(CreateConfig(Node("node-0.example.com"))));

        var withExternal = CreateConfig(
            Node("node-0.example.com", External("203.0.113.10")),
            Node("node-1.example.com", External("203.0.113.11")));

        Assert.Equal(NetworkResolution.Default, selector.Select(withExternal));
        Assert.Equal(NetworkResolution.Default, selector.Selected);
    }

    [Fact]
    public void Select_PickIsExternalAndSomeNodesHaveIt_GivesExternalAndLogsMissingNodes()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com", logger);
        selector.Select(CreateConfig(Node("node-0.example.com", External("203.0.113.10"))));

        // A newer revision: a config at the revision the selector has seen logs nothing.
        var config = CreateConfig(2,
            Node("node-0.example.com", External("203.0.113.10")),
            Node("node-1.example.com"),
            Node("node-2.example.com"));

        Assert.Equal(NetworkResolution.External, selector.Select(config));
        var error = Assert.Single(logger.Messages(LogLevel.Error));
        Assert.Contains("node-1.example.com, node-2.example.com", error);
        Assert.DoesNotContain("node-0.example.com", error);
    }

    [Fact]
    public void Select_PickIsExternalAndNoNodeHasIt_GivesNull()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com", logger);
        selector.Select(CreateConfig(Node("node-0.example.com", External("203.0.113.10"))));

        Assert.Null(selector.Select(CreateConfig(2, Node("node-0.example.com"))));
        Assert.Equal(NetworkResolution.External, selector.Selected);
        Assert.Equal(1, logger.Count(LogLevel.Error));
    }

    [Fact]
    public void Select_ExplicitNetworkAppearsThenDisappears()
    {
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com");

        Assert.Equal(NetworkResolution.Default, selector.Select(CreateConfig(1, Node("node-0.example.com"))));
        Assert.Null(selector.Selected);

        Assert.Equal(NetworkResolution.External,
            selector.Select(CreateConfig(2, Node("node-0.example.com", External("203.0.113.10")))));
        Assert.Equal(NetworkResolution.External, selector.Selected);

        Assert.Null(selector.Select(CreateConfig(3, Node("node-0.example.com"))));
        Assert.Equal(NetworkResolution.External, selector.Selected);
    }

    [Fact]
    public void Select_AutoPicksDefault_LaterExternalAddressesStillGiveDefault()
    {
        var selector = CreateSelector(NetworkResolution.Auto, "couchbase://lb.example.com");

        Assert.Equal(NetworkResolution.Default, selector.Select(CreateConfig(1, Node("node-0.example.com"))));
        Assert.Equal(NetworkResolution.Default,
            selector.Select(CreateConfig(2, Node("node-0.example.com", External("203.0.113.10")))));
        Assert.Equal(NetworkResolution.Default, selector.Selected);
    }

    [Fact]
    public void Select_AutoPicksExternal_ThenPartialThenNone()
    {
        var selector = CreateSelector(NetworkResolution.Auto, "couchbase://203.0.113.10");

        Assert.Equal(NetworkResolution.External, selector.Select(CreateConfig(1,
            Node("node-0.example.com", External("203.0.113.10")),
            Node("node-1.example.com", External("203.0.113.11")))));

        Assert.Equal(NetworkResolution.External, selector.Select(CreateConfig(2,
            Node("node-0.example.com", External("203.0.113.10")),
            Node("node-1.example.com"))));

        Assert.Null(selector.Select(CreateConfig(3,
            Node("node-0.example.com"),
            Node("node-1.example.com"))));
        Assert.Equal(NetworkResolution.External, selector.Selected);
    }

    [Fact]
    public void Select_ReadsConnectionStringAtPickTime()
    {
        var options = new ClusterOptions { ConnectionString = "couchbase://dns-srv.example.com" };
        var selector = new NetworkSelector(options, new CountingLogger(), new Redactor(RedactionLevel.None));

        options.ConnectionString = "couchbase://node-0.example.com";

        Assert.Equal(NetworkResolution.Default,
            selector.Select(CreateConfig(Node("node-0.example.com", External("203.0.113.10")))));
    }

    [Fact]
    public void Select_ParallelFirstCalls_StoreOnePick()
    {
        const int threadCount = 8;
        var withExternal = CreateConfig(Node("node-0.example.com", External("203.0.113.10")));
        var withoutExternal = CreateConfig(Node("node-0.example.com"));

        for (var round = 0; round < 50; round++)
        {
            // The seed matches the external address of one config and nothing in the other, which has no
            // external address, so the first picks external and the second picks default.
            var selector = CreateSelector(NetworkResolution.Auto, "couchbase://203.0.113.10");
            var configs = new ClusterConfig[threadCount];
            var results = new string?[threadCount];
            using var gate = new ManualResetEventSlim(false);
            var released = 0;
            var threads = new Thread[threadCount];
            for (var i = 0; i < threadCount; i++)
            {
                var index = i;
                configs[i] = i % 2 == 0 ? withExternal : withoutExternal;
                threads[i] = new Thread(() =>
                {
                    if (gate.Wait(TimeSpan.FromSeconds(30)))
                    {
                        Interlocked.Increment(ref released);
                        results[index] = selector.Select(configs[index]);
                    }
                });
                threads[i].Start();
            }

            gate.Set();
            foreach (var thread in threads)
            {
                Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "A selector thread did not finish.");
            }

            Assert.Equal(threadCount, released);

            var selected = selector.Selected;
            Assert.Contains(selected, new[] { NetworkResolution.Default, NetworkResolution.External });
            for (var i = 0; i < threadCount; i++)
            {
                var hasSelected = configs[i].NodesExt.Any(node =>
                    NodeNetworkAddress.TryResolve(node, selected!, out _, out _));
                Assert.Equal(hasSelected ? selected : null, results[i]);
            }
        }
    }

    #endregion

    #region SelectAgain

    [Fact]
    public void SelectAgain_ExternalPickedAndNewSeedsMatchADefaultAddress_PicksDefault()
    {
        var options = new ClusterOptions { ConnectionString = "couchbase://203.0.113.10" };
        var selector = new NetworkSelector(options, new CountingLogger(), new Redactor(RedactionLevel.None));
        var config = CreateConfig(Node("node-0.example.com", External("203.0.113.10")));
        Assert.Equal(NetworkResolution.External, selector.Select(config));

        options.ConnectionString = "couchbase://node-0.example.com";

        Assert.Equal(NetworkResolution.Default,
            selector.SelectAgain(CreateConfig(Node("node-0.example.com", External("203.0.113.10")))));
        Assert.Equal(NetworkResolution.Default, selector.Selected);
    }

    [Fact]
    public void SelectAgain_DefaultPickedAndNewSeedsMatchAnExternalAddress_PicksExternal()
    {
        var options = new ClusterOptions { ConnectionString = "couchbase://node-0.example.com" };
        var logger = new CountingLogger();
        var selector = new NetworkSelector(options, logger, new Redactor(RedactionLevel.None));
        Assert.Equal(NetworkResolution.Default,
            selector.Select(CreateConfig(Node("node-0.example.com", External("203.0.113.10")))));

        options.ConnectionString = "couchbase://203.0.113.10";

        Assert.Equal(NetworkResolution.External,
            selector.SelectAgain(CreateConfig(Node("node-0.example.com", External("203.0.113.10")))));
        Assert.Equal(NetworkResolution.External, selector.Selected);
        var info = logger.Messages(LogLevel.Information).Last();
        Assert.Contains("Using the cluster's \"external\" addresses", info);
        Assert.Contains("in place of \"default\"", info);
    }

    [Fact]
    public void SelectAgain_SamePick_KeepsIt()
    {
        var selector = CreateSelector(NetworkResolution.Auto, "couchbase://203.0.113.10");
        var config = CreateConfig(Node("node-0.example.com", External("203.0.113.10")));
        Assert.Equal(NetworkResolution.External, selector.Select(config));

        Assert.Equal(NetworkResolution.External,
            selector.SelectAgain(CreateConfig(2, Node("node-0.example.com", External("203.0.113.10")))));
        Assert.Equal(NetworkResolution.External, selector.Selected);
    }

    [Fact]
    public void SelectAgain_ExplicitNetworkThatNoNodeHas_GivesDefaultAndStoresNoPick()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com", logger);
        selector.Select(CreateConfig(Node("node-0.example.com", External("203.0.113.10"))));
        Assert.Equal(NetworkResolution.External, selector.Selected);

        Assert.Equal(NetworkResolution.Default, selector.SelectAgain(CreateConfig(Node("node-9.example.com"))));

        Assert.Null(selector.Selected);
        var warning = Assert.Single(logger.Messages(LogLevel.Warning));
        Assert.Contains("in place of \"external\"", warning);
    }

    [Fact]
    public void SelectAgain_ExplicitNetworkThatANodeHas_GivesItAgain()
    {
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com");
        selector.SelectAgain(CreateConfig(Node("node-0.example.com")));
        Assert.Null(selector.Selected);

        Assert.Equal(NetworkResolution.External, selector.SelectAgain(CreateConfig(
            Node("node-0.example.com"), Node("node-1.example.com", External("203.0.113.11")))));
        Assert.Equal(NetworkResolution.External, selector.Selected);
    }

    // The new cluster can have lower config versions, so a version that was logged before logs again.
    [Fact]
    public void SelectAgain_RestartsTheRepeatedLogs()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com", logger);
        selector.Select(CreateConfig(1, Node("node-0.example.com", External("203.0.113.10"))));
        Assert.Null(selector.Select(CreateConfig(5, Node("node-0.example.com"))));
        Assert.Equal(1, logger.Count(LogLevel.Error));

        selector.SelectAgain(CreateConfig(1, Node("node-0.example.com", External("203.0.113.10"))));
        Assert.Null(selector.Select(CreateConfig(5, Node("node-0.example.com"))));

        Assert.Equal(2, logger.Count(LogLevel.Error));
    }

    [Fact]
    public void SelectAgain_RestartsTheMissingNetworkWarning()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(Custom, "couchbase://node-0.example.com", logger);
        selector.Select(CreateConfig(5, Node("node-0.example.com")));
        Assert.Equal(1, logger.Count(LogLevel.Warning));

        selector.SelectAgain(CreateConfig(5, Node("node-0.example.com")));

        Assert.Equal(2, logger.Count(LogLevel.Warning));
    }

    // Select stores a pick only when none is stored, and SelectAgain replaces the pick in one write. So the stored
    // pick is always a value that one of the calls computed.
    [Theory]
    [InlineData(NetworkResolution.Auto)]
    [InlineData(NetworkResolution.External)]
    public void SelectAgain_ParallelWithSelect_StoresAPickThatOneCallComputed(string requested)
    {
        const int threadCount = 8;
        var withExternal = CreateConfig(Node("node-0.example.com", External("203.0.113.10")));
        var withoutExternal = CreateConfig(Node("node-0.example.com"));

        for (var round = 0; round < 50; round++)
        {
            // With auto, Select on the first config picks external and SelectAgain on the second picks default.
            // With external, Select picks external and SelectAgain stores no pick.
            var selector = CreateSelector(requested, "couchbase://203.0.113.10");
            var results = new string?[threadCount];
            using var gate = new ManualResetEventSlim(false);
            var released = 0;
            var threads = new Thread[threadCount];
            for (var i = 0; i < threadCount; i++)
            {
                var index = i;
                threads[i] = new Thread(() =>
                {
                    if (gate.Wait(TimeSpan.FromSeconds(30)))
                    {
                        Interlocked.Increment(ref released);
                        results[index] = index % 2 == 0
                            ? selector.Select(withExternal)
                            : selector.SelectAgain(withoutExternal);
                    }
                });
                threads[i].Start();
            }

            gate.Set();
            foreach (var thread in threads)
            {
                Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "A selector thread did not finish.");
            }

            Assert.Equal(threadCount, released);
            var selected = selector.Selected;
            if (requested == NetworkResolution.Auto)
            {
                // Select cannot replace a stored pick, and SelectAgain always stores one, so its pick stays.
                Assert.Equal(NetworkResolution.Default, selected);
            }
            else
            {
                Assert.Contains(selected, new[] { null, NetworkResolution.External });
            }

            for (var i = 0; i < threadCount; i++)
            {
                if (i % 2 == 1)
                {
                    Assert.Equal(NetworkResolution.Default, results[i]);
                }
                else if (requested == NetworkResolution.Auto)
                {
                    // A Select that reads the pick of SelectAgain maps on it.
                    Assert.Contains(results[i], new[] { NetworkResolution.External, NetworkResolution.Default });
                }
                else
                {
                    Assert.Equal(NetworkResolution.External, results[i]);
                }
            }
        }
    }

    #endregion

    #region Logs

    // RFC 0087 "Network type selection": the selection is logged once, with the network, the setting, the reason
    // and the networks in the config.
    [Fact]
    public void Select_PickIsLoggedOnce()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.Auto, "couchbase://203.0.113.10", logger);

        selector.Select(CreateConfig(1, Node("node-0.example.com", External("203.0.113.10"))));
        selector.Select(CreateConfig(2, Node("node-0.example.com", External("203.0.113.10"))));

        var info = Assert.Single(logger.Messages(LogLevel.Information));
        Assert.Equal(
            "Using the cluster's \"external\" addresses to connect (network=auto): a seed node matched one of them." +
            "  Available: \"default\", \"external\"", info);
    }

    [Theory]
    [InlineData(NetworkResolution.Auto, "couchbase://node-0.example.com", "default",
        "a seed node matched one of them")]
    [InlineData(NetworkResolution.Auto, "couchbase://lb.example.com", "external",
        "no seed node matched any address, so using \"external\" as a node has addresses on it")]
    [InlineData(NetworkResolution.External, "couchbase://node-0.example.com", "external",
        "the network was set in the options")]
    [InlineData(NetworkResolution.Default, "couchbase://203.0.113.10", "default",
        "the network was set in the options")]
    public void Select_PickLine_GivesTheReason(string requested, string connectionString, string picked,
        string reason)
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(requested, connectionString, logger);

        selector.Select(CreateConfig(Node("node-0.example.com", External("203.0.113.10"))));

        var info = Assert.Single(logger.Messages(LogLevel.Information));
        Assert.StartsWith($"Using the cluster's \"{picked}\" addresses to connect (network={requested}): {reason}.",
            info);
    }

    [Fact]
    public void Select_PickLine_NoSeedMatchAndNoAlternate_UsesTheDefault()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.Auto, "couchbase://lb.example.com", logger);

        selector.Select(CreateConfig(Node("node-0.example.com")));

        Assert.Equal(
            "Using the cluster's \"default\" addresses to connect (network=auto): no seed node matched any address, " +
            "so using the default.  Available: \"default\"", Assert.Single(logger.Messages(LogLevel.Information)));
    }

    [Fact]
    public void Available_ListsDefaultThenEachNetworkOnce()
    {
        var config = CreateConfig(
            Node("node-0.example.com", External("203.0.113.10")),
            Node("node-1.example.com", External("203.0.113.11")),
            Node("node-2.example.com", (Custom, Alternate("198.51.100.12"))));

        Assert.Equal($"\"default\", \"external\", \"{Custom}\"", NetworkSelector.Available(config));
    }

    // RFC 0087: a network name that is not in the config is one WARN line, and not one for each config.
    [Fact]
    public void Select_MissingRequestedNetwork_WarnsOnce()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(Custom, "couchbase://node-0.example.com", logger);

        for (ulong rev = 1; rev <= 3; rev++)
        {
            selector.Select(CreateConfig(rev, Node("node-0.example.com", External("203.0.113.10"))));
        }

        var warning = Assert.Single(logger.Messages(LogLevel.Warning));
        Assert.Equal(
            $"Using the cluster's \"default\" addresses to connect (network={Custom}): no addresses named " +
            $"\"{Custom}\" are in the config, so using the default until a config has them." +
            "  Available: \"default\", \"external\"", warning);
        Assert.Empty(logger.Messages(LogLevel.Information));
    }

    [Fact]
    public void Select_IgnoredConfig_LogsErrorOncePerVersion()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com", logger);
        selector.Select(CreateConfig(1, Node("node-0.example.com", External("203.0.113.10"))));

        for (var i = 0; i < 3; i++)
        {
            Assert.Null(selector.Select(CreateConfig(5, Node("node-0.example.com"))));
        }

        Assert.Equal(1, logger.Count(LogLevel.Error));

        selector.Select(CreateConfig(6, Node("node-0.example.com")));
        Assert.Equal(2, logger.Count(LogLevel.Error));
    }

    // NCBC-4459: a node can lack the address for many revisions, as during a rebalance, so the error is logged when
    // the set of such nodes changes and not on each revision.
    [Fact]
    public void Select_NodesWithoutAddress_LogsErrorWhenTheSetChanges()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com", logger);
        var withExternal = Node("node-0.example.com", External("203.0.113.10"));

        for (ulong rev = 5; rev <= 7; rev++)
        {
            selector.Select(CreateConfig(rev, withExternal, Node("node-1.example.com")));
        }

        Assert.Equal(1, logger.Count(LogLevel.Error));

        selector.Select(CreateConfig(8, withExternal, Node("node-1.example.com"), Node("node-2.example.com")));
        Assert.Equal(2, logger.Count(LogLevel.Error));

        // All nodes have the address, then one lacks it again: that is a change.
        selector.Select(CreateConfig(9, withExternal));
        selector.Select(CreateConfig(10, withExternal, Node("node-1.example.com")));
        Assert.Equal(3, logger.Count(LogLevel.Error));
    }

    // NCBC-4459: the parse runs before the SDK drops an older config, so an older config also reaches the selector.
    // An older and a newer config with other sets, arriving in turn, must not log the error each time.
    [Fact]
    public void Select_NodesWithoutAddress_OlderConfigWithAnotherSet_LogsNothing()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com", logger);
        var withExternal = Node("node-0.example.com", External("203.0.113.10"));
        var setA = new[] { withExternal, Node("node-1.example.com") };
        var setB = new[] { withExternal, Node("node-1.example.com"), Node("node-2.example.com") };

        selector.Select(CreateConfig(10, setA));
        selector.Select(CreateConfig(12, setB));
        Assert.Equal(2, logger.Count(LogLevel.Error));

        selector.Select(CreateConfig(11, setA));
        selector.Select(CreateConfig(12, setB));
        selector.Select(CreateConfig(11, setA));

        Assert.Equal(2, logger.Count(LogLevel.Error));
    }

    // An older config that the selector would ignore is dropped by the SDK anyway, so it logs nothing.
    [Fact]
    public void Select_IgnoredConfigOlderThanTheNewest_LogsNothing()
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com", logger);
        selector.Select(CreateConfig(10, Node("node-0.example.com", External("203.0.113.10"))));

        Assert.Null(selector.Select(CreateConfig(8, Node("node-0.example.com"))));

        Assert.Equal(0, logger.Count(LogLevel.Error));
    }

    // NCBC-4459: revisions of the cluster config and of a bucket config cannot be compared, so a higher revision
    // logged for one config must not hide the error of another.
    [Theory]
    [InlineData("travel-sample")]
    [InlineData("CLUSTER")]
    public void Select_IgnoredConfig_IsLoggedForTheClusterAndForTheBucket(string bucketName)
    {
        var logger = new CountingLogger();
        var selector = CreateSelector(NetworkResolution.External, "couchbase://node-0.example.com", logger);
        selector.Select(CreateConfig(1, Node("node-0.example.com", External("203.0.113.10"))));

        Assert.Null(selector.Select(CreateConfig(100, Node("node-0.example.com"))));
        Assert.Null(selector.Select(CreateBucketConfig(bucketName, 80, Node("node-0.example.com"))));

        Assert.Equal(2, logger.Count(LogLevel.Error));
    }

    [Fact]
    public void Select_ErrorLines_NameTheConfigAndTheRevision()
    {
        var logger = new CountingLogger();
        var selector = new NetworkSelector(
            new ClusterOptions { NetworkResolution = NetworkResolution.External },
            logger, new Redactor(RedactionLevel.Full));
        selector.Select(CreateConfig(1, Node("node-0.example.com", External("203.0.113.10"))));

        selector.Select(CreateBucketConfig("travel-sample", 5,
            Node("node-0.example.com", External("203.0.113.10")), Node("node-1.example.com")));
        selector.Select(CreateBucketConfig("travel-sample", 6, Node("node-0.example.com")));
        selector.Select(CreateConfig(7, Node("node-0.example.com")));

        Assert.Collection(logger.Messages(LogLevel.Error),
            m => Assert.Contains("in the config for bucket [<md>travel-sample</md>] at revision 0.5.", m),
            m => Assert.StartsWith("No node in the config for bucket [<md>travel-sample</md>] at revision 0.6 has", m),
            m => Assert.StartsWith("No node in the cluster-level config at revision 0.7 has", m));
    }

    [Fact]
    public void Select_NodesWithoutAddress_RedactsHostNames()
    {
        var logger = new CountingLogger();
        var selector = new NetworkSelector(
            new ClusterOptions { NetworkResolution = NetworkResolution.External },
            logger, new Redactor(RedactionLevel.Full));

        selector.Select(CreateConfig(Node("node-0.example.com", External("203.0.113.10")), Node("node-1.example.com")));

        Assert.Contains("<sd>node-1.example.com</sd>", Assert.Single(logger.Messages(LogLevel.Error)));
    }

    #endregion

    #region Helpers

    private static NetworkSelector CreateSelector(string? requested, string connectionString,
        CountingLogger? logger = null) =>
        new(new ClusterOptions { ConnectionString = connectionString, NetworkResolution = requested! },
            logger ?? new CountingLogger(), new Redactor(RedactionLevel.None));

    private static IReadOnlyList<NetworkSeed> Seeds(string connectionString, bool tls = false) =>
        NetworkSeed.FromConnectionString(ConnectionString.Parse(connectionString), tls);

    private static ClusterConfig CreateConfig(params NodesExt[] nodes) => CreateConfig(1, nodes);

    private static ClusterConfig CreateConfig(ulong rev, params NodesExt[] nodes)
    {
        var config = new ClusterConfig { Rev = rev, NodesExt = nodes.ToList() };
        config.OnDeserialized();
        return config;
    }

    private static BucketConfig CreateBucketConfig(string name, ulong rev, params NodesExt[] nodes)
    {
        var config = new BucketConfig { Name = name, Rev = rev, NodesExt = nodes.ToList() };
        config.OnDeserialized();
        return config;
    }

    private static NodesExt Node(string hostname, params (string Network, ExternalAddressesConfig Address)[] alternates) =>
        new()
        {
            Hostname = hostname,
            Services = new Services { Kv = 11210, KvSsl = 11207, Mgmt = 8091, MgmtSsl = 18091 },
            AlternateAddresses = alternates.Length == 0
                ? null
                : alternates.ToDictionary(alternate => alternate.Network, alternate => alternate.Address)
        };

    private static (string, ExternalAddressesConfig) External(string hostname) =>
        (NetworkResolution.External, Alternate(hostname));

    private static ExternalAddressesConfig Alternate(string hostname, int kv = 11210) =>
        new()
        {
            Hostname = hostname,
            Ports = new Services { Kv = kv, KvSsl = 11207, Mgmt = 8091, MgmtSsl = 18091 }
        };

    private sealed class CountingLogger : ILogger<NetworkSelector>
    {
        private readonly object _sync = new();
        private readonly List<(LogLevel Level, string Message)> _entries = new();

        public int Count(LogLevel level) => Messages(level).Count;

        public List<string> Messages(LogLevel level)
        {
            lock (_sync)
            {
                return _entries.Where(entry => entry.Level == level).Select(entry => entry.Message).ToList();
            }
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_sync)
            {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    #endregion
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2026 Couchbase, Inc.
 *
 *    Licensed under the Apache License, Version 2.0 (the "License");
 *    you may not use this file except in compliance with the License.
 *    You may obtain a copy of the License at
 *
 *        http://www.apache.org/licenses/LICENSE-2.0
 *
 *    Unless required by applicable law or agreed to in writing, software
 *    distributed under the License is distributed on an "AS IS" BASIS,
 *    WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 *    See the License for the specific language governing permissions and
 *    limitations under the License.
 *
 * ************************************************************/
