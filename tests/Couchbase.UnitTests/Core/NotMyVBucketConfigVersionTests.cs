using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Compression.Snappier.Internal;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Converters;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Sharding;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Couchbase.UnitTests.Core
{
    /// <summary>
    /// Tests the drop of a not-my-vbucket config that is not newer than the config the bucket applied, before the full
    /// parse.
    /// </summary>
    [Collection("ClusterNode")]
    public class NotMyVBucketConfigVersionTests : ClusterNodeTestBase
    {
        private const string ConfigLocalhostPath = @"Documents\Configs\config-localhost.json";
        private const string OriginHost = "10.0.0.5";
        private const string BucketName = "default";
        private const int NotNewerEventId = 107;
        private const int UnreadableEventId = 106;

        private static readonly IOperationCompressor SnappyCompressor =
            new OperationCompressor(new SnappierCompression(), new ClusterOptions(),
                NullLogger<OperationCompressor>.Instance);

        public NotMyVBucketConfigVersionTests(ITestOutputHelper outputHelper) : base(outputHelper) { }

        [Fact]
        public void GetAppliedConfigVersion_OpenBucket_GivesTheVersionOfItsConfig()
        {
            using var context = CreateContextThatRecordsConfigs([]);
            using var bucket = OpenBucket(context, ParseConfig(context, 1, 10));

            Assert.Equal(new ConfigVersion(1, 10), context.GetAppliedConfigVersion(BucketName));
            Assert.Null(context.GetAppliedConfigVersion(null));
            Assert.Null(context.GetAppliedConfigVersion("other"));
        }

        [Fact]
        public void GetAppliedConfigVersion_BucketWithNoConfig_GivesNull()
        {
            using var context = CreateContextThatRecordsConfigs([]);
            using var bucket = OpenBucket(context, config: null);

            Assert.Null(context.GetAppliedConfigVersion(BucketName));
        }

        [Theory]
        [InlineData(false, 9ul)]
        [InlineData(false, 10ul)]
        [InlineData(true, 9ul)]
        [InlineData(true, 10ul)]
        public async Task NotMyVBucket_BodyThatIsNotNewer_PublishesNothingAndLogsAtTrace(bool snappy, ulong bodyRev)
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            using var bucket = OpenBucket(context, ParseConfig(context, 1, 10));
            var logger = LoggerWithEverythingEnabled();
            using var clusterNode = CreateClusterNode(context, PoolThatReplies(snappy, 1, bodyRev), host: OriginHost,
                logger: logger.Object);

            using var op = NewOp(BucketName);
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer,
                await clusterNode.SendAsync(op).WaitAsync(Deadline));

            Assert.Empty(published);
            VerifyLogged(logger, LogLevel.Trace, NotNewerEventId, Times.Once());
            VerifyLogged(logger, LogLevel.Debug, UnreadableEventId, Times.Never());
        }

        // The read stops once it has the name, rev and revEpoch. It does not see a broken tail, and it takes the first
        // of two rev properties where the full parse takes the last.
        [Theory]
        [InlineData("{\"rev\":9,\"revEpoch\":1,\"name\":\"default\",\"nodesExt\":[")]
        [InlineData("{\"rev\":9,\"revEpoch\":1,\"name\":\"default\",\"nodesExt\":[],\"rev\":11}")]
        public async Task NotMyVBucket_NotNewerVersionFirst_DropsTheBodyWithNoWarning(string json)
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            using var bucket = OpenBucket(context, ParseConfig(context, 1, 10));
            var logger = LoggerWithEverythingEnabled();
            using var clusterNode = CreateClusterNode(context,
                PoolThatReplies(DataType.Json, Encoding.UTF8.GetBytes(json)), host: OriginHost, logger: logger.Object);

            using var op = NewOp(BucketName);
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer,
                await clusterNode.SendAsync(op).WaitAsync(Deadline));

            Assert.Empty(published);
            VerifyLogged(logger, LogLevel.Trace, NotNewerEventId, Times.Once());
            VerifyLogged(logger, LogLevel.Debug, UnreadableEventId, Times.Never());
        }

        // The version read gives up at the first nested value, and the body goes to the full parse.
        [Fact]
        public async Task NotMyVBucket_NotNewerBodyWithTheVersionAtTheEnd_PublishesWhatTheFullParseGives()
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            using var bucket = OpenBucket(context, ParseConfig(context, 1, 10));
            var logger = LoggerWithEverythingEnabled();
            var json = JsonNode.Parse(ConfigJson(1, 9))!.AsObject();
            foreach (var name in new[] { "rev", "revEpoch", "name" })
            {
                var value = json[name]!.DeepClone();
                json.Remove(name);
                json[name] = value;
            }

            using var clusterNode = CreateClusterNode(context,
                PoolThatReplies(DataType.Json, Encoding.UTF8.GetBytes(json.ToJsonString())), host: OriginHost,
                logger: logger.Object);

            using var op = NewOp(BucketName);
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer,
                await clusterNode.SendAsync(op).WaitAsync(Deadline));

            Assert.Equal(new ConfigVersion(1, 9), Assert.Single(published).ConfigVersion);
            VerifyLogged(logger, LogLevel.Trace, NotNewerEventId, Times.Never());
        }

        [Fact]
        public async Task NotMyVBucket_BodyWithNoRev_PublishesWhatTheFullParseGives()
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            using var bucket = OpenBucket(context, ParseConfig(context, 1, 10));
            var json = JsonNode.Parse(ConfigJson(1, 9))!.AsObject();
            json.Remove("rev");
            using var clusterNode = CreateClusterNode(context,
                PoolThatReplies(DataType.Json, Encoding.UTF8.GetBytes(json.ToJsonString())), host: OriginHost);

            using var op = NewOp(BucketName);
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer,
                await clusterNode.SendAsync(op).WaitAsync(Deadline));

            Assert.Equal(new ConfigVersion(1, 0), Assert.Single(published).ConfigVersion);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NotMyVBucket_NewerBody_PublishesItOnce(bool snappy)
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            using var bucket = OpenBucket(context, ParseConfig(context, 1, 10));
            var logger = LoggerWithEverythingEnabled();
            using var clusterNode = CreateClusterNode(context, PoolThatReplies(snappy, 1, 11), host: OriginHost,
                logger: logger.Object);

            using var op = NewOp(BucketName);
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer,
                await clusterNode.SendAsync(op).WaitAsync(Deadline));

            var config = Assert.Single(published);
            Assert.Equal(new ConfigVersion(1, 11), config.ConfigVersion);
            Assert.Equal(OriginHost, Assert.Single(config.NodesExt).Hostname);
            VerifyLogged(logger, LogLevel.Trace, NotNewerEventId, Times.Never());
        }

        // With no applied version to compare to, an older body goes to the full parse and is published.
        [Theory]
        [InlineData(null)]
        [InlineData("other")]
        public async Task NotMyVBucket_OpOfNoBucketOrOfABucketThatIsNotOpen_PublishesTheOlderBody(string opBucketName)
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            using var bucket = OpenBucket(context, ParseConfig(context, 1, 10));
            using var clusterNode = CreateClusterNode(context, PoolThatReplies(false, 1, 9), host: OriginHost);

            using var op = NewOp(opBucketName);
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer,
                await clusterNode.SendAsync(op).WaitAsync(Deadline));

            Assert.Equal(new ConfigVersion(1, 9), Assert.Single(published).ConfigVersion);
        }

        [Theory]
        [InlineData("other")]
        [InlineData(null)]
        public async Task NotMyVBucket_OlderBodyThatNamesAnotherBucketOrNone_PublishesWhatTheFullParseGives(
            string bodyName)
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            using var bucket = OpenBucket(context, ParseConfig(context, 1, 10));
            var logger = LoggerWithEverythingEnabled();
            var json = JsonNode.Parse(ConfigJson(1, 9))!.AsObject();
            if (bodyName is null) json.Remove("name");
            else json["name"] = bodyName;
            using var clusterNode = CreateClusterNode(context,
                PoolThatReplies(DataType.Json, Encoding.UTF8.GetBytes(json.ToJsonString())), host: OriginHost,
                logger: logger.Object);

            using var op = NewOp(BucketName);
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer,
                await clusterNode.SendAsync(op).WaitAsync(Deadline));

            // The full parse throws for a config with no bucket name.
            if (bodyName is null)
            {
                Assert.Empty(published);
                VerifyLogged(logger, LogLevel.Debug, UnreadableEventId, Times.Once());
            }
            else
            {
                Assert.Equal(bodyName, Assert.Single(published).Name);
            }

            VerifyLogged(logger, LogLevel.Trace, NotNewerEventId, Times.Never());
        }

        [Fact]
        public async Task NotMyVBucket_BucketWithNoConfig_PublishesTheBody()
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            using var bucket = OpenBucket(context, config: null);
            using var clusterNode = CreateClusterNode(context, PoolThatReplies(false, 1, 9), host: OriginHost);

            using var op = NewOp(BucketName);
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer,
                await clusterNode.SendAsync(op).WaitAsync(Deadline));

            Assert.Equal(new ConfigVersion(1, 9), Assert.Single(published).ConfigVersion);
        }

        [Theory]
        [InlineData("{\"rev\":\"9\",\"revEpoch\":1,\"name\":\"default\",\"nodesExt\":[]}")]
        [InlineData("{\"rev\":9,\"name\":\"default\",\"nodesExt\":[")]
        [InlineData("not a config")]
        public async Task NotMyVBucket_UnreadableBodyAndAnAppliedVersion_LogsItOnce(string json)
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            using var bucket = OpenBucket(context, ParseConfig(context, 1, 10));
            var logger = LoggerWithEverythingEnabled();
            using var clusterNode = CreateClusterNode(context,
                PoolThatReplies(DataType.Json, Encoding.UTF8.GetBytes(json)), host: OriginHost, logger: logger.Object);

            using var op = NewOp(BucketName);
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer,
                await clusterNode.SendAsync(op).WaitAsync(Deadline));

            Assert.Empty(published);
            logger.Verify(
                l => l.Log(LogLevel.Debug, It.Is<EventId>(id => id.Id == UnreadableEventId),
                    It.IsAny<It.IsAnyType>(), It.Is<Exception>(e => e is JsonException),
                    It.IsAny<Func<It.IsAnyType, Exception, string>>()),
                Times.Once);
            VerifyLogged(logger, LogLevel.Trace, NotNewerEventId, Times.Never());
        }

        private static Get<object> NewOp(string bucketName) =>
            new() { Key = "key", BucketName = bucketName, OperationCompressor = SnappyCompressor };

        private static Mock<ILogger<ClusterNode>> LoggerWithEverythingEnabled()
        {
            var logger = new Mock<ILogger<ClusterNode>>();
            logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
            return logger;
        }

        private static void VerifyLogged(Mock<ILogger<ClusterNode>> logger, LogLevel level, int eventId, Times times) =>
            logger.Verify(
                l => l.Log(level, It.Is<EventId>(id => id.Id == eventId), It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception, string>>()),
                times);

        /// <summary>
        /// The localhost config at the given version, with cluster capabilities and cluster labels. The rev, revEpoch
        /// and name come first, as a server writes them.
        /// </summary>
        private static string ConfigJson(ulong revEpoch, ulong rev)
        {
            var source = JsonNode.Parse(ResourceHelper.ReadResource(ConfigLocalhostPath))!.AsObject();
            var config = new JsonObject { ["rev"] = rev, ["revEpoch"] = revEpoch, ["name"] = BucketName };
            foreach (var property in source.ToList())
            {
                if (property.Key is "rev" or "revEpoch" or "name") continue;
                source.Remove(property.Key);
                config[property.Key] = property.Value;
            }

            config["clusterName"] = "cluster";
            config["clusterUUID"] = "4b7a7b2dd1a6e2c3f2a8c2a5c4d3b1e0";
            config["clusterCapabilitiesVer"] = new JsonArray(1, 0);
            config["clusterCapabilities"] = new JsonObject
            {
                ["n1ql"] = new JsonArray("enhancedPreparedStatements")
            };
            return config.ToJsonString();
        }

        // The parse runs through the selector of the context, which then has picked the network of the config.
        private static BucketConfig ParseConfig(ClusterContext context, ulong revEpoch, ulong rev) =>
            ConfigParser.ParseBucketConfig(Encoding.UTF8.GetBytes(ConfigJson(revEpoch, rev)), DataType.Json,
                OriginHost, context.GlobalTranscoder, SnappyCompressor, NoopRequestSpan.Instance,
                context.NetworkSelector, context.ConfigReceiptLog,
                new ConfigSource(new HostEndpointWithPort(OriginHost, 11210), ConfigSourceKind.KvFetch))!;

        private static CouchbaseBucket OpenBucket(ClusterContext context, BucketConfig config)
        {
            var bucket = new CouchbaseBucket(BucketName, context, new Mock<IScopeFactory>().Object,
                new Mock<IRetryOrchestrator>().Object, new Mock<IVBucketKeyMapperFactory>().Object,
                new Mock<ILogger<CouchbaseBucket>>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance, new Mock<IOperationConfigurator>().Object, new BestEffortRetryStrategy(),
                config, context.ServiceProvider.GetRequiredService<IConfigRefresherFactory>());
            context.RegisterBucket(bucket);
            return bucket;
        }

        private static IConnectionPool PoolThatReplies(bool snappy, ulong revEpoch, ulong rev)
        {
            var json = Encoding.UTF8.GetBytes(ConfigJson(revEpoch, rev));
            if (!snappy)
            {
                return PoolThatReplies(DataType.Json, json);
            }

            using var compressed = new SnappierCompression().Compress(json);
            return PoolThatReplies(DataType.Json | DataType.Snappy, compressed.Memory.ToArray());
        }

        /// <summary>
        /// A pool that answers every op with not-my-vbucket and the given body.
        /// </summary>
        private static IConnectionPool PoolThatReplies(DataType dataType, byte[] body)
        {
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(ResponseFrame(op.Opaque, dataType, body));
                    return Task.CompletedTask;
                });
            return pool.Object;
        }

        private static SlicedMemoryOwner<byte> ResponseFrame(uint opaque, DataType dataType, byte[] body)
        {
            var frame = new byte[HeaderOffsets.HeaderLength + body.Length];
            frame[HeaderOffsets.Magic] = (byte)Magic.ClientResponse;
            frame[HeaderOffsets.Opcode] = (byte)OpCode.Get;
            frame[HeaderOffsets.Datatype] = (byte)dataType;
            ByteConverter.FromInt16((short)ResponseStatus.VBucketBelongsToAnotherServer,
                frame.AsSpan(HeaderOffsets.Status));
            ByteConverter.FromInt32(body.Length, frame.AsSpan(HeaderOffsets.BodyLength));
            ByteConverter.FromUInt32(opaque, frame.AsSpan(HeaderOffsets.Opaque));
            body.CopyTo(frame.AsSpan(HeaderOffsets.HeaderLength));
            return new SlicedMemoryOwner<byte>(new FakeMemoryOwner<byte>(frame));
        }
    }
}
