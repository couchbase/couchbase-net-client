#nullable enable
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace Couchbase.UnitTests.Utils
{
    /// <summary>
    /// Builds network selectors for tests that parse a config.
    /// </summary>
    internal static class TestNetworkSelector
    {
        /// <summary>
        /// A selector for <paramref name="requested"/>. The default network maps every config on the default
        /// addresses and ignores none, which suits a test that does not check the network.
        /// </summary>
        public static NetworkSelector Create(string requested = NetworkResolution.Default,
            string connectionString = "couchbase://localhost") =>
            new(new ClusterOptions { ConnectionString = connectionString, NetworkResolution = requested },
                NullLogger<NetworkSelector>.Instance, TestRedactor.None);

        /// <summary>
        /// Maps <paramref name="config"/> as the parser does, for a test that builds its config with no parser.
        /// </summary>
        /// <returns>The config, or null when the selector ignores it.</returns>
        public static TConfig? Map<TConfig>(this NetworkSelector selector, TConfig config) where TConfig : ConfigBase
        {
            var network = selector.Select(config);
            if (network is null)
            {
                return null;
            }

            config.ApplyNetwork(network);
            return config;
        }

        /// <summary>
        /// Picks the network again on <paramref name="config"/> and maps it, as the parser does for the seed fetch of
        /// a rebootstrap from new DNS SRV records.
        /// </summary>
        public static TConfig MapAgain<TConfig>(this NetworkSelector selector, TConfig config) where TConfig : ConfigBase
        {
            config.ApplyNetwork(selector.SelectAgain(config));
            return config;
        }

        /// <summary>
        /// A selector that picked the external network on a config in which a node has an external address. It
        /// ignores a later config in which no node has one.
        /// </summary>
        public static NetworkSelector PickedExternal()
        {
            var selector = Create(NetworkResolution.External);
            var config = ResourceHelper.ReadResource(@"Documents\Configs\private-link.json",
                InternalSerializationContext.Default.BucketConfig);
            selector.Select(config);
            return selector;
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
