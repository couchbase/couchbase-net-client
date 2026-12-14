#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Couchbase.Core.Configuration.Server;
using Couchbase.Test.Common.Configuration;
using Couchbase.Test.Common.Utils;
using Xunit;

namespace Couchbase.UnitTests.Core.Configuration.Harness
{
    public class ConfigHarnessTests
    {
        internal const string BucketName = "travel";
        internal const string QueryNode = "node-2.example.com";

        /// <summary>
        /// Two data and query nodes, plus one query only node.
        /// </summary>
        internal static ClusterMapBuilder GlobalMap(ulong rev = 10) => WithNodes(ClusterMapBuilder.Global(), rev);

        internal static ClusterMapBuilder BucketMap(ulong rev = 10) => BucketMap(BucketName, rev);

        internal static ClusterMapBuilder BucketMap(string name, ulong rev = 10) => WithNodes(ClusterMapBuilder.Bucket(name), rev);

        internal static ConfigVersion Rev(ulong rev) => new(1, rev);

        private static ClusterMapBuilder WithNodes(ClusterMapBuilder map, ulong rev) => map.Rev(rev)
            .Nodes(2, n => n.Kv().Query())
            .Node(QueryNode, n => n.Uuid("node-uuid-2").Query());

        internal static ClusterMapBuilder WithAlternateAddresses(ClusterMapBuilder map, params int[] nodes)
        {
            foreach (var i in nodes)
            {
                map.Node($"node-{i}.example.com", n => n.Uuid($"node-uuid-{i}")
                    .AlternateAddress("external", $"203.0.113.{10 + i}", p => p.Mgmt(32091, 32191).Kv(32210, 32207)));
            }

            return map;
        }

        [Fact]
        public async Task Create_BootstrapsGlobalNodes()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());

