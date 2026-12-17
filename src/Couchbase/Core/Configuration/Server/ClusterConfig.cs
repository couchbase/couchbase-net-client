using System;
using System.Collections.Generic;
using Couchbase.Core.Exceptions;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// The config of the cluster, which a KV connection with no bucket returns.
    /// It has the members of every config and no bucket members.
    /// </summary>
    internal sealed class ClusterConfig : ConfigBase, IEquatable<ClusterConfig>
    {
        /// <summary>
        /// One node per nodesExt entry, each with its KV ports and its address on the network of the config.
        /// </summary>
        /// <remarks>
        /// A node with no address on that network gets no adapter.
        /// </remarks>
        /// <exception cref="ServiceMissingException">No nodesExt entry gives an adapter.</exception>
        internal override List<NodeAdapter> GetNodes()
        {
            var nodeAdapters = CreateNodeAdapters();
            if (nodeAdapters.Count == 0)
            {
                throw new ServiceMissingException(
                    $"No node adapters selected.  nodesExt = {NodesExt?.Count}");
            }

            return nodeAdapters;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The list is the <see cref="GetNodes"/> list, except that a nodesExt list in which no entry has an address
        /// on the network of the config gives an empty list and throws nothing.
        /// </remarks>
        internal override List<NodeAdapter> GetClusterNodes() =>
            NodesExt is { Count: > 0 } ? CreateNodeAdapters() : GetNodes();

        private List<NodeAdapter> CreateNodeAdapters()
        {
            var nodesExt = NodesExt ?? [];
            var nodeAdapters = new List<NodeAdapter>(nodesExt.Count);
            foreach (var nodeExt in nodesExt)
            {
                AddIfResolved(nodeAdapters, null, nodeExt, this, NodeAdapterKv.Keep);
            }

            return nodeAdapters;
        }

        public bool Equals(ClusterConfig other) => other is not null && HasSameClusterMembers(other);

        public override bool Equals(object obj)
        {
            if (obj == null) return false;
            if (obj.GetType() != GetType()) return false;
            return Equals((ClusterConfig)obj);
        }

        public override int GetHashCode() => GetClusterMembersHashCode();
    }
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
