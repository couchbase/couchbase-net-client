#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.DI;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Connections.Channels;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Test.Common.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;
using static Couchbase.UnitTests.Core.Configuration.Harness.ConfigHarnessTests;
using static Couchbase.UnitTests.Core.Configuration.Harness.ConfigPushTests;

namespace Couchbase.UnitTests.Core.Configuration.Harness
{
    /// <summary>
    /// The harness in real mode. The nodes reach the fake server through the SDK pools and connections, over streams that
    /// split the frames.
    /// </summary>
    public class RealConnectionTests
    {
        internal static readonly TimeSpan SmallKvTimeout = TimeSpan.FromMilliseconds(200);

        [Fact]
        public async Task KvOpAndConfigFetch_OverFragmentedStreams_Complete()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            await WaitForFullPoolsAsync(harness, Node0);
            var node = bucket.Nodes.Single(n => n.EndPoint.Host == Node0);

            await Assert.ThrowsAsync<DocumentNotFoundException>(() =>
                bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node0)).WaitAsync(Timeout));
            var config = await node.GetBucketConfig();

            Assert.Equal(Rev(10), config.ConfigVersion);
            var pool = Assert.IsType<ChannelConnectionPool>(((ClusterNode)node).ConnectionPool);
            Assert.All(pool.GetConnections(), c => Assert.IsType<MultiplexingConnection>(c));
            Assert.Equal(1, harness.Server.ReceivedCount(Node0, OpCode.Get));
            var counters = harness.Server.Counters(Node0);
            Assert.Equal(counters.RequestsReceived, counters.RequestsAnswered);
            Assert.True(counters.PartialReadsByServer > 0, $"The node read no partial frame. {counters}");
            Assert.True(counters.PartialReadsBySdk > 0, $"The SDK read no partial frame. {counters}");
            // The connection of the cluster node and the two of the bucket node.
            Assert.Equal([null, BucketName, BucketName],
                harness.Server.ConnectionsOn(Node0).Select(c => c.Bucket).OrderBy(b => b, StringComparer.Ordinal));
        }

        [Fact]
        public async Task BriefPush_ReachesSdkThroughReceiveLoop()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            harness.Server.ClearFetches();
            harness.Server.SetMap(BucketMap(11).VBuckets(1024, replicas: 2));

            harness.Server.PushBrief(Node0, 1, 11);
            await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
            await harness.DrainAsync();

            // The push also reaches the cluster connections, whose refresher fetches too.
            var fetch = Assert.Single(harness.Server.Fetches, f => f.Bucket == BucketName);
            Assert.Equal(Rev(10), fetch.KnownVersion);
            Assert.Equal(Rev(11), fetch.Served);
            Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
            Assert.Equal(2, bucket.CurrentConfig!.VBucketServerMap.NumReplicas);
        }

        [Fact]
        public async Task Hang_TimesOutKvOp_AndResumeDeliversHeldReplyAsOrphan()
        {
            // One connection with one in-flight slot, so the next op can only go out once the late reply frees the slot.
            await using var harness = ConfigHarness.Create(GlobalMap(), options =>
            {
                options.KvTimeout = SmallKvTimeout;
                OneConnection(options, inFlight: 1);
            }, clock: TimeProvider.System, mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            var node = bucket.Nodes.Single(n => n.EndPoint.Host == Node0);
            var pool = Assert.IsType<ChannelConnectionPool>(((ClusterNode)node).ConnectionPool);
            Assert.Equal((1, 1), (pool.MinimumSize, pool.MaximumSize));
            var key = KeyOn(bucket, Node0);
            var before = harness.Server.Counters(Node0);
            harness.Server.Hang(Node0);

            var elapsed = Stopwatch.StartNew();
            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => bucket.DefaultCollection().GetAsync(key));
            elapsed.Stop();
            Assert.Equal(1, harness.Server.Counters(Node0).RepliesHeld);

            harness.Server.Resume(Node0);
            await harness.WaitUntilAsync(() => harness.Server.Counters(Node0).RequestsAnswered == before.RequestsAnswered + 1,
                Timeout, "The held reply going out");
            await Assert.ThrowsAsync<DocumentNotFoundException>(() => bucket.DefaultCollection().GetAsync(key));

            Assert.InRange(elapsed.Elapsed, SmallKvTimeout - TimeSpan.FromMilliseconds(20), Timeout);
            var after = harness.Server.Counters(Node0);
            Assert.Equal(before.ConnectionsOpened, after.ConnectionsOpened);
            Assert.Equal(before.ConnectionsClosed, after.ConnectionsClosed);
            Assert.Equal(2, harness.Server.ReceivedCount(Node0, OpCode.Get));
        }

        [Fact]
        public async Task Stall_BlocksWritesOnceBufferIsFull_AndResumeUnblocksThem()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => OneConnection(options, inFlight: 1024),
                mode: ConnectionMode.Real, network: new NetworkOptions { BufferSize = 1024 });
            var bucket = await harness.OpenBucketAsync(BucketMap());
            // Each request is about 150 bytes, so a few fill the buffer.
            var keys = KeysOn(bucket, Node0, padding: 120).Take(40).ToList();
            harness.Server.Stall(Node0);

            var gets = keys.Select(k => bucket.DefaultCollection().GetAsync(k)).ToList();
            await harness.WaitUntilAsync(() => harness.Server.Counters(Node0).BlockedWrites == 1, Timeout, "An SDK write blocking");
            await harness.SettleAsync();

            Assert.Equal(0, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.Equal(1, harness.Server.Counters(Node0).BlockedWrites);
            Assert.DoesNotContain(gets, g => g.IsCompleted);

            harness.Server.Resume(Node0);
            foreach (var get in gets)
            {
                await Assert.ThrowsAsync<DocumentNotFoundException>(() => get.WaitAsync(Timeout));
            }

            Assert.Equal(keys.Count, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.Equal(0, harness.Server.Counters(Node0).BlockedWrites);
        }

        /// <summary>
        /// The request is much bigger than the buffer, so its write blocks. The KV timeout fails the op but does not
        /// cancel the write, because the channel pool writes a queued op with no cancellation token. When the node reads
        /// again, the whole frame goes out and the connection stays open.
        /// </summary>
        [Fact]
        public async Task Stall_WithTimedOutWrite_SendsWholeFrameAndKeepsConnection()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => OneConnection(options, inFlight: 16),
                clock: TimeProvider.System, mode: ConnectionMode.Real, network: new NetworkOptions { BufferSize = 1024 });
            var bucket = await harness.OpenBucketAsync(BucketMap());
            // Set once every connection is up, so a setup request under load does not time out on real time.
            harness.Options.KvTimeout = SmallKvTimeout;
            var key = KeyOn(bucket, Node0);
            var before = harness.Server.Counters(Node0);
            harness.Server.Stall(Node0);

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() =>
                bucket.DefaultCollection().UpsertAsync(key, new string('x', 64 * 1024)));

            harness.Server.Resume(Node0);
            await harness.WaitUntilAsync(() => harness.Server.ReceivedCount(Node0, OpCode.Set) == 1, Timeout,
                "The node reading the whole upsert");
            await Assert.ThrowsAsync<DocumentNotFoundException>(() =>
                bucket.DefaultCollection().GetAsync(key).WaitAsync(Timeout));

            var after = harness.Server.Counters(Node0);
            Assert.Equal(before.ConnectionsOpened, after.ConnectionsOpened);
            Assert.Equal(before.ConnectionsClosed, after.ConnectionsClosed);
        }

        [Fact]
        public async Task Close_EndsConnections_AndPoolOpensNewOnes()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            await WaitForFullPoolsAsync(harness, Node0);
            var before = harness.Server.Counters(Node0);
            // The connection of the cluster node and the two of the bucket node.
            var closed = harness.Server.ConnectionsOn(Node0).Select(c => c.Id).ToList();

            harness.Server.Close(Node0);
            // A new bucket connection is open before its select lands, so wait for both counts.
            await harness.WaitUntilAsync(() => harness.Server.Counters(Node0).OpenConnections == 3
                    && BucketConnectionsOn(harness, Node0).Count == 2, Timeout,
                "The pools replacing the three connections");
            await Assert.ThrowsAsync<DocumentNotFoundException>(() =>
                bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node0)).WaitAsync(Timeout));

            var after = harness.Server.Counters(Node0);
            Assert.Equal(3, closed.Count);
            Assert.Equal(before.ConnectionsClosed + 3, after.ConnectionsClosed);
            Assert.Equal(before.ConnectionsOpened + 3, after.ConnectionsOpened);
            Assert.All(harness.Server.ConnectionsOn(Node0), c => Assert.DoesNotContain(c.Id, closed));
        }

        [Fact]
        public async Task HangClusterConnections_HoldsNewClusterConnectionsAndLetsBucketConnectionsOpen()
        {
            // Long enough that the held setup requests do not time out.
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.KvTimeout = TimeSpan.FromSeconds(30),
                mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            await WaitForFullPoolsAsync(harness, Node0);
            harness.Server.HangClusterConnections(Node0);

            harness.Server.Close(Node0);
            // The cluster pool opens its one replacement, which hangs.
            await harness.WaitUntilAsync(() => BucketConnectionsOn(harness, Node0).Count == 2
                    && harness.Server.ConnectionsOn(Node0).Any(c => c.Bucket is null && c.RepliesHeld > 0), Timeout,
                "The bucket pool opening both connections while a cluster connection hangs");
            Assert.DoesNotContain(harness.Server.ConnectionsOn(Node0), c => c.Bucket is null && c.RepliesHeld == 0);
            await Assert.ThrowsAsync<DocumentNotFoundException>(() =>
                bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node0)).WaitAsync(Timeout));

            harness.Server.Resume(Node0);
            await harness.WaitUntilAsync(() => harness.Server.ConnectionsOn(Node0) is { Count: 3 } open && open.All(c => c.RepliesHeld == 0),
                Timeout, "The cluster connection finishing its setup");
        }

        [Fact]
        public async Task Close_WhileRefusing_NewConnectionsFailUntilRefuseIsOff()
        {
            // The scale controller adds the connections the pool could not replace, on each pass.
            await using var harness = ConfigHarness.Create(GlobalMap(), options =>
                {
                    // The Get times out on real time, so keep it out of reach of the test.
                    options.KvTimeout = TimeSpan.FromSeconds(30);
                    options.AddClusterService<IConnectionPoolScaleControllerFactory, FastScaleControllerFactory>(sp =>
                        new FastScaleControllerFactory(sp.GetRequiredService<Redactor>(),
                            sp.GetRequiredService<ILogger<DefaultConnectionPoolScaleController>>()));
                },
                mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            await WaitForFullPoolsAsync(harness, Node0);
            var opened = harness.Server.Counters(Node0).ConnectionsOpened;

            harness.Server.Refuse(Node0, true);
            harness.Server.Close(Node0);
            await harness.WaitUntilAsync(() => harness.Server.Counters(Node0).ConnectionsRefused >= 6, Timeout,
                "Six refused connects");
            var get = bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node0));
            await harness.SettleAsync();

            Assert.Equal(0, harness.Server.Counters(Node0).OpenConnections);
            Assert.Equal(opened, harness.Server.Counters(Node0).ConnectionsOpened);
            Assert.False(get.IsCompleted);

            harness.Server.Refuse(Node0, false);
            await harness.WaitUntilAsync(() => BucketConnectionsOn(harness, Node0).Count == 2, Timeout,
                "The scale controller opening both bucket connections");
            // The empty pool failed the Get at once, and its retry waits on the harness clock.
            Assert.True(await harness.AdvanceUntilAsync(() => get.IsCompleted, TimeSpan.FromSeconds(1)),
                "The Get did not complete after its retry.");
            await Assert.ThrowsAsync<DocumentNotFoundException>(() => get.WaitAsync(Timeout));
        }

        /// <summary>
        /// The bucket pool of node-0 has no connection, so a Get for a key on node-0 fails at once and is retried. A newer
        /// map moves every active vBucket to node-1, and the retry sends the Get there. The circuit breaker sees the
        /// failure and does not count it.
        /// </summary>
        [Fact]
        public async Task Get_ForNodeWithNoBucketConnection_RetriesOnTheNodeOfTheNewerMap()
        {
            var seen = new ConcurrentQueue<Exception>();
            var counted = new ConcurrentQueue<Exception>();
            await using var harness = ConfigHarness.Create(GlobalMap(), options =>
            {
                // The Get times out on real time, so keep it out of reach of the test.
                options.KvTimeout = TimeSpan.FromSeconds(30);
                options.CircuitBreakerConfiguration = new CircuitBreakerConfiguration
                {
                    CompletionCallback = e =>
                    {
                        seen.Enqueue(e);
                        var failure = CircuitBreakerConfiguration.Default.CompletionCallback(e);
                        if (failure) counted.Enqueue(e);
                        return failure;
                    }
                };
            }, mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            await WaitForFullPoolsAsync(harness, Node0);
            var pool = ((ClusterNode)bucket.Nodes.Single(n => n.EndPoint.Host == Node0)).ConnectionPool;
            var key = KeyOn(bucket, Node0);

            harness.Server.Refuse(Node0, true);
            harness.Server.Close(Node0);
            await harness.WaitUntilAsync(() => pool.Size == 0 && harness.Server.Counters(Node0).ConnectionsRefused > 0,
                Timeout, "The node-0 bucket pool losing its connections");

            var get = bucket.DefaultCollection().GetAsync(key);
            await harness.SettleAsync();

            Assert.False(get.IsCompleted);
            Assert.Equal(0, pool.PendingSends);
            Assert.Contains(seen, e => e is SocketNotAvailableException);

            var moved = BucketMap(11).VBucketMap(Enumerable.Range(0, 1024).Select(_ => new short[] { 1, 0 }).ToArray());
            harness.Server.SetMap(moved);
            harness.Publish(moved);
            await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
            await harness.DrainAsync().WaitAsync(Timeout);
            Assert.Equal(Node1, bucket.KeyMapper!.MapKey(key).LocatePrimary()?.Host);

            Assert.True(await harness.AdvanceUntilAsync(() => get.IsCompleted, TimeSpan.FromSeconds(1)),
                "The Get did not complete after its retry.");
            await Assert.ThrowsAsync<DocumentNotFoundException>(() => get.WaitAsync(Timeout));

            Assert.Equal(0, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.Equal(1, harness.Server.ReceivedCount(Node1, OpCode.Get));
            Assert.Empty(counted);
        }

        [Fact]
        public async Task InFlightCapOfOne_WithHungHost_SecondOpWaitsForSlot()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), options => OneConnection(options, inFlight: 1),
                mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            var keys = KeysOn(bucket, Node0).Take(2).ToList();
            harness.Server.Hang(Node0);

            var first = bucket.DefaultCollection().GetAsync(keys[0]);
            await harness.WaitUntilAsync(() => harness.Server.Counters(Node0).RepliesHeld == 1, Timeout, "The first Get reaching node-0");
            var second = bucket.DefaultCollection().GetAsync(keys[1]);
            await harness.SettleAsync();

            Assert.Equal(1, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.False(second.IsCompleted);

            harness.Server.Resume(Node0);
            await Assert.ThrowsAsync<DocumentNotFoundException>(() => first.WaitAsync(Timeout));
            await Assert.ThrowsAsync<DocumentNotFoundException>(() => second.WaitAsync(Timeout));
            Assert.Equal(2, harness.Server.ReceivedCount(Node0, OpCode.Get));
        }

        /// <summary>
        /// With the default pool of 2 connections, each connection holds one op and the others wait in the pool.
        /// </summary>
        [Fact]
        public async Task InFlightCapOfOne_WithHungHost_HoldsOneOpPerConnection()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(),
                options => options.Tuning.MaximumInFlightOperationsPerConnection = 1, mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            await WaitForFullPoolsAsync(harness, Node0);
            harness.Server.Hang(Node0);

            var gets = KeysOn(bucket, Node0).Take(4).Select(k => bucket.DefaultCollection().GetAsync(k)).ToList();
            await harness.WaitUntilAsync(() => BucketConnectionsOn(harness, Node0) is { Count: 2 } open && open.All(c => c.RepliesHeld == 1), Timeout,
                "Each node-0 bucket connection holding one Get");
            await harness.SettleAsync();

            Assert.Equal(2, harness.Server.ReceivedCount(Node0, OpCode.Get));
            Assert.Equal([1, 1], BucketConnectionsOn(harness, Node0).Select(c => c.RepliesHeld));

            harness.Server.Resume(Node0);
            foreach (var get in gets)
            {
                await Assert.ThrowsAsync<DocumentNotFoundException>(() => get.WaitAsync(Timeout));
            }
            Assert.Equal(4, harness.Server.ReceivedCount(Node0, OpCode.Get));
        }

        [Fact]
        public async Task SettleAsync_WithHeldReplyAndStalledHost_GoesQuiet()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            // A connection still in setup would have its next request held too, and the count below would pass 1.
            await WaitForFullPoolsAsync(harness, Node0);
            harness.Server.Hang(Node0);
            harness.Server.Stall(Node1);

            var held = bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node0));
            var unread = bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node1));
            await harness.WaitUntilAsync(() => harness.Server.Counters(Node0).RepliesHeld == 1, Timeout, "The Get reaching node-0");
            await harness.SettleAsync();

            Assert.False(held.IsCompleted);
            Assert.False(unread.IsCompleted);
            Assert.Equal(0, harness.Server.ReceivedCount(Node1, OpCode.Get));
        }

        /// <summary>
        /// The pools replace the closed connections on a stalled host, and each setup waits on its unread HELLO. A settle
        /// does not count these held setups, and they end once the host reads again.
        /// </summary>
        [Fact]
        public async Task SettleAsync_WithSetupsOnStalledHost_GoesQuietAndTracksThemUntilResume()
        {
            await using var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            await harness.OpenBucketAsync(BucketMap());
            await WaitForFullPoolsAsync(harness, Node0);
            harness.Server.Stall(Node0);

            harness.Server.Close(Node0);
            // The bucket pool opens one or both of its connections at once, as it sees the closes.
            await harness.WaitUntilAsync(() => harness.Setups.Count >= 2 && !harness.Setups.AnyRunning, Timeout,
                "The cluster and bucket pools each waiting on a setup to node-0");
            await harness.SettleAsync();
            Assert.True(harness.Setups.Count >= 2);
            Assert.Empty(harness.Setups.Running());

            harness.Server.Resume(Node0);
            await harness.WaitUntilAsync(() => harness.Setups.Count == 0, Timeout, "The setups on node-0 ending");
            await WaitForFullPoolsAsync(harness, Node0);
        }

        [Fact]
        public async Task DisposeAsync_WithHungAndStalledHosts_FinishesFast()
        {
            var harness = ConfigHarness.Create(GlobalMap(), mode: ConnectionMode.Real);
            var bucket = await harness.OpenBucketAsync(BucketMap());
            harness.Server.Hang(Node0);
            harness.Server.Stall(Node1);
            _ = bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node0));
            _ = bucket.DefaultCollection().GetAsync(KeyOn(bucket, Node1));
            // The bucket refresher fetches from node-0 too, or waits on node-1 first.
            harness.Server.PushBrief(Node1, 1, 11);
            await harness.WaitUntilAsync(() => harness.Server.Counters(Node0).RepliesHeld >= 1, Timeout, "A request reaching node-0");

            var elapsed = Stopwatch.StartNew();
            await harness.DisposeAsync();

            Assert.InRange(elapsed.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
            Assert.Empty(harness.Server.ConnectionsOn(Node0));
            Assert.Empty(harness.Server.ConnectionsOn(Node1));
        }

        /// <summary>
        /// A new cluster node on a hung host joins the context at once, and the apply does not wait for its connect. Its one
        /// connection gets the HELLO and no reply. A map without the node disposes it, which closes that connection, and no
        /// attempt follows.
        /// </summary>
        [Fact]
        public async Task NewGlobalNode_OnHungHost_JoinsAtOnceAndClosesItsConnectionWhenRemoved()
        {
            const string node3 = "node-3.example.com";
            // Out of reach of the test, so the HELLO does not time out.
            await using var harness = ConfigHarness.Create(GlobalMap(), options => options.KvTimeout = TimeSpan.FromMinutes(10),
                mode: ConnectionMode.Real);
            harness.Server.Hang(node3);

            harness.Publish(GlobalMap(11).Nodes(1));
            await harness.DrainAsync().WaitAsync(Timeout);

            var node = Assert.Single(harness.Context.Nodes, n => harness.Server.NodeAt(n.EndPoint) == node3);
            await harness.WaitUntilAsync(() => harness.Server.ReceivedCount(node3, OpCode.Helo) == 1, Timeout,
                $"The HELLO reaching {node3}");
            Assert.True(node.IsAwaitingFirstConnection);
            Assert.Equal(0, harness.Server.Counters(node3).RequestsAnswered);

            harness.Publish(GlobalMap(12));
            await harness.DrainAsync().WaitAsync(Timeout);
            await harness.WaitUntilAsync(() => harness.Server.Counters(node3).OpenConnections == 0, Timeout,
                $"The connection to {node3} closing");

            Assert.True(node.IsDead);
            Assert.DoesNotContain(harness.Nodes, n => n.Name == node3);
            var counters = harness.Server.Counters(node3);
            Assert.Equal(1, counters.ConnectionsClosed);
            Assert.Equal(1, harness.Server.ReceivedCount(node3, OpCode.Helo));
            Assert.Equal(0, counters.RequestsAnswered);
        }

        private static void OneConnection(ClusterOptions options, int inFlight)
        {
            options.NumKvConnections = 1;
            options.MaxKvConnections = 1;
            options.Tuning.MaximumInFlightOperationsPerConnection = inFlight;
        }

        /// <summary>
        /// Keys whose active copy is on the host. The padding makes each request longer.
        /// </summary>
        internal static IEnumerable<string> KeysOn(CouchbaseBucket bucket, string host, int padding = 0) =>
            Enumerable.Range(0, 10_000)
                .Select(i => $"key-{i}{new string('x', padding)}")
                .Where(k => bucket.KeyMapper!.MapKey(k).LocatePrimary()?.Host == host);

        internal static string KeyOn(CouchbaseBucket bucket, string host) => KeysOn(bucket, host).First();

        /// <summary>
        /// Waits until the cluster node on the host has its connection and the bucket node has both. A pool returns at its
        /// first connection and opens the second one after that.
        /// </summary>
        internal static Task WaitForFullPoolsAsync(ConfigHarness harness, string host) =>
            harness.WaitUntilAsync(() => harness.Server.Counters(host).OpenConnections == 3
                    && BucketConnectionsOn(harness, host).Count == 2, Timeout,
                $"Both pools on {host} having both connections");

        /// <summary>
        /// The open connections on the host that selected the bucket. The cluster node has connections there too.
        /// </summary>
        internal static List<FakeClusterServer.Session> BucketConnectionsOn(ConfigHarness harness, string host) =>
            harness.Server.ConnectionsOn(host).Where(c => c.Bucket == BucketName).ToList();

        /// <summary>
        /// The SDK scale controller with a short pass interval, so a test sees it add connections.
        /// </summary>
        private sealed class FastScaleControllerFactory(Redactor redactor, ILogger<DefaultConnectionPoolScaleController> logger)
            : IConnectionPoolScaleControllerFactory
        {
            public IConnectionPoolScaleController Create() =>
                new DefaultConnectionPoolScaleController(redactor, logger) { PollInterval = TimeSpan.FromMilliseconds(50) };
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
