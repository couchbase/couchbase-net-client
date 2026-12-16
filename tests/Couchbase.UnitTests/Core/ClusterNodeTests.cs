using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Compression.Snappier.Internal;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Converters;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Test.Common.Utils;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Couchbase.UnitTests.Core
{
    [Collection("ClusterNode")]
    public class ClusterNodeTests : ClusterNodeTestBase
    {
        public ClusterNodeTests(ITestOutputHelper outputHelper) : base(outputHelper) { }

        private const string ConfigWithFfMapsPath = @"Documents\Configs\config-with-ffmaps.json";
        private const string ConfigLocalhostPath = @"Documents\Configs\config-localhost.json";
        private const string OriginHost = "10.0.0.5";
        private const string PrivateLinkPath = @"Documents\Configs\private-link.json";
        private const string PrivateLinkHost = "private-endpoint.ui0cn1dkh45zmrb.cloud.couchbase.com";

        /// <summary>
        /// A pool that answers a config fetch with success and the given body.
        /// </summary>
        private static IConnectionPool PoolThatServesConfig(byte[] body)
        {
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.TrySendImmediatelyAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(ResponseFrame(op.Opaque, ResponseStatus.Success, DataType.Json, body));
                    return Task.FromResult(true);
                });
            return pool.Object;
        }

        /// <summary>
        /// Makes the selector of <paramref name="context"/> pick the external network.
        /// </summary>
        private static void PickExternal(ClusterContext context) =>
            context.NetworkSelector.Select(ResourceHelper.ReadResource(PrivateLinkPath,
                InternalSerializationContext.Default.BucketConfig));

        private static void AssertOnPrivateLinkExternal(BucketConfig config)
        {
            Assert.Equal(NetworkResolution.External, config.NetworkResolution);
            Assert.Equal(new[] { $"{PrivateLinkHost}:11209", $"{PrivateLinkHost}:11210", $"{PrivateLinkHost}:11208" },
                config.VBucketServerMap.ServerList);
        }

        private static readonly IOperationCompressor SnappyCompressor =
            new OperationCompressor(new SnappierCompression(), new ClusterOptions(), NullLogger<OperationCompressor>.Instance);

        /// <summary>
        /// A pool that answers every op with not-my-vbucket and the given body.
        /// </summary>
        private static IConnectionPool PoolThatReplies(DataType dataType, byte[] body)
        {
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(ResponseFrame(op.Opaque,
                        ResponseStatus.VBucketBelongsToAnotherServer, dataType, body));
                    return Task.CompletedTask;
                });
            return pool.Object;
        }

        private static SlicedMemoryOwner<byte> ResponseFrame(uint opaque, ResponseStatus status, DataType dataType,
            byte[] body)
        {
            var frame = new byte[HeaderOffsets.HeaderLength + body.Length];
            frame[HeaderOffsets.Magic] = (byte)Magic.ClientResponse;
            frame[HeaderOffsets.Opcode] = (byte)OpCode.Get;
            frame[HeaderOffsets.Datatype] = (byte)dataType;
            ByteConverter.FromInt16((short)status, frame.AsSpan(HeaderOffsets.Status));
            ByteConverter.FromInt32(body.Length, frame.AsSpan(HeaderOffsets.BodyLength));
            ByteConverter.FromUInt32(opaque, frame.AsSpan(HeaderOffsets.Opaque));
            body.CopyTo(frame.AsSpan(HeaderOffsets.HeaderLength));
            return new SlicedMemoryOwner<byte>(new FakeMemoryOwner<byte>(frame));
        }

        [Fact]
        public void Test_GetHashCode()
        {
            var pool = new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy());

            var beerSample = new Mock<IBucket>();
                beerSample
                    .Setup(x => x.Name)
                    .Returns("beer-sample");

            var node1 = new ClusterNode(new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), pool, new CircuitBreaker(),
                new Mock<IOperationConfigurator>().Object)
            {
                Owner = beerSample.Object,
                EndPoint = new HostEndpointWithPort("127.0.0.1", 10210)
            };

            var travelSample = new Mock<IBucket>();
            travelSample
                .Setup(x => x.Name)
                .Returns("travel-sample");
            var node2 = new ClusterNode(new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), pool, new CircuitBreaker(),
                new Mock<IOperationConfigurator>().Object)
            {
                Owner = travelSample.Object,
                EndPoint = new HostEndpointWithPort("127.0.0.1", 10210)
            };

            Assert.NotEqual(node1.GetHashCode(), node2.GetHashCode());
        }

        [Fact]
        public async Task External_Cancellation_Is_Not_TimeoutException()
        {
            using var clusterNode = MockClusterNode("default");
            var op = new Get<object>();
            var cancelled = new CancellationToken(canceled: true);
            var cancellationTokenPair = new CancellationTokenPair(new CancellationTokenPairSource(externalToken: cancelled));
            await Assert.ThrowsAsync<OperationCanceledException>(() => clusterNode.SendAsync(op, cancellationTokenPair));
        }

        [Fact]
        public async Task Internal_Cancellation_Is_TimeoutException()
        {
            using var clusterNode = MockClusterNode("default");
            var op = new Get<object>();
            var cts = new CancellationTokenPairSource();
#if NET8_0_OR_GREATER
            await cts.CancelAsync();
#else
            cts.Cancel();
#endif

            var cancellationTokenPair = new CancellationTokenPair(cts);
            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => clusterNode.SendAsync(op, cancellationTokenPair));
        }

        /// <summary>
        /// The error map is fetched after HELO, so it is still null when HELO itself fails. The
        /// "not found in Error Map" warning claims a lookup that never happened, which sends anyone
        /// reading the log after a failed HELO looking at the error map instead of the handshake.
        /// </summary>
        [Fact]
        public async Task Failed_Hello_Does_Not_Blame_The_Error_Map()
        {
            var logger = new Mock<ILogger<ClusterNode>>();
            logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

            using var clusterNode = MockClusterNode("default", logger: logger.Object);

            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ConnectionId).Returns(1UL);
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(),
                    It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(
                        AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.InternalError));
                    return default;
                });

            await Assert.ThrowsAsync<ConnectException>(() =>
                clusterNode.ConnectionInitializer.InitializeConnectionAsync(connection.Object, null, default));

            logger.Verify(
                l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception, string>>()),
                Times.Never);
        }

        [Fact]
        public async Task NotMyVBucket_WithNoConfig_FetchesNothing()
        {
            // The op retries and the config comes from a push or a poll.
            using var context = CreateContextWithoutPolling();
            using var bucket = new CouchbaseBucket("default", context, new Mock<IScopeFactory>().Object,
                new Mock<IRetryOrchestrator>().Object, new Mock<IVBucketKeyMapperFactory>().Object,
                new Mock<ILogger<CouchbaseBucket>>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object, new BestEffortRetryStrategy(), new BucketConfig(),
                context.ServiceProvider.GetRequiredService<IConfigRefresherFactory>());
            var bucketNode = MockKvNode(owner: bucket, onFetch: () => { });
            bucket.Nodes.Add(bucketNode.Object);
            bucket.ConfigRefresher.Start();

            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.SendAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(
                        AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.VBucketBelongsToAnotherServer));
                    return Task.CompletedTask;
                });
            using var clusterNode = CreateClusterNode(context, pool.Object);
            clusterNode.Owner = bucket;

            using var op = new Get<object> { Key = "key" };
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer, await clusterNode.SendAsync(op));

            pool.Verify(p => p.TrySendImmediatelyAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()), Times.Never);
            bucketNode.Verify(x => x.GetBucketConfig(It.IsAny<ConfigVersion?>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task NotMyVBucket_WithASnappyConfigBody_PublishesTheConfig()
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigWithFfMapsPath));
            using var compressed = new SnappierCompression().Compress(json);
            using var clusterNode = CreateClusterNode(context,
                PoolThatReplies(DataType.Json | DataType.Snappy, compressed.Memory.ToArray()), host: OriginHost);

            using var op = new Get<object> { Key = "key", OperationCompressor = SnappyCompressor };
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer, await clusterNode.SendAsync(op));

            var config = Assert.Single(published);
            Assert.Equal("default", config.Name);
            Assert.Equal(ResourceHelper.ReadResource(ConfigWithFfMapsPath, InternalSerializationContext.Default.BucketConfig).Rev,
                config.Rev);
        }

        [Fact]
        public async Task NotMyVBucket_WithAHostPlaceholderInTheBody_PublishesTheConfigWithTheNodeHost()
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigLocalhostPath));
            using var clusterNode = CreateClusterNode(context, PoolThatReplies(DataType.Json, body), host: OriginHost);

            using var op = new Get<object> { Key = "key" };
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer, await clusterNode.SendAsync(op));

            var config = Assert.Single(published);
            Assert.Equal(OriginHost, config.NodesExt.Single().Hostname);
            Assert.Equal($"{OriginHost}:8091", config.Nodes.Single().Hostname);
            Assert.Equal(new[] { $"{OriginHost}:11210" }, config.VBucketServerMap.ServerList);
        }

        [Fact]
        public async Task NotMyVBucket_WithABodyThatIsNotJson_PublishesNothing()
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            using var clusterNode = CreateClusterNode(context,
                PoolThatReplies(DataType.Json, Encoding.UTF8.GetBytes("not a config")));

            using var op = new Get<object> { Key = "key" };
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer, await clusterNode.SendAsync(op));

            Assert.Empty(published);
        }

        [Fact]
        public async Task NotMyVBucket_WithASnappyBodyAndNoCompressor_PublishesNothing()
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            var json = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigWithFfMapsPath));
            using var compressed = new SnappierCompression().Compress(json);
            using var clusterNode = CreateClusterNode(context,
                PoolThatReplies(DataType.Json | DataType.Snappy, compressed.Memory.ToArray()));

            using var op = new Get<object> { Key = "key" };
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer, await clusterNode.SendAsync(op));

            Assert.Empty(published);
        }

        [Fact]
        public async Task NotMyVBucket_WithAnEmptyBody_PublishesNothing()
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            using var clusterNode = CreateClusterNode(context, PoolThatReplies(DataType.Json, []));

            using var op = new Get<object> { Key = "key" };
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer, await clusterNode.SendAsync(op));

            Assert.Empty(published);
        }

        // The config log gives the WARN with the body, so the node adds the op at DEBUG only.
        [Fact]
        public async Task NotMyVBucket_WithABodyThatHasNoNodesExt_PublishesNothingAndLogsTheReason()
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published);
            var logger = new Mock<ILogger<ClusterNode>>();
            logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
            var body = Encoding.UTF8.GetBytes("{\"rev\":2,\"name\":\"default\"}");
            using var clusterNode = CreateClusterNode(context, PoolThatReplies(DataType.Json, body),
                logger: logger.Object);

            using var op = new Get<object> { Key = "key" };
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer, await clusterNode.SendAsync(op));

            Assert.Empty(published);
            logger.Verify(
                l => l.Log(LogLevel.Debug, It.Is<EventId>(id => id.Id == 106), It.IsAny<It.IsAnyType>(),
                    It.Is<Exception>(e => e is JsonException && e.Message.Contains("nodesExt")),
                    It.IsAny<Func<It.IsAnyType, Exception, string>>()),
                Times.Once);
        }

        [Fact]
        public async Task NotMyVBucket_WithAConfigBody_PublishesItOnTheNetworkOfTheSelector()
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published,
                networkResolution: NetworkResolution.External);
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(PrivateLinkPath));
            using var clusterNode = CreateClusterNode(context, PoolThatReplies(DataType.Json, body), host: OriginHost);

            using var op = new Get<object> { Key = "key" };
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer, await clusterNode.SendAsync(op).WaitAsync(Deadline));

            AssertOnPrivateLinkExternal(Assert.Single(published));
        }

        // The selector picked external, and no node of the config in the body has an external address.
        [Fact]
        public async Task NotMyVBucket_WithAnIgnoredConfig_PublishesNothingAndThrowsNothing()
        {
            var published = new List<BucketConfig>();
            using var context = CreateContextThatRecordsConfigs(published,
                networkResolution: NetworkResolution.External);
            PickExternal(context);
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigWithFfMapsPath));
            using var clusterNode = CreateClusterNode(context, PoolThatReplies(DataType.Json, body), host: OriginHost);

            using var op = new Get<object> { Key = "key" };
            Assert.Equal(ResponseStatus.VBucketBelongsToAnotherServer, await clusterNode.SendAsync(op).WaitAsync(Deadline));

            Assert.Empty(published);
        }

        // NCBC-4459 (RFC 0087): each config is logged when it is parsed, with the node that sent it and how.
        [Fact]
        public async Task GetBucketConfig_LogsTheConfigWithTheNode()
        {
            var loggerFactory = new ListLoggerFactory();
            using var context = CreateContextThatRecordsConfigs(new List<BucketConfig>(), loggerFactory: loggerFactory);
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigWithFfMapsPath));
            using var clusterNode = CreateClusterNode(context, PoolThatServesConfig(body), host: OriginHost);

            await clusterNode.GetBucketConfig().WaitAsync(Deadline);

            Assert.StartsWith($"Saw config for bucket [default] for the first time, at revision ",
                Assert.Single(loggerFactory.MessagesOf(nameof(ConfigReceiptLog))));
            Assert.Contains($"from {OriginHost}:11210 (KV fetch): {{", loggerFactory.MessagesOf(nameof(ConfigReceiptLog))[0]);
        }

        [Fact]
        public async Task NotMyVBucket_LogsTheConfigWithTheNode()
        {
            var loggerFactory = new ListLoggerFactory();
            using var context = CreateContextThatRecordsConfigs(new List<BucketConfig>(), loggerFactory: loggerFactory);
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigWithFfMapsPath));
            using var clusterNode = CreateClusterNode(context, PoolThatReplies(DataType.Json, body), host: OriginHost);

            using var op = new Get<object> { Key = "key" };
            await clusterNode.SendAsync(op).WaitAsync(Deadline);

            Assert.Contains($"from {OriginHost}:11210 (not-my-vbucket): {{",
                Assert.Single(loggerFactory.MessagesOf(nameof(ConfigReceiptLog))));
        }

        // A DNS SRV rebootstrap can lead to another cluster with lower revisions, so its configs are logged as new.
        [Fact]
        public async Task GetClusterConfigAndPickNetwork_LogsTheConfigAsTheFirst()
        {
            var loggerFactory = new ListLoggerFactory();
            using var context = CreateContextThatRecordsConfigs(new List<BucketConfig>(), loggerFactory: loggerFactory);
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigWithFfMapsPath));
            using var clusterNode = CreateClusterNode(context, PoolThatServesConfig(body), host: OriginHost);
            await clusterNode.GetClusterConfig().WaitAsync(Deadline);

            await clusterNode.GetClusterConfigAndPickNetwork(CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal(2, loggerFactory.MessagesOf(nameof(ConfigReceiptLog))
                .Count(m => m.StartsWith("Saw cluster-level config for the first time")));
        }

        // The log forgets the old cluster when the new config is parsed, and not when the fetch is sent. A late config
        // of the old cluster with a higher revision, received while the fetch is out, must not make the new cluster's
        // config look older.
        [Fact]
        public async Task GetClusterConfigAndPickNetwork_LateConfigOfTheOldCluster_NewConfigIsStillTheFirst()
        {
            var loggerFactory = new ListLoggerFactory();
            using var context = CreateContextThatRecordsConfigs(new List<BucketConfig>(), loggerFactory: loggerFactory);
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigWithFfMapsPath));
            var late = System.Text.Json.Nodes.JsonNode.Parse(body)!;
            late["rev"] = late["rev"]!.GetValue<ulong>() + 1000;
            var lateJson = late.ToJsonString();
            var lateConfig = System.Text.Json.JsonSerializer.Deserialize(lateJson,
                InternalSerializationContext.Default.ClusterConfig)!;

            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.TrySendImmediatelyAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken _) =>
                {
                    context.ConfigReceiptLog.Received(lateConfig, Encoding.UTF8.GetBytes(lateJson),
                        new ConfigSource(new HostEndpointWithPort("10.0.0.99", 11210), ConfigSourceKind.KvFetch));
                    op.HandleOperationCompleted(ResponseFrame(op.Opaque, ResponseStatus.Success, DataType.Json, body));
                    return Task.FromResult(true);
                });
            using var clusterNode = CreateClusterNode(context, pool.Object, host: OriginHost);

            await clusterNode.GetClusterConfigAndPickNetwork(CancellationToken.None).WaitAsync(Deadline);

            var messages = loggerFactory.MessagesOf(nameof(ConfigReceiptLog));
            Assert.Equal(2, messages.Count);
            Assert.StartsWith("Saw cluster-level config for the first time", messages[1]);
            Assert.Contains("(KV fetch)", messages[1]);
        }

        [Fact]
        public async Task GetBucketConfig_GivesTheConfigOnTheNetworkOfTheSelector()
        {
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(PrivateLinkPath));
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.NetworkResolution = NetworkResolution.External;
            using var context = new ClusterContext(null, options);
            using var clusterNode = CreateClusterNode(context, PoolThatServesConfig(body), host: OriginHost);

            var config = await clusterNode.GetBucketConfig().WaitAsync(Deadline);

            AssertOnPrivateLinkExternal(config);
            Assert.Equal(NetworkResolution.External, context.NetworkSelector.Selected);
        }

        [Fact]
        public async Task GetClusterConfig_WithAnIgnoredConfig_GivesNull()
        {
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigWithFfMapsPath));
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.NetworkResolution = NetworkResolution.External;
            using var context = new ClusterContext(null, options);
            PickExternal(context);
            using var clusterNode = CreateClusterNode(context, PoolThatServesConfig(body), host: OriginHost);

            Assert.Null(await clusterNode.GetClusterConfig().WaitAsync(Deadline));
        }

        // The same config that a normal fetch ignores. The fetch of a DNS SRV rebootstrap picks the network again on it,
        // and as no node has the asked network, it maps the config on the default addresses and stores no pick.
        [Fact]
        public async Task GetClusterConfigAndPickNetwork_PicksTheNetworkAgainOnTheFetchedConfig()
        {
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigWithFfMapsPath));
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.NetworkResolution = NetworkResolution.External;
            using var context = new ClusterContext(null, options);
            PickExternal(context);
            using var clusterNode = CreateClusterNode(context, PoolThatServesConfig(body), host: OriginHost);

            var config = await clusterNode.GetClusterConfigAndPickNetwork(CancellationToken.None).WaitAsync(Deadline);

            Assert.NotNull(config);
            Assert.Equal(NetworkResolution.Default, config.NetworkResolution);
            Assert.Null(context.NetworkSelector.Selected);
        }

        [Fact]
        public async Task GetBucketConfig_WithAHostPlaceholderInTheBody_GivesTheConfigWithTheNodeHost()
        {
            var body = Encoding.UTF8.GetBytes(ResourceHelper.ReadResource(ConfigLocalhostPath));
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.TrySendImmediatelyAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(ResponseFrame(op.Opaque, ResponseStatus.Success, DataType.Json, body));
                    return Task.FromResult(true);
                });
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            using var clusterNode = CreateClusterNode(context, pool.Object, host: OriginHost);

            var config = await clusterNode.GetBucketConfig().WaitAsync(Deadline);

            Assert.Equal(OriginHost, config.NodesExt.Single().Hostname);
            Assert.Equal($"{OriginHost}:8091", config.Nodes.Single().Hostname);
            Assert.Equal(new[] { $"{OriginHost}:11210" }, config.VBucketServerMap.ServerList);
        }

        [Fact]
        public async Task GetBucketConfig_PushConfigOffAndKnownVersionGranted_SendsTheVersionTheClientHas()
        {
            byte[] request = null;
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.TrySendImmediatelyAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken _) =>
                {
                    var configOp = Assert.IsType<BucketConfigOperation>(op);
                    using var builder = new OperationBuilder();
                    builder.AdvanceToSegment(OperationSegment.Extras);
                    configOp.WriteExtras(builder);
                    builder.AdvanceToSegment(OperationSegment.Key);
                    builder.AdvanceToSegment(OperationSegment.Body);
                    builder.WriteHeader(configOp.CreateHeader(DataType.None));
                    request = builder.GetBuffer().ToArray();

                    // The server has nothing newer than the version the client sent.
                    op.HandleOperationCompleted(ResponseFrame(op.Opaque, ResponseStatus.Success, DataType.Json, []));
                    return Task.FromResult(true);
                });
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.Experiments.EnablePushConfig = false;
            using var context = new ClusterContext(null, options);
            using var clusterNode = CreateClusterNode(context, pool.Object);
            ((IKvHandshakeNode)clusterNode).SetServerFeatures(
                new ServerFeatureSet([ServerFeatures.GetClusterConfigWithKnownVersion]));

            var config = await clusterNode.GetBucketConfig(new ConfigVersion(0x42, 0x0102030405060708)).WaitAsync(Deadline);

            Assert.Null(config);
            Assert.NotNull(request);
            Assert.Equal(16, request[HeaderOffsets.ExtrasLength]);
            Assert.Equal(0x42UL, ByteConverter.ToUInt64(request.AsSpan(HeaderOffsets.HeaderLength), useNbo: true));
            Assert.Equal(0x0102030405060708UL, ByteConverter.ToUInt64(request.AsSpan(HeaderOffsets.HeaderLength + 8), useNbo: true));
        }

        [Fact]
        public async Task GetClusterConfig_WithAFailedStatus_Throws()
        {
            // A null config means the server has nothing newer, so a failure must not return one.
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.TrySendImmediatelyAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .Returns((IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(AsyncState.BuildErrorResponse(op.Opaque, ResponseStatus.TemporaryFailure));
                    return Task.FromResult(true);
                });
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            using var clusterNode = CreateClusterNode(context, pool.Object);

            await Assert.ThrowsAsync<TemporaryFailureException>(() => clusterNode.GetClusterConfig());
        }

        [Fact]
        public async Task GetBucketConfig_WithATimeout_TimesOutAfterItAndNotAfterKvTimeout()
        {
            // The node never replies.
            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.TrySendImmediatelyAsync(It.IsAny<IOperation>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.KvTimeout = TimeSpan.FromHours(1);
            using var context = new ClusterContext(null, options);
            using var clusterNode = CreateClusterNode(context, pool.Object);

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() =>
                clusterNode.GetBucketConfig(timeout: TimeSpan.FromMilliseconds(50)).WaitAsync(Deadline));
        }

        [Fact]
        public async Task CreateAndConnectAsync_FirstConnectFails_DisposesTheNodeAndThrowsTheSameException()
        {
            // Arrange

            using var context = new ClusterContext(new CancellationTokenSource(),
                new ClusterOptions().WithPasswordAuthentication("username", "password"));
            var error = new AuthenticationFailureException("Bad credentials.");

            var pool = new Mock<IConnectionPool>();
            pool.Setup(p => p.InitializeAsync(It.IsAny<CancellationToken>())).Returns(Task.FromException(error));
            var connectionPoolFactory = new Mock<IConnectionPoolFactory>();
            connectionPoolFactory.Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>())).Returns(pool.Object);

            var loggerFactory = new TestOutputLoggerFactory(outputHelper);
            var factory = new ClusterNodeFactory(context, connectionPoolFactory.Object,
                new Logger<ClusterNode>(loggerFactory),
                new Logger<KvConnectionInitializer>(loggerFactory),
                new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                new Mock<ISaslMechanismFactory>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance, new Mock<IOperationConfigurator>().Object);

            // Act

            var thrown = await Assert.ThrowsAsync<AuthenticationFailureException>(
                () => factory.CreateAndConnectAsync(new HostEndpointWithPort("localhost", 11210)).WaitAsync(Deadline));

            // Assert

            Assert.Same(error, thrown);
            pool.Verify(p => p.Dispose(It.IsAny<KvConnectionEnding>()), Times.Once);
        }

        // NCBC-4454. RFC 0087: the reason the node closes its KV connections reaches the pool, and a plain dispose is
        // a close by the SDK.
        [Fact]
        public void Dispose_GivesThePoolTheReason()
        {
            var removedPool = new Mock<IConnectionPool>();
            var plainPool = new Mock<IConnectionPool>();
            var removed = MockClusterNode("default", mockConnectionPool: removedPool);
            var plain = MockClusterNode("default", mockConnectionPool: plainPool);
            var reason = KvConnectionEnding.NodeRemoved(new ConfigVersion(1, 4581));

            removed.Dispose(reason);
            removed.Dispose();
            plain.Dispose();

            removedPool.Verify(p => p.Dispose(reason), Times.Once);
            removedPool.Verify(p => p.Dispose(It.IsAny<KvConnectionEnding>()), Times.Once);
            plainPool.Verify(p => p.Dispose(KvConnectionEnding.ClosedBySdk), Times.Once);
        }

        [Fact]
        public void BucketNode_HasItsBucketNameBeforeThePoolIsCreated()
        {
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            string nameAtPoolCreation = "not read";
            var connectionPoolFactory = new Mock<IConnectionPoolFactory>();
            connectionPoolFactory
                .Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>()))
                .Callback((IConnectionInitializer _, string bucketName) => nameAtPoolCreation = bucketName)
                .Returns(new Mock<IConnectionPool>().Object);

            using var node = CreateClusterNode(context, connectionPoolFactory.Object, "travel-sample");

            Assert.Equal("travel-sample", nameAtPoolCreation);
            Assert.Equal("travel-sample", node.BucketName);
        }

        [Fact]
        public void ClusterNode_HasNoBucketNameWhenThePoolIsCreated()
        {
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            string nameAtPoolCreation = "not read";
            var connectionPoolFactory = new Mock<IConnectionPoolFactory>();
            connectionPoolFactory
                .Setup(m => m.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>()))
                .Callback((IConnectionInitializer _, string bucketName) => nameAtPoolCreation = bucketName)
                .Returns(new Mock<IConnectionPool>().Object);

            using var node = CreateClusterNode(context, connectionPoolFactory.Object);

            Assert.Null(nameAtPoolCreation);
        }

        [Fact]
        public void ToString_NodeWithNoBucket_IsTheEndPoint_AndANodeOfBucketClusterCarriesTheName()
        {
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            using var clusterNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object);
            using var bucketNode = CreateClusterNode(context, new Mock<IConnectionPool>().Object, "CLUSTER");

            Assert.Null(clusterNode.BucketName);
            Assert.Equal(clusterNode.EndPoint.ToString(), clusterNode.ToString());
            Assert.Equal($"{bucketNode.EndPoint}-CLUSTER", bucketNode.ToString());
        }

        [Fact]
        public void BucketNode_OwnerOfAnotherBucket_IsRejected()
        {
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            using var node = CreateClusterNode(context, new Mock<IConnectionPool>().Object, "travel-sample");
            var other = new Mock<IBucket>();
            other.SetupGet(x => x.Name).Returns("beer-sample");

            Assert.Throws<ArgumentException>(() => node.Owner = other.Object);

            Assert.Null(node.Owner);
            Assert.Equal("travel-sample", node.BucketName);
        }

        [Fact]
        public void BucketNode_OwnerOfItsBucket_IsSet()
        {
            using var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password"));
            using var node = CreateClusterNode(context, new Mock<IConnectionPool>().Object, "travel-sample");
            var bucket = new Mock<IBucket>();
            bucket.SetupGet(x => x.Name).Returns("travel-sample");

            node.Owner = bucket.Object;

            Assert.Same(bucket.Object, node.Owner);
        }
    }
}