            Assert.Equal(Rev(10), harness.GlobalVersion);
            Assert.Equal(3, harness.NodesCreated);
            Assert.Equal(["node-0.example.com", "node-1.example.com", QueryNode], harness.Nodes.Select(n => n.Hostname));
            Assert.Equal(["node-uuid-0", "node-uuid-1", "node-uuid-2"], harness.Nodes.Select(n => n.NodeUuid));
            Assert.All(harness.Nodes, n =>
            {
                Assert.Null(n.Owner);
                Assert.Equal(Rev(10), n.Version);
            });
            Assert.Equal(new Uri("http://node-0.example.com:8093/query/service"), harness.Nodes[0].QueryUri);
        }

        [Fact]
        public async Task OpenBucketAsync_AssignsDataNodesToBucket()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());

            var bucket = await harness.OpenBucketAsync(BucketMap());

            var view = harness.Bucket(BucketName);
            Assert.Equal(Rev(10), view.Version);
            Assert.Equal(10UL, view.KeyMapperRev);
            Assert.Equal(["node-0.example.com", "node-1.example.com"], view.Nodes);
            Assert.All(harness.Nodes, n => Assert.Null(n.Owner));
            // Three cluster nodes and the two bucket nodes.
            Assert.Equal(5, harness.NodesCreated);
            Assert.True(bucket.SupportsCollections);
        }

        [Fact]
        public async Task NewerGlobalMap_WithNewHost_AddsNode()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());

            await harness.ApplyGlobalAsync(GlobalMap(11).Nodes(1).BuildCluster());

            Assert.Equal(4, harness.NodesCreated);
            Assert.Equal("node-3.example.com", harness.Nodes.Last().Hostname);
            Assert.All(harness.Nodes, n => Assert.Equal(Rev(11), n.Version));
            Assert.Equal(Rev(11), harness.GlobalVersion);
        }

        [Fact]
        public async Task NewerGlobalMap_WithoutHost_PrunesNode()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());

            await harness.ApplyGlobalAsync(GlobalMap(11).RemoveNode(QueryNode).BuildCluster());

            Assert.Equal(["node-0.example.com", "node-1.example.com"], harness.Nodes.Select(n => n.Hostname));
            Assert.All(harness.Nodes, n => Assert.Equal(Rev(11), n.Version));
        }

        [Fact]
        public async Task DuplicateMaps_ChangeNothing()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap());
            var adapters = harness.Context.Nodes.Select(n => n.NodesAdapter).ToList();
            var config = bucket.CurrentConfig;
            var keyMapper = bucket.KeyMapper;

            harness.Publish(GlobalMap());
            harness.Publish(BucketMap());
            await harness.DrainAsync();

            Assert.Equal(adapters, harness.Context.Nodes.Select(n => n.NodesAdapter));
            Assert.Same(config, bucket.CurrentConfig);
            Assert.Same(keyMapper, bucket.KeyMapper);
            // Three cluster nodes and the two bucket nodes.
            Assert.Equal(5, harness.NodesCreated);
        }

        [Fact]
        public async Task BucketMap_WithVBucketChange_RebuildsKeyMapper()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap());
            var keyMapper = bucket.KeyMapper;

            harness.Publish(BucketMap(11).VBuckets(1024, replicas: 2));
            await harness.DrainAsync();

            var view = harness.Bucket(BucketName);
            Assert.NotSame(keyMapper, bucket.KeyMapper);
            Assert.Equal(11UL, view.KeyMapperRev);
            Assert.Equal(Rev(11), view.Version);
            Assert.Equal(2, bucket.CurrentConfig!.VBucketServerMap.NumReplicas);
            Assert.Equal(["node-0.example.com", "node-1.example.com"], view.Nodes);
            // Three cluster nodes and the two bucket nodes.
            Assert.Equal(5, harness.NodesCreated);
        }

        [Fact]
        public async Task PublishThenDrain_AppliesTheNewestConfig()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());

            // The handler can skip rev 11 and 12, as a newer config replaces one that waits.
            harness.Publish(GlobalMap(11).Node("node-3.example.com"));
            harness.Publish(GlobalMap(12).Node("node-3.example.com").Node("node-4.example.com"));
            harness.Publish(GlobalMap(13).Node("node-4.example.com"));
            await harness.DrainAsync();

            Assert.Equal(["node-0.example.com", "node-1.example.com", QueryNode, "node-4.example.com"],
                harness.Nodes.Select(n => n.Hostname));
            Assert.All(harness.Nodes, n => Assert.Equal(Rev(13), n.Version));
            Assert.Equal(Rev(13), harness.GlobalVersion);
        }

        [Fact]
        public async Task OlderBucketMap_IsIgnoredByBucket()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var bucket = await harness.OpenBucketAsync(BucketMap());

            // The drain lets rev 11 reach the bucket, as the handler drops a config older than the one that waits.
            harness.Publish(BucketMap(12).VBuckets(1024, replicas: 2));
            await harness.DrainAsync();
            harness.Publish(BucketMap(11).VBuckets(1024, replicas: 0));
            await harness.DrainAsync();

            Assert.True(harness.HasDispatched(BucketName, Rev(11)));
            var view = harness.Bucket(BucketName);
            Assert.Equal(Rev(12), view.Version);
            Assert.Equal(12UL, view.KeyMapperRev);
            Assert.Equal(2, bucket.CurrentConfig!.VBucketServerMap.NumReplicas);
        }

        [Fact]
        public async Task AdvanceAsync_StepsFromTimerToTimer()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), pollInterval: TimeSpan.FromSeconds(1));
            var clock = (SteppableClock)harness.Clock;
            var start = clock.GetUtcNow();
            await harness.StartPollingAsync();

            // One jump to 3.5 s would run one pass, and the next pass would be due at 4.5 s.
            await harness.AdvanceAsync(TimeSpan.FromSeconds(3.5));

            // Each pass fetches from one node.
            Assert.Equal(3, harness.Server.Fetches.Count);
            Assert.Equal(start.AddSeconds(3.5), clock.GetUtcNow());
            Assert.Equal(start.AddSeconds(4), clock.NextDueTime);
        }

        // Stands for SDK code that shows no signal between two sleeps for longer than a settle, for example under load.
        private sealed class LateSleeper
        {
            private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _atGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private volatile bool _done;

            public LateSleeper(TimeProvider clock) => Run = Task.Run(async () =>
            {
                await SleepAsync(clock, TimeSpan.FromMilliseconds(10));
                _atGate.SetResult(true);
                await _gate.Task;
                await SleepAsync(clock, TimeSpan.FromMilliseconds(20));
                _done = true;
            });

            private static async Task SleepAsync(TimeProvider clock, TimeSpan duration)
            {
                var slept = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var timer = clock.CreateTimer(_ => slept.TrySetResult(true), null, duration, System.Threading.Timeout.InfiniteTimeSpan);
                await slept.Task;
            }

            public Task Run { get; }

            public Task AtGate => _atGate.Task;

            public bool Done => _done;

            public void Release() => _gate.SetResult(true);
        }

        [Fact]
        public async Task AdvanceAsync_MovesPastATimerThatCodeSetsAfterTheSettle()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var clock = (SteppableClock)harness.Clock;
            var start = clock.GetUtcNow();
            var firstSleep = clock.WaitForSleepAsync(TimeSpan.FromMilliseconds(10));
            var sleeper = new LateSleeper(clock);
            await firstSleep.WaitAsync(ConfigPushTests.Timeout);

            var advancing = harness.AdvanceAsync(TimeSpan.FromSeconds(1));
            await sleeper.AtGate.WaitAsync(ConfigPushTests.Timeout);
            await advancing.WaitAsync(ConfigPushTests.Timeout);
            var secondSleep = clock.WaitForSleepAsync(TimeSpan.FromMilliseconds(20));
            sleeper.Release();
            await secondSleep.WaitAsync(ConfigPushTests.Timeout);

            Assert.False(sleeper.Done);
            Assert.Equal(start.AddSeconds(1).AddMilliseconds(20), clock.NextDueTime);
        }

        [Fact]
        public async Task AdvanceUntilAsync_WaitsForATimerThatCodeSetsAfterTheSettle()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var clock = (SteppableClock)harness.Clock;
            var start = clock.GetUtcNow();
            var firstSleep = clock.WaitForSleepAsync(TimeSpan.FromMilliseconds(10));
            var sleeper = new LateSleeper(clock);
            await firstSleep.WaitAsync(ConfigPushTests.Timeout);

            var advancing = harness.AdvanceUntilAsync(() => sleeper.Done, TimeSpan.FromSeconds(1));
            await sleeper.AtGate.WaitAsync(ConfigPushTests.Timeout);
            sleeper.Release();

            Assert.True(await advancing.WaitAsync(ConfigPushTests.Timeout));
            Assert.Equal(start.AddMilliseconds(30), clock.GetUtcNow());
            await sleeper.Run.WaitAsync(ConfigPushTests.Timeout);
        }

        [Fact]
        public async Task AdvanceUntilAsync_WhenTheConditionNeverHolds_StopsAtTheLimit()
        {
            await using var harness = ConfigHarness.Create(GlobalMap());
            var clock = (SteppableClock)harness.Clock;
            var start = clock.GetUtcNow();

            Assert.False(await harness.AdvanceUntilAsync(() => false, TimeSpan.FromSeconds(1)).WaitAsync(ConfigPushTests.Timeout));
            Assert.Equal(start.AddSeconds(1), clock.GetUtcNow());
        }

        // The network chosen at bootstrap must not depend on the order of nodesExt. The seed is an external address, as
        // for a client outside the cluster network, so auto picks external too.
        [Theory]
        [InlineData(NetworkResolution.External)]
        [InlineData(NetworkResolution.Auto)]
        public async Task NewerGlobalMap_WithSameNodesReordered_KeepsExternalNetwork(string network)
        {
            var map = WithAlternateAddresses(ClusterMapBuilder.Global().Rev(10), 1, 2)
                .Node("node-0.example.com", n => n.Uuid("node-uuid-0"));
            await using var harness = ConfigHarness.Create(map, options =>
            {
                options.NetworkResolution = network;
                options.ConnectionString = "couchbase://203.0.113.11:32210";
            });
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);

            var reordered = ClusterMapBuilder.Global().Rev(11).Node("node-0.example.com", n => n.Uuid("node-uuid-0"));
            harness.Publish(WithAlternateAddresses(reordered, 1, 2));
            await harness.DrainAsync();

            Assert.Equal(Rev(11), harness.GlobalVersion);
            Assert.Equal(NetworkResolution.External, harness.PickedNetwork);
            Assert.Equal(NetworkResolution.External, harness.Context.GlobalConfig.NetworkResolution);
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
