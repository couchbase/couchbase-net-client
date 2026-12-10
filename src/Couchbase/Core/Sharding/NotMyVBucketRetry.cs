using Couchbase.Core.Configuration.Server;
using Couchbase.KeyValue;

#nullable enable

namespace Couchbase.Core.Sharding
{
    /// <summary>
    /// Chooses the vBucket for the send that follows a not-my-vbucket refusal.
    /// </summary>
    internal static class NotMyVBucketRetry
    {
        /// <summary>
        /// Returns the forward map vBucket when the config that the refused send was mapped with is still the current
        /// one, and the forward vBucket names a node for what the op needs. Returns the current vBucket otherwise.
        /// </summary>
        /// <param name="current">The vBucket of the current map.</param>
        /// <param name="forward">The vBucket of the forward map, or null when the config has none.</param>
        /// <param name="refusedVersion">The config version of the refused send.</param>
        /// <param name="currentVersion">The config version of the snapshot for this send.</param>
        /// <param name="replicaStrategy">The replica strategy of the op, or null when it has none.</param>
        /// <param name="replicaNumber">The replica number of the op, or null when it has none.</param>
        public static VBucket Select(VBucket current, VBucket? forward, ConfigVersion refusedVersion,
            ConfigVersion? currentVersion, GetReplicaStrategy? replicaStrategy, short? replicaNumber)
        {
            // A refused op follows the forward map only on the config that refused it, as a newer config can
            // already hold the move.
            if (forward is null || refusedVersion != currentVersion)
            {
                return current;
            }

            bool usable;
            if (replicaStrategy is not null)
            {
                usable = replicaStrategy.CanSelectReplica(forward.Replicas, forward.NumReplicas, forward.ServerCount);
            }
            else if (replicaNumber is { } number and >= 0)
            {
                usable = forward.ReplicaServerIndex(number) >= 0;
            }
            else
            {
                usable = forward.Primary >= 0 && forward.Primary < forward.ServerCount;
            }

            return usable ? forward : current;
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
