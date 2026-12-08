using System.Collections.Generic;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Moq;
using Xunit;

#nullable enable

namespace Couchbase.UnitTests.Core;

public class NodeMatchTests
{
    #region IsNodeOf

    [Fact]
    public void IsNodeOf_SameEndPointAndNodeId_Matches()
    {
        var entry = Entry("10.0.0.1", 11210);

        Assert.True(NodeMatch.IsNodeOf(Node(entry), EndPoint(entry), entry));
    }

    [Fact]
    public void IsNodeOf_OtherEndPoint_DoesNotMatch()
    {
        var entry = Entry("10.0.0.1", 11210);

        Assert.False(NodeMatch.IsNodeOf(Node(entry), new HostEndpointWithPort("10.0.0.2", 11210), entry));
    }

    [Fact]
    public void IsNodeOf_SameEndPointButOtherNodeId_DoesNotMatch()
    {
        // Two nodes with no KV service on one host have the same endpoint, and only the node id tells them apart.
        var first = Entry("10.0.0.1", 0, mgmt: 8091);
        var second = Entry("10.0.0.1", 0, mgmt: 9091);

        Assert.Equal(EndPoint(first), EndPoint(second));
        Assert.False(NodeMatch.IsNodeOf(Node(first), EndPoint(second), second));
    }

    [Fact]
    public void IsNodeOf_NodeWithNoAdapter_MatchesOnTheEndPoint()
    {
        var entry = Entry("10.0.0.1", 11210);

        Assert.True(NodeMatch.IsNodeOf(Node(EndPoint(entry), null), EndPoint(entry), entry));
    }

    [Fact]
    public void IsNodeOf_NoEntry_MatchesOnTheEndPoint()
    {
        var entry = Entry("10.0.0.1", 11210);

        Assert.True(NodeMatch.IsNodeOf(Node(entry), EndPoint(entry), null));
    }

    #endregion

    #region FindNode

    [Fact]
    public void FindNode_TwoNodesOnOneHost_ReturnsTheNodeWithThePortOfTheEntry()
    {
        var first = Entry("127.0.0.1", 12000, mgmt: 9000);
        var second = Entry("127.0.0.1", 12002, mgmt: 9001);
        var nodes = new List<IClusterNode> { Node(first), Node(second) };

        Assert.Same(nodes[1], NodeMatch.FindNode(nodes, EndPoint(second), second));
    }

    [Fact]
    public void FindNode_NoNodeMatches_ReturnsNull()
    {
        var entry = Entry("10.0.0.1", 11210);
        var nodes = new List<IClusterNode> { Node(Entry("10.0.0.2", 11210)) };

        Assert.Null(NodeMatch.FindNode(nodes, EndPoint(entry), entry));
    }

    [Fact]
    public void FindNode_EmptyList_ReturnsNull()
    {
        var entry = Entry("10.0.0.1", 11210);

        Assert.Null(NodeMatch.FindNode(new List<IClusterNode>(), EndPoint(entry), entry));
    }

    #endregion

    #region FindKvEntry

    [Fact]
    public void FindKvEntry_TwoEntriesOnOneHost_ReturnsTheIndexOfTheEntryOfTheNode()
    {
        var entries = new List<NodeAdapter>
        {
            Entry("127.0.0.1", 12000, mgmt: 9000), Entry("127.0.0.1", 12002, mgmt: 9001)
        };

        Assert.Equal(1, NodeMatch.FindKvEntry(Node(entries[1]), entries, EndPoints(entries)));
    }

    [Fact]
    public void FindKvEntry_EntryWithNoKv_IsSkipped()
    {
        // The node matches the entry, but the entry has no KV service.
        var entries = new List<NodeAdapter> { Entry("10.0.0.1", 0) };
        var node = Node(entries[0]);

        Assert.True(NodeMatch.IsNodeOf(node, EndPoint(entries[0]), entries[0]));
        Assert.Equal(-1, NodeMatch.FindKvEntry(node, entries, EndPoints(entries)));
    }

    [Fact]
    public void FindKvEntry_NoEntryMatches_ReturnsMinusOne()
    {
        var entries = new List<NodeAdapter> { Entry("10.0.0.1", 11210) };

        Assert.Equal(-1, NodeMatch.FindKvEntry(Node(Entry("10.0.0.2", 11210)), entries, EndPoints(entries)));
    }

    [Fact]
    public void FindKvEntry_EmptyList_ReturnsMinusOne()
    {
        Assert.Equal(-1, NodeMatch.FindKvEntry(Node(Entry("10.0.0.1", 11210)), new List<NodeAdapter>(),
            new List<HostEndpointWithPort>()));
    }

    #endregion

    #region HasNodeAt

    [Fact]
    public void HasNodeAt_NodeOfTheEntry_ReturnsTrue()
    {
        var entry = Entry("10.0.0.1", 11210);

        Assert.True(NodeMatch.HasNodeAt(new List<IClusterNode> { Node(entry) }, EndPoint(entry), entry));
    }

    [Fact]
    public void HasNodeAt_OnlyANodeWithAnotherPortOnTheHost_ReturnsFalse()
    {
        var entry = Entry("127.0.0.1", 12002, mgmt: 9001);
        var nodes = new List<IClusterNode> { Node(Entry("127.0.0.1", 12000, mgmt: 9000)) };

        Assert.False(NodeMatch.HasNodeAt(nodes, EndPoint(entry), entry));
    }

