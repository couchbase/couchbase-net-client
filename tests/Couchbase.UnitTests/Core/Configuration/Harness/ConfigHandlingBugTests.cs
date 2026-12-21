#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Bootstrapping;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Connections.Channels;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Sharding;
using Couchbase.Diagnostics;
using Couchbase.KeyValue;
using Couchbase.Management.Buckets;
using Couchbase.Test.Common.Configuration;
using Couchbase.Test.Common.Configuration.Model;
using Couchbase.Test.Common.Configuration.Scenarios;
using Couchbase.Test.Common.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Couchbase.UnitTests.Core.Configuration.Harness.ConfigHarnessTests;
using static Couchbase.UnitTests.Core.Configuration.Harness.ConfigPushTests;
using static Couchbase.UnitTests.Core.Configuration.Harness.RealConnectionTests;

namespace Couchbase.UnitTests.Core.Configuration.Harness
{
    /// <summary>
    /// Each test asserts the correct behaviour for a known config handling bug, so it fails until the bug is fixed.
    /// </summary>
    public class ConfigHandlingBugTests
    {
        private const string OtherBucket = "inventory";

        /// <summary>
        /// The real time a bucket gets to apply a pushed map while one of its nodes hangs. Two passes can each wait out
        /// the shortest config fetch timeout on the hung node.
        /// </summary>
        private static readonly TimeSpan HungNodeDeadline = TimeSpan.FromSeconds(3);

        /// <summary>
        /// Gives the shortest config fetch timeout, which is 1 s.
        /// </summary>
        private static readonly TimeSpan FastestPollInterval = TimeSpan.FromSeconds(1);

        // Bug 1
        [Fact]
        public async Task NewerGlobalMap_WithSameHosts_ReplacesGlobalConfig()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());

            await harness.ApplyGlobalAsync(GlobalMap(20).Node("node-0.example.com", n => n.Query(9093)).BuildCluster());

