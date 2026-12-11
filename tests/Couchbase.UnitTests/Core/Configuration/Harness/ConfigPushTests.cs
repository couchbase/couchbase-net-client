#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.IO.Operations;
using Couchbase.Test.Common.Configuration;
using Xunit;
using static Couchbase.UnitTests.Core.Configuration.Harness.ConfigHandlingBugTests;
using static Couchbase.UnitTests.Core.Configuration.Harness.ConfigHarnessTests;

namespace Couchbase.UnitTests.Core.Configuration.Harness
{
    /// <summary>
    /// Config paths that go over KV, which are CCCP fetches, clustermap change notifications and polling.
    /// </summary>
    public class ConfigPushTests
    {
        internal const string Node0 = "node-0.example.com";
        internal const string Node1 = "node-1.example.com";
        internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The SDK default.
        /// </summary>
        internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2.5);

        internal static TimeSpan PollPasses(int passes) => TimeSpan.FromTicks(passes * PollInterval.Ticks);

        [Fact]
        public async Task BriefPush_ForNewerVersion_FetchesWithKnownVersionAndAppliesMap()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap());
            harness.Server.ClearFetches();
            harness.Server.SetMap(BucketMap(11).VBuckets(1024, replicas: 2));

            harness.Server.PushBrief(Node0, 1, 11);
            await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
            await harness.DrainAsync();

            var fetch = Assert.Single(BucketFetches(harness));
            Assert.Equal(BucketName, fetch.Bucket);
            Assert.Equal(Rev(10), fetch.KnownVersion);
            Assert.Equal(Rev(11), fetch.Served);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.Equal(2, bucket.CurrentConfig!.VBucketServerMap.NumReplicas);
        }

        [Fact]
        public async Task BriefPush_ForCurrentOrOlderVersion_DoesNotFetch()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(BucketMap());
            harness.Server.ClearFetches();

            harness.Server.PushBrief(Node0, 1, 10);
            harness.Server.PushBrief(Node1, 1, 9);
            harness.Server.PushBrief(Node0, 0, 50);
            await harness.SettleAsync();

            // Each refresher drops these pushes before it wakes its fetch loop.
            Assert.Empty(harness.Server.Fetches);

            harness.Server.SetMap(BucketMap(11).VBuckets(1024, replicas: 2));
            harness.Server.PushBrief(Node0, 1, 11);
            await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
            await harness.DrainAsync();

            Assert.Equal(Rev(10), Assert.Single(BucketFetches(harness)).KnownVersion);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
        }

        // A server from 7.6 on grants only the brief push when the SDK asks for both, so the full push needs an older server.
        [Fact]
        public async Task FullPush_AppliesMap()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), release: ServerRelease.Before76);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            harness.Server.ClearFetches();

            harness.Server.PushFull(Node1, BucketMap(11).VBuckets(1024, replicas: 2));
            await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
            await harness.DrainAsync();

            Assert.Empty(harness.Server.Fetches);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.Equal(2, bucket.CurrentConfig!.VBucketServerMap.NumReplicas);
            Assert.Equal([Node0, Node1], harness.Bucket(BucketName).Nodes);
        }

        // A server before 7.6 grants no brief push, so the SDK polls the bucket and finds a map that came with no push.
        [Fact]
        public async Task ServerBefore76_GetsConfigByPoll()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), pollInterval: PollInterval, release: ServerRelease.Before76);
            await harness.StartPollingAsync().WaitAsync(Timeout);
            await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.ClearFetches();
            harness.Server.SetMap(BucketMap(11).VBuckets(1024, replicas: 2));

            Assert.True(await harness.AdvanceUntilAsync(() => harness.Bucket(BucketName).Version == Rev(11), PollPasses(2))
                .WaitAsync(Timeout));
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.Contains(BucketFetches(harness), f => f.Served == Rev(11));
            // The server did not grant the fetch with a known version, so no fetch sends one.
            Assert.All(harness.Server.Fetches, f => Assert.Null(f.KnownVersion));
            Assert.All(harness.Server.Hellos, h => Assert.DoesNotContain(ServerFeatures.ClustermapChangeNotificationBrief, h.Granted));
        }

        [Fact]
        public async Task BriefPushStorm_ForSameVersion_FetchesOnce()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(BucketMap());
            harness.Server.ClearFetches();
            harness.Server.SetMap(BucketMap(11).VBuckets(1024, replicas: 2));

            for (var i = 0; i < 100; i++)
            {
                harness.Server.PushBrief(i % 2 == 0 ? Node0 : Node1, 1, 11);
            }
            await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
            await harness.DrainAsync();

            Assert.Single(BucketFetches(harness));
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
        }

        [Fact]
        public async Task BriefPush_WhileNodesLag_AppliesPushedVersionOnceANodeServesIt()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(BucketMap());
            harness.Server.ClearFetches();

            // Node-1 stays on rev 10. Node-0 has nothing newer for its next three fetches, so three fetch passes find nothing.
            harness.Server.SetMapAfter(3, BucketMap(11).VBuckets(1024, replicas: 2), Node0);
            // The push also reaches the cluster connections. With the cluster map at rev 11 the cluster refresher
            // finds it at once, so only the bucket refresher sleeps for the retry delays below.
            harness.Server.SetMap(GlobalMap(11));
            harness.Server.PushBrief(Node0, 1, 11);
            // The bucket refresher waits 10, 20 and then 40 ms after each empty pass.
            await harness.AdvanceUntilAsync(() => harness.HasDispatched(BucketName, Rev(11)), TimeSpan.FromSeconds(1))
                .WaitAsync(Timeout);
            await harness.DrainAsync();

            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.Equal(4, BucketFetches(harness).Count(f => f.Host == Node0));
            Assert.InRange(BucketFetches(harness).Count(f => f.Host == Node1), 3, 4);
            Assert.All(BucketFetches(harness), f => Assert.Equal(Rev(10), f.KnownVersion));
        }

        [Fact]
        public async Task BriefPush_WhileServerHasNothingNewer_AsksAgainAfter10MsThen20Ms()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            // The bucket is on node-0 only, so each fetch pass is one fetch.
            await harness.OpenBucketAsync(OneNodeBucketMap(10));
            harness.Server.ClearFetches();
            harness.Server.SetMapAfter(2, OneNodeBucketMap(11).VBuckets(1024, replicas: 0), Node0);

            // With the cluster map at rev 11 the cluster refresher does not retry, so only bucket timers are due.
            harness.Server.SetMap(GlobalMap(11));
            var pushed = harness.Clock.GetUtcNow();
            harness.Server.PushBrief(Node0, 1, 11);
            // A limit of zero waits for the first fetch and does not move the clock.
            Assert.True(await harness.AdvanceUntilAsync(() => BucketFetches(harness).Count == 1, TimeSpan.Zero).WaitAsync(Timeout));

            // The clock moves from timer to timer and stops at the first time the condition holds.
            Assert.True(await harness.AdvanceUntilAsync(() => BucketFetches(harness).Count == 2, TimeSpan.FromSeconds(1)).WaitAsync(Timeout));
            Assert.Equal(pushed.AddMilliseconds(10), harness.Clock.GetUtcNow());
            Assert.Equal(Rev(10), harness.Bucket(BucketName).Version);
            Assert.True(await harness.AdvanceUntilAsync(() => BucketFetches(harness).Count == 3, TimeSpan.FromSeconds(1)).WaitAsync(Timeout));
            Assert.Equal(pushed.AddMilliseconds(30), harness.Clock.GetUtcNow());
            await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
            await harness.DrainAsync();

            Assert.Equal([null, null, Rev(11)], BucketFetches(harness).Select(f => f.Served));
            Assert.All(BucketFetches(harness), f => Assert.Equal(Rev(10), f.KnownVersion));
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
        }

        [Fact]
        public async Task Polling_WithAllNodesOnSameMap_AppliesItOnce()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), pollInterval: PollInterval);
            harness.Server.SetMap(GlobalMap(11).Node("node-3.example.com"));
            await harness.StartPollingAsync();

            // Each pass fetches from one random KV node, with the version the SDK has.
            await harness.AdvanceAsync(PollInterval);
            var first = Assert.Single(harness.Server.Fetches);
            Assert.Equal(Rev(10), first.KnownVersion);
            var adapters = harness.Context.Nodes.ToDictionary(n => n.EndPoint.Host, n => n.NodesAdapter);

            // The SDK has rev 11 now, so the nodes have nothing newer for the later passes.
            await harness.AdvanceAsync(PollPasses(2));
            Assert.Equal(3, harness.Server.Fetches.Count);
            Assert.All(harness.Server.Fetches.Skip(1), f => Assert.Equal(Rev(11), f.KnownVersion));
            Assert.All(harness.Server.Fetches.Skip(1), f => Assert.Null(f.Served));

            Assert.Equal(Rev(11), harness.GlobalVersion);
            Assert.Equal(4, harness.NodesCreated);
            Assert.All(harness.Context.Nodes, n => Assert.Same(adapters[n.EndPoint.Host], n.NodesAdapter));
        }

        [Fact]
        public async Task Polling_AfterPassWhereEveryNodeFails_KeepsPolling()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), pollInterval: PollInterval);
            harness.Server.FailFetchesAfter(0, Node0, Node1);
            await harness.StartPollingAsync();

            // A failed fetch moves the pass to the next node, so the pass asks both.
            await harness.AdvanceAsync(PollInterval);
            Assert.Equal(2, harness.Server.Fetches.Count);
            Assert.All(harness.Server.Fetches, f => Assert.Null(f.Served));

            harness.Server.AnswerFetches(Node0, Node1);
            harness.Server.SetMap(GlobalMap(11).Node("node-3.example.com"));
            await harness.AdvanceAsync(PollInterval);

            Assert.Equal(3, harness.Server.Fetches.Count);
            Assert.Equal(Rev(11), harness.GlobalVersion);
            Assert.Equal(4, harness.NodesCreated);
        }

        // NCBC-4423
        // The cluster connections stay after a bucket opens, so one push reaches both refreshers. Each fetches once.
        [Fact]
        public async Task NCBC4423_BriefPushOfOneNewRevision_FetchesOnceForTheClusterAndOnceForTheBucket()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(BucketMap());
            harness.Server.ClearFetches();
            harness.Server.SetMap(GlobalMap(11));
            harness.Server.SetMap(BucketMap(11));

            harness.Server.PushBrief(Node0, 1, 11);
            await harness.WaitForPublishedAsync(BucketConfig.GlobalBucketName, Rev(11), Timeout);
            await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
            await harness.DrainAsync();
            await harness.SettleAsync();

            Assert.Single(harness.Server.Fetches, f => f.Bucket is null);
            Assert.Single(BucketFetches(harness));
            Assert.Equal(2, harness.Server.Fetches.Count);
        }

        // NCBC-4423
        // SIT saw 14 to 22 config changes per second in a rebalance. The node list stays the same here, so the configs
        // must cost no node work, and the refreshers must merge the pushes they have not handled yet.
        [Fact]
        public async Task NCBC4423_PushStormAtRisingRevisions_MergesFetchesAndChangesNoNode()
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10));
            var bucket = await harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10));
            var clusterNodes = harness.Context.Nodes.ToList();
            var bucketNodes = bucket.Nodes.ToList();
            var created = harness.NodesCreated;
            harness.Server.ClearFetches();
            const int pushes = 60;
            var last = Rev(10 + pushes);

            for (var i = 1; i <= pushes; i++)
            {
                var rev = 10 + (ulong)i;
                harness.Server.SetMap(ThreeKvNodes(ClusterMapBuilder.Global(), rev));
                harness.Server.SetMap(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), rev));
                harness.Server.PushBrief(ThreeHosts[i % ThreeHosts.Length], 1, rev);
            }
            await harness.WaitForPublishedAsync(BucketConfig.GlobalBucketName, last, Timeout);
            await harness.WaitForPublishedAsync(BucketName, last, Timeout);
            await harness.DrainAsync();
            await harness.SettleAsync();

            Assert.Equal(last, harness.GlobalVersion);
            Assert.Equal(last, harness.Bucket(BucketName).Version);
            AssertSameNodes(harness, bucket, clusterNodes, bucketNodes, created);
            // Each push reaches one cluster and one bucket connection. Each refresher asks one node per push, because the
            // first node it asks has the pushed version. A push that comes during a fetch merges with the next one.
            var fetches = harness.Server.Fetches.Count;
            Assert.True(fetches <= 2 * pushes, $"{pushes} pushes to {ThreeHosts.Length} nodes led to {fetches} fetches.");

            // Versions the client has cost no fetch.
            harness.Server.ClearFetches();
            for (var i = 0; i < pushes; i++)
            {
                harness.Server.PushBrief(ThreeHosts[i % ThreeHosts.Length], 1, 10 + (ulong)i);
            }
            await harness.SettleAsync();

            Assert.Empty(harness.Server.Fetches);
            AssertSameNodes(harness, bucket, clusterNodes, bucketNodes, created);
        }

        private static void AssertSameNodes(ConfigHarness harness, CouchbaseBucket bucket, List<IClusterNode> clusterNodes,
            List<IClusterNode> bucketNodes, int created)
        {
            Assert.Equal(created, harness.NodesCreated);
            Assert.True(harness.Context.Nodes.OrderBy(n => n.EndPoint.ToString()).SequenceEqual(
                clusterNodes.OrderBy(n => n.EndPoint.ToString())), "The cluster nodes changed.");
            Assert.True(bucket.Nodes.OrderBy(n => n.EndPoint.ToString()).SequenceEqual(
                bucketNodes.OrderBy(n => n.EndPoint.ToString())), "The bucket nodes changed.");
            Assert.All(clusterNodes.Concat(bucketNodes), n => Assert.False(n.IsDead));
        }

        // A brief push also reaches the cluster connections of the host, so the cluster refresher can fetch too.
        private static List<ConfigFetch> BucketFetches(ConfigHarness harness) =>
            harness.Server.Fetches.Where(f => f.Bucket == BucketName).ToList();

        private static ClusterMapBuilder OneNodeBucketMap(ulong rev) =>
            ClusterMapBuilder.Bucket(BucketName).Rev(rev).Nodes(1, n => n.Kv().Query());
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
