#nullable enable

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// Gives the host and ports of a node on one network.
    /// </summary>
    internal static class NodeNetworkAddress
    {
        /// <summary>
        /// Gets the host and ports of <paramref name="node"/> on <paramref name="network"/>.
        /// </summary>
        /// <param name="node">The node of the config.</param>
        /// <param name="network">The network name, <see cref="NetworkResolution.Default"/> or the name of an alternate address.</param>
        /// <param name="host">The host name of the node on that network.</param>
        /// <param name="ports">The ports of the node on that network.</param>
        /// <returns>False when the node has no address on that network.</returns>
        public static bool TryResolve(NodesExt node, string network, out string host, out Services ports)
        {
            if (network == NetworkResolution.Default)
            {
                host = node.Hostname;
                ports = node.Services;
                return true;
            }

            if (node.AlternateAddresses is { } alternates
                && alternates.TryGetValue(network, out var alternate)
                && alternate is not null
                && !string.IsNullOrEmpty(alternate.Hostname))
            {
                host = alternate.Hostname;
                // An alternate address with no ports object uses the ports of the default address.
                ports = alternate.Ports ?? node.Services;
                return true;
            }

            host = null!;
            ports = null!;
            return false;
        }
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
