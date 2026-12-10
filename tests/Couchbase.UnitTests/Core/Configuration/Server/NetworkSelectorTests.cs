using System;
using System.Collections.Generic;
using Couchbase.Core.Configuration.Server;
using Xunit;

namespace Couchbase.UnitTests.Core.Configuration.Server;

public class NetworkSelectorTests
{
    private const string Custom = "custom";

    [Theory]
    [InlineData(NetworkResolution.Auto)]
    [InlineData(NetworkResolution.Default)]
    [InlineData(NetworkResolution.External)]
    [InlineData(Custom)]
    public void Select_NoNodeHasAlternateAddress_ReturnsDefault(string requested)
    {
        var config = CreateConfig(false, false);

        Assert.Equal(NetworkResolution.Default, NetworkSelector.Select(config, requested));
    }

    [Theory]
    [InlineData(NetworkResolution.Auto, NetworkResolution.External)]
    [InlineData(NetworkResolution.Default, NetworkResolution.Default)]
    [InlineData(NetworkResolution.External, NetworkResolution.External)]
    [InlineData(Custom, Custom)]
    public void Select_EveryNodeHasAlternateAddress_ReturnsExternalForAutoElseRequested(string requested, string expected)
    {
        var config = CreateConfig(true, true);

        Assert.Equal(expected, NetworkSelector.Select(config, requested));
    }

    [Theory]
    [InlineData(NetworkResolution.Auto, NetworkResolution.External)]
    [InlineData(NetworkResolution.Default, NetworkResolution.Default)]
    [InlineData(NetworkResolution.External, NetworkResolution.External)]
    [InlineData(Custom, Custom)]
    public void Select_OnlyFirstNodeHasAlternateAddress_ReturnsExternalForAutoElseRequested(string requested, string expected)
    {
        var config = CreateConfig(true, false);

        Assert.Equal(expected, NetworkSelector.Select(config, requested));
    }

    [Theory]
    [InlineData(NetworkResolution.Auto)]
    [InlineData(NetworkResolution.Default)]
    [InlineData(NetworkResolution.External)]
    [InlineData(Custom)]
    public void Select_OnlyLaterNodeHasAlternateAddress_ReturnsDefaultAsFirstNodeDecides(string requested)
    {
        var config = CreateConfig(false, true);

        Assert.Equal(NetworkResolution.Default, NetworkSelector.Select(config, requested));
    }

    [Fact]
    public void Select_EmptyNodesExt_ThrowsNullReferenceException()
    {
        var config = new BucketConfig { NodesExt = new List<NodesExt>() };

        Assert.Throws<NullReferenceException>(() => NetworkSelector.Select(config, NetworkResolution.Auto));
    }

    [Fact]
    public void Select_NullNodesExt_ThrowsArgumentNullException()
    {
        var config = new BucketConfig { NodesExt = null };

        Assert.Throws<ArgumentNullException>(() => NetworkSelector.Select(config, NetworkResolution.Auto));
    }

    private static BucketConfig CreateConfig(params bool[] hasAlternateAddress)
    {
        var nodesExt = new List<NodesExt>();
        for (var i = 0; i < hasAlternateAddress.Length; i++)
        {
            var hostname = $"10.0.0.{i + 1}";
            nodesExt.Add(new NodesExt
            {
                Hostname = hostname,
                Services = new Services { Kv = 11210, KvSsl = 11207 },
                AlternateAddresses = hasAlternateAddress[i]
                    ? new Dictionary<string, ExternalAddressesConfig>
                    {
                        [NetworkResolution.External] = new()
                        {
                            Hostname = $"node{i + 1}.example.com",
                            Ports = new Services { Kv = 31000 + i, KvSsl = 32000 + i }
                        }
                    }
                    : null
            });
        }

        return new BucketConfig { NodesExt = nodesExt };
    }
}
