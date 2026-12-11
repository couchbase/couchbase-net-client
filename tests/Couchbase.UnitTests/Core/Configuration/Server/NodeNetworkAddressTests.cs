using System.Collections.Generic;
using Couchbase.Core.Configuration.Server;
using Xunit;

namespace Couchbase.UnitTests.Core.Configuration.Server;

public class NodeNetworkAddressTests
{
    private static readonly Services DefaultPorts = new() { Kv = 11210, KvSsl = 11207, Mgmt = 8091, MgmtSsl = 18091 };

    [Fact]
    public void TryResolve_DefaultNetwork_GivesDefaultAddress()
    {
        var node = CreateNode(NetworkResolution.External, new ExternalAddressesConfig
        {
            Hostname = "external.example.com",
            Ports = new Services { Kv = 31000 }
        });

        Assert.True(NodeNetworkAddress.TryResolve(node, NetworkResolution.Default, out var host, out var ports));
        Assert.Equal("node-0.example.com", host);
        Assert.Same(DefaultPorts, ports);
    }

    [Fact]
    public void TryResolve_AlternateWithPorts_GivesAlternateAddressAndPorts()
    {
        var alternatePorts = new Services { Kv = 31000, KvSsl = 32000 };
        var node = CreateNode(NetworkResolution.External, new ExternalAddressesConfig
        {
            Hostname = "external.example.com",
            Ports = alternatePorts
        });

        Assert.True(NodeNetworkAddress.TryResolve(node, NetworkResolution.External, out var host, out var ports));
        Assert.Equal("external.example.com", host);
        Assert.Same(alternatePorts, ports);
    }

    [Fact]
    public void TryResolve_AlternateWithNoPortsObject_GivesDefaultPorts()
    {
        var node = CreateNode(NetworkResolution.External, new ExternalAddressesConfig
        {
            Hostname = "external.example.com"
        });

        Assert.True(NodeNetworkAddress.TryResolve(node, NetworkResolution.External, out var host, out var ports));
        Assert.Equal("external.example.com", host);
        Assert.Same(DefaultPorts, ports);
    }

    [Fact]
    public void TryResolve_NoAlternateAddresses_ReturnsFalse()
    {
        var node = CreateNode(null, null);

        Assert.False(NodeNetworkAddress.TryResolve(node, NetworkResolution.External, out _, out _));
    }

    [Fact]
    public void TryResolve_EmptyAlternateAddresses_ReturnsFalse()
    {
        var node = CreateNode(null, null);
        node.AlternateAddresses = new Dictionary<string, ExternalAddressesConfig>();

        Assert.False(NodeNetworkAddress.TryResolve(node, NetworkResolution.External, out _, out _));
    }

    [Fact]
    public void TryResolve_EntryForAnotherNetworkOnly_ReturnsFalse()
    {
        var node = CreateNode("custom", new ExternalAddressesConfig { Hostname = "custom.example.com" });

        Assert.False(NodeNetworkAddress.TryResolve(node, NetworkResolution.External, out _, out _));
    }

    [Fact]
    public void TryResolve_CustomNetworkName_GivesItsAddress()
    {
        var customPorts = new Services { Kv = 41000 };
        var node = CreateNode("custom", new ExternalAddressesConfig
        {
            Hostname = "custom.example.com",
            Ports = customPorts
        });

        Assert.True(NodeNetworkAddress.TryResolve(node, "custom", out var host, out var ports));
        Assert.Equal("custom.example.com", host);
        Assert.Same(customPorts, ports);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TryResolve_AlternateWithNoHostName_ReturnsFalse(string hostname)
    {
        var node = CreateNode(NetworkResolution.External, new ExternalAddressesConfig
        {
            Hostname = hostname,
            Ports = new Services { Kv = 31000 }
        });

        Assert.False(NodeNetworkAddress.TryResolve(node, NetworkResolution.External, out _, out _));
    }

    private static NodesExt CreateNode(string network, ExternalAddressesConfig alternate) =>
        new()
        {
            Hostname = "node-0.example.com",
            Services = DefaultPorts,
            AlternateAddresses = network is null
                ? null
                : new Dictionary<string, ExternalAddressesConfig> { [network] = alternate }
        };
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