            Assert.Equal(Rev(20), harness.GlobalVersion);
        }

        // Bug 1
        [Fact]
        public async Task OlderGlobalMap_AfterNewerOne_LeavesNodesAtNewerRev()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(BucketMap());
            Assert.Equal([Node0, Node1], harness.Bucket(BucketName).Nodes);
            Assert.Equal([Node0, Node1, QueryNode], harness.Nodes.Select(n => n.Name));

            await harness.ApplyGlobalAsync(GlobalMap(20).Node("node-0.example.com", n => n.Query(9093)).BuildCluster());
            await harness.ApplyGlobalAsync(GlobalMap(15).BuildCluster());

            Assert.All(harness.Nodes, n => Assert.Equal(Rev(20), n.Version));
            Assert.Equal(9093, harness.Nodes[0].QueryUri!.Port);
        }

        // Bug 1
        [Fact]
        public async Task OlderGlobalMap_AfterNewerOneRemovedHost_DoesNotRecreateIt()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.ApplyGlobalAsync(GlobalMap(20).RemoveNode(QueryNode).BuildCluster());

            await harness.ApplyGlobalAsync(GlobalMap(15).BuildCluster());

            Assert.DoesNotContain(QueryNode, harness.Nodes.Select(n => n.Hostname));
            Assert.Equal(3, harness.NodesCreated);
        }

        // Bug 1
        [Fact]
        public async Task NewerGlobalMap_WithNewClusterCapability_IsVisibleOnGlobalConfig()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());

            await harness.ApplyGlobalAsync(GlobalMap(20).ClusterCapabilities("n1ql", "enhancedPreparedStatements").BuildCluster());

            Assert.True(harness.Context.GlobalConfig.HasClusterCap("n1ql.enhancedPreparedStatements"),
                "GlobalConfig does not have the n1ql.enhancedPreparedStatements capability of rev 20.");
        }

        // Bug 1
        [Fact]
        public async Task Polling_WithLaggingNode_LeavesNodesAtNewestRev()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), pollInterval: PollInterval);
            harness.Server.SetMap(GlobalMap(20).Node(Node0, n => n.Query(9093)), Node0, Node1);
            await harness.StartPollingAsync();
            await harness.AdvanceAsync(PollInterval);

            // Node-1 now lags on rev 15 and node-0 fails, so the next poll gets rev 15 from node-1 after rev 20.
            harness.Server.SetMap(GlobalMap(15), Node1);
            harness.Server.FailFetchesAfter(0, Node0);
            await harness.AdvanceAsync(PollInterval);

            Assert.All(harness.Nodes, n => Assert.Equal(Rev(20), n.Version));
            Assert.Equal(9093, harness.Nodes[0].QueryUri!.Port);
        }

        // NCBC-4467
        // The cluster was renamed at rev 20, and a lagging node then sends the bucket map of rev 15 with the old name.
        [Fact]
        public async Task OlderBucketMap_AfterRename_KeepsNewClusterLabels()
        {
            await using var harness = ConfigHarness.Create(GlobalMap().ClusterLabels("old-name", "uuid-1"));
            await harness.OpenBucketAsync(BucketMap().ClusterLabels("old-name", "uuid-1")).WaitAsync(Timeout);
            harness.Publish(GlobalMap(20).ClusterLabels("new-name", "uuid-1"));
            await harness.DrainAsync().WaitAsync(Timeout);
            Assert.Equal("new-name", harness.Context.ClusterLabels?.ClusterName);

            harness.Publish(BucketMap(15).ClusterLabels("old-name", "uuid-1"));
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(15), harness.Bucket(BucketName).Version);
            Assert.Equal("new-name", harness.Context.ClusterLabels?.ClusterName);
            Assert.Equal("uuid-1", harness.Context.ClusterLabels?.ClusterUuid);
        }

        // NCBC-4478
        // A bucket that closes leaves the open buckets first and unsubscribes from the config handler after. A reopen of
        // the same bucket between the two steps subscribes while the closed bucket still holds the HTTP streaming listener
        // of that name. The reopened bucket must still have a listener that starts when the refresher falls back to HTTP.
        [Fact]
        public async Task NCBC4478_BucketReopenedBeforeTheCloseUnsubscribes_StartsItsHttpListener()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), bootstrap: BootstrapMode.Sdk);
            var closed = await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);

            using var hold = harness.HoldNextUnsubscribe(BucketName);
            var close = Task.Run(closed.Dispose);
            await hold.Reached.WaitAsync(Timeout);
            var reopened = await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            hold.Release();
            await close.WaitAsync(Timeout);

            harness.StartHttpStreaming(BucketName);

            Assert.NotSame(closed, reopened);
            Assert.True(harness.IsHttpStreaming(reopened), "The reopened bucket has no HTTP streaming listener.");
            Assert.False(harness.IsHttpStreaming(closed));
        }

        // Bug 3
        [Fact]
        public async Task NotMyVBucketBody_WithHostPlaceholder_UsesNodeHost()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            // A bucket config lists every node of the cluster, so both maps list the query node too.
            var bucket = await harness.OpenBucketAsync(ClusterMapBuilder.Bucket(BucketName).Rev(10)
                .Nodes(2, n => n.Kv().Query()).Node(QueryNode, n => n.Query()));
            var key = Enumerable.Range(0, 100).Select(i => $"key-{i}")
                .First(k => bucket.KeyMapper!.MapKey(k).LocatePrimary()?.Host == Node0);

            // Node-0 names itself $HOST in the body, like a server with no hostname set.
            harness.Server.NotMyVBucket(Node0, ClusterMapBuilder.Bucket(BucketName).Rev(11)
                .Node(NodeBuilder.HostPlaceholder, n => n.Uuid("node-uuid-0").Kv().Query())
                .Node(Node1, n => n.Uuid("node-uuid-1").Kv().Query())
                .Node(QueryNode, n => n.Query())
                .VBuckets(1024, replicas: 2));
            // Only the not-my-vbucket reply matters, so the Get stops once its config is published.
            // Its retries wait on the harness clock, which does not move here.
            using var cts = new System.Threading.CancellationTokenSource();
            var get = Record.ExceptionAsync(() => bucket.DefaultCollection().GetAsync(key, o => o.CancellationToken(cts.Token)));
            await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
            cts.Cancel();
            await get;
            await harness.DrainAsync();

            // The SDK turns a hostname that still holds $HOST into localhost, so check every host.
            Assert.Equal([Node0, Node1, QueryNode], harness.Nodes.Select(n => n.Hostname));
            Assert.Equal([Node0, Node1], harness.Bucket(BucketName).Nodes);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.Equal([$"{Node0}:11210", $"{Node1}:11210"], bucket.CurrentConfig!.VBucketServerMap.ServerList);
        }

        // Bug 4
        [Fact]
        public async Task BucketMap_WithIgnoreRevAndSameRev_IsApplied()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap());

            // A DNS SRV rebootstrap can reach a cluster whose map has the same rev.
            var config = BucketMap().VBuckets(1024, replicas: 2).Build();
            config.IgnoreRev = true;
            await harness.ApplyBucketAsync(BucketName, config);

            Assert.Equal(2, bucket.CurrentConfig!.VBucketServerMap.NumReplicas);
        }

        // Bug 5, NCBC-4414
        // A connect to a new node cannot fail the apply. The node joins and its pool connects once the host answers.
        [Fact]
        public async Task BucketMap_WithANodeThatRefusesConnections_IsAppliedAndTheNodeConnectsLater()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            var next = BucketMap(11).Node(Node3);
            harness.Server.SetMap(next);
            harness.Server.Refuse(Node3, true);

            harness.Publish(next);
            await harness.DrainAsync().WaitAsync(Timeout);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.Contains(Node3, harness.Bucket(BucketName).Nodes);

            harness.Server.Refuse(Node3, false);
            var connected = await harness.AdvanceUntilAsync(
                () => harness.HostsWithBucketConnection(BucketName).Contains(Node3), TimeSpan.FromSeconds(10)).WaitAsync(Timeout);

            Assert.True(connected, $"{Node3} accepts connections, but has no bucket connection. {harness.Server.Counters(Node3)}");
            Assert.Equal(0, harness.NodeCreationAttempts(Node3));
        }

        // Bug 5, NCBC-4414
        // A node that stays unreachable is in the bucket until a map drops it. That map applies and disposes the node.
        [Fact]
        public async Task BucketMap_WithNodeThatStaysUnreachable_AppliesTheNextMapWithoutIt()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            var withNode3 = BucketMap(11).Node(Node3);
            harness.Server.SetMap(withNode3);
            harness.Server.Refuse(Node3, true);
            harness.Publish(withNode3);
            await harness.DrainAsync().WaitAsync(Timeout);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            var node3 = bucket.Nodes.Single(n => harness.Server.NodeAt(n.EndPoint) == Node3);
            Assert.True(node3.IsAwaitingFirstConnection);

            harness.Publish(BucketMap(12).VBuckets(1024, replicas: 2));
            await harness.DrainAsync().WaitAsync(Timeout);

            var view = harness.Bucket(BucketName);
            Assert.Equal(Rev(12), view.Version);
            Assert.Equal([Node0, Node1], view.Nodes);
            Assert.Equal(2, bucket.CurrentConfig!.VBucketServerMap.NumReplicas);
            Assert.True(node3.IsDead);
            // Three cluster nodes, the two bucket nodes, and the cluster and bucket nodes of node-3.
            Assert.Equal(7, harness.NodesCreated);
        }

        // Bug 6
        [Fact]
        public async Task BucketMap_WithOnlyNewRev_BecomesCurrentConfig()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(BucketMap());

            harness.Publish(BucketMap(11));
            await harness.DrainAsync();

            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
        }

        // Bug 6
        [Fact]
        public async Task BucketMap_WithOnlyNewBucketCapability_BecomesCurrentConfig()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap());

            harness.Publish(BucketMap(11).BucketCapabilities("rangeScan"));
            await harness.DrainAsync();

            Assert.True(bucket.CurrentConfig!.HasBucketCap("rangeScan"),
                $"The bucket config at rev {bucket.CurrentConfig.ConfigVersion} does not have the rangeScan capability of rev 11.");
        }

        // Bug 10
        [Fact]
        public async Task ExternalNetwork_BucketMapWithNodeMissingAlternateAddress_IsApplied()
        {
            await using var harness = ConfigHarness.Create(External(ClusterMapBuilder.Global().Rev(10)),
                options => options.NetworkResolution = NetworkResolution.External);
            await harness.OpenBucketAsync(External(ClusterMapBuilder.Bucket(BucketName).Rev(10)));

            // A node added on Kubernetes can show up before its alternate address does.
            harness.Publish(External(ClusterMapBuilder.Bucket(BucketName).Rev(11)).Node("node-2.example.com"));
            await harness.DrainAsync();

            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.All(harness.Nodes.Where(n => n.Hostname.StartsWith("203.0.113.")),
                n => Assert.Equal(Rev(11), n.Version));
        }

        // NCBC-4421, decision 2
        // The app asks for the external network before any node has an external address. The SDK runs on the default
        // addresses and makes no pick. The first maps with external addresses move every node to them, and after that a
        // map with no external address is ignored.
        [Fact]
        public async Task NCBC4421_ExternalNetworkThatNoNodeHasYet_RunsOnDefaultUntilAMapHasIt()
        {
            await using var harness = ConfigHarness.Create(DefaultOnly(ClusterMapBuilder.Global().Rev(10)),
                options => options.NetworkResolution = NetworkResolution.External, bootstrap: BootstrapMode.Sdk);
            var bucket = await harness.OpenBucketAsync(DefaultOnly(ClusterMapBuilder.Bucket(BucketName).Rev(10)))
                .WaitAsync(Timeout);

            Assert.Null(harness.PickedNetwork);
            Assert.Equal(NetworkResolution.Default, harness.Context.GlobalConfig.NetworkResolution);
            Assert.Equal(NetworkResolution.Default, bucket.CurrentConfig!.NetworkResolution);
            Assert.All(harness.Nodes, n => Assert.Equal((n.Name, 11210), (n.EndPoint.Host, n.EndPoint.Port)));
            Assert.Equal([$"{Node0}:11210", $"{Node1}:11210"], bucket.CurrentConfig.VBucketServerMap.ServerList);

            harness.Server.SetMap(External(ClusterMapBuilder.Global().Rev(11)));
            harness.Server.SetMap(External(ClusterMapBuilder.Bucket(BucketName).Rev(11)));
            harness.Server.PushBrief(Node0, 1, 11);
            await harness.WaitForClusterPublishedAsync(Rev(11), Timeout);
            await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
            await harness.DrainAsync();

            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            Assert.Equal(NetworkResolution.External, harness.Context.GlobalConfig.NetworkResolution);
            Assert.Equal(NetworkResolution.External, bucket.CurrentConfig!.NetworkResolution);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.All(harness.Nodes, n => Assert.True(IsExternal(n.EndPoint), $"Node {n.Name} is still on {n.EndPoint}."));
            Assert.Equal([Node0, Node1], harness.Nodes.Select(n => n.Name).Distinct());
            Assert.Equal([Node0, Node1], harness.Bucket(BucketName).Nodes);
            Assert.All(harness.BucketNodes(BucketName), n => Assert.True(IsExternal(n.EndPoint), $"Bucket node {n.Name} is on {n.EndPoint}."));
            Assert.Equal(["203.0.113.10:32210", "203.0.113.11:32210"], bucket.CurrentConfig.VBucketServerMap.ServerList);

            harness.Server.SetMap(DefaultOnly(ClusterMapBuilder.Global().Rev(12)));
            harness.Server.SetMap(DefaultOnly(ClusterMapBuilder.Bucket(BucketName).Rev(12)));
            harness.Server.PushBrief(Node0, 1, 12);
            // Each refresher asks again for the pushed version a bounded number of times, then gives up.
            await harness.AdvanceAsync(TimeSpan.FromSeconds(15)).WaitAsync(Timeout);

            Assert.Contains(harness.Server.Fetches, f => f.Bucket is null && f.Served == Rev(12));
            Assert.Contains(harness.Server.Fetches, f => f.Bucket == BucketName && f.Served == Rev(12));
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            Assert.Equal(Rev(11), harness.GlobalVersion);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.All(harness.Nodes, n => Assert.True(IsExternal(n.EndPoint), $"Node {n.Name} moved to {n.EndPoint}."));
            Assert.Equal(["203.0.113.10:32210", "203.0.113.11:32210"], bucket.CurrentConfig!.VBucketServerMap.ServerList);
        }

        // NCBC-4421, decision 3
        // After the pick of the external network, the polled maps have no node with an external address. The SDK ignores
        // them, keeps its config and its nodes, and keeps polling. An ignored map is not a failed fetch, so no rebootstrap
        // starts, which the DNS SRV connection string would show as a new lookup. A later map on the external network
        // applies. With auto the DNS SRV records name the external addresses, as for a client outside the network.
        [Theory]
        [InlineData(NetworkResolution.External)]
        [InlineData(NetworkResolution.Auto)]
        public async Task NCBC4421_PolledMapsWithNoNodeOnThePickedNetwork_AreIgnoredAndStartNoRebootstrap(string network)
        {
            await using var harness = ConfigHarness.Create(External(ClusterMapBuilder.Global().Rev(10)),
                options => options.NetworkResolution = network, pollInterval: PollInterval, bootstrap: BootstrapMode.Sdk,
                dnsSrv: true, dnsSrvRecords: network == NetworkResolution.Auto ? ExternalDnsSrvRecords : null);
            await harness.StartPollingAsync().WaitAsync(Timeout);
            var bucket = await harness.OpenBucketAsync(External(ClusterMapBuilder.Bucket(BucketName).Rev(10)))
                .WaitAsync(Timeout);
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            var lookups = harness.DnsSrvLookups;
            harness.Server.ClearFetches();

            harness.Server.SetMap(DefaultOnly(ClusterMapBuilder.Global().Rev(11)));
            harness.Server.SetMap(DefaultOnly(ClusterMapBuilder.Bucket(BucketName).Rev(11)));
            await harness.AdvanceAsync(PollPasses(4)).WaitAsync(Timeout);

            var fetches = harness.Server.Fetches;
            Assert.True(fetches.Count(f => f.Bucket is null && f.Served == Rev(11)) >= 3,
                $"The cluster refresher did not keep polling. Fetches [{string.Join(", ", fetches)}].");
            Assert.Contains(fetches, f => f.Bucket == BucketName && f.Served == Rev(11));
            Assert.Equal(lookups, harness.DnsSrvLookups);
            Assert.True(harness.Context.Rebootstrapper.LastRebootstrap.IsCompleted, "A rebootstrap is running.");
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            Assert.Equal(Rev(10), harness.GlobalVersion);
            Assert.Equal(Rev(10), harness.Bucket(BucketName).Version);
            Assert.Equal([Node0, Node1], harness.Nodes.Select(n => n.Name).Distinct());
            Assert.All(harness.Nodes, n => Assert.True(IsExternal(n.EndPoint), $"Node {n.Name} moved to {n.EndPoint}."));
            Assert.Equal(["203.0.113.10:32210", "203.0.113.11:32210"], bucket.CurrentConfig!.VBucketServerMap.ServerList);

            harness.Server.SetMap(External(ClusterMapBuilder.Global().Rev(12)));
            harness.Server.SetMap(External(ClusterMapBuilder.Bucket(BucketName).Rev(12)));
            var applied = await harness.AdvanceUntilAsync(
                () => harness.GlobalVersion == Rev(12) && harness.Bucket(BucketName).Version == Rev(12),
                PollPasses(4)).WaitAsync(Timeout);

            Assert.True(applied, $"The SDK is at cluster {harness.GlobalVersion} and bucket {harness.Bucket(BucketName).Version}.");
            Assert.Equal(lookups, harness.DnsSrvLookups);
            Assert.All(harness.Nodes, n => Assert.True(IsExternal(n.EndPoint), $"Node {n.Name} moved to {n.EndPoint}."));
        }

        // NCBC-4421, decision 3
        // After the pick of the external network, a node pushes a new version, and the map of that version has no node
        // with an external address. Each fetch of it is ignored, which the refresher reads as "the server has nothing
        // newer". So it asks every node again with a growing delay, a bounded number of times, then gives up with no
        // rebootstrap. A later version on the external network applies.
        // The delay to the next pass starts when a pass ends. With only the bucket map ignored, the bucket refresher has
        // the only due timers, the clock moves only between its passes, and the time of the give up is exact. With the
        // cluster map ignored too, the clock can move to a timer of the cluster refresher while a bucket pass still runs
        // on its thread, and that pass then ends at a later clock time. So that row only checks that neither refresher
        // gives up sooner than the sum of the delays. Both rows check the same fetches.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NCBC4421_PushedVersionWhoseMapHasNoNodeOnThePickedNetwork_IsRetriedThenDropped(bool clusterMapIgnoredToo)
        {
            await using var harness = ConfigHarness.Create(External(ClusterMapBuilder.Global().Rev(10)),
                options => options.NetworkResolution = NetworkResolution.External, bootstrap: BootstrapMode.Sdk, dnsSrv: true);
            await harness.OpenBucketAsync(External(ClusterMapBuilder.Bucket(BucketName).Rev(10))).WaitAsync(Timeout);
            var lookups = harness.DnsSrvLookups;
            harness.Server.ClearFetches();
            // A pass asks each of the two bucket nodes, and the refresher runs one pass and then its retries.
            var fetchesUntilGiveUp = (ConfigRefresher.MaxNullConfigRetries + 1) * 2;
            var timeUntilGiveUp = TimeSpan.FromTicks(Enumerable.Range(0, ConfigRefresher.MaxNullConfigRetries)
                .Sum(retry => ConfigRefresher.GetNullConfigRetryDelay(retry).Ticks));
            int IgnoredBucketFetches() => harness.Server.Fetches.Count(f => f.Bucket == BucketName && f.Served == Rev(11));
            int IgnoredClusterFetches() => harness.Server.Fetches.Count(f => f.Bucket is null && f.Served == Rev(11));
            // The cluster has the same two nodes, and its refresher can end its last pass after the bucket refresher.
            bool GaveUp() => IgnoredBucketFetches() == fetchesUntilGiveUp
                             && (!clusterMapIgnoredToo || IgnoredClusterFetches() == fetchesUntilGiveUp);
            // Each refresher can fall behind the timers of the other, at most by the whole schedule of the other.
            var lateWork = clusterMapIgnoredToo ? timeUntilGiveUp : TimeSpan.FromSeconds(1);

            harness.Server.SetMap(clusterMapIgnoredToo
                ? DefaultOnly(ClusterMapBuilder.Global().Rev(11))
                : External(ClusterMapBuilder.Global().Rev(11)));
            harness.Server.SetMap(DefaultOnly(ClusterMapBuilder.Bucket(BucketName).Rev(11)));
            var clusterVersion = clusterMapIgnoredToo ? Rev(10) : Rev(11);
            var pushed = harness.Clock.GetUtcNow();
            harness.Server.PushBrief(Node0, 1, 11);
            var gaveUp = await harness.AdvanceUntilAsync(GaveUp, timeUntilGiveUp + lateWork).WaitAsync(Timeout);

            Assert.True(gaveUp, $"Rev 11 was fetched {IgnoredBucketFetches()} times for the bucket and {IgnoredClusterFetches()} times "
                                + $"for the cluster, not {fetchesUntilGiveUp}.");
            if (clusterMapIgnoredToo)
            {
                Assert.InRange(harness.Clock.GetUtcNow() - pushed, timeUntilGiveUp, timeUntilGiveUp + lateWork);
            }
            else
            {
                Assert.Equal(pushed + timeUntilGiveUp, harness.Clock.GetUtcNow());
            }
            Assert.Contains(harness.Server.Fetches, f => f.Bucket is null && f.Served == Rev(11));

            harness.Server.ClearFetches();
            await harness.AdvanceAsync(TimeSpan.FromSeconds(10)).WaitAsync(Timeout);

            Assert.True(harness.Server.Fetches.Count == 0,
                $"The refreshers kept fetching after they gave up. Fetches [{string.Join(", ", harness.Server.Fetches)}].");
            Assert.Equal(lookups, harness.DnsSrvLookups);
            Assert.False(harness.HasDispatched(BucketName, Rev(11)));
            Assert.Equal(clusterVersion, harness.GlobalVersion);
            Assert.Equal(Rev(10), harness.Bucket(BucketName).Version);

            harness.Server.SetMap(External(ClusterMapBuilder.Global().Rev(12)));
            harness.Server.SetMap(External(ClusterMapBuilder.Bucket(BucketName).Rev(12)));
            harness.Server.PushBrief(Node0, 1, 12);
            await harness.WaitForClusterPublishedAsync(Rev(12), Timeout);
            await harness.WaitForPublishedAsync(BucketName, Rev(12), Timeout);
            await harness.DrainAsync();

            Assert.Equal(Rev(12), harness.GlobalVersion);
            Assert.Equal(Rev(12), harness.Bucket(BucketName).Version);
            Assert.Equal(lookups, harness.DnsSrvLookups);
        }

        // NCBC-4421, decision 3
        // After the pick of the external network, a node refuses a Get with not-my-vbucket, and the map in the reply has
        // no node with an external address. The SDK ignores that map and retries the Get as for a reply with no map.
        [Fact]
        public async Task NCBC4421_NotMyVBucketBodyWithNoNodeOnThePickedNetwork_IsIgnoredAndTheOperationRetries()
        {
            await using var harness = ConfigHarness.Create(External(ClusterMapBuilder.Global().Rev(10)),
                options => options.NetworkResolution = NetworkResolution.External);
            var bucket = await harness.OpenBucketAsync(External(ClusterMapBuilder.Bucket(BucketName).Rev(10)));
            var key = KeyOn(bucket, "203.0.113.10");
            harness.Server.NotMyVBucket(Node0, DefaultOnly(ClusterMapBuilder.Bucket(BucketName).Rev(11)).VBuckets(1024, replicas: 1));

            var get = Record.ExceptionAsync(() => bucket.DefaultCollection().GetAsync(key));
            Assert.True(await harness.AdvanceUntilAsync(() => get.IsCompleted, RetryLimit).WaitAsync(Timeout), "The Get did not finish.");
            await harness.DrainAsync();

            Assert.IsType<DocumentNotFoundException>(await get);
            Assert.Equal(2, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.Equal(0, harness.Server.ReceivedCount(Node1, OpCode.Get));
            Assert.False(harness.HasDispatched(BucketName, Rev(11)));
            Assert.Equal(Rev(10), harness.Bucket(BucketName).Version);
            Assert.Equal(["203.0.113.10:32210", "203.0.113.11:32210"], bucket.CurrentConfig!.VBucketServerMap.ServerList);
        }

        // Bug 11
        [Fact]
        public async Task BucketMap_WithOnlyServerGroupChange_UpdatesServerGroups()
        {
            var map = BucketMap()
                .Node("node-0.example.com", n => n.ServerGroup("group-1"))
                .Node("node-1.example.com", n => n.ServerGroup("group-2"));
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(map);
            Assert.Equal(["node-1.example.com:11210"], harness.Bucket(BucketName).ServerGroups["group-2"]);

            harness.Publish(map.Clone().Rev(11).Node("node-1.example.com", n => n.ServerGroup("group-1")));
            await harness.DrainAsync();

            Assert.Equal(["node-0.example.com:11210", "node-1.example.com:11210"],
                harness.Bucket(BucketName).ServerGroups["group-1"]);
        }

        // Bug 12
        [Fact]
        public async Task ExternalNetwork_ServerGroupsAfterBucketMapApplied_MapToNodes()
        {
            await using var harness = ConfigHarness.Create(External(ClusterMapBuilder.Global().Rev(10)),
                options => options.NetworkResolution = NetworkResolution.External);
            var bucket = await harness.OpenBucketAsync(WithServerGroups(External(ClusterMapBuilder.Bucket(BucketName).Rev(10))));
            harness.Server.SetMap(WithServerGroups(External(ClusterMapBuilder.Bucket(BucketName).Rev(11)).VBuckets(1024, replicas: 0)));

            harness.Server.PushBrief(Node0, 1, 11);
            await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
            await harness.DrainAsync();

            Assert.Equal(Rev(11), bucket.CurrentConfig!.ConfigVersion);
            Assert.Null(Record.Exception(() => bucket.CurrentConfig.ServerGroupNodeIndexes));
            var groups = harness.Bucket(BucketName).ServerGroups;
            Assert.Equal(["203.0.113.10:32210"], groups["group-1"]);
            Assert.Equal(["203.0.113.11:32210"], groups["group-2"]);
        }

        // Bug 17
        [Theory]
        [InlineData(NetworkResolution.External)]
        [InlineData(NetworkResolution.Auto)]
        public async Task NewerGlobalMap_WithNewFirstNodeWithoutAlternateAddress_KeepsExternalNetwork(string network)
        {
            await using var harness = ConfigHarness.Create(
                WithAlternateAddresses(ClusterMapBuilder.Global().Rev(10), 1, 2),
                options =>
                {
                    options.NetworkResolution = network;
                    options.ConnectionString = "couchbase://203.0.113.11:32210";
                });
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);

            var next = ClusterMapBuilder.Global().Rev(11).Node("node-0.example.com", n => n.Uuid("node-uuid-0"));
            harness.Publish(WithAlternateAddresses(next, 1, 2));
            await harness.DrainAsync();

            Assert.Equal(Rev(11), harness.GlobalVersion);
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            Assert.Equal(NetworkResolution.External, harness.Context.GlobalConfig.NetworkResolution);
        }

        // Bug 17
        [Theory]
        [InlineData(NetworkResolution.External)]
        [InlineData(NetworkResolution.Auto)]
        public async Task NewerGlobalMap_WhereFirstNodeLosesAlternateAddress_KeepsExternalNetwork(string network)
        {
            await using var harness = ConfigHarness.Create(
                WithAlternateAddresses(ClusterMapBuilder.Global().Rev(10), 0, 1),
                options =>
                {
                    options.NetworkResolution = network;
                    options.ConnectionString = "couchbase://203.0.113.10:32210";
                });
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);

            var next = ClusterMapBuilder.Global().Rev(11).Node("node-0.example.com", n => n.Uuid("node-uuid-0"));
            harness.Publish(WithAlternateAddresses(next, 1));
            await harness.DrainAsync();

            Assert.Equal(Rev(11), harness.GlobalVersion);
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            Assert.Equal(NetworkResolution.External, harness.Context.GlobalConfig.NetworkResolution);
        }

        // Bug 18
        [Fact]
        public async Task BucketMap_WithDataNodeOutsideBucket_MapsServerGroupsToBucketNodes()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(WithServerGroups(BucketMap()));

            // The node joined the cluster but not yet the bucket, like at the start of a Capella scale out.
            harness.Publish(WithServerGroups(BucketMap(11))
                .Node("node-3.example.com", n => n.Uuid("node-uuid-3").Kv().ServerGroup("group-1").OutsideBucket()));
            await harness.DrainAsync();

            Assert.Equal(Rev(11), bucket.CurrentConfig!.ConfigVersion);
            Assert.Null(Record.Exception(() => bucket.CurrentConfig.ServerGroupNodeIndexes));
            var groups = harness.Bucket(BucketName).ServerGroups;
            Assert.Equal(["node-0.example.com:11210"], groups["group-1"]);
            Assert.Equal(["node-1.example.com:11210"], groups["group-2"]);
        }

        // Bug 19
        [Fact]
        public async Task BucketMap_WithForwardMap_GivesEachForwardVBucketOneEntryPerReplica()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());

            var bucket = await harness.OpenBucketAsync(BucketMap().ForwardMap());

            var forward = Assert.IsType<VBucketKeyMapper>(bucket.KeyMapper).GetVBucketsForwards();
            Assert.NotEmpty(forward);
            Assert.Equal([1], forward.Select(v => ((VBucket)v).Replicas.Length).Distinct());
        }

        // Bug 19, NCBC-4425
        // The old node refuses with no config body. The held config is still the one the send was mapped with, so the
        // retry goes to the node of the forward map.
        [Fact]
        public async Task NotMyVBucket_OnTheSameConfig_RetriesOnTheForwardNode()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap().VBucketMap(Chains(0, 1)).ForwardMap(Chains(1, 0)));
            harness.Server.NotMyVBucket(Node0);

            await GetAfterRefusalAsync(harness, bucket);

            Assert.Equal(1, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.Equal(1, harness.Server.ReceivedCount(Node1, OpCode.Get));
        }

        // Bug 19, NCBC-4425
        // A new revision comes in after the refusal. It still has a forward map and the key's vBucket has not moved yet,
        // while the other vBuckets have. The retry follows the current map of the new revision.
        [Fact]
        public async Task NotMyVBucket_ThenNewConfigWithVBucketNotMoved_RetriesOnTheCurrentNode()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap().VBucketMap(Chains(0, 1)).ForwardMap(Chains(1, 0)));
            var vBucket = ((VBucket)bucket.KeyMapper!.MapKey(RefusedKey)).Index;
            harness.Server.NotMyVBucket(Node0);

            var get = Record.ExceptionAsync(() => bucket.DefaultCollection().GetAsync(RefusedKey));
            await harness.WaitUntilAsync(() => harness.Server.ReceivedCount(Node0, OpCode.Get) == 1, Timeout, "The refused Get");
            await harness.SettleAsync();
            var partialMove = Chains(1, 0);
            partialMove[vBucket] = [0, 1];
            await harness.ApplyBucketAsync(BucketName, BucketMap(11).VBucketMap(partialMove).ForwardMap(Chains(1, 0)).Build());
            Assert.True(await harness.AdvanceUntilAsync(() => get.IsCompleted, RetryLimit), "The Get did not finish.");
            Assert.IsType<DocumentNotFoundException>(await get);

            Assert.Equal(2, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.Equal(0, harness.Server.ReceivedCount(Node1, OpCode.Get));
        }

        // Bug 19, NCBC-4425
        [Fact]
        public async Task NotMyVBucket_WithNoForwardActive_RetriesOnTheCurrentNode()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap().VBucketMap(Chains(0, 1)).ForwardMap(Chains(-1, 1)));
            harness.Server.NotMyVBucket(Node0);

            await GetAfterRefusalAsync(harness, bucket);

            Assert.Equal(2, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.Equal(0, harness.Server.ReceivedCount(Node1, OpCode.Get));
        }

        // Bug 19, NCBC-4425
        [Fact]
        public async Task NotMyVBucket_WithNoForwardMap_RetriesOnTheCurrentNode()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap().VBucketMap(Chains(0, 1)));
            harness.Server.NotMyVBucket(Node0);

            await GetAfterRefusalAsync(harness, bucket);

            Assert.Equal(2, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.Equal(0, harness.Server.ReceivedCount(Node1, OpCode.Get));
        }

        // NCBC-4469
        // A node refuses a Get with not-my-vbucket and a map at or below the applied version. The SDK drops the map
        // before the config handler, so the bucket keeps its config, and the Get retries on that config.
        [Theory]
        [InlineData(10ul)]
        [InlineData(9ul)]
        public async Task NCBC4469_NotMyVBucketBodyThatIsNotNewer_IsDroppedAndTheOperationRetries(ulong bodyRev)
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap().VBucketMap(Chains(0, 1)));
            var applied = bucket.ConfigSnapshot;
            harness.ForgetDispatched();
            harness.Server.NotMyVBucket(Node0, BucketMap(bodyRev).VBucketMap(Chains(1, 0)));

            await GetAfterRefusalAsync(harness, bucket);
            await harness.DrainAsync();

            Assert.Equal(2, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.Equal(0, harness.Server.ReceivedCount(Node1, OpCode.Get));
            Assert.Same(applied, bucket.ConfigSnapshot);
            Assert.False(harness.HasDispatched(BucketName, Rev(bodyRev)));
        }

        // Bug 19, NCBC-4425
        // A new config moves node 1 to the end of the server list, so its old position names node 2, which holds no
        // copy. The retry of the replica read goes to node 1, which still holds the first replica.
        [Fact]
        public async Task ReplicaRead_ThenServerListOrderChanges_RetriesOnTheReplicaNode()
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10));
            var bucket = await harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10)
                .VBucketMap(Chains(0, 1)));
            harness.Server.NotMyVBucket(Node1);

            var read = Record.ExceptionAsync(() => bucket.DefaultCollection().GetAnyReplicaAsync(RefusedKey));
            await harness.WaitUntilAsync(() => harness.Server.ReceivedCount(Node1, OpCode.ReplicaRead) == 1, Timeout,
                "The refused replica read");
            await harness.SettleAsync();
            var reordered = ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 11)
                .RemoveNode(Node1)
                .Node(Node1, n => n.Uuid("node-uuid-1").Kv().Query())
                .VBucketMap(Chains(0, 2));
            await harness.ApplyBucketAsync(BucketName, reordered.Build());
            Assert.True(await harness.AdvanceUntilAsync(() => read.IsCompleted, RetryLimit), "The replica read did not finish.");
            Assert.IsType<DocumentUnretrievableException>(await read);

            Assert.Equal(2, harness.Server.ReceivedCount(Node1, OpCode.ReplicaRead));
            Assert.Equal(0, harness.Server.ReceivedCount(Node2, OpCode.ReplicaRead));
        }

        // Bug 19, NCBC-4425
        // The first replica moves from node 1 to node 2 in the forward map. The held config is still the one that
        // refused the read, so the retry goes to the first replica of the forward chain.
        [Fact]
        public async Task ReplicaRead_NotMyVBucketOnTheSameConfig_RetriesOnTheForwardReplica()
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10));
            var bucket = await harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10)
                .VBucketMap(Chains(0, 1)).ForwardMap(Chains(0, 2)));
            harness.Server.NotMyVBucket(Node1);

            var read = Record.ExceptionAsync(() => bucket.DefaultCollection().GetAnyReplicaAsync(RefusedKey));
            Assert.True(await harness.AdvanceUntilAsync(() => read.IsCompleted, RetryLimit), "The replica read did not finish.");
            Assert.IsType<DocumentUnretrievableException>(await read);

            Assert.Equal(1, harness.Server.ReceivedCount(Node1, OpCode.ReplicaRead));
            Assert.Equal(1, harness.Server.ReceivedCount(Node2, OpCode.ReplicaRead));
        }

        // Bug 19, NCBC-4425
        // The same move as above for a lookup-in on the replicas. The active and the replica lookups share one opcode,
        // so node 0 gets the lookup of the active only.
        [Fact]
        public async Task ReplicaLookupIn_NotMyVBucketOnTheSameConfig_RetriesOnTheForwardReplica()
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10));
            var bucket = await harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10)
                .BucketCapabilities(BucketCapabilities.SUBDOC_REPLICA_READ)
                .VBucketMap(Chains(0, 1)).ForwardMap(Chains(0, 2)));
            harness.Server.NotMyVBucket(Node1);

            var lookup = Record.ExceptionAsync(() => bucket.DefaultCollection()
                .LookupInAnyReplicaAsync(RefusedKey, [LookupInSpec.Get("name")]));
            Assert.True(await harness.AdvanceUntilAsync(() => lookup.IsCompleted, RetryLimit), "The lookup did not finish.");
            Assert.IsType<DocumentUnretrievableException>(await lookup);

            Assert.Equal(1, harness.Server.ReceivedCount(Node0, OpCode.MultiLookup));
            Assert.Equal(1, harness.Server.ReceivedCount(Node1, OpCode.MultiLookup));
            Assert.Equal(1, harness.Server.ReceivedCount(Node2, OpCode.MultiLookup));
        }

        private const string RefusedKey = "key-0";

        private const string Node2 = "node-2.example.com";

        // Covers the retry delays of a few not-my-vbucket refusals.
        private static readonly TimeSpan RetryLimit = TimeSpan.FromSeconds(1);

        // The same chain for each of the 1024 vBuckets.
        private static short[][] Chains(short active, short replica) =>
            Enumerable.Range(0, 1024).Select(_ => new[] { active, replica }).ToArray();

        // The bucket holds no documents, so the Get ends with not found once a node accepts it.
        private static async Task GetAfterRefusalAsync(ConfigHarness harness, CouchbaseBucket bucket)
        {
            var get = Record.ExceptionAsync(() => bucket.DefaultCollection().GetAsync(RefusedKey));
            Assert.True(await harness.AdvanceUntilAsync(() => get.IsCompleted, RetryLimit), "The Get did not finish.");
            Assert.IsType<DocumentNotFoundException>(await get);
        }

        // Bug 20
        // The push handler fetches the map from a random bucket node. On node-1 the fetch waits for an in-flight slot
        // with no timeout, and the hung node keeps every slot, so the fetch never ends.
        // A config fetch times out after the poll interval, and at least 1 s.
        [Fact]
        public async Task BucketMap_PushedWhileANodeHangsWithFullSlots_IsApplied()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options =>
            {
                options.KvTimeout = SmallKvTimeout;
                options.ConfigPollInterval = FastestPollInterval;
                options.Tuning.MaximumInFlightOperationsPerConnection = 1;
            }, clock: TimeProvider.System, mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            await WaitForFullPoolsAsync(harness, Node1);
            harness.Server.Hang(Node1);
            foreach (var key in KeysOn(bucket, Node1).Take(4))
            {
                _ = bucket.DefaultCollection().GetAsync(key);
            }
            await harness.WaitUntilAsync(() => BucketConnectionsOn(harness, Node1) is { Count: 2 } open && open.All(c => c.RepliesHeld == 1),
                Timeout, "Each node-1 bucket connection holding one Get");

            // Node-0 has nothing newer for the first fetch, so the bucket refresher asks node-1 in either order.
            harness.Server.SetMapAfter(1, BucketMap(11).VBuckets(1024, replicas: 2), Node0);
            harness.Server.PushBrief(Node0, 1, 11);

            await harness.WaitUntilAsync(() => harness.Bucket(BucketName).Version == Rev(11), HungNodeDeadline,
                "The bucket taking rev 11");
        }

        // Bug 20
        // The fetch on the hung node-1 times out. The push handler then drops the pushed version and waits for a newer
        // push, and polling skips bucket nodes, so nothing fetches the map again.
        // A config fetch times out after the poll interval, and at least 1 s.
        [Fact]
        public async Task BucketMap_PushedWhileANodeHangs_IsApplied()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options =>
            {
                options.KvTimeout = SmallKvTimeout;
                options.ConfigPollInterval = FastestPollInterval;
            }, clock: TimeProvider.System, mode: ConnectionMode.Real);
            await harness.OpenBucketAsync(BucketMap());
            await WaitForFullPoolsAsync(harness, Node1);
            harness.Server.Hang(Node1);

            // Node-0 has nothing newer for the first fetch, so the bucket refresher asks node-1 in either order.
            harness.Server.SetMapAfter(1, BucketMap(11).VBuckets(1024, replicas: 2), Node0);
            harness.Server.PushBrief(Node0, 1, 11);

            await harness.WaitUntilAsync(() => harness.Bucket(BucketName).Version == Rev(11), HungNodeDeadline,
                "The bucket taking rev 11");
        }

        // Bug 22
        // Polling skips a bucket connection that negotiated brief push, and once a bucket opens every kv node belongs to
        // it. So a map that comes with no push, or a push the handler dropped, never reaches the bucket.
        // The expected behaviour is the Java SDK's, which polls a bucket on its interval with push on. No RFC requires it.
        [Fact]
        public async Task BucketMap_ServedWithNoPush_IsFoundByPolling()
        {
            await using var scenario = await Scenario.On(ClusterProfile.Docker).StartAsync();

            await scenario.NoPush().FailOver("node-2", Failover.Hard).RunAsync();
        }

        // Bug 23
        // On Private Link every map node has the seed host. The bootstrap matches the map nodes to the seed node by host
        // only, so it creates no node for them and gives the seed node the adapter of each map node in turn.
        [Fact]
        public async Task PrivateLink_Bootstrap_CreatesAGlobalNodePerMapNode()
        {
            var model = ClusterModel.Create(PrivateLink, buckets: []);

            await using var harness = ConfigHarness.Create(model.Render(model.Cluster, null), ConnectThroughPrivateEndpoint,
                bootstrap: BootstrapMode.Sdk);

            AssertGlobalNodePerMapNode(harness, model.Cluster);
        }

        // Bug 23
        // A global map update finds the node of each map node by host only. On Private Link that is the first node for
        // every map node, so a new node gets no global node and the first node gets the adapter of the last map node.
        [Fact]
        public async Task PrivateLink_NewerGlobalMapWithNewNode_KeepsAGlobalNodePerMapNode()
        {
            var model = ClusterModel.Create(PrivateLink, buckets: []);
            await using var harness = ConfigHarness.Create(model.Render(model.Cluster, null), ConnectThroughPrivateEndpoint);

            model.Apply(new AddNodes(1));
            await PublishGlobalAsync(harness, model);

            AssertGlobalNodePerMapNode(harness, model.Cluster);
        }

        // Bug 23
        // The prune keeps a global node when a map node has its host. On Private Link every map node has it, so a node
        // that leaves the map keeps its global node.
        [Fact]
        public async Task PrivateLink_NewerGlobalMapWithoutANode_RemovesItsGlobalNode()
        {
            var model = ClusterModel.Create(PrivateLink, buckets: []);
            await using var harness = ConfigHarness.Create(model.Render(model.Cluster, null), ConnectThroughPrivateEndpoint);

            var leaving = model.Cluster.Nodes[^1].Hostname;
            model.Apply(new EjectNodes([leaving]));
            await PublishGlobalAsync(harness, model);

            // Only the names count, as the update also gives the adapters by host.
            var global = GlobalNodes(harness).Select(n => n.Node).ToList();
            Assert.True(global.SequenceEqual(MapNodes(model.Cluster)),
                $"{leaving} left the global map, but the global nodes are [{string.Join(", ", global)}].");
        }

        // Bug 24
        // Node-1 left the cluster. It closed its connections and every reconnect fails SELECT_BUCKET, so its pool has no
        // live connection. The push handler still picks it, and the fetch waits in a send queue that nothing reads until
        // it times out. The fetch timeout, 5 s for this poll interval, is longer than the deadline, so the bucket misses
        // the deadline.
        [Theory]
        [InlineData(ResponseStatus.Eaccess)]
        [InlineData(ResponseStatus.KeyNotFound)]
        public async Task BucketMap_PushedAfterANodeLeft_IsApplied(ResponseStatus selectBucketStatus)
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options =>
            {
                options.KvTimeout = TimeSpan.FromSeconds(10);
                options.ConfigPollInterval = TimeSpan.FromSeconds(10);
            }, clock: TimeProvider.System, mode: ConnectionMode.Real);
            await harness.OpenBucketAsync(BucketMap());
            harness.Server.Leave(Node1, selectBucketStatus);
            await harness.WaitUntilAsync(() => harness.Server.Counters(Node1) is { SelectBucketsFailed: > 0 }
                    && BucketConnectionsOn(harness, Node1).Count == 0,
                Timeout, "Node-1 failing SELECT_BUCKET with no open bucket connection");

            // Node-0 has nothing newer for the first fetch, so the bucket refresher asks node-1 in either order.
            harness.Server.SetMapAfter(1, BucketMap(11).VBuckets(1024, replicas: 2), Node0);
            harness.Server.PushBrief(Node0, 1, 11);

            await harness.WaitUntilAsync(() => harness.Bucket(BucketName).Version == Rev(11), HungNodeDeadline,
                "The bucket taking rev 11");
        }

        // NCBC-4390, NCBC-4414
        // The connect to a new node hangs. The apply waits for no connect, so the copies of the map and the map of
        // another bucket apply at once.
        [Fact]
        public async Task BucketMap_WhileTheConnectToItsNewNodeHangs_DoesNotHoldTheMapOfAnotherBucket()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.KvTimeout = LongKvTimeout,
                mode: ConnectionMode.Real);
            await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            await harness.OpenBucketAsync(BucketMap(OtherBucket)).WaitAsync(Timeout);
            var withNode3 = BucketMap(11).Node(Node3);
            harness.Server.SetMap(withNode3);
            harness.Server.HangBucketConnections(Node3);
            var created = harness.NodesCreated;

            for (var i = 0; i < 10; i++)
            {
                harness.Publish(withNode3);
            }
            harness.Publish(BucketMap(OtherBucket, 11).VBuckets(1024, replicas: 2));
            await harness.DrainAsync(HungNodeDeadline);

            Assert.Equal(Rev(11), harness.Bucket(OtherBucket).Version);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.DoesNotContain(Node3, harness.HostsWithBucketConnection(BucketName));
            // The bucket node and the cluster node of node-3, once each.
            Assert.Equal(created + 2, harness.NodesCreated);
        }

        // NCBC-4390
        // A DNS SRV rebootstrap runs this rebootstrap for each bucket. A cluster created again behind the same DNS name
        // starts at low revisions, and the bucket skipped each push at or below a version the old cluster pushed.
        [Fact]
        public async Task BriefPush_AfterARebootstrapToLowerRevisions_IsFetched()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(BucketMap());
            harness.Server.SetMap(BucketMap(100));
            // The push also wakes the cluster refresher, so wait for the bucket version, not for quiet.
            harness.Server.PushBrief(Node0, 1, 100);
            await harness.WaitForPublishedAsync(BucketName, Rev(100), Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);
            Assert.Equal(Rev(100), harness.Bucket(BucketName).Version);

            harness.Server.SetMap(BucketMap(5));
            await harness.ReloadBucketAsync(BucketName).WaitAsync(Timeout);
            Assert.Equal(Rev(5), harness.Bucket(BucketName).Version);

            harness.Server.SetMap(BucketMap(6));
            harness.Server.PushBrief(Node0, 1, 6);
            await harness.WaitForPublishedAsync(BucketName, Rev(6), Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(6), harness.Bucket(BucketName).Version);
        }

        // NCBC-4417
        // Before 7.6.2 the server sends the map of a new bucket before it places the vbuckets, so for about a second
        // vBucketMap is empty (MB-60405). A DNS SRV rebootstrap forces the map on the bucket with IgnoreRev.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task BucketMap_WithEmptyVBucketMap_IsDroppedUntilAMapArrives(bool ignoreRev)
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap());
            var keyMapper = bucket.KeyMapper;

            var empty = BucketMap(11).Node("node-3.example.com").VBuckets(0).Build();
            if (ignoreRev)
            {
                empty.IgnoreRev = true;
                await harness.ApplyBucketAsync(BucketName, empty).WaitAsync(Timeout);
            }
            else
            {
                harness.Publish(empty);
                await harness.DrainAsync().WaitAsync(Timeout);
            }

            Assert.Equal(Rev(10), harness.Bucket(BucketName).Version);
            Assert.Same(keyMapper, bucket.KeyMapper);
            Assert.Equal(0, harness.NodeCreationAttempts("node-3.example.com"));
            // Three cluster nodes and the two bucket nodes.
            Assert.Equal(5, harness.NodesCreated);

            harness.Publish(BucketMap(12).Node("node-3.example.com"));
            await harness.DrainAsync().WaitAsync(Timeout);

            var view = harness.Bucket(BucketName);
            Assert.Equal(Rev(12), view.Version);
            Assert.Contains("node-3.example.com", view.Nodes);
        }

        // NCBC-4417
        // An open right after the bucket was created gets a config with no map from a server before 7.6.2 (MB-60405).
        // The open fetches the config again until the map arrives.
        [Fact]
        public async Task BucketOpen_WhileTheServerHasNoVBucketMap_WaitsForTheMap()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), bootstrap: BootstrapMode.Sdk);
            var open = harness.OpenBucketAsync(BucketMap().VBuckets(0));
            await harness.SettleAsync();
            Assert.False(open.IsCompleted, "The open did not wait for the vbucket map.");

            // The next fetch has no map either, and the one after has it.
            harness.Server.SetMapAfter(1, BucketMap(11), Node0);
            await harness.AdvanceAsync(TimeSpan.FromTicks(2 * harness.Options.ConfigPollFloorInterval.Ticks));

            await open.WaitAsync(Timeout);
            var view = harness.Bucket(BucketName);
            Assert.Equal(Rev(11), view.Version);
            Assert.Equal([Node0, Node1], view.Nodes);
            Assert.Equal(3, harness.Server.Fetches.Count(f => f.Bucket == BucketName));
        }

        // NCBC-4417
        // When no map arrives within KvTimeout the open fails. Each failed attempt must leave no node and no running
        // config refresher behind.
        [Fact]
        public async Task BucketOpen_WhenNoVBucketMapArrivesInKvTimeout_FailsAndLeavesNothingRunning()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), bootstrap: BootstrapMode.Sdk);
            var clock = (SteppableClock)harness.Clock;
            clock.RecordTimerOrigins = true;
            await harness.SettleAsync();
            var before = Describe(clock);

            var open = harness.OpenBucketAsync(BucketMap().VBuckets(0));
            await harness.AdvanceAsync(harness.Options.KvTimeout);

            await Assert.ThrowsAsync<BucketNotFoundException>(() => open.WaitAsync(Timeout));
            Assert.Empty(harness.HostsWithBucketConnection(BucketName));
            // A config refresher that still runs sleeps on the clock.
            var after = Describe(clock);
            if (after.Count != before.Count)
            {
                // Tells a timer that a late dispose releases from one that stays.
                await harness.SettleAsync();
                Assert.Fail($"Pending timers before the open [{string.Join(", ", before)}], after it " +
                            $"[{string.Join(", ", after)}], after one more settle [{string.Join(", ", Describe(clock))}].");
            }
        }

        private static List<string> Describe(SteppableClock clock)
        {
            var now = clock.GetUtcNow();
            return clock.PendingTimers.Select(t => $"due in {(t.DueTime - now).TotalMilliseconds} ms from {t.Origin}").ToList();
        }

        // NCBC-4424
        // The bucket updates its nodes only when the nodes or nodesExt compare changes, and that compare skips the
        // search and analytics ports. The global map is the same, so nothing else updates the node.
        [Theory]
        [InlineData(ServiceType.Search)]
        [InlineData(ServiceType.Analytics)]
        public async Task BucketMap_WithOnlyANewServiceOnANode_UpdatesTheNode(ServiceType service)
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(BucketMap());

            harness.Publish(WithService(BucketMap(11), Node0, service));
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            var node = harness.Nodes.Single(n => n.Name == Node0);
            Assert.NotNull(service == ServiceType.Search ? node.SearchUri : node.AnalyticsUri);
        }

        // NCBC-4424
        // On the external network the vbucket server list holds the alternate addresses, so a new alternate host moves
        // the vbuckets of node-1 to a new endpoint. The nodes compare skips alternate addresses, so the bucket keeps its
        // node at the old endpoint and an operation on those vbuckets finds no node.
        // The server routes the old and the new address to node-1, so the asserts check endpoints, not node names.
        [Fact]
        public async Task ExternalNetwork_BucketMapWithNewAlternateHost_MovesTheBucketNode()
        {
            await using var harness = ConfigHarness.Create(External(ClusterMapBuilder.Global().Rev(10)),
                options => options.NetworkResolution = NetworkResolution.External);
            var bucket = await harness.OpenBucketAsync(External(ClusterMapBuilder.Bucket(BucketName).Rev(10)));
            var oldEndPoint = new HostEndpointWithPort("203.0.113.11", 32210);
            var newEndPoint = new HostEndpointWithPort("203.0.113.21", 32210);
            Assert.Contains(oldEndPoint, BucketEndPoints(harness));

            var next = External(ClusterMapBuilder.Bucket(BucketName).Rev(11)).Node(Node1, n => n
                .AlternateAddress("external", newEndPoint.Host, p => p.Mgmt(32091, 32191).Kv(32210, 32207)));
            harness.Server.SetMap(next);
            harness.Publish(next);
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            var endPoints = BucketEndPoints(harness);
            Assert.Contains(newEndPoint, endPoints);
            Assert.DoesNotContain(oldEndPoint, endPoints);

            // Each vbucket's active endpoint must find a node, as an operation looks it up.
            var keyMapper = Assert.IsType<VBucketKeyMapper>(bucket.KeyMapper);
            var unreachable = Enumerable.Range(0, 1024)
                .Select(v => keyMapper[(short)v].LocatePrimary())
                .Where(e => e is null || !bucket.Nodes.TryGet(e.Value, out _))
                .Distinct()
                .ToList();
            Assert.Empty(unreachable);
        }

        // NCBC-4424, NCBC-4414
        // A bucket open connects only its seed. The other nodes of its map connect in the background, so a map of
        // another bucket applies while the connect of one of them hangs.
        [Fact]
        public async Task BucketMap_IsAppliedWhileANodeOfAnotherBucketOpenStillConnects()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.KvTimeout = LongKvTimeout,
                mode: ConnectionMode.Real, bootstrap: BootstrapMode.Sdk);
            await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.HangBucketConnections(Node1);
            var other = await harness.OpenBucketAsync(BucketMap(OtherBucket)).WaitAsync(Timeout);
            var hung = other.Nodes.Single(n => harness.Server.NodeAt(n.EndPoint) == Node1);
            Assert.True(hung.IsAwaitingFirstConnection);

            harness.Publish(BucketMap(11).VBuckets(1024, replicas: 2));
            await harness.DrainAsync().WaitAsync(Timeout);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);

            harness.Publish(WithService(BucketMap(12).VBuckets(1024, replicas: 2), Node0, ServiceType.Search));
            await harness.DrainAsync().WaitAsync(Timeout);
            Assert.Equal(Rev(12), harness.Bucket(BucketName).Version);
            Assert.NotNull(harness.BucketNodes(BucketName).Single(n => n.Name == Node0).SearchUri);
            Assert.True(hung.IsAwaitingFirstConnection);

            harness.Server.Resume(Node1);
            var connected = await harness.AdvanceUntilAsync(() => !hung.IsAwaitingFirstConnection, TimeSpan.Zero)
                .WaitAsync(Timeout);
            Assert.True(connected, $"The bucket node of {OtherBucket} on {Node1} did not connect after {nameof(harness.Server.Resume)}.");
        }

        // NCBC-4424
        // Revisions count for the whole cluster, so a bucket map can be older than the cluster map the nodes took and
        // still newer than the map of the bucket. The bucket takes it, but its nodes must keep the newer ports.
        [Fact]
        public async Task OlderBucketMap_AfterANewerGlobalMapMovedPorts_KeepsTheNewerNodeView()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(BucketMap());
            harness.Publish(GlobalMap(20).Node(Node0, n => n.Query(9093)).Node(QueryNode, n => n.Query(9094)));
            await harness.DrainAsync().WaitAsync(Timeout);

            harness.Publish(BucketMap(15));
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(15), harness.Bucket(BucketName).Version);
            Assert.All(harness.Nodes, n => Assert.Equal(Rev(20), n.Version));
            Assert.Equal(9093, harness.Nodes.Single(n => n.Name == Node0).QueryUri!.Port);
            Assert.Equal(9094, harness.Nodes.Single(n => n.Name == QueryNode).QueryUri!.Port);
        }

        // NCBC-4423
        // A bucket prunes only the nodes it owns, and a node with no KV service has no owner. Once the bucket owns every
        // KV node no cluster map arrives, so nothing removes the query node.
        [Fact]
        public async Task NCBC4423_BucketMapWithoutANodeWithNoKv_RemovesTheNode()
        {
            await using var harness = ConfigHarness.Create(WithQueryOnlyNode(ThreeKvNodes(ClusterMapBuilder.Global(), 10)));
            await harness.OpenBucketAsync(WithQueryOnlyNode(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10))).WaitAsync(Timeout);
            Assert.Single(harness.Nodes, n => n.Name == Node3);
            Assert.DoesNotContain(Node3, harness.Bucket(BucketName).Nodes);

            harness.Server.SetMap(ThreeKvNodes(ClusterMapBuilder.Global(), 11));
            harness.Server.SetMap(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 11));
            harness.Publish(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 11));
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.True(harness.Nodes.All(n => n.Name != Node3),
                $"{Node3} left the bucket map, but the context has [{string.Join(", ", harness.Nodes)}].");
            var picked = Enumerable.Range(0, 200)
                .Select(_ => harness.Server.NodeAt(harness.Context.GetRandomNodeForService(ServiceType.Query).EndPoint))
                .Distinct()
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            Assert.True(!picked.Contains(Node3), $"Query picked [{string.Join(", ", picked)}] after {Node3} left.");
        }

        // NCBC-4423
        // The open takes a cluster node for each endpoint it tries. When the select fails, it removes and disposes that node.
        [Fact]
        public async Task NCBC4423_BucketOpenRefusedOnEveryHost_KeepsTheClusterNodes()
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10), bootstrap: BootstrapMode.Sdk);
            AssertClusterNodesKept(harness);
            harness.Server.RefuseBucket(BucketName, ResponseStatus.Eaccess);

            await Assert.ThrowsAnyAsync<Exception>(() => harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10)).WaitAsync(Timeout));

            AssertClusterNodesKept(harness);
        }

        // NCBC-4423
        // Every node denies the bucket with Eaccess. The open tries each seed once and throws the denial.
        [Theory]
        [InlineData(ConnectionMode.Fake)]
        [InlineData(ConnectionMode.Real)]
        public async Task NCBC4423_BucketOpenDeniedOnEveryHost_ThrowsTheDenialWithNoWait(ConnectionMode mode)
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10), bootstrap: BootstrapMode.Sdk,
                mode: mode);
            harness.Server.RefuseBucket(BucketName, ResponseStatus.Eaccess);
            var started = harness.Clock.GetUtcNow();

            var error = await Record.ExceptionAsync(() =>
                harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10)).WaitAsync(Timeout));

            Assert.IsType<AuthenticationFailureException>(error);
            Assert.Equal(started, harness.Clock.GetUtcNow());
            AssertClusterNodesKept(harness);
            Assert.Empty(harness.HostsWithBucketConnection(BucketName));
        }

        // NCBC-4423
        // A node refuses a bucket with KeyNotFound when the bucket does not exist, and also while it warms the bucket
        // up. The open tries the seeds again with a longer wait each time, and throws once KvConnectTimeout is over.
        [Theory]
        [InlineData(ConnectionMode.Fake)]
        [InlineData(ConnectionMode.Real)]
        public async Task NCBC4423_BucketOpenRefusedOnEveryHost_TriesAgainUntilKvConnectTimeoutThenThrows(ConnectionMode mode)
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10), bootstrap: BootstrapMode.Sdk,
                mode: mode);
            harness.Server.RefuseBucket(BucketName, ResponseStatus.KeyNotFound);
            var started = harness.Clock.GetUtcNow();

            var open = Record.ExceptionAsync(() => harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10)));
            var finished = await harness.AdvanceUntilAsync(() => open.IsCompleted, RefusedOpenLimit).WaitAsync(Timeout);

            Assert.True(finished, $"The open did not finish in {RefusedOpenLimit.TotalSeconds} s of SDK time.");
            Assert.IsType<BucketNotFoundException>(await open.WaitAsync(Timeout));
            // The last wait ends at the limit. A timer of other SDK code can move the clock a little further.
            Assert.InRange(harness.Clock.GetUtcNow() - started, harness.Options.KvConnectTimeout,
                harness.Options.KvConnectTimeout + TimeSpan.FromSeconds(5));
            var refusals = ThreeHosts.Sum(h => harness.Server.Counters(h).SelectBucketsFailed);
            Assert.True(refusals > ThreeHosts.Length, $"The open tried the seeds once, with {refusals} refused selects.");
            AssertClusterNodesKept(harness);
            Assert.Empty(harness.HostsWithBucketConnection(BucketName));
        }

        // NCBC-4423
        // Every node refuses the bucket while it warms the bucket up, then accepts it. The open that started during
        // the warmup returns the bucket.
        [Fact]
        public async Task NCBC4423_BucketOpenRefusedOnEveryHostAtFirst_OpensOnceTheNodesAcceptTheBucket()
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10), bootstrap: BootstrapMode.Sdk);
            harness.Server.RefuseBucket(BucketName, ResponseStatus.KeyNotFound);
            var warmup = TimeSpan.FromSeconds(1);

            var open = harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10));
            await harness.AdvanceAsync(warmup).WaitAsync(Timeout);
            Assert.False(open.IsCompleted, "The open finished while every node refused the bucket.");
            harness.Server.AcceptBucket(BucketName);
            var opened = await harness.AdvanceUntilAsync(() => open.IsCompleted, RefusedOpenLimit).WaitAsync(Timeout);

            Assert.True(opened, $"The open did not finish in {RefusedOpenLimit.TotalSeconds} s of SDK time.");
            var bucket = await open.WaitAsync(Timeout);
            Assert.Equal(ThreeHosts, harness.Bucket(BucketName).Nodes);
            Assert.All(bucket.Nodes, n => Assert.False(n.IsDead));
            AssertClusterNodesKept(harness);
        }

        /// <summary>The SDK time a test gives an open that every node refuses, with slack over KvConnectTimeout.</summary>
        private static readonly TimeSpan RefusedOpenLimit = TimeSpan.FromSeconds(30);

        // NCBC-4423
        // The cluster connections stay after a bucket opens, so a cluster push is still fetched.
        [Fact]
        public async Task NCBC4423_ClusterPushAfterABucketOpens_IsFetchedOnAClusterConnection()
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10));
            await harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10)).WaitAsync(Timeout);
            harness.Server.ClearFetches();
            harness.Server.SetMap(ThreeKvNodes(ClusterMapBuilder.Global(), 11));

            harness.Server.PushBrief(ThreeHosts[0], 1, 11);
            await harness.WaitForClusterPublishedAsync(Rev(11), Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(11), harness.GlobalVersion);
            Assert.Contains(harness.Server.Fetches, f => f.Bucket is null && f.Served == Rev(11));
        }

        // NCBC-4423
        [Fact]
        public async Task NCBC4423_BucketOpenWithNoVBucketMapInKvTimeout_KeepsTheClusterNodes()
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10), bootstrap: BootstrapMode.Sdk);
            await harness.SettleAsync();
            AssertClusterNodesKept(harness);

            var open = harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10).VBuckets(0));
            await harness.AdvanceAsync(harness.Options.KvTimeout);

            await Assert.ThrowsAsync<BucketNotFoundException>(() => open.WaitAsync(Timeout));
            AssertClusterNodesKept(harness);
        }

        // NCBC-4423, NCBC-4414
        // The bucket map has a KV node that joined after the cluster bootstrap and refuses the bucket. The open does
        // not wait for that node. The node joins the bucket with no connection, and the cluster nodes stay.
        [Fact]
        public async Task NCBC4423_BucketOpenWhereANewNodeRefusesTheBucket_OpensAndKeepsTheClusterNodes()
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10), bootstrap: BootstrapMode.Sdk);
            AssertClusterNodesKept(harness);
            harness.Server.RefuseBucket(Node3, BucketName, ResponseStatus.KeyNotFound);

            var bucket = await harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10).Node(Node3))
                .WaitAsync(Timeout);

            AssertClusterNodesKept(harness);
            Assert.Contains(Node3, harness.Bucket(BucketName).Nodes);
            Assert.False(bucket.Nodes.Single(n => harness.Server.NodeAt(n.EndPoint) == Node3).IsDead);
        }

        // NCBC-4423
        // The bucket has nodes of its own, and its Dispose removes only those.
        [Fact]
        public async Task NCBC4423_BucketClosedWhileClusterStaysOpen_KeepsTheClusterNodes()
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10), bootstrap: BootstrapMode.Sdk);
            var bucket = await harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10)).WaitAsync(Timeout);
            Assert.Equal(ThreeHosts, harness.Bucket(BucketName).Nodes);
            AssertClusterNodesKept(harness);

            await bucket.DisposeAsync().AsTask().WaitAsync(Timeout);

            AssertClusterNodesKept(harness);
        }

        // NCBC-4414
        // A new node is in the bucket map before it accepts the bucket. Each refused select closes the connection. The
        // pool tries a few replacements at once, then waits 30 s of real time for the scale controller. The node has no
        // connection meanwhile, so the operations for its vbuckets fail although it accepts the bucket after a few seconds.
        [Fact]
        public async Task NCBC4414_NewNodeThatRefusesTheBucketAtFirst_GetsConnectionsOnTheSdkClock()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.RefuseBucket(Node3, BucketName, ResponseStatus.KeyNotFound);
            var withNode3 = BucketMap(11).Node(Node3);
            harness.Server.SetMap(withNode3);

            harness.Publish(withNode3);
            await harness.DrainAsync().WaitAsync(Timeout);
            // The first refill round is over once the loop sleeps until its next attempt.
            await ((SteppableClock)harness.Clock).WaitForSleepAsync(ChannelConnectionPool.MinRefillDelay).WaitAsync(Timeout);
            await harness.SettleAsync().WaitAsync(Timeout);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.DoesNotContain(harness.Server.ConnectionsOn(Node3), c => c.Bucket == BucketName);
            var refusedAtApply = harness.Server.Counters(Node3).SelectBucketsFailed;
            Assert.True(refusedAtApply > 0, $"{Node3} refused no select. {harness.Server.Counters(Node3)}");

            await harness.AdvanceUntilAsync(() => harness.Server.Counters(Node3).SelectBucketsFailed > refusedAtApply,
                ChannelConnectionPool.MinRefillDelay).WaitAsync(Timeout);
            var refusedBeforeAccept = harness.Server.Counters(Node3).SelectBucketsFailed;
            harness.Server.AcceptBucket(Node3, BucketName);
            var node = (ClusterNode)bucket.Nodes.Single(n => harness.Server.NodeAt(n.EndPoint) == Node3);
            // The pool adds each connection once its select is done, so the wait is for a full pool.
            bool PoolIsFull()
            {
                var withBucket = harness.Server.ConnectionsOn(Node3).Count(c => c.Bucket == BucketName);
                return withBucket == node.ConnectionPool.MinimumSize && withBucket == node.ConnectionPool.Size;
            }
            await harness.AdvanceUntilAsync(PoolIsFull, TimeSpan.FromSeconds(10)).WaitAsync(Timeout);

            Assert.IsType<ChannelConnectionPool>(node.ConnectionPool);
            var connections = harness.Server.ConnectionsOn(Node3);
            Assert.True(PoolIsFull() && connections.All(c => c.Bucket is null or BucketName),
                $"{Node3} accepts the bucket and its bucket node has {node.ConnectionPool.Size} connections, but the server " +
                $"has [{string.Join(", ", connections)}]. {harness.Server.Counters(Node3)}");
            await Assert.ThrowsAsync<DocumentNotFoundException>(() =>
                bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node3)).WaitAsync(Timeout));
            Assert.Equal(1, harness.Server.ReceivedCount(Node3, OpCode.Get));
            Assert.True(refusedBeforeAccept > refusedAtApply,
                $"The pool did not retry the select on the clock. Refused {refusedAtApply} at apply and {refusedBeforeAccept} 32 ms later.");
        }

        // NCBC-4423
        // A bucket map adds node-3. The bucket connects to node-3, but the cluster connect to it hangs. The bucket apply
        // creates the cluster node first and waits for its connect under the config lock, so the bucket stays behind
        // until that connect times out.
        [Fact]
        public async Task NCBC4423_BucketMapWithANewNode_IsAppliedWhileTheClusterConnectToItHangs()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.KvTimeout = LongKvTimeout,
                mode: ConnectionMode.Real);
            await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.HangClusterConnections(Node3);
            var withNode3 = BucketMap(11).Node(Node3);
            harness.Server.SetMap(withNode3);

            harness.Publish(withNode3);
            var drain = await Record.ExceptionAsync(() => harness.DrainAsync(HungNodeDeadline));

            var version = harness.Bucket(BucketName).Version;
            Assert.True(drain is null && version == Rev(11),
                $"The bucket is at {version} {HungNodeDeadline.TotalSeconds} s after the map. {drain?.Message}");
            // The bucket node of node-3 connects in the background.
            var bucketConnected = await harness.AdvanceUntilAsync(
                () => harness.HostsWithBucketConnection(BucketName).Contains(Node3), TimeSpan.Zero).WaitAsync(Timeout);
            Assert.True(bucketConnected, $"{Node3} has no bucket connection. {harness.Server.Counters(Node3)}");
            Assert.Contains(harness.Nodes, n => n.Name == Node3);
        }

        // NCBC-4423
        // A cluster map adds node-3 while node-3 refuses connections, and polling is off. The cluster connect fails once,
        // the apply fails, and nothing connects again, because no poll tick and no new config comes.
        [Fact]
        public async Task NCBC4423_ClusterNodeWhoseFirstConnectFails_ConnectsOnTheSdkClockWithPollingOff()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            harness.Server.Refuse(Node3, true);
            var withNode3 = GlobalMap(11).Node(Node3, n => n.Kv());
            harness.Server.SetMap(withNode3);
            harness.Publish(withNode3);
            await harness.DrainAsync().WaitAsync(Timeout);
            await harness.SettleAsync().WaitAsync(Timeout);
            Assert.True(harness.Server.Counters(Node3).ConnectionsRefused > 0, $"{Node3} refused no connect.");
            harness.Server.ClearFetches();

            harness.Server.Refuse(Node3, false);
            // Past the longest wait between two connect attempts.
            await harness.AdvanceUntilAsync(() => harness.Nodes.Any(n => n.Name == Node3) &&
                    harness.Server.ConnectionsOn(Node3).Any(c => c.Bucket is null), TimeSpan.FromSeconds(10))
                .WaitAsync(Timeout);

            var nodes = harness.Nodes;
            var connections = harness.Server.ConnectionsOn(Node3);
            Assert.True(nodes.Any(n => n.Name == Node3) && connections.Any(c => c.Bucket is null),
                $"{Node3} accepts connections again, but the context has [{string.Join(", ", nodes)}] and the server " +
                $"has [{string.Join(", ", connections)}]. {harness.Server.Counters(Node3)}");
            Assert.Empty(harness.Server.Fetches);
        }

        // NCBC-4423
        // DNS SRV records give an endpoint that no map node has, and the map has alternate addresses. So the bootstrap
        // drops the seed. This models DNS SRV with alternate addresses, not Capella Private Link, which has no DNS SRV
        // record. Every connect of a cluster node hangs in its first attempt, so no poll pass can fail and none starts
        // a rebootstrap.
        [Fact]
        public async Task NCBC4423_DnsSrvSeedDroppedWhileEveryClusterConnectHangs_StartsNoRebootstrap()
        {
            var model = ClusterModel.Create(PrivateLink, buckets: []);
            var hosts = MapNodes(model.Cluster).Select(n => n!).ToList();
            await using var harness = ConfigHarness.Create(model.Render(model.Cluster, null), options =>
                {
                    ConnectThroughPrivateEndpoint(options);
                    options.KvTimeout = LongKvTimeout;
                    options.KvConnectTimeout = LongKvTimeout;
                }, pollInterval: PollInterval, mode: ConnectionMode.Real, bootstrap: BootstrapMode.Sdk,
                prepare: server => hosts.ForEach(server.HangClusterConnections), dnsSrv: true);
            Assert.Equal(1, harness.DnsSrvLookups);
            var nodes = harness.Nodes;
            Assert.True(hosts.All(h => nodes.Any(n => n.Name == h)),
                $"Each of [{string.Join(", ", hosts)}] needs a cluster node, but the context has [{string.Join(", ", nodes)}].");
            harness.Server.ClearFetches();

            await harness.StartPollingAsync().WaitAsync(Timeout);
            // StartPollingAsync waited for the first sleep. The fifth sleep starts once the fourth pass is over. A wake up
            // with no pass also sleeps one interval, so the wait also needs the time of the fourth pass.
            var clock = (SteppableClock)harness.Clock;
            var fourthPassTime = clock.GetUtcNow() + PollPasses(4);
            var fifthSleep = Task.CompletedTask;
            for (var pass = 0; pass < 4; pass++)
            {
                fifthSleep = clock.WaitForSleepAsync(PollInterval);
            }
            bool FourPassesOver() => fifthSleep.IsCompleted && clock.GetUtcNow() >= fourthPassTime;
            await harness.AdvanceUntilAsync(FourPassesOver, PollPasses(4)).WaitAsync(Timeout);

            Assert.True(harness.DnsSrvLookups == 1,
                $"The client looked up DNS SRV {harness.DnsSrvLookups} times. Fetches [{string.Join(", ", harness.Server.Fetches)}].");
            Assert.Empty(harness.Server.Fetches);
            Assert.True(FourPassesOver(), "The cluster refresher did not run 4 poll passes.");
        }

        // NCBC-4423
        // Capella Private Link has no DNS SRV record, and no map node has the endpoint address, so the bootstrap drops the
        // seed. Every map node refuses the connect of its cluster node, so no cluster node ever connects and each poll
        // pass fails. The bootstrap then runs again, at most once every 10 s. Once a node connects, it does not.
        [Fact]
        public async Task NCBC4423_PrivateLinkWhileEveryClusterConnectIsRefused_BootstrapsAgainEveryTenSecondsUntilANodeConnects()
        {
            var model = ClusterModel.Create(PrivateLink, buckets: []);
            var hosts = MapNodes(model.Cluster).Select(n => n!).ToList();
            await using var harness = ConfigHarness.Create(model.Render(model.Cluster, null), ConnectThroughPrivateEndpoint,
                pollInterval: PollInterval, mode: ConnectionMode.Real, bootstrap: BootstrapMode.Sdk,
                prepare: server => hosts.ForEach(h => server.RefuseClusterConnections(h, true)));
            // A connection string with one host and no port is valid for DNS SRV, so each bootstrap looks it up.
            Assert.Equal(1, harness.DnsSrvLookups);
            var clock = (SteppableClock)harness.Clock;
            var start = clock.GetUtcNow();
            await harness.StartPollingAsync().WaitAsync(Timeout);

            var bootstrappedThreeTimes = await harness.AdvanceUntilAsync(() => harness.DnsSrvLookups >= 4,
                RefusedHostLimit).WaitAsync(Timeout);
            var elapsed = clock.GetUtcNow() - start;
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);

            Assert.True(bootstrappedThreeTimes,
                $"The client bootstrapped again {harness.DnsSrvLookups - 1} times in {RefusedHostLimit.TotalSeconds} s.");
            Assert.Equal(4, harness.DnsSrvLookups);
            // The first one follows the first poll pass, and each next one comes at least 10 s after the one before.
            Assert.True(elapsed >= TimeSpan.FromSeconds(20) + PollInterval,
                $"The client bootstrapped again 3 times in {elapsed.TotalSeconds} s of SDK time.");

            harness.Server.RefuseClusterConnections(hosts[0], false);
            bool Connected() => harness.Context.Nodes.Any(n => n.HasKv && !n.IsAwaitingFirstConnection);
            var connected = await harness.AdvanceUntilAsync(Connected, RefusedHostLimit).WaitAsync(Timeout);
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            var lookups = harness.DnsSrvLookups;
            harness.Server.ClearFetches();
            int ClusterFetches() => harness.Server.Fetches.Count(f => f.Bucket is null);
            // Each poll pass asks the connected node, so five fetches span at least 10 s, the time between two rebootstraps.
            var polled = await harness.AdvanceUntilAsync(() => ClusterFetches() >= 5, RefusedHostLimit).WaitAsync(Timeout);

            Assert.True(connected, $"{hosts[0]} accepts connections, but its cluster node did not connect.");
            Assert.True(polled, $"The client fetched the cluster config {ClusterFetches()} times in {RefusedHostLimit.TotalSeconds} s.");
            Assert.True(harness.DnsSrvLookups == lookups,
                $"A node is connected, but the client bootstrapped again {harness.DnsSrvLookups - lookups} times.");
        }

        // NCBC-4423
        // As above with config polling off. Nodes that never connected push nothing, so the cluster refresher polls at
        // the default interval while no cluster node has connected. Once a node connects, it waits for pushes only.
        [Fact]
        public async Task NCBC4423_PrivateLinkWithPollingOffWhileEveryClusterConnectIsRefused_BootstrapsAgainEveryTenSecondsUntilANodeConnects()
        {
            var model = ClusterModel.Create(PrivateLink, buckets: []);
            var hosts = MapNodes(model.Cluster).Select(n => n!).ToList();
            await using var harness = ConfigHarness.Create(model.Render(model.Cluster, null), ConnectThroughPrivateEndpoint,
                mode: ConnectionMode.Real, bootstrap: BootstrapMode.Sdk,
                prepare: server => hosts.ForEach(h => server.RefuseClusterConnections(h, true)));
            Assert.False(harness.Options.EnableConfigPolling);
            Assert.Equal(1, harness.DnsSrvLookups);
            var clock = (SteppableClock)harness.Clock;
            var start = clock.GetUtcNow();

            var bootstrappedThreeTimes = await harness.AdvanceUntilAsync(() => harness.DnsSrvLookups >= 4,
                RefusedHostLimit).WaitAsync(Timeout);
            var elapsed = clock.GetUtcNow() - start;
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);

            Assert.True(bootstrappedThreeTimes,
                $"The client bootstrapped again {harness.DnsSrvLookups - 1} times in {RefusedHostLimit.TotalSeconds} s.");
            Assert.Equal(4, harness.DnsSrvLookups);
            // The first one follows the first poll pass, and each next one comes at least 10 s after the one before.
            Assert.True(elapsed >= TimeSpan.FromSeconds(20) + ClusterOptions.DefaultConfigPollInterval,
                $"The client bootstrapped again 3 times in {elapsed.TotalSeconds} s of SDK time.");

            harness.Server.RefuseClusterConnections(hosts[0], false);
            bool Connected() => harness.Context.Nodes.Any(n => n.HasKv && !n.IsAwaitingFirstConnection);
            var connected = await harness.AdvanceUntilAsync(Connected, RefusedHostLimit).WaitAsync(Timeout);
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            var lookups = harness.DnsSrvLookups;
            // Two times the shortest time between two rebootstraps. The other hosts still refuse, so their pools keep
            // timers on the clock.
            var end = clock.GetUtcNow() + Rebootstrapper.MinTimeBetweenRebootstraps + Rebootstrapper.MinTimeBetweenRebootstraps;
            var covered = await harness.AdvanceUntilAsync(() => clock.GetUtcNow() >= end, RefusedHostLimit).WaitAsync(Timeout);
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);

            Assert.True(connected, $"{hosts[0]} accepts connections, but its cluster node did not connect.");
            Assert.True(covered, $"The clock is at {clock.GetUtcNow()}, short of {end}.");
            Assert.True(harness.DnsSrvLookups == lookups,
                $"A node is connected, but the client bootstrapped again {harness.DnsSrvLookups - lookups} times.");
        }

        // NCBC-4423
        // Capella Private Link as above, and every connect of a cluster node hangs in its first attempt. A node in its
        // first attempt may still connect, so no poll pass fails and none starts a bootstrap.
        [Fact]
        public async Task NCBC4423_PrivateLinkWhileEveryClusterConnectHangs_StartsNoRebootstrap()
        {
            var model = ClusterModel.Create(PrivateLink, buckets: []);
            var hosts = MapNodes(model.Cluster).Select(n => n!).ToList();
            await using var harness = ConfigHarness.Create(model.Render(model.Cluster, null), options =>
                {
                    ConnectThroughPrivateEndpoint(options);
                    options.KvTimeout = LongKvTimeout;
                    options.KvConnectTimeout = LongKvTimeout;
                }, pollInterval: PollInterval, mode: ConnectionMode.Real, bootstrap: BootstrapMode.Sdk,
                prepare: server => hosts.ForEach(server.HangClusterConnections));
            Assert.Equal(1, harness.DnsSrvLookups);
            harness.Server.ClearFetches();

            await harness.StartPollingAsync().WaitAsync(Timeout);
            // StartPollingAsync waited for the first sleep. The fifth sleep starts once the fourth pass is over.
            var clock = (SteppableClock)harness.Clock;
            var fourthPassTime = clock.GetUtcNow() + PollPasses(4);
            var fifthSleep = Task.CompletedTask;
            for (var pass = 0; pass < 4; pass++)
            {
                fifthSleep = clock.WaitForSleepAsync(PollInterval);
            }
            bool FourPassesOver() => fifthSleep.IsCompleted && clock.GetUtcNow() >= fourthPassTime;
            await harness.AdvanceUntilAsync(FourPassesOver, PollPasses(4)).WaitAsync(Timeout);
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);

            Assert.True(FourPassesOver(), "The cluster refresher did not run 4 poll passes.");
            Assert.True(harness.DnsSrvLookups == 1,
                $"The client looked up DNS SRV {harness.DnsSrvLookups} times. Fetches [{string.Join(", ", harness.Server.Fetches)}].");
            Assert.Empty(harness.Server.Fetches);
        }

        // NCBC-4423
        // The seed is a map node and stays connected. The other KV node refuses the connect of its cluster node. Each
        // poll pass gets an answer from the seed, so none fails and none starts a bootstrap.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NCBC4423_ConnectedSeedWhileTheOtherClusterConnectIsRefused_StartsNoRebootstrap(bool dnsSrv)
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), pollInterval: PollInterval, mode: ConnectionMode.Real,
                bootstrap: BootstrapMode.Sdk, prepare: server => server.RefuseClusterConnections(Node1, true), dnsSrv: dnsSrv);
            var lookups = harness.DnsSrvLookups;
            harness.Server.ClearFetches();
            bool Node1Failed() => harness.Context.Nodes.Any(n =>
                harness.Server.NodeAt(n.EndPoint) == Node1 && n.HasKv && n.HasFailedFirstConnect);
            int Node0Fetches() => harness.Server.Fetches.Count(f => f.Host == Node0 && f.Bucket is null);

            await harness.StartPollingAsync().WaitAsync(Timeout);
            var polled = await harness.AdvanceUntilAsync(() => Node0Fetches() >= 4, RefusedHostLimit).WaitAsync(Timeout);
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);

            Assert.True(polled && Node1Failed(),
                $"Need 4 fetches from {Node0} and a failed connect to {Node1}. Fetches [{string.Join(", ", harness.Server.Fetches)}], " +
                $"{harness.Server.Counters(Node1)}.");
            Assert.True(harness.DnsSrvLookups == lookups,
                $"The client bootstrapped again {harness.DnsSrvLookups - lookups} times. Fetches [{string.Join(", ", harness.Server.Fetches)}].");
        }

        // NCBC-4423
        // The bootstrap connects every map node one by one after the seed. The hung connect to node-1 fails after
        // KvTimeout, and the bootstrap then stops, so node-1 and the query node behind it get no cluster node.
        [Fact]
        public async Task NCBC4423_ClusterBootstrap_ReturnsWithEveryMapNodeWhileTheConnectToOneHangs()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.KvTimeout = LongKvTimeout,
                mode: ConnectionMode.Real, bootstrap: BootstrapMode.Sdk, prepare: server => server.Hang(Node1));
            // A connect to node-1 that timed out has closed its connection.
            var closed = harness.Server.Counters(Node1).ConnectionsClosed;

            var nodes = harness.Nodes;
            Assert.True(new[] { Node0, Node1, QueryNode }.All(h => nodes.Any(n => n.Name == h)),
                $"Each map node needs a cluster node, but the context has [{string.Join(", ", nodes)}].");
            Assert.True(closed == 0, $"The bootstrap returned after {closed} connects to {Node1} timed out.");
            Assert.Equal(0, harness.Server.Counters(Node1).RequestsAnswered);
            var picked = Enumerable.Range(0, 200)
                .Select(_ => harness.Server.NodeAt(harness.Context.GetRandomNodeForService(ServiceType.Query).EndPoint))
                .Distinct()
                .ToList();
            Assert.Contains(Node1, picked);
        }

        // NCBC-4423
        // RFC 48 and Java keep one KV connection with no bucket per node. The cluster node uses the configured pool
        // size, so each host has two.
        [Fact]
        public async Task NCBC4423_EachKvHost_HasOneConnectionWithNoBucket()
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 10), mode: ConnectionMode.Real,
                bootstrap: BootstrapMode.Sdk);
            await harness.SettleAsync().WaitAsync(Timeout);
            AssertConnectionsPerHost(harness, bucketConnections: 0);

            await harness.OpenBucketAsync(ThreeKvNodes(ClusterMapBuilder.Bucket(BucketName), 10)).WaitAsync(Timeout);
            var bucketConnections = harness.Options.NumKvConnections;
            await harness.WaitUntilAsync(() => ThreeHosts.All(h =>
                    harness.Server.ConnectionsOn(h).Count(c => c.Bucket == BucketName) == bucketConnections),
                Timeout, "Each bucket pool opening all its connections");
            await harness.SettleAsync().WaitAsync(Timeout);

            AssertConnectionsPerHost(harness, bucketConnections);
        }

        // NCBC-4423
        // The cluster connect to node-1 hangs while node-0 connects. A cluster level wait checks no KV, as the bucket
        // level wait does that, so a wait for KV has nothing to check and is Online.
        [Fact]
        public async Task NCBC4423_ClusterWaitWhileTheClusterConnectToOneKvNodeHangs_ChecksNoKvAndIsOnline()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.KvTimeout = LongKvTimeout,
                mode: ConnectionMode.Real, bootstrap: BootstrapMode.Sdk,
                prepare: server => server.HangClusterConnections(Node1));
            var kvOnly = new WaitUntilReadyOptions().ServiceTypes(ServiceType.KeyValue);
            bool HasConnection(string host) => harness.Context.Nodes
                .Single(n => n.HasKv && harness.Server.NodeAt(n.EndPoint) == host)
                .ConnectionPool.GetConnections().Any();
            Assert.True(await harness.AdvanceUntilAsync(() => HasConnection(Node0), TimeSpan.Zero).WaitAsync(Timeout),
                $"The cluster node on {Node0} has no connection.");
            Assert.False(HasConnection(Node1), $"The cluster connect to {Node1} does not hang.");

            var hung = await ClusterWaitPassAsync(harness, kvOnly);

            Assert.Empty(hung.Expected);
            Assert.Equal(0, hung.KvNodesWithNoConnection);
            Assert.True(hung.Readiness.State == ClusterState.Online,
                $"The cluster wait checks no KV and is {hung.Readiness.State}, " +
                $"{WaitUntilReadyEvaluator.Describe(hung.Report, hung.Expected, hung.KvNodesWithNoConnection)}.");
        }

        // NCBC-4414
        // A new node joins the bucket while it refuses the bucket, so its bucket node has no connection. The bucket wait
        // counts that node as not Ok until the node accepts the bucket and its pool connects.
        [Fact]
        public async Task NCBC4414_BucketWaitWhileANewNodeRefusesTheBucket_IsDegradedUntilItConnects()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.RefuseBucket(Node3, BucketName, ResponseStatus.KeyNotFound);
            var withNode3 = BucketMap(11).Node(Node3);
            harness.Server.SetMap(withNode3);
            harness.Publish(withNode3);
            await harness.DrainAsync().WaitAsync(Timeout);
            await harness.SettleAsync().WaitAsync(Timeout);
            var kvOnly = new WaitUntilReadyOptions().ServiceTypes(ServiceType.KeyValue);
            var node = bucket.Nodes.Single(n => harness.Server.NodeAt(n.EndPoint) == Node3);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);

            var refused = await BucketWaitPassAsync(harness, bucket, kvOnly);
            harness.Server.AcceptBucket(Node3, BucketName);
            // The same read as the wait, the pool adds a connection once its select is done.
            var connectedInTime = await harness.AdvanceUntilAsync(() => node.ConnectionPool.GetConnections().Any(),
                TimeSpan.FromSeconds(10)).WaitAsync(Timeout);
            var accepted = await BucketWaitPassAsync(harness, bucket, kvOnly);

            Assert.True(refused.Readiness.State == ClusterState.Degraded && refused.KvNodesWithNoConnection == 1,
                $"{Node3} refuses the bucket and the wait is {refused.Readiness.State}, " +
                $"{WaitUntilReadyEvaluator.Describe(refused.Report, refused.Expected, refused.KvNodesWithNoConnection)}.");
            Assert.True(connectedInTime, $"The bucket node on {Node3} has no connection after {nameof(harness.Server.AcceptBucket)}.");
            Assert.True(accepted.Readiness.State == ClusterState.Online,
                $"Every KV bucket node is connected and the wait is {accepted.Readiness.State}, " +
                $"{WaitUntilReadyEvaluator.Describe(accepted.Report, accepted.Expected, accepted.KvNodesWithNoConnection)}.");
        }

        // NCBC-4414
        // Capella Private Link, where about half of the fresh connects hung in a test run. The open waits only for its
        // seed, so it returns while the bucket connects to every other node hang. A wait for Degraded returns at once.
        // Each node gets its connections once its host answers, and the wait for Online then returns.
        [Fact]
        public async Task NCBC4414_PrivateLinkBucketOpen_ReturnsWithTheSeedWhileEveryOtherBucketConnectHangs()
        {
            var model = ClusterModel.Create(PrivateLink);
            var hosts = MapNodes(model.Bucket(model.Buckets[0])).Select(n => n!).ToList();
            await using var harness = ConfigHarness.Create(model.Render(model.Cluster, null), options =>
                {
                    ConnectThroughPrivateEndpoint(options);
                    options.KvTimeout = LongKvTimeout;
                }, mode: ConnectionMode.Real, bootstrap: BootstrapMode.Sdk);
            // The open seeds on the first bootstrap endpoint of the newest config.
            var seedHost = harness.Server.NodeAt(harness.Context.Topology.ClusterNodesConfig!
                .GetBootstrapEndpoints(harness.Options.EnableTls).First());
            var others = hosts.Where(h => h != seedHost).ToList();
            Assert.True(seedHost is not null && others.Count == hosts.Count - 1 && others.Count > 0,
                $"The seed {seedHost} must be one of [{string.Join(", ", hosts)}].");
            others.ForEach(harness.Server.HangBucketConnections);
            var kvOnly = new WaitUntilReadyOptions().ServiceTypes(ServiceType.KeyValue);

            var bucket = await harness.OpenBucketAsync(model.Render(model.Bucket(model.Buckets[0]), null)).WaitAsync(Timeout);

            var nodes = bucket.Nodes.ToList();
            Assert.Equal(hosts.OrderBy(h => h, StringComparer.Ordinal).ToList(),
                nodes.Select(n => harness.Server.NodeAt(n.EndPoint) ?? "none").OrderBy(h => h, StringComparer.Ordinal).ToList());
            Assert.All(nodes.Where(n => harness.Server.NodeAt(n.EndPoint) != seedHost),
                n => Assert.True(n.IsAwaitingFirstConnection, $"{n.EndPoint} has a connection while its host hangs."));
            await bucket.WaitUntilReadyAsync(Timeout, new WaitUntilReadyOptions().ServiceTypes(ServiceType.KeyValue)
                .DesiredState(ClusterState.Degraded)).WaitAsync(Timeout);
            var degraded = await BucketWaitPassAsync(harness, bucket, kvOnly);

            others.ForEach(harness.Server.Resume);
            bool EveryNodeConnected() => nodes.All(n => n.ConnectionPool.GetConnections().Any());
            var connected = await harness.AdvanceUntilAsync(EveryNodeConnected, TimeSpan.FromSeconds(10)).WaitAsync(Timeout);
            Assert.True(connected, $"Not every bucket node connected after {nameof(harness.Server.Resume)}.");
            await bucket.WaitUntilReadyAsync(Timeout, kvOnly).WaitAsync(Timeout);

            Assert.True(degraded.Readiness.State == ClusterState.Degraded && degraded.KvNodesWithNoConnection == others.Count,
                $"Only the seed is connected and the wait is {degraded.Readiness.State}, " +
                $"{WaitUntilReadyEvaluator.Describe(degraded.Report, degraded.Expected, degraded.KvNodesWithNoConnection)}.");
        }

        // NCBC-4414
        // The bucket connect to the new node-3 hangs. The map is stored at once, and the next one too. An operation for a
        // vbucket on a connected node works meanwhile.
        [Fact]
        public async Task NCBC4414_BucketMapWithANewNode_IsAppliedWhileTheBucketConnectToItHangs()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.KvTimeout = LongKvTimeout,
                mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.HangBucketConnections(Node3);
            var withNode3 = BucketMap(11).Node(Node3);
            harness.Server.SetMap(withNode3);

            harness.Publish(withNode3);
            await harness.DrainAsync(HungNodeDeadline);
            var node3 = bucket.Nodes.Single(n => harness.Server.NodeAt(n.EndPoint) == Node3);
            var next = BucketMap(12).Node(Node3).VBuckets(1024, replicas: 2);
            harness.Server.SetMap(next);
            harness.Publish(next);
            await harness.DrainAsync(HungNodeDeadline);
            var getsOnNode0 = harness.Server.ReceivedCount(Node0, OpCode.Get);

            await Assert.ThrowsAsync<DocumentNotFoundException>(() =>
                bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node0)).WaitAsync(Timeout));

            Assert.Equal(Rev(12), harness.Bucket(BucketName).Version);
            Assert.Equal(2, bucket.CurrentConfig!.VBucketServerMap.NumReplicas);
            Assert.True(node3.IsAwaitingFirstConnection);
            Assert.False(node3.IsDead);
            Assert.DoesNotContain(Node3, harness.HostsWithBucketConnection(BucketName));
            Assert.Equal(getsOnNode0 + 1, harness.Server.ReceivedCount(Node0, OpCode.Get));
        }

        // NCBC-4414
        // Node-3 leaves the map while its first bucket connects hang. The node is disposed, so its connects stop. Node-3
        // answers later, and no connection of the node selects the bucket.
        [Fact]
        public async Task NCBC4414_NodeThatLeavesTheMapDuringItsFirstConnect_IsDisposedAndItsLateConnectionClosed()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.KvTimeout = LongKvTimeout,
                mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.HangBucketConnections(Node3);
            var withNode3 = BucketMap(11).Node(Node3);
            harness.Server.SetMap(withNode3);
            harness.Publish(withNode3);
            await harness.DrainAsync(HungNodeDeadline);
            var node3 = bucket.Nodes.Single(n => harness.Server.NodeAt(n.EndPoint) == Node3);
            List<FakeClusterServer.Session> Hung() => harness.Server.ConnectionsOn(Node3).Where(c => c.RepliesHeld > 0).ToList();
            var minimum = harness.Options.NumKvConnections;
            Assert.True(await harness.AdvanceUntilAsync(() => Hung().Count == minimum, TimeSpan.Zero).WaitAsync(Timeout),
                $"{Node3} holds the setup of [{string.Join(", ", Hung())}], not of {minimum} bucket connections.");
            var hung = Hung();

            var without = BucketMap(12);
            harness.Server.SetMap(without);
            harness.Publish(without);
            await harness.DrainAsync().WaitAsync(Timeout);
            harness.Server.Resume(Node3);
            var closed = await harness.AdvanceUntilAsync(() => hung.All(c => c.IsClosed), TimeSpan.Zero).WaitAsync(Timeout);
            await harness.SettleAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(12), harness.Bucket(BucketName).Version);
            Assert.True(node3.IsDead);
            Assert.DoesNotContain(bucket.Nodes, n => harness.Server.NodeAt(n.EndPoint) == Node3);
            Assert.True(closed, $"{Node3} answered, and the connections of the disposed node are [{string.Join(", ", hung)}].");
            Assert.DoesNotContain(harness.Server.ConnectionsOn(Node3), c => c.Bucket == BucketName);
        }

        // NCBC-4414
        // The bucket connect to the new node-3 hangs, so an operation for its vbucket finds no connection and is retried
        // on the SDK clock. Node-3 answers and the operation reaches it, with no operation timeout.
        [Fact]
        public async Task NCBC4414_OperationForANodeWithNoConnectionYet_SucceedsOnceTheNodeConnects()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.KvTimeout = LongKvTimeout,
                mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.HangBucketConnections(Node3);
            var withNode3 = BucketMap(11).Node(Node3);
            harness.Server.SetMap(withNode3);
            harness.Publish(withNode3);
            await harness.DrainAsync(HungNodeDeadline);
            var node3 = bucket.Nodes.Single(n => harness.Server.NodeAt(n.EndPoint) == Node3);

            var get = bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node3));
            await harness.SettleAsync().WaitAsync(Timeout);
            Assert.False(get.IsCompleted, $"The get ended before {Node3} answered: {get.Exception?.InnerException?.Message}");
            harness.Server.Resume(Node3);
            var done = await harness.AdvanceUntilAsync(() => get.IsCompleted, TimeSpan.FromSeconds(10)).WaitAsync(Timeout);

            Assert.True(done, $"The get did not end after {Node3} answered.");
            await Assert.ThrowsAsync<DocumentNotFoundException>(() => get.WaitAsync(Timeout));
            Assert.Equal(1, harness.Server.ReceivedCount(Node3, OpCode.Get));
            Assert.False(node3.IsAwaitingFirstConnection);
        }

        // NCBC-4415
        // A bucket refresher starts a DNS SRV rebootstrap when no bucket node returns a config, which means a bucket node
        // with no connection is a normal state here. The first DNS record is node-3, and the bucket node on node-3 has no
        // connection. The bucket step fetches on a new node at each host and keeps the bucket open.
        [Fact]
        public async Task NCBC4415_RebootstrapWhileTheBucketNodeOfTheFirstHostHasNoConnection_KeepsTheBucket()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), bootstrap: BootstrapMode.Sdk, dnsSrv: true);
            var bucket = await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.RefuseBucket(Node3, BucketName, ResponseStatus.KeyNotFound);
            harness.Server.SetMap(GlobalMap(11).Node(Node3));
            var withNode3 = BucketMap(11).Node(Node3);
            harness.Server.SetMap(withNode3);
            harness.Publish(withNode3);
            await harness.DrainAsync().WaitAsync(Timeout);
            var node3 = bucket.Nodes.Single(n => harness.Server.NodeAt(n.EndPoint) == Node3);
            Assert.True(node3.IsAwaitingFirstConnection);
            harness.SetDnsSrvRecords(Node3, Node0);

            harness.Context.SignalConfigRefreshFailed();
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.False(bucket.Disposed, "The rebootstrap disposed the bucket.");
            Assert.Same(bucket, await harness.Context.GetOrCreateBucketAsync(BucketName).AsTask().WaitAsync(Timeout));
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            await Assert.ThrowsAsync<DocumentNotFoundException>(() =>
                bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node0)).WaitAsync(Timeout));
        }

        // NCBC-4415
        // The first DNS record names a host that left the cluster, and a connect to it fails. The bucket step tries the KV
        // nodes of the fetched cluster config, and it reloads both buckets from a live host.
        [Fact]
        public async Task NCBC4415_RebootstrapWhereTheFirstDnsRecordLeftTheCluster_ReloadsEveryBucketFromALiveHost()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), bootstrap: BootstrapMode.Sdk, dnsSrv: true);
            await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            await harness.OpenBucketAsync(BucketMap(OtherBucket)).WaitAsync(Timeout);
            harness.Server.SetMap(BucketMap(11));
            harness.Server.SetMap(BucketMap(OtherBucket, 11));
            harness.SetDnsSrvRecords(GoneHost, Node0);
            harness.FailNodeCreation(GoneHost);

            harness.Context.SignalConfigRefreshFailed();
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.Equal(Rev(11), harness.Bucket(OtherBucket).Version);
            Assert.DoesNotContain(harness.BucketNodeCreations(BucketName), e => e.Host == GoneHost);
            Assert.DoesNotContain(harness.BucketNodeCreations(OtherBucket), e => e.Host == GoneHost);
        }

        // NCBC-4415
        // The DNS name now points at a cluster that was created again. It has lower revisions, another cluster UUID and
        // another node set. The rebootstrap forces its config on the bucket, and the next push of that cluster is fetched.
        [Fact]
        public async Task NCBC4415_RebootstrapToARecreatedClusterWithLowerRevisions_StoresItsConfigAndTakesItsNextPush()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), bootstrap: BootstrapMode.Sdk, dnsSrv: true);
            var bucket = await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.SetMap(BucketMap(100));
            harness.Server.PushBrief(Node0, 1, 100);
            await harness.WaitForPublishedAsync(BucketName, Rev(100), Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);
            Assert.Equal(Rev(100), harness.Bucket(BucketName).Version);

            harness.Server.SetMap(Recreated(GlobalMap(3)));
            harness.Server.SetMap(Recreated(BucketMap(5)).VBuckets(1024, replicas: 0));
            harness.Context.SignalConfigRefreshFailed();
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);

            var view = harness.Bucket(BucketName);
            Assert.Equal(Rev(5), view.Version);
            Assert.Equal(RecreatedUuid, bucket.CurrentConfig!.ClusterUuid);
            Assert.Equal(0, bucket.CurrentConfig.VBucketServerMap.NumReplicas);
            Assert.Equal([Node0, Node3], view.Nodes);

            harness.Server.SetMap(Recreated(BucketMap(6)).VBuckets(1024, replicas: 0));
            harness.Server.PushBrief(Node0, 1, 6);
            await harness.WaitForPublishedAsync(BucketName, Rev(6), Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(6), harness.Bucket(BucketName).Version);
        }

        // NCBC-4415
        // The cluster config loads, and no host serves the bucket. The bucket keeps its config. The next signal after the
        // shortest time between two rebootstraps looks up DNS SRV again and reloads the bucket once a host serves it.
        [Fact]
        public async Task NCBC4415_RebootstrapWhereNoHostServesTheBucket_KeepsTheBucketAndTheNextOneReloadsIt()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), bootstrap: BootstrapMode.Sdk, dnsSrv: true);
            var bucket = await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.RefuseBucket(Node0, BucketName, ResponseStatus.KeyNotFound);
            harness.Server.RefuseBucket(Node1, BucketName, ResponseStatus.KeyNotFound);
            harness.Server.FailBucketFetches(BucketName, true);
            var lookups = harness.DnsSrvLookups;

            harness.Context.SignalConfigRefreshFailed();
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.False(bucket.Disposed, "The rebootstrap disposed the bucket.");
            Assert.Equal(lookups + 1, harness.DnsSrvLookups);
            Assert.Equal(Rev(10), harness.Bucket(BucketName).Version);

            harness.Server.FailBucketFetches(BucketName, false);
            harness.Server.AcceptBucket(Node1, BucketName);
            harness.Server.SetMap(BucketMap(11));
            await harness.AdvanceAsync(Rebootstrapper.MinTimeBetweenRebootstraps).WaitAsync(Timeout);
            harness.Context.SignalConfigRefreshFailed();
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.False(bucket.Disposed, "The rebootstrap disposed the bucket.");
            Assert.Equal(lookups + 2, harness.DnsSrvLookups);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
        }

        // NCBC-4415
        // Two buckets are open and no host serves one of them. The rebootstrap still reloads the other one.
        [Fact]
        public async Task NCBC4415_RebootstrapWhereNoHostServesOneBucket_ReloadsTheOtherBucket()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), bootstrap: BootstrapMode.Sdk, dnsSrv: true);
            await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            var other = await harness.OpenBucketAsync(BucketMap(OtherBucket)).WaitAsync(Timeout);
            harness.Server.RefuseBucket(OtherBucket, ResponseStatus.KeyNotFound);
            harness.Server.FailBucketFetches(OtherBucket, true);
            harness.Server.SetMap(BucketMap(11));

            harness.Context.SignalConfigRefreshFailed();
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.False(other.Disposed, "The rebootstrap disposed the bucket that no host serves.");
            Assert.Equal(Rev(10), harness.Bucket(OtherBucket).Version);
        }

        // NCBC-4415
        // The SDK uses the external network. The bucket step connects to the alternate address and KV port of each node,
        // not to the DNS record, which has the default KV port.
        [Fact]
        public async Task NCBC4415_RebootstrapOnTheExternalNetwork_FetchesTheBucketOnTheExternalAddresses()
        {
            await using var harness = ConfigHarness.Create(WithAlternateAddresses(ClusterMapBuilder.Global().Rev(10), 0, 1),
                options => options.NetworkResolution = NetworkResolution.External, bootstrap: BootstrapMode.Sdk, dnsSrv: true);
            await harness.OpenBucketAsync(WithAlternateAddresses(ClusterMapBuilder.Bucket(BucketName).Rev(10), 0, 1))
                .WaitAsync(Timeout);
            var opened = harness.BucketNodeCreations(BucketName).Count;
            harness.Server.SetMap(WithAlternateAddresses(ClusterMapBuilder.Bucket(BucketName).Rev(11), 0, 1));

            harness.Context.SignalConfigRefreshFailed();
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            var fetchNodes = harness.BucketNodeCreations(BucketName).Skip(opened).ToList();
            Assert.NotEmpty(fetchNodes);
            Assert.All(fetchNodes, e => Assert.True(e.Host.StartsWith("203.0.113.", StringComparison.Ordinal) && e.Port == 32210,
                $"The bucket step connected to {e}, not to an external address."));
        }

        // NCBC-4415, NCBC-4421
        // The cluster config of a DNS SRV rebootstrap has a first node with no alternate address. The rebootstrap picks
        // the network again and gets external, as node-1 still has an external address. With auto the DNS SRV records
        // name the external addresses, as for a client outside the cluster network, and the record of node-1 matches.
        [Theory]
        [InlineData(NetworkResolution.External)]
        [InlineData(NetworkResolution.Auto)]
        public async Task NCBC4415_RebootstrapWhereTheFirstNodeHasNoAlternateAddress_PicksExternalAgain(string network)
        {
            await using var harness = ConfigHarness.Create(WithAlternateAddresses(ClusterMapBuilder.Global().Rev(10), 0, 1),
                options => options.NetworkResolution = network, bootstrap: BootstrapMode.Sdk, dnsSrv: true,
                dnsSrvRecords: network == NetworkResolution.Auto ? ExternalDnsSrvRecords : null);
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            var next = ClusterMapBuilder.Global().Rev(11).Node(Node0, n => n.Uuid("node-uuid-0"));
            harness.Server.SetMap(WithAlternateAddresses(next, 1));

            harness.Context.SignalConfigRefreshFailed();
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(11), harness.GlobalVersion);
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            Assert.Equal(NetworkResolution.External, harness.Context.GlobalConfig.NetworkResolution);
        }

        // NCBC-4422
        // A server pushes a cluster map change to every connection with an empty key, bucket connections included. The SDK
        // routes a push by its key, so the cluster refresher fetches the new version and the bucket refresher does not look
        // for a version that only the cluster map has.
        [Fact]
        public async Task NCBC4422_ClusterPushOnBucketConnection_FetchesNoBucketConfig()
        {
            var log = new WarningLog();
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.WithLogging(log));
            await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.ClearFetches();
            harness.Server.SetMap(GlobalMap(12));

            harness.Server.Serve(Node0, GlobalMap(12));
            await harness.WaitForClusterPublishedAsync(Rev(12), Timeout);
            await harness.AdvanceAsync(PushRetryWindow).WaitAsync(Timeout);

            Assert.Equal(Rev(12), harness.GlobalVersion);
            Assert.Equal(Rev(10), harness.Bucket(BucketName).Version);
            Assert.Contains(harness.Server.Fetches, f => f.Bucket is null && f.Served == Rev(12));
            Assert.DoesNotContain(harness.Server.Fetches, f => f.Bucket == BucketName);
            Assert.DoesNotContain(log.Warnings, m => m.Contains("No node returned pushed version"));
        }

        // NCBC-4422
        // A server from 7.6 on grants only the brief push when both are asked, and RFC 75 says not to ask for the full push.
        // Every HELLO asks for the brief push and Duplex, and none asks for the full push.
        [Fact]
        public async Task NCBC4422_Hello_AsksForTheBriefPushOnly()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);

            var hellos = harness.Server.Hellos;
            Assert.NotEmpty(hellos);
            Assert.All(hellos, h => Assert.Contains(ServerFeatures.Duplex, h.Asked));
            Assert.All(hellos, h => Assert.Contains(ServerFeatures.ClustermapChangeNotificationBrief, h.Asked));
            Assert.All(hellos, h => Assert.DoesNotContain(ServerFeatures.ClustermapChangeNotification, h.Asked));
        }

        // NCBC-4422
        // With push off, HELLO still asks for Duplex, the fetch with a known version and the not-my-vbucket dedupe. So a poll
        // sends the version the SDK has and gets the map only when the server has a newer one.
        [Fact]
        public async Task NCBC4422_PushOff_SendsKnownVersionAndAsksForDedupe()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.Experiments.EnablePushConfig = false,
                pollInterval: PollInterval);
            harness.Server.SetMap(GlobalMap(11));
            await harness.StartPollingAsync().WaitAsync(Timeout);

            await harness.AdvanceAsync(PollInterval).WaitAsync(Timeout);

            var hellos = harness.Server.Hellos;
            Assert.NotEmpty(hellos);
            Assert.All(hellos, h => Assert.DoesNotContain(ServerFeatures.ClustermapChangeNotificationBrief, h.Asked));
            Assert.All(hellos, h => Assert.DoesNotContain(ServerFeatures.ClustermapChangeNotification, h.Asked));
            Assert.All(hellos, h => Assert.Contains(ServerFeatures.Duplex, h.Asked));
            Assert.All(hellos, h => Assert.Contains(ServerFeatures.GetClusterConfigWithKnownVersion, h.Asked));
            Assert.All(hellos, h => Assert.Contains(ServerFeatures.DedupeNotMyVbucketClustermap, h.Asked));
            Assert.Equal(Rev(10), Assert.Single(harness.Server.Fetches).KnownVersion);
        }

        // NCBC-4422
        // A server sends a cluster push to every connection that asked for pushes, also one that has not finished its
        // setup. The SDK sets the push handler before HELLO, so a push between the HELLO reply and the end of the setup
        // is fetched.
        [Fact]
        public async Task NCBC4422_PushDuringHandshake_IsHandled()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            harness.Server.SetMap(GlobalMap(11));
            harness.Server.ClearFetches();
            var pushes = harness.Server.Counters(Node0).PushesSent;
            harness.Server.PushAfterNextHello(Node0, "", Rev(11));

            harness.Server.Close(Node0);
            await harness.WaitUntilAsync(() => harness.Server.Counters(Node0) is { OpenConnections: 1 } counters
                    && counters.PushesSent == pushes + 1, Timeout,
                "The cluster pool opening a new connection that gets the push");
            await harness.AdvanceUntilAsync(() => harness.GlobalVersion == Rev(11), TimeSpan.FromSeconds(1)).WaitAsync(Timeout);

            Assert.Equal(Rev(11), harness.GlobalVersion);
            Assert.Contains(harness.Server.Fetches, f => f.Bucket is null && f.Served == Rev(11));
        }

        // NCBC-4422
        // After a rebootstrap to a cluster with lower revisions, a connection delivers a late push of the old cluster.
        // No node serves that version. The bucket refresher forgets it after the 20 retries, so a later push of the new
        // cluster below it is fetched with polling off.
        [Fact]
        public async Task NCBC4422_LatePushOfOldCluster_DoesNotBlockLowerPushes()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), bootstrap: BootstrapMode.Sdk, dnsSrv: true);
            await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.SetMap(Recreated(GlobalMap(3)));
            harness.Server.SetMap(Recreated(BucketMap(5)).VBuckets(1024, replicas: 0));
            harness.Context.SignalConfigRefreshFailed();
            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);
            Assert.Equal(Rev(5), harness.Bucket(BucketName).Version);
            harness.Server.ClearFetches();

            harness.Server.PushBrief(Node0, BucketName, 1, 5000);
            await harness.AdvanceAsync(PushRetryWindow).WaitAsync(Timeout);
            var chase = harness.Server.Fetches.Where(f => f.Bucket == BucketName).ToList();
            Assert.True(chase.Count > ConfigRefresher.MaxNullConfigRetries, $"The bucket refresher fetched {chase.Count} times.");
            Assert.All(chase, f => Assert.Null(f.Served));

            harness.Server.ClearFetches();
            harness.Server.SetMap(Recreated(BucketMap(6)).VBuckets(1024, replicas: 0));
            harness.Server.PushBrief(Node0, BucketName, 1, 6);
            await harness.AdvanceUntilAsync(() => harness.Bucket(BucketName).Version == Rev(6), TimeSpan.FromSeconds(1))
                .WaitAsync(Timeout);

            Assert.Equal(Rev(6), harness.Bucket(BucketName).Version);
            Assert.Contains(harness.Server.Fetches, f => f.Bucket == BucketName && f.Served == Rev(6));
        }

        // NCBC-4422
        // A server sends a bucket push only to the connections of that bucket. A push with the key of another bucket is
        // not for this bucket, and the SDK drops it with no fetch.
        [Fact]
        public async Task NCBC4422_BucketPushWithAnotherBucketKey_IsDropped()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            await harness.OpenBucketAsync(BucketMap()).WaitAsync(Timeout);
            harness.Server.ClearFetches();
            var connections = harness.Server.ConnectionsOn(Node0).Where(c => c.Bucket == BucketName).ToList();
            Assert.NotEmpty(connections);

            foreach (var connection in connections)
            {
                harness.Server.PushBrief(connection, OtherBucket, 1, 11);
            }
            await harness.SettleAsync().WaitAsync(Timeout);

            Assert.Equal(Rev(10), harness.Bucket(BucketName).Version);
            Assert.Empty(harness.Server.Fetches);
        }

        // NCBC-4421
        // With auto the first cluster has no external address, so the pick is default. The DNS records then name the
        // external addresses. In the first row the old nodes stop answering and the DNS name points at another cluster
        // with higher revisions. In the second row it is the same cluster at the same revision, whose nodes got external
        // addresses, and the nodes still answer. The rebootstrap picks external, and every node moves to it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NCBC4421_DnsSrvMoveToExternalRecords_PicksExternalAndMovesEveryNode(bool sameRevision)
        {
            await using var harness = ConfigHarness.Create(DefaultOnly(ClusterMapBuilder.Global().Rev(10)),
                options => options.NetworkResolution = NetworkResolution.Auto, pollInterval: PollInterval,
                bootstrap: BootstrapMode.Sdk, dnsSrv: true);
            await harness.StartPollingAsync().WaitAsync(Timeout);
            var bucket = await harness.OpenBucketAsync(DefaultOnly(ClusterMapBuilder.Bucket(BucketName).Rev(10)))
                .WaitAsync(Timeout);
            Assert.Equal(NetworkResolution.Default, harness.PickedNetwork);
            AssertEveryNodeOn(harness, bucket, NetworkResolution.Default, [Node0, Node1], [$"{Node0}:11210", $"{Node1}:11210"]);

            if (sameRevision)
            {
                harness.Server.SetMap(External(ClusterMapBuilder.Global().Rev(10)));
                harness.Server.SetMap(External(ClusterMapBuilder.Bucket(BucketName).Rev(10)));
                harness.SetDnsSrvRecords(ExternalDnsSrvRecords);
                await DnsSrvRebootstrapAsync(harness);
            }
            else
            {
                harness.Server.SetMap(MovedCluster(ClusterMapBuilder.Global().Rev(20), external: true));
                harness.Server.SetMap(MovedCluster(ClusterMapBuilder.Bucket(BucketName).Rev(20), external: true));
                harness.SetDnsSrvRecords(MovedExternalDnsSrvRecords);
                await DnsSrvRebootstrapAsync(harness, Node0, Node1);
            }

            var (names, endPoints) = sameRevision
                ? (new[] { Node0, Node1 }, new[] { "203.0.113.10:32210", "203.0.113.11:32210" })
                : (new[] { Node3, Node4 }, new[] { "203.0.113.13:32210", "203.0.113.14:32210" });
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            Assert.Equal(sameRevision ? Rev(10) : Rev(20), harness.GlobalVersion);
            Assert.Equal(sameRevision ? Rev(10) : Rev(20), harness.Bucket(BucketName).Version);
            AssertEveryNodeOn(harness, bucket, NetworkResolution.External, names, endPoints);
            await AssertGetReachesAsync(harness, bucket, names[0], sameRevision ? "203.0.113.10" : "203.0.113.13");

            await harness.AdvanceAsync(PollPasses(2)).WaitAsync(Timeout);
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            AssertEveryNodeOn(harness, bucket, NetworkResolution.External, names, endPoints);
        }

        // NCBC-4421
        // With auto the DNS records name external addresses, so the first pick is external. The DNS records then name the
        // default addresses of nodes that also have external addresses, as for a client inside the cluster network. In
        // the first row the old nodes stop answering and the DNS name points at another cluster with higher revisions. In
        // the second row only the records change, on the same cluster at the same revision. The rebootstrap picks default,
        // and every node moves to it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NCBC4421_DnsSrvMoveToDefaultRecords_PicksDefaultAndMovesEveryNode(bool sameRevision)
        {
            await using var harness = await StartOnExternalAsync(NetworkResolution.Auto);
            var bucket = (CouchbaseBucket)await harness.Context.GetOrCreateBucketAsync(BucketName).AsTask().WaitAsync(Timeout);

            if (sameRevision)
            {
                harness.SetDnsSrvRecords(Node0, Node1);
                await DnsSrvRebootstrapAsync(harness);
            }
            else
            {
                harness.Server.SetMap(MovedCluster(ClusterMapBuilder.Global().Rev(20), external: true));
                harness.Server.SetMap(MovedCluster(ClusterMapBuilder.Bucket(BucketName).Rev(20), external: true));
                harness.SetDnsSrvRecords(Node3, Node4);
                await DnsSrvRebootstrapAsync(harness, Node0, Node1);
            }

            var names = sameRevision ? new[] { Node0, Node1 } : new[] { Node3, Node4 };
            var endPoints = names.Select(n => $"{n}:11210").ToArray();
            Assert.Equal(NetworkResolution.Default, harness.PickedNetwork);
            Assert.Equal(sameRevision ? Rev(10) : Rev(20), harness.GlobalVersion);
            Assert.Equal(sameRevision ? Rev(10) : Rev(20), harness.Bucket(BucketName).Version);
            AssertEveryNodeOn(harness, bucket, NetworkResolution.Default, names, endPoints);
            await AssertGetReachesAsync(harness, bucket, names[0], names[0]);

            await harness.AdvanceAsync(PollPasses(2)).WaitAsync(Timeout);
            Assert.Equal(NetworkResolution.Default, harness.PickedNetwork);
            AssertEveryNodeOn(harness, bucket, NetworkResolution.Default, names, endPoints);
        }

        // NCBC-4421
        // With auto the first pick is external. The old nodes stop answering and the DNS name points at another cluster,
        // whose nodes have no external address. The rebootstrap picks default, and every node moves to it.
        [Fact]
        public async Task NCBC4421_DnsSrvMoveToAClusterWithNoExternalAddress_PicksDefault()
        {
            await using var harness = await StartOnExternalAsync(NetworkResolution.Auto);
            var bucket = (CouchbaseBucket)await harness.Context.GetOrCreateBucketAsync(BucketName).AsTask().WaitAsync(Timeout);

            harness.Server.SetMap(MovedCluster(ClusterMapBuilder.Global().Rev(20), external: false));
            harness.Server.SetMap(MovedCluster(ClusterMapBuilder.Bucket(BucketName).Rev(20), external: false));
            harness.SetDnsSrvRecords(Node3, Node4);
            await DnsSrvRebootstrapAsync(harness, Node0, Node1);

            Assert.Equal(NetworkResolution.Default, harness.PickedNetwork);
            Assert.Equal(Rev(20), harness.GlobalVersion);
            Assert.Equal(Rev(20), harness.Bucket(BucketName).Version);
            AssertEveryNodeOn(harness, bucket, NetworkResolution.Default, [Node3, Node4], [$"{Node3}:11210", $"{Node4}:11210"]);
            await AssertGetReachesAsync(harness, bucket, Node3, Node3);
        }

        // NCBC-4421, decision 2
        // The app asks for the external network, and the first pick is external. The old nodes stop answering and the
        // DNS name points at another cluster, whose nodes have no external address. The rebootstrap stores no pick and
        // the SDK runs on the default addresses. A later map in which the nodes have external addresses picks external,
        // and every node moves to it.
        [Fact]
        public async Task NCBC4421_ExplicitExternalAfterDnsSrvMoveToAClusterWithoutIt_RunsOnDefaultUntilAMapHasIt()
        {
            await using var harness = await StartOnExternalAsync(NetworkResolution.External);
            var bucket = (CouchbaseBucket)await harness.Context.GetOrCreateBucketAsync(BucketName).AsTask().WaitAsync(Timeout);

            harness.Server.SetMap(MovedCluster(ClusterMapBuilder.Global().Rev(20), external: false));
            harness.Server.SetMap(MovedCluster(ClusterMapBuilder.Bucket(BucketName).Rev(20), external: false));
            harness.SetDnsSrvRecords(Node3, Node4);
            await DnsSrvRebootstrapAsync(harness, Node0, Node1);

            Assert.Null(harness.PickedNetwork);
            Assert.Equal(Rev(20), harness.GlobalVersion);
            Assert.Equal(Rev(20), harness.Bucket(BucketName).Version);
            AssertEveryNodeOn(harness, bucket, NetworkResolution.Default, [Node3, Node4], [$"{Node3}:11210", $"{Node4}:11210"]);
            await AssertGetReachesAsync(harness, bucket, Node3, Node3);

            harness.Server.SetMap(MovedCluster(ClusterMapBuilder.Global().Rev(21), external: true));
            harness.Server.SetMap(MovedCluster(ClusterMapBuilder.Bucket(BucketName).Rev(21), external: true));
            var applied = await harness.AdvanceUntilAsync(
                () => harness.GlobalVersion == Rev(21) && harness.Bucket(BucketName).Version == Rev(21),
                PollPasses(4)).WaitAsync(Timeout);

            Assert.True(applied, $"The SDK is at cluster {harness.GlobalVersion} and bucket {harness.Bucket(BucketName).Version}.");
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            AssertEveryNodeOn(harness, bucket, NetworkResolution.External, [Node3, Node4],
                ["203.0.113.13:32210", "203.0.113.14:32210"]);
            await AssertGetReachesAsync(harness, bucket, Node3, "203.0.113.13");
        }

        // NCBC-4421
        // The pick is external. At the rebootstrap the DNS SRV lookup returns no record, so the SDK bootstraps from the
        // records of the last lookup and keeps the pick. The map it fetches has no external address, which a new pick
        // would follow to the default addresses. With the kept pick that map is ignored, and the SDK stays on external.
        [Theory]
        [InlineData(NetworkResolution.External)]
        [InlineData(NetworkResolution.Auto)]
        public async Task NCBC4421_DnsSrvRebootstrapWithNoRecords_KeepsThePick(string network)
        {
            await using var harness = await StartOnExternalAsync(network);
            var bucket = (CouchbaseBucket)await harness.Context.GetOrCreateBucketAsync(BucketName).AsTask().WaitAsync(Timeout);
            harness.Server.ClearFetches();

            harness.Server.SetMap(DefaultOnly(ClusterMapBuilder.Global().Rev(11)));
            harness.Server.SetMap(DefaultOnly(ClusterMapBuilder.Bucket(BucketName).Rev(11)));
            harness.SetDnsSrvRecords();
            await DnsSrvRebootstrapAsync(harness);

            Assert.Contains(harness.Server.Fetches, f => f.Bucket is null && f.Served == Rev(11));
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            Assert.Equal(Rev(10), harness.GlobalVersion);
            Assert.Equal(Rev(10), harness.Bucket(BucketName).Version);
            AssertEveryNodeOn(harness, bucket, NetworkResolution.External, [Node0, Node1],
                ["203.0.113.10:32210", "203.0.113.11:32210"]);
            await AssertGetReachesAsync(harness, bucket, Node0, "203.0.113.10");
        }

        // NCBC-4458
        // A bucket can have the name CLUSTER. The SDK keeps its configs apart from the cluster config, so the bucket
        // configs never replace GlobalConfig, and the nodes of the bucket are the nodes the bucket config lists.
        // The bucket revs stay above the cluster revs, so a bucket config taken as the cluster config shows in GlobalConfig.
        [Theory]
        [InlineData(ConnectionMode.Fake)]
        [InlineData(ConnectionMode.Real)]
        public async Task NCBC4458_BucketNamedCluster_KeepsItsConfigsApartFromTheClusterConfig(ConnectionMode mode)
        {
            await using var harness = ConfigHarness.Create(ThreeKvNodes(ClusterMapBuilder.Global(), 20), bootstrap: BootstrapMode.Sdk,
                mode: mode);
            var bucket = await harness.OpenBucketAsync(BucketNamedCluster(25, Chains(1, 0))).WaitAsync(Timeout);
            Assert.Equal([Node0, Node1], harness.Bucket(ClusterBucket).Nodes);
            // The SDK open returns once the seed node connects, and the other bucket nodes connect in the background.
            await harness.WaitUntilAsync(() => bucket.Nodes.All(n => !n.IsAwaitingFirstConnection), Timeout,
                "Each bucket node connecting");

            // Every vBucket is active on node-1, so the Get goes there.
            var getsOnNode0 = harness.Server.ReceivedCount(Node0, OpCode.Get);
            var getsOnNode1 = harness.Server.ReceivedCount(Node1, OpCode.Get);
            await Assert.ThrowsAsync<DocumentNotFoundException>(() => bucket.DefaultCollection().GetAsync("key").WaitAsync(Timeout));
            Assert.Equal(getsOnNode0, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.Equal(getsOnNode1 + 1, harness.Server.ReceivedCount(Node1, OpCode.Get));

            harness.Server.SetMap(ThreeKvNodes(ClusterMapBuilder.Global(), 21));
            harness.Server.SetMap(BucketNamedCluster(30, Chains(1, 0)));
            harness.Server.PushBrief(Node0, "", 1, 21);
            harness.Server.PushBrief(Node0, ClusterBucket, 1, 30);
            await harness.WaitForClusterPublishedAsync(Rev(21), Timeout);
            await harness.WaitForPublishedAsync(ClusterBucket, Rev(30), Timeout);

            // Only the not-my-vbucket reply matters, so the Get stops once its config is published.
            // Its retries wait on the harness clock, which does not move here.
            harness.Server.NotMyVBucket(Node1, BucketNamedCluster(31, Chains(0, 1)));
            using var cts = new System.Threading.CancellationTokenSource();
            var get = Record.ExceptionAsync(() => bucket.DefaultCollection().GetAsync("key", o => o.CancellationToken(cts.Token)));
            await harness.WaitForPublishedAsync(ClusterBucket, Rev(31), Timeout);
            cts.Cancel();
            await get.WaitAsync(Timeout);
            await harness.DrainAsync();

            Assert.Equal(Rev(21), harness.GlobalVersion);
            Assert.Equal(ThreeHosts, harness.Context.GlobalConfig.NodesExt.Select(n => n.Hostname));
            Assert.Equal(Rev(31), harness.Bucket(ClusterBucket).Version);
            Assert.Equal(Node0, harness.Bucket(ClusterBucket).Active(0));
            var nodes = harness.Context.GetNodes(ClusterBucket).ToList();
            Assert.Equal(bucket.Nodes.OrderBy(n => n.EndPoint.ToString()), nodes.OrderBy(n => n.EndPoint.ToString()));
            Assert.Equal([Node0, Node1], nodes.Select(n => harness.Server.NodeAt(n.EndPoint)).OrderBy(h => h, StringComparer.Ordinal));
            Assert.All(nodes, n => Assert.Same(bucket, n.Owner));
        }

        private const string ClusterBucket = "CLUSTER";

        // Node-2 runs the data service outside the bucket, so the bucket has fewer nodes than the cluster.
        private static ClusterMapBuilder BucketNamedCluster(ulong rev, short[][] chains) =>
            ThreeKvNodes(ClusterMapBuilder.Bucket(ClusterBucket), rev).Node(Node2, n => n.OutsideBucket()).VBucketMap(chains);

        // A cluster on the external network, with polling and an open bucket. The DNS records name the external addresses.
        private static async Task<ConfigHarness> StartOnExternalAsync(string network)
        {
            var harness = ConfigHarness.Create(External(ClusterMapBuilder.Global().Rev(10)),
                options => options.NetworkResolution = network, pollInterval: PollInterval, bootstrap: BootstrapMode.Sdk,
                dnsSrv: true, dnsSrvRecords: ExternalDnsSrvRecords);
            try
            {
                await harness.StartPollingAsync().WaitAsync(Timeout);
                var bucket = await harness.OpenBucketAsync(External(ClusterMapBuilder.Bucket(BucketName).Rev(10)))
                    .WaitAsync(Timeout);
                Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
                AssertEveryNodeOn(harness, bucket, NetworkResolution.External, [Node0, Node1],
                    ["203.0.113.10:32210", "203.0.113.11:32210"]);
                return harness;
            }
            catch
            {
                await harness.DisposeAsync();
                throw;
            }
        }

        // Runs one DNS SRV rebootstrap and waits for its end. When nodes are given, they stop answering config fetches and
        // the failed polls start it. Else the nodes still answer, as on the same cluster, and the test signals the failed
        // refresh itself. No poll can apply the new map on the old pick first, as the old nodes fail their fetches or the
        // clock does not move before the signal.
        private static async Task DnsSrvRebootstrapAsync(ConfigHarness harness, params string[] silentNodes)
        {
            var lookups = harness.DnsSrvLookups;
            if (silentNodes.Length > 0)
            {
                harness.Server.FailFetchesAfter(0, silentNodes);
                var started = await harness.AdvanceUntilAsync(() => harness.DnsSrvLookups > lookups, PollPasses(4))
                    .WaitAsync(Timeout);
                Assert.True(started, "The failed polls started no rebootstrap.");
            }
            else
            {
                harness.Context.SignalConfigRefreshFailed();
            }

            await harness.Context.Rebootstrapper.LastRebootstrap.WaitAsync(Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);
            Assert.Equal(lookups + 1, harness.DnsSrvLookups);
        }

        // Every cluster node and every bucket node is one of the named nodes at one of the endpoints, with one node per
        // name, and the stored configs and the vbucket server list are on the network.
        private static void AssertEveryNodeOn(ConfigHarness harness, CouchbaseBucket bucket, string network,
            string[] names, string[] endPoints)
        {
            static string Text(HostEndpointWithPort e) => $"{e.Host}:{e.Port}";

            Assert.Equal(network, harness.Context.GlobalConfig.NetworkResolution);
            Assert.Equal(network, bucket.CurrentConfig!.NetworkResolution);
            Assert.Equal(endPoints, bucket.CurrentConfig.VBucketServerMap.ServerList);
            var cluster = harness.Nodes.Where(n => n.Owner is null).ToList();
            Assert.Equal(names, cluster.Select(n => n.Name));
            Assert.All(cluster, n => Assert.True(endPoints.Contains(Text(n.EndPoint)), $"Cluster node {n.Name} is on {Text(n.EndPoint)}."));
            var bucketNodes = harness.BucketNodes(BucketName);
            Assert.Equal(names, bucketNodes.Select(n => n.Name));
            Assert.All(bucketNodes, n => Assert.True(endPoints.Contains(Text(n.EndPoint)), $"Bucket node {n.Name} is on {Text(n.EndPoint)}."));
        }

        // A Get for a key on the endpoint host reaches the node. The fake server has no document, so it fails with not found.
        private static async Task AssertGetReachesAsync(ConfigHarness harness, CouchbaseBucket bucket, string node, string host)
        {
            var before = harness.Server.ReceivedCount(node, OpCode.Get);
            await Assert.ThrowsAsync<DocumentNotFoundException>(() =>
                bucket.DefaultCollection().GetAsync(KeyOn(bucket, host)).WaitAsync(Timeout));
            Assert.Equal(before + 1, harness.Server.ReceivedCount(node, OpCode.Get));
        }

        private static async Task<WaitUntilReadyPass> BucketWaitPassAsync(ConfigHarness harness, BucketBase bucket,
            WaitUntilReadyOptions options)
        {
            using var cts = new System.Threading.CancellationTokenSource(Timeout);
            var config = bucket.CurrentConfig;
            return await WaitUntilReadyEvaluator.EvaluatePassAsync(harness.Context, options, bucket.Name,
                config, NullLogger.Instance, cts.Token).WaitAsync(Timeout);
        }

        private static async Task<WaitUntilReadyPass> ClusterWaitPassAsync(ConfigHarness harness, WaitUntilReadyOptions options)
        {
            using var cts = new System.Threading.CancellationTokenSource(Timeout);
            return await WaitUntilReadyEvaluator.EvaluatePassAsync(harness.Context, options, bucketName: null,
                harness.Context.GlobalConfig, NullLogger.Instance, cts.Token).WaitAsync(Timeout);
        }

        /// <summary>
        /// The SDK time a test with a refusing host gives a poll check. The pool of that host retries every few seconds,
        /// so the clock moves on while the refresher has no timer yet. Under load the poll passes then come late in SDK
        /// time.
        /// </summary>
        private static readonly TimeSpan RefusedHostLimit = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Long enough that a hung connect does not time out during the test.
        /// </summary>
        private static readonly TimeSpan LongKvTimeout = TimeSpan.FromSeconds(30);

        private static void AssertConnectionsPerHost(ConfigHarness harness, int bucketConnections)
        {
            var wrong = ThreeHosts
                .Select(h => (Host: h, Buckets: harness.Server.ConnectionsOn(h).Select(c => c.Bucket ?? "none").ToList()))
                .Where(h => h.Buckets.Count(b => b == "none") != 1 || h.Buckets.Count(b => b == BucketName) != bucketConnections)
                .Select(h => $"{h.Host} [{string.Join(", ", h.Buckets)}]")
                .ToList();
            Assert.True(wrong.Count == 0, $"Each KV host needs 1 connection with no bucket and {bucketConnections} with " +
                                          $"{BucketName}, but {string.Join(", ", wrong)}.");
        }

        /// <summary>
        /// Longer than the 20 retries that follow a push no node serves, which take about 7.6 s.
        /// </summary>
        private static readonly TimeSpan PushRetryWindow = TimeSpan.FromSeconds(9);

        /// <summary>
        /// Keeps the text of each Warning or higher that the SDK logs.
        /// </summary>
        private sealed class WarningLog : ILoggerFactory, ILogger
        {
            private readonly ConcurrentQueue<string> _warnings = new();

            public IReadOnlyList<string> Warnings => _warnings.ToList();

            public ILogger CreateLogger(string categoryName) => this;

            public void AddProvider(ILoggerProvider provider)
            {
            }

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) _warnings.Enqueue(formatter(state, exception));
            }

            public void Dispose()
            {
            }
        }

        private const string Node3 = "node-3.example.com";

        // A host that left the cluster and that DNS SRV still lists.
        private const string GoneHost = "node-9.example.com";

        private const string RecreatedUuid = "recreated-cluster-uuid";

        // The cluster created again behind the same DNS name, with node-1 replaced by node-3.
        private static ClusterMapBuilder Recreated(ClusterMapBuilder map) =>
            map.RemoveNode(Node1).Node(Node3).ClusterLabels("recreated", RecreatedUuid);

        internal static readonly string[] ThreeHosts = ["node-0.example.com", "node-1.example.com", "node-2.example.com"];

        internal static ClusterMapBuilder ThreeKvNodes(ClusterMapBuilder map, ulong rev) => map.Rev(rev).Nodes(3, n => n.Kv().Query());

        private static ClusterMapBuilder WithQueryOnlyNode(ClusterMapBuilder map) => map.Node(Node3, n => n.Uuid("node-uuid-3").Query());

        private static void AssertClusterNodesKept(ConfigHarness harness)
        {
            var nodes = harness.Nodes;
            var described = string.Join(", ", nodes);
            Assert.True(ThreeHosts.All(h => nodes.Count(n => n.Name == h) == 1),
                $"Each of [{string.Join(", ", ThreeHosts)}] needs one node, but the context has [{described}].");
            var query = Record.Exception(() => harness.Context.GetRandomNodeForService(ServiceType.Query));
            Assert.True(query is null, $"Query picks no node, it throws {query?.GetType().Name}. The context has [{described}].");
        }

        private static ClusterMapBuilder WithService(ClusterMapBuilder map, string host, ServiceType service) =>
            service == ServiceType.Search ? map.Node(host, n => n.Search()) : map.Node(host, n => n.Analytics());

        // The endpoints of the bucket nodes.
        private static List<HostEndpointWithPort> BucketEndPoints(ConfigHarness harness) => harness.BucketNodes(BucketName)
            .Select(n => n.EndPoint)
            .OrderBy(e => e.ToString(), StringComparer.Ordinal)
            .ToList();

        private static ClusterProfile PrivateLink => ClusterProfile.Load(ClusterProfile.CapellaPrivateLink);

        private static void ConnectThroughPrivateEndpoint(ClusterOptions options)
        {
            options.ConnectionString = "couchbases://private-endpoint.example.com";
            options.NetworkResolution = NetworkResolution.Auto;
        }

        private static async Task PublishGlobalAsync(ConfigHarness harness, ClusterModel model)
        {
            var map = model.Render(model.Cluster, null);
            harness.Server.SetMap(map);
            harness.Publish(map);
            await harness.DrainAsync();
        }

        // Each global node as the node at its endpoint and the node at the endpoint of its adapter. Null is no node.
        private static List<(string? Node, string? Adapter)> GlobalNodes(ConfigHarness harness) => harness.Context.Nodes
            .Where(n => n.Owner is null)
            .Select(n => (harness.Server.NodeAt(n.EndPoint),
                n.NodesAdapter is { } adapter ? harness.Server.NodeAt(HostEndpointWithPort.Create(adapter, harness.Options)) : null))
            .OrderBy(n => n.Item1, StringComparer.Ordinal)
            .ToList();

        private static void AssertGlobalNodePerMapNode(ConfigHarness harness, ModelMap map)
        {
            var global = GlobalNodes(harness);

            // The seed node can stay or go.
            Assert.True(MapNodes(map).Select(n => (n, n)).SequenceEqual(global.Where(n => n.Node is not null)),
                $"Each of [{string.Join(", ", MapNodes(map))}] needs one global node at its own endpoint with its own " +
                $"adapter, but the global nodes are " +
                $"[{string.Join(", ", global.Select(n => $"{n.Node ?? "seed"} with the adapter of {n.Adapter ?? "none"}"))}].");
        }

        private static IEnumerable<string?> MapNodes(ModelMap map) =>
            map.Nodes.Select(n => (string?)n.Hostname).OrderBy(n => n, StringComparer.Ordinal);

        private static ClusterMapBuilder WithServerGroups(ClusterMapBuilder map) => map
            .Node("node-0.example.com", n => n.ServerGroup("group-1"))
            .Node("node-1.example.com", n => n.ServerGroup("group-2"));

        // DNS SRV records of the external addresses that External gives node-0 and node-1.
        private static readonly HostEndpoint[] ExternalDnsSrvRecords =
            [new HostEndpoint("203.0.113.10", 32210), new HostEndpoint("203.0.113.11", 32210)];

        private const string Node4 = "node-4.example.com";

        // DNS SRV records of the external addresses that MovedCluster gives node-3 and node-4.
        private static readonly HostEndpoint[] MovedExternalDnsSrvRecords =
            [new HostEndpoint("203.0.113.13", 32210), new HostEndpoint("203.0.113.14", 32210)];

        // Another cluster behind the same DNS name, with node-3 and node-4 and, when asked, their external addresses.
        private static ClusterMapBuilder MovedCluster(ClusterMapBuilder map, bool external)
        {
            foreach (var (name, i) in new[] { (Node3, 3), (Node4, 4) })
            {
                map.Node(name, n =>
                {
                    n.Uuid($"node-uuid-{i}");
                    if (external) n.AlternateAddress("external", $"203.0.113.{10 + i}", p => p.Mgmt(32091, 32191).Kv(32210, 32207));
                });
            }

            return map.ClusterLabels("moved", "moved-cluster-uuid");
        }

        private static ClusterMapBuilder DefaultOnly(ClusterMapBuilder map) => map
            .Node("node-0.example.com", n => n.Uuid("node-uuid-0"))
            .Node("node-1.example.com", n => n.Uuid("node-uuid-1"));

        private static bool IsExternal(HostEndpointWithPort endPoint) =>
            endPoint.Host.StartsWith("203.0.113.", StringComparison.Ordinal) && endPoint.Port == 32210;

        private static ClusterMapBuilder External(ClusterMapBuilder map) => map
            .Node("node-0.example.com", n => n.Uuid("node-uuid-0")
                .AlternateAddress("external", "203.0.113.10", p => p.Mgmt(32091, 32191).Kv(32210, 32207)))
            .Node("node-1.example.com", n => n.Uuid("node-uuid-1")
                .AlternateAddress("external", "203.0.113.11", p => p.Mgmt(32091, 32191).Kv(32210, 32207)));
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
