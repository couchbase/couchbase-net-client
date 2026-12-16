using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.Configuration.Server;

/// <summary>
/// Keeps the cluster config up to date from the KV nodes of the cluster.
/// </summary>
internal sealed class GlobalConfigRefresher : ConfigRefresher<ClusterConfig>
{
    public GlobalConfigRefresher(ClusterContext context, IConfigHandler configHandler, ILogger logger,
        Redactor redactor, TimeProvider timeProvider)
        : base(context, configHandler, logger, redactor, timeProvider)
    {
    }

    // A bucket name cannot contain angle brackets, which means no bucket refresher logs the same name.
    protected override string Name => "<cluster>";

    protected override IEnumerable<IClusterNode> Nodes => Context.Nodes;

    protected override ConfigVersion? CurrentVersion => Context.GlobalConfig?.ConfigVersion;

    // A pass then finds the failed first connects, and its signal can start a rebootstrap. It stops at the first connection.
    protected override bool PollsWithPollingOff => Context.IsAwaitingEveryClusterConnection();

    protected override Task<ClusterConfig?> FetchFromNodeAsync(IClusterNode node, ConfigVersion? knownVersion,
        TimeSpan timeout, CancellationToken token) =>
        node.GetClusterConfig(knownVersion, timeout, token);

    protected override void Publish(ClusterConfig config) => ConfigHandler.PublishClusterConfig(config);

    // With a bucket open only the bucket refreshers start the rebootstrap, as it also reloads the config of every
    // open bucket.
    protected override void SignalRefreshFailed()
    {
        if (!Context.HasOpenBuckets)
        {
            base.SignalRefreshFailed();
        }
    }

    // With no config over KV, every bucket switches to HTTP streaming. The cluster config has no stream of its own.
    protected override void StartHttpStreaming() => ConfigHandler.StartHttpStreaming();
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
