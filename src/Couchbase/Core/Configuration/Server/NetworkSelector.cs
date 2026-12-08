#nullable enable
using System.Linq;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// Picks the network name to use for alternate addresses with this heuristic.
    /// "internal": The SDK should be using the normal addresses/ports as specified in the config.
    /// "external": The SDK should be using the "external" alternate-address address/ports as specified in the config.
    /// "auto" (default): The SDK should be making a determination based on the heuristic that is in the RFC at bootstrap
    /// time only, and then once this determination has been made, the network resolution mode should be unambiguously
    /// set to "internal" or "external".
    /// </summary>
    internal static class NetworkSelector
    {
        /// <summary>
        /// Returns the network name for <paramref name="config"/>. It reads only its arguments and writes nothing.
        /// </summary>
        /// <param name="config">The config to read the alternate addresses from.</param>
        /// <param name="requested">The network the user set in <see cref="ClusterOptions.NetworkResolution"/>.</param>
        public static string Select(BucketConfig config, string requested)
        {
            if (config.NodesExt.FirstOrDefault()!.HasAlternateAddress)
            {
                //Use heuristic to derive the network resolution from auto
                if (requested == NetworkResolution.Auto)
                {
                    foreach (var nodesExt in config.NodesExt)
                    {
                        if (nodesExt.AlternateAddresses.Any())
                        {
                            return NetworkResolution.External;
                        }
                    }

                    //We detect internal or "default" should be used
                    return NetworkResolution.Default;
                }

                //use whatever the caller wants to use
                return requested;
            }

            //we don't have any alt addresses so just use the internal address
            return NetworkResolution.Default;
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