    [Fact]
    public void HasNodeAt_EmptyList_ReturnsFalse()
    {
        var entry = Entry("10.0.0.1", 11210);

        Assert.False(NodeMatch.HasNodeAt(new List<IClusterNode>(), EndPoint(entry), entry));
    }

    #endregion

    #region GetEndPoints

    [Fact]
    public void GetEndPoints_GivesTheHostAndKvPortOfEachEntryInOrder()
    {
        var entries = new List<NodeAdapter> { Entry("10.0.0.1", 11210), Entry("10.0.0.2", 11211) };

        Assert.Equal(
            new[] { new HostEndpointWithPort("10.0.0.1", 11210), new HostEndpointWithPort("10.0.0.2", 11211) },
            NodeMatch.GetEndPoints(entries, new ClusterOptions()));
    }

    [Fact]
    public void GetEndPoints_WithTls_GivesTheTlsKvPort()
    {
        var entries = new List<NodeAdapter> { Entry("10.0.0.1", 11210, kvSsl: 11207) };

        Assert.Equal(new[] { new HostEndpointWithPort("10.0.0.1", 11207) },
            NodeMatch.GetEndPoints(entries, new ClusterOptions { EnableTls = true }));
    }

    [Fact]
    public void GetEndPoints_ExternalNetwork_GivesTheAlternateAddress()
    {
        var options = new ClusterOptions { NetworkResolution = NetworkResolution.External };
        var nodeExt = new NodesExt
        {
            Hostname = "10.0.0.1",
            Services = new Services { Mgmt = 8091, Kv = 11210 },
            AlternateAddresses = new Dictionary<string, ExternalAddressesConfig>
            {
                [NetworkResolution.External] = new()
                {
                    Hostname = "localhost", Ports = new Services { Mgmt = 32091, Kv = 32092 }
                }
            }
        };
        var config = Config();
        config.NodesExt = [nodeExt];
        config.SetEffectiveNetworkResolution(options);

        var endPoints = NodeMatch.GetEndPoints(new List<NodeAdapter> { new(null, nodeExt, config) }, options);

        Assert.Equal(new[] { new HostEndpointWithPort("localhost", 32092) }, endPoints);
    }

    [Fact]
    public void GetEndPoints_EmptyList_ReturnsAnEmptyList()
    {
        Assert.Empty(NodeMatch.GetEndPoints(new List<NodeAdapter>(), new ClusterOptions()));
    }

    #endregion

    #region IsInMap

    [Fact]
    public void IsInMap_NodeOfAnEntry_ReturnsTrue()
    {
        var entries = new List<NodeAdapter> { Entry("10.0.0.1", 11210), Entry("10.0.0.2", 11210) };

        Assert.True(NodeMatch.IsInMap(Node(entries[1]), entries, EndPoints(entries)));
    }

    [Fact]
    public void IsInMap_NodeOfAnEntryWithNoKv_ReturnsTrue()
    {
        var entries = new List<NodeAdapter> { Entry("10.0.0.1", 0) };

        Assert.True(NodeMatch.IsInMap(Node(entries[0]), entries, EndPoints(entries)));
    }

    [Fact]
    public void IsInMap_NodeWithAnotherPortOnTheHost_ReturnsFalse()
    {
        var entries = new List<NodeAdapter> { Entry("127.0.0.1", 12000, mgmt: 9000) };

        Assert.False(NodeMatch.IsInMap(Node(Entry("127.0.0.1", 12002, mgmt: 9001)), entries, EndPoints(entries)));
    }

    [Fact]
    public void IsInMap_EmptyList_ReturnsFalse()
    {
        Assert.False(NodeMatch.IsInMap(Node(Entry("10.0.0.1", 11210)), new List<NodeAdapter>(),
            new List<HostEndpointWithPort>()));
    }

    #endregion

    private static BucketConfig Config() =>
        new() { Name = BucketConfig.GlobalBucketName, NetworkResolution = NetworkResolution.Default };

    /// <summary>
    /// The entry of a cluster config for a node on the default network. A KV port of 0 means no KV service.
    /// </summary>
    private static NodeAdapter Entry(string host, int kv, int mgmt = 8091, int kvSsl = 0) =>
        new(null, new NodesExt { Hostname = host, Services = new Services { Mgmt = mgmt, Kv = kv, KvSsl = kvSsl } },
            Config());

    private static HostEndpointWithPort EndPoint(NodeAdapter entry) => new(entry.Hostname, entry.KeyValue);

    private static List<HostEndpointWithPort> EndPoints(List<NodeAdapter> entries) =>
        entries.ConvertAll(EndPoint);

    private static IClusterNode Node(NodeAdapter entry) => Node(EndPoint(entry), entry);

    private static IClusterNode Node(HostEndpointWithPort endPoint, NodeAdapter? entry)
    {
        var node = new Mock<IClusterNode>();
        node.Setup(x => x.EndPoint).Returns(endPoint);
        node.Setup(x => x.NodesAdapter).Returns(entry!);
        return node.Object;
    }
}
