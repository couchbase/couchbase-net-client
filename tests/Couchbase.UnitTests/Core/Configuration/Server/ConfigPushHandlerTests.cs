#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.Configuration;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Sharding;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Couchbase.UnitTests.Core.Configuration.Server
{
    [Collection("ClusterNode")]
    public class ConfigPushHandlerTests : ClusterNodeTestBase
    {
        private const string BucketName = "travel-sample";

        public ConfigPushHandlerTests(ITestOutputHelper outputHelper) : base(outputHelper) { }

        [Fact]
        public void ClusterPush_OnANodeABucketOwns_WakesTheClusterRefresherAndNotTheBucketRefresher()
        {
            using var context = CreateContext();
            var bucket = CreateBucket(context);
            using var bucketNode = CreateOwnedNode(context, bucket);
            AssertNothingWoken(context, bucket);

            bucketNode.HandleServerRequest(Push(key: "", Extras(1, 1102)));

            Assert.True(context.GlobalConfigRefresher.HasPendingWakeUp);
            Assert.False(bucket.ConfigRefresher.HasPendingWakeUp);
        }

        [Fact]
        public void BucketPush_WithTheNameOfTheBucket_WakesTheBucketRefresher()
        {
            using var context = CreateContext();
            var bucket = CreateBucket(context);
            using var bucketNode = CreateOwnedNode(context, bucket);
            AssertNothingWoken(context, bucket);

            bucketNode.HandleServerRequest(Push(key: BucketName, Extras(1, 1102)));

            Assert.True(bucket.ConfigRefresher.HasPendingWakeUp);
            Assert.False(context.GlobalConfigRefresher.HasPendingWakeUp);
        }

        [Fact]
        public void BucketPush_ForAnotherBucket_WakesNothing()
        {
            using var context = CreateContext();
            var bucket = CreateBucket(context);
            using var bucketNode = CreateOwnedNode(context, bucket);

            bucketNode.HandleServerRequest(Push(key: "beer-sample", Extras(1, 1102)));

            AssertNothingWoken(context, bucket);
        }

        [Fact]
        public void ClusterPush_OnABucketSeedNodeNoBucketOwnsYet_WakesTheClusterRefresher()
        {
            using var context = CreateContext();
            using var seedNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object, BucketName);

            seedNode.HandleServerRequest(Push(key: "", Extras(1, 1102)));

            Assert.True(context.GlobalConfigRefresher.HasPendingWakeUp);
        }

        [Fact]
        public void BucketPush_OnABucketSeedNodeNoBucketOwnsYet_WakesNothing()
        {
            using var context = CreateContext();
            using var seedNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object, BucketName);

            seedNode.HandleServerRequest(Push(key: BucketName, Extras(1, 1102)));

            Assert.False(context.GlobalConfigRefresher.HasPendingWakeUp);
        }

        [Fact]
        public void ClusterPush_OnANodeNoBucketOwns_WakesTheClusterRefresher()
        {
            using var context = CreateContext();
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object);

            clusterNode.HandleServerRequest(Push(key: "", Extras(1, 1102)));

            Assert.True(context.GlobalConfigRefresher.HasPendingWakeUp);
        }

        [Fact]
        public async Task ClusterPush_DeliveredByManyBucketConnections_GivesOneFetchChase()
        {
            // Arrange

            var clock = new SteppableClock();
            using var context = CreateContext(clock);
            var fetches = new AsyncCounter();
            context.Topology.AddNode(MockKvNode(owner: null, onFetch: fetches.Increment).Object);
            var bucket = CreateBucket(context);
            var bucketNodes = Enumerable.Range(0, 5).Select(_ => CreateOwnedNode(context, bucket)).ToList();
            context.GlobalConfigRefresher.Start();

            // Act

            // Every connection of the bucket gets the same cluster push.
            foreach (var node in bucketNodes)
            {
                node.HandleServerRequest(Push(key: "", Extras(1, 1102)));
            }

            // Assert

            // The fake node has no newer config, so the first pass ends in the first retry delay.
            await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
            Assert.Equal(1, fetches.Count);
            Assert.False(bucket.ConfigRefresher.HasPendingWakeUp);
            bucketNodes.ForEach(node => node.Dispose());
        }

        [Fact]
        public void ServerRequest_WithAnotherOpcode_WakesNoRefresher()
        {
            using var context = CreateContext();
            var bucket = CreateBucket(context);
            using var bucketNode = CreateOwnedNode(context, bucket);
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object);

            clusterNode.HandleServerRequest(Push(key: "", Extras(1, 1102), opcode: 0x02));
            bucketNode.HandleServerRequest(Push(key: BucketName, Extras(1, 1102), opcode: 0x02));

            AssertNothingWoken(context, bucket);
        }

        [Fact]
        public async Task PushWithABody_AsksForARefreshOfItsVersionAndPublishesNothingFromTheBody()
        {
            // Arrange

            var clock = new SteppableClock();
            var published = new List<ConfigBase>();
            using var context = CreateContext(clock, published);
            var fetches = new AsyncCounter();
            context.Topology.AddNode(MockKvNode(owner: null, onFetch: fetches.Increment).Object);
            context.GlobalConfigRefresher.Start();
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object);
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(@"Documents\Configs\config-localhost.json"));

            // Act

            clusterNode.HandleServerRequest(Push(key: "", Extras(1, 59), DataType.Json, body));

            // Assert

            // A retry delay means the refresher chases the announced version.
            await clock.WaitForSleepAsync(ConfigRefresher.InitialNullConfigRetryDelay).WaitAsync(Deadline);
            Assert.Equal(1, fetches.Count);
            Assert.Empty(published);
        }

        [Fact]
        public async Task Push_With4ByteExtras_FetchesThatRevision()
        {
            // Arrange

            var clock = new SteppableClock();
            var published = new List<ConfigBase>();
            using var context = CreateContext(clock, published);
            var node = MockKvNode(owner: null, onFetch: () => { });
            node.Setup(x => x.GetClusterConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ClusterConfig(epoch: 0, rev: 7));
            context.Topology.AddNode(node.Object);
            context.GlobalConfigRefresher.Start();
            await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object);

            // Act

            clusterNode.HandleServerRequest(Push(key: "", Extras4(7)));

            // Assert

            // The fetched 0/7 meets the announced version, so the loop sleeps with no retry.
            await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
            Assert.Equal(new ConfigVersion(0, 7), Assert.Single(published).ConfigVersion);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(8)]
        public async Task Push_WithNoVersionInTheExtras_RunsOnePassWithNoRetry(int extrasLength)
        {
            // Arrange

            var clock = new SteppableClock();
            using var context = CreateContext(clock);
            var fetches = new AsyncCounter();
            context.Topology.AddNode(MockKvNode(owner: null, onFetch: fetches.Increment).Object);
            context.GlobalConfigRefresher.Start();
            await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object);

            // Act

            clusterNode.HandleServerRequest(Push(key: "", new byte[extrasLength]));

            // Assert

            // A retry would sleep for the retry delay instead.
            await fetches.WaitForAsync(1).WaitAsync(Deadline);
            await clock.WaitForSleepAsync(ConfigRefresher.MaxSleep).WaitAsync(Deadline);
            Assert.Equal(1, fetches.Count);
        }

        [Fact]
        public void ClusterPush_RecordsOneOperationMetricWithTheTagsOfAPush()
        {
            // The meters are shared by every test, so only the records of this thread for a push count.
            var threadId = Environment.CurrentManagedThreadId;
            var records = new List<(string Meter, string Instrument, Dictionary<string, object?> Tags)>();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name is "CouchbaseNetClient" or "CouchbaseNetClient.Modern")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
            {
                var tagMap = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
                if (Environment.CurrentManagedThreadId == threadId
                    && tagMap.Any(t => t.Key is "db.operation" or "db.operation.name"
                        && Equals(t.Value, "ClusterMapChangeNotification")))
                {
                    records.Add((instrument.Meter.Name, instrument.Name, tagMap));
                }
            }
            listener.SetMeasurementEventCallback<long>(Record);
            listener.SetMeasurementEventCallback<double>(Record);
            listener.Start();

            using var context = CreateContext();
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object);

            clusterNode.HandleServerRequest(Push(key: "", Extras(1, 1102)));

            var legacyTags = new Dictionary<string, object?>
            {
                ["db.couchbase.service"] = "kv",
                ["db.operation"] = "ClusterMapChangeNotification",
                ["db.name"] = null,
                ["db.couchbase.scope"] = null,
                ["db.couchbase.collection"] = null,
                ["outcome"] = "Success",
            };
            var modernTags = new Dictionary<string, object?>
            {
                ["db.system.name"] = "couchbase",
                ["couchbase.service"] = "kv",
                ["db.operation.name"] = "ClusterMapChangeNotification",
                ["db.namespace"] = null,
                ["couchbase.scope.name"] = null,
                ["couchbase.collection.name"] = null,
                ["error.type"] = "Success",
            };
            Assert.Collection(records.OrderBy(r => r.Meter).ThenBy(r => r.Instrument),
                r => AssertRecord(r, "CouchbaseNetClient", "db.couchbase.operations", legacyTags),
                r => AssertRecord(r, "CouchbaseNetClient", "db.couchbase.operations.count", legacyTags),
                r => AssertRecord(r, "CouchbaseNetClient.Modern", "db.client.operation.duration", modernTags));
        }

        private static void AssertRecord((string Meter, string Instrument, Dictionary<string, object?> Tags) record,
            string meter, string instrument, Dictionary<string, object?> tags)
        {
            Assert.Equal(meter, record.Meter);
            Assert.Equal(instrument, record.Instrument);
            Assert.Equal(tags.OrderBy(t => t.Key), record.Tags.OrderBy(t => t.Key));
        }

        private static void AssertNothingWoken(ClusterContext context, CouchbaseBucket bucket)
        {
            Assert.False(context.GlobalConfigRefresher.HasPendingWakeUp);
            Assert.False(bucket.ConfigRefresher.HasPendingWakeUp);
        }

        /// <summary>
        /// A context with no polling that records each config it publishes.
        /// </summary>
        private static ClusterContext CreateContext(TimeProvider? clock = null, List<ConfigBase>? published = null)
        {
            var configHandler = new Mock<IConfigHandler>();
            configHandler.Setup(x => x.PublishClusterConfig(It.IsAny<ClusterConfig>()))
                .Callback<ClusterConfig>(config => published?.Add(config));
            configHandler.Setup(x => x.PublishBucketConfig(It.IsAny<BucketConfig>()))
                .Callback<BucketConfig>(config => published?.Add(config));
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.EnableConfigPolling = false;
            options.AddClusterService(configHandler.Object);
            if (clock is not null)
            {
                options.AddClusterService(clock);
            }

            return new ClusterContext(null, options);
        }

        /// <summary>
        /// A Couchbase bucket with its own refresher, which is not started.
        /// </summary>
        private static CouchbaseBucket CreateBucket(ClusterContext context) =>
            new(BucketName, context,
                new Mock<IScopeFactory>().Object,
                new Mock<IRetryOrchestrator>().Object,
                new Mock<IVBucketKeyMapperFactory>().Object,
                context.ServiceProvider.GetRequiredService<ILogger<CouchbaseBucket>>(),
                new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                Config(epoch: 1, rev: 1),
                context.ServiceProvider.GetRequiredService<IConfigRefresherFactory>());

        private ClusterNode CreateOwnedNode(ClusterContext context, CouchbaseBucket bucket)
        {
            var node = CreateClusterNode(context, new Mock<IConnectionPool>().Object, BucketName);
            node.Owner = bucket;
            return node;
        }

        private static ClusterConfig ClusterConfig(ulong epoch, ulong rev)
        {
            var config = new ClusterConfig { RevEpoch = epoch, Rev = rev };
            config.OnDeserialized();
            return config;
        }

        private static BucketConfig Config(ulong epoch, ulong rev)
        {
            var config = new BucketConfig { Name = BucketName, RevEpoch = epoch, Rev = rev };
            config.OnDeserialized();
            return config;
        }

        private static byte[] Extras(long epoch, long revision)
        {
            var extras = new byte[16];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(extras, epoch);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(extras.AsSpan(8), revision);
            return extras;
        }

        private static byte[] Extras4(int revision)
        {
            var extras = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(extras, revision);
            return extras;
        }

        /// <summary>
        /// A request the server sends on a KV connection, by default a brief clustermap change notification.
        /// </summary>
        internal static byte[] Push(string key, byte[] extras, DataType dataType = DataType.None,
            byte[]? body = null, byte opcode = ClusterMapChangeNotificationFrame.WireOpCode)
        {
            var keyBytes = Encoding.UTF8.GetBytes(key);
            body ??= [];
            var frame = new byte[HeaderOffsets.HeaderLength + extras.Length + keyBytes.Length + body.Length];
            frame[HeaderOffsets.Magic] = (byte)Magic.ServerRequest;
            frame[HeaderOffsets.Opcode] = opcode;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(HeaderOffsets.KeyLength),
                (ushort)keyBytes.Length);
            frame[HeaderOffsets.ExtrasLength] = (byte)extras.Length;
            frame[HeaderOffsets.Datatype] = (byte)dataType;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(HeaderOffsets.BodyLength),
                (uint)(extras.Length + keyBytes.Length + body.Length));
            extras.CopyTo(frame, HeaderOffsets.HeaderLength);
            keyBytes.CopyTo(frame, HeaderOffsets.HeaderLength + extras.Length);
            body.CopyTo(frame, HeaderOffsets.HeaderLength + extras.Length + keyBytes.Length);
            return frame;
        }
    }
}
