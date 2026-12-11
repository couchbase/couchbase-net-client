namespace Couchbase
{
    /// <summary>
    /// Names the network whose node addresses the SDK connects to. A node can have a default address and alternate
    /// addresses, for example an external address for clients outside a container network.
    /// </summary>
    public static class NetworkResolution
    {
        /// <summary>
        /// The SDK picks the network from the seed hosts of the connection string. A seed that equals an address of
        /// a node picks the network of that address. With no match the SDK uses the external addresses when a node
        /// has them, and the default addresses if not. A new config does not change the pick. When the SDK bootstraps
        /// again from new DNS SRV records, it picks the network again. This is the default.
        /// </summary>
        public const string Auto ="auto";

        /// <summary>
        /// Use the default address of each node, and never an alternate address.
        /// </summary>
        public const string Default = "default";

        /// <summary>
        /// Use the external address of each node. A node with no external address gets no connection.
        /// </summary>
        public const string External = "external";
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
