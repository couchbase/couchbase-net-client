using System.Collections.Generic;
using Couchbase.Core.Configuration.Server;

namespace Couchbase.Core
{
    /// <summary>
    /// The rules that match a node of the client to an entry of a config.
    /// </summary>
    internal static class NodeMatch
    {
#nullable enable
        /// <summary>
        /// Returns true when <paramref name="node"/> is the node of a cluster map entry.
        /// </summary>
        /// <param name="node">The node to check.</param>
        /// <param name="endPoint">The K/V endpoint of the map entry.</param>
        /// <param name="nodeAdapter">The map entry, if known.</param>
        /// <remarks>
        /// The endpoint must match, as a node keeps its endpoint and connections for life.
        /// Nodes on an alternate network can share a host, and nodes with no K/V service then share the endpoint.
        /// So the <see cref="NodeAdapter.NodeId"/> must also match when both sides have one.
        /// </remarks>
        internal static bool IsNodeOf(IClusterNode node, HostEndpointWithPort endPoint, NodeAdapter? nodeAdapter) =>
            node.EndPoint.Equals(endPoint)
            && (node.NodesAdapter?.NodeId is not { } nodeId
                || nodeAdapter?.NodeId is not { } mapNodeId
                || nodeId.Equals(mapNodeId));
#nullable restore

        internal static IClusterNode FindNode(List<IClusterNode> nodes, HostEndpointWithPort endPoint,
            NodeAdapter nodeAdapter)
        {
            foreach (var node in nodes)
            {
                if (IsNodeOf(node, endPoint, nodeAdapter))
                {
                    return node;
                }
            }

            return null;
        }

        /// <summary>
        /// The index of the KV entry of the node, or -1 when no KV entry lists it.
        /// </summary>
        internal static int FindKvEntry(IClusterNode node, List<NodeAdapter> mapNodes,
            List<HostEndpointWithPort> endPoints)
        {
            for (var i = 0; i < mapNodes.Count; i++)
            {
                if (mapNodes[i].IsKvNode && IsNodeOf(node, endPoints[i], mapNodes[i]))
                {
                    return i;
                }
            }

            return -1;
        }

        internal static bool HasNodeAt(List<IClusterNode> nodes, HostEndpointWithPort endPoint, NodeAdapter nodeAdapter) =>
            FindNode(nodes, endPoint, nodeAdapter) is not null;

        internal static List<HostEndpointWithPort> GetEndPoints(List<NodeAdapter> mapNodes, ClusterOptions clusterOptions)
        {
            var endPoints = new List<HostEndpointWithPort>(mapNodes.Count);
            foreach (var nodeAdapter in mapNodes)
            {
                endPoints.Add(HostEndpointWithPort.Create(nodeAdapter, clusterOptions));
            }

            return endPoints;
        }

        internal static bool IsInMap(IClusterNode node, List<NodeAdapter> mapNodes, List<HostEndpointWithPort> endPoints)
        {
            for (var i = 0; i < mapNodes.Count; i++)
            {
                if (IsNodeOf(node, endPoints[i], mapNodes[i]))
                {
                    return true;
                }
            }

            return false;
        }
    }
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2021 Couchbase, Inc.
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
