using Couchbase.Core.Compatibility;
using System;

#nullable enable

namespace Couchbase
{
    /// <summary>
    /// Settings to enable various experiments. These experiments may improve performance, but also
    /// may have stability issues. If successful, they will become the standard approach.
    /// </summary>
    public class ExperimentalOptions
    {
        /// <summary>
        /// Use System.Threading.Channels for connection pool distribution.
        /// </summary>
        [InterfaceStability(Level.Volatile)]
        [Obsolete("ChannelConnectionPool is now the default pool since 3.3.0. To revert back to the DataFlowConnectionPool set this to false.")]
        public bool ChannelConnectionPools { get; set; } = true;

        /// <summary>
        /// If supported by the server and by the client, HTTP version 2.0 will be used for Query.
        /// </summary>
        /// <remarks>This only applies to the Query service.</remarks>
        [InterfaceStability(Level.Volatile)]
        public bool EnableHttpVersion2 { get; set; } = false;

        /// <summary>
        /// When true (default), the server tells the SDK at once when a config changes (Server 7.6 and later).
        /// When false, or with an older server, the SDK gets config changes from its config poll.
        /// </summary>
        [InterfaceStability(Level.Volatile)] public bool EnablePushConfig { get; set; } = true;

        /// <summary>
        /// When true (default), the SDK polls for config changes every <see cref="ClusterOptions.ConfigPollInterval"/>
        /// even when the server pushes them, so it finds a change it missed. When false, it polls only when a node does
        /// not push. No effect when <see cref="EnablePushConfig"/> or <see cref="ClusterOptions.EnableConfigPolling"/>
        /// is false. A <see cref="ClusterOptions.ConfigPollInterval"/> of zero or less, including
        /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>, turns polling off, so only pushes update the config.
        /// </summary>
        [InterfaceStability(Level.Volatile)] public bool EnablePollingWithPushConfig { get; set; } = true;

        /// <summary>
        /// The most TCP connects the SDK starts at once for one KV connection. It starts one connect, then one
        /// more each second while none has connected. The first to connect is used and the others are closed.
        /// All of them share <see cref="ClusterOptions.KvConnectTimeout"/>. A value below 1 counts as 1, which
        /// makes a single connect. The default is 5.
        /// </summary>
        [InterfaceStability(Level.Volatile)] public int MaxKvConnectAttempts { get; set; } = 5;

        /// <summary>
        /// This is an internal setting to bypass product validation when doing Analytics queries against
        /// an EA cluster.
        /// </summary>
        internal bool EnableEnterpriseAnalytics { get; set; } = false;

        /// <summary>
        /// We disambiguate between a Timeout and an OperationCanceled exception using a heuristic -
        /// if the elapsed time for an operation is >95% of the Timeout, we consider it a timeout -
        /// when this is enabled.
        /// </summary>
        internal bool EnableTimeoutThresholdHeuristic { get; set; } = true;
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
