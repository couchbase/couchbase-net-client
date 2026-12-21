using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.KeyValue;
using Couchbase.Management.Buckets;
using Couchbase.Management.Collections;
using Couchbase.Management.Views;
using Couchbase.Views;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using Xunit.Abstractions;
#pragma warning disable CS0672 // Member overrides obsolete member
#pragma warning disable CS0618 // Type or member is obsolete

namespace Couchbase.UnitTests.Core.Configuration
{
    public class ConfigHandlerTests
    {
        private readonly ITestOutputHelper _output;

        public ConfigHandlerTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void Publish_GreaterRevisionExcepted()
        {
            //arrange

            var mutex = new SemaphoreSlim(0, 1);
            var bucket = new FakeBucket(_output, mutex);

            var httpStreamingConfigListenerFactory = CreateHttpStreamingConfigListenerFactoryMock(bucket, out ClusterContext context);
            using var handler = new ConfigHandler(context, httpStreamingConfigListenerFactory.Object,
                new Mock<ILogger<ConfigHandler>>().Object);

            handler.Start();
            handler.Subscribe(bucket);

            var config1 = new BucketConfig
            {
                Name = "default",
                Rev = 1
            };

            var config2 = new BucketConfig
            {
                Name = "default",
                Rev = 2
            };

            //act
            handler.PublishBucketConfig(config1);

            mutex.Wait();

            handler.PublishBucketConfig(config2);

            mutex.Wait();

            //assert
            Assert.Equal(config2.Rev, bucket.LatestConfig.Rev);
        }

        private Mock<IHttpStreamingConfigListenerFactory> CreateHttpStreamingConfigListenerFactoryMock(IConfigUpdateEventSink bucket, out ClusterContext context)
        {
            var clusterOptions = new ClusterOptions().WithPasswordAuthentication("username", "password");
            context = new ClusterContext(new CancellationTokenSource(), clusterOptions);
            var httpStreamingConfigListenerFactory = new Mock<IHttpStreamingConfigListenerFactory>();
            var httpClientFactory = new CouchbaseHttpClientFactory(context, new Mock<ILogger<CouchbaseHttpClientFactory>>().Object, new Redactor(RedactionLevel.None), new Mock<ICertificateValidationCallbackFactory>().Object);
            var configHandler = new Mock<IConfigHandler>();
            var logger = new Mock<ILogger<HttpStreamingConfigListener>>();
            var htpStreamingConfigListener = new HttpStreamingConfigListener(bucket, clusterOptions, httpClientFactory, configHandler.Object, context.NetworkSelector, logger.Object, context.ConfigReceiptLog);
            httpStreamingConfigListenerFactory.Setup(x => x.Create(It.IsAny<IConfigUpdateEventSink>(), It.IsAny<IConfigHandler>())).Returns(htpStreamingConfigListener);

            return httpStreamingConfigListenerFactory;
        }

        [Fact]
        public void Can_Subscribe()
        {
            //arrange

            var mutex = new SemaphoreSlim(0, 1);
            var bucket = new FakeBucket(_output, mutex);

            var httpStreamingConfigListenerFactory = CreateHttpStreamingConfigListenerFactoryMock(bucket, out ClusterContext context);
            using var handler = new ConfigHandler(context, httpStreamingConfigListenerFactory.Object,
                new Mock<ILogger<ConfigHandler>>().Object);

            handler.Start();
            handler.Subscribe(bucket);

            var config = new BucketConfig
            {
                Name = "default",
                Rev = 1
            };

            //act
            handler.PublishBucketConfig(config);
            mutex.Wait();

            //assert
            Assert.Equal(1u, bucket.LatestConfig.Rev);
        }

        [Fact]
        public void Publish_LesserRevisionIgnored()
        {
            //arrange
            var mutex = new SemaphoreSlim(0, 1);
            var bucket = new FakeBucket(_output, mutex);

            var httpStreamingConfigListenerFactory = CreateHttpStreamingConfigListenerFactoryMock(bucket, out ClusterContext context);
            using var handler = new ConfigHandler(context, httpStreamingConfigListenerFactory.Object,
                new Mock<ILogger<ConfigHandler>>().Object);

            handler.Start();
            handler.Subscribe(bucket);

            //act
            var config1 = new BucketConfig
            {
                Name = "default",
                Rev = 5
            };

            var config2 = new BucketConfig
            {
                Name = "default",
                Rev = 3
            };

            handler.PublishBucketConfig(config1);
            mutex.Wait();

            handler.PublishBucketConfig(config2);
            mutex.Wait();

            //assert
            Assert.Equal(config1.Rev, bucket.LatestConfig.Rev);
        }

        [Fact]
        public void Publish_EqualRevisionIgnored()
        {
            //arrange
            var mutex = new SemaphoreSlim(0, 1);
            var bucket = new FakeBucket(_output, mutex);

            var httpStreamingConfigListenerFactory = CreateHttpStreamingConfigListenerFactoryMock(bucket, out ClusterContext context);
            using var handler = new ConfigHandler(context, httpStreamingConfigListenerFactory.Object,
                new Mock<ILogger<ConfigHandler>>().Object);

            handler.Start();
            handler.Subscribe(bucket);

            var config1 = new BucketConfig
            {
                Name = "default",
                Rev = 3
            };

            var config2 = new BucketConfig
            {
                Name = "default",
                Rev = 3
            };

            //act
            handler.PublishBucketConfig(config1);
            mutex.Wait();

            handler.PublishBucketConfig(config2);

            //assert
            Assert.Equal(config1.Rev, bucket.LatestConfig.Rev);
        }

        [Fact]
        public void Publish_When_Stopped_Throw_ContextStoppedException()
        {
            //arrange
            var mutex = new SemaphoreSlim(0, 1);
            var bucket = new FakeBucket(_output, mutex);

            var httpStreamingConfigListenerFactory = CreateHttpStreamingConfigListenerFactoryMock(bucket, out ClusterContext context);
            using var handler = new ConfigHandler(context, httpStreamingConfigListenerFactory.Object,
                new Mock<ILogger<ConfigHandler>>().Object);

            //act
            handler.Start();
            handler.Subscribe(bucket);
            handler.Dispose();

            var config = new BucketConfig
            {
                Name = "default",
                Rev = 1
            };

            //act
            Assert.Throws<ContextStoppedException>(() =>
            {
                handler.PublishBucketConfig(config);
                mutex.Wait();
            });
        }

        // Bounds each wait, so a regression fails instead of hanging.
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        [Fact]
        public async Task Publish_SeveralVersionsWhileApplyHeld_OnlyNewestIsProcessed()
        {
            var sink = new HeldSink();
            using var handler = CreateStartedHandler(sink);
            var held = Config("a", 10);
            handler.PublishBucketConfig(held);
            Assert.Same(held, await sink.NextAsync());

            handler.PublishBucketConfig(Config("a", 11));
            handler.PublishBucketConfig(Config("a", 12));
            var newest = Config("a", 13);
            handler.PublishBucketConfig(newest);
            handler.PublishBucketConfig(Config("barrier", 1));
            sink.Release();

            Assert.Same(newest, await sink.NextAsync());
            Assert.Equal("barrier", (await sink.NextAsync()).Name);
        }

        [Fact]
        public async Task Publish_SameConfigRepeatedDuringSlowApply_OtherBucketIsNotStarved()
        {
            var sink = new HeldSink();
            using var handler = CreateStartedHandler(sink);
            var held = Config("a", 2);
            handler.PublishBucketConfig(held);
            Assert.Same(held, await sink.NextAsync());

            // The refresher publishes the same version on every poll while the apply fails.
            for (var i = 0; i < 10; i++) handler.PublishBucketConfig(Config("a", 2));
            var other = Config("b", 1);
            handler.PublishBucketConfig(other);
            for (var i = 0; i < 10; i++) handler.PublishBucketConfig(Config("a", 2));
            sink.Release();

            Assert.Equal("a", (await sink.NextAsync()).Name);
            Assert.Same(other, await sink.NextAsync());
        }

        [Fact]
        public async Task Publish_SameVersionAfterWorkerTookIt_IsProcessedAgain()
        {
            var sink = new HeldSink();
            using var handler = CreateStartedHandler(sink);
            var held = Config("a", 2);
            handler.PublishBucketConfig(held);
            Assert.Same(held, await sink.NextAsync());

            var again = Config("a", 2);
            handler.PublishBucketConfig(again);
            sink.Release();

            Assert.Same(again, await sink.NextAsync());
        }

        [Theory]
        [InlineData(5ul)]
        [InlineData(3ul)]
        public async Task Publish_NotNewerThanPending_IsDropped(ulong rev)
        {
            var sink = new HeldSink();
            using var handler = CreateStartedHandler(sink);
            var held = Config("a", 1);
            handler.PublishBucketConfig(held);
            Assert.Same(held, await sink.NextAsync());

            var pending = Config("a", 5);
            handler.PublishBucketConfig(pending);
            handler.PublishBucketConfig(Config("a", rev));
            handler.PublishBucketConfig(Config("barrier", 1));
            sink.Release();

            Assert.Same(pending, await sink.NextAsync());
            Assert.Equal("barrier", (await sink.NextAsync()).Name);
        }

        [Fact]
        public async Task PublishClusterConfig_BecomesTheGlobalConfig()
        {
            var sink = new HeldSink();
            using var handler = CreateStartedHandler(sink, out var context);
            handler.SubscribeCluster();
            sink.Release();
            var config = ClusterConfigAt(1);

            handler.PublishClusterConfig(config);
            await WaitForWorkerAsync(handler, sink);

            Assert.Same(config, context.GlobalConfig);
        }

        [Fact]
        public async Task PublishClusterConfig_IsNotSentToBuckets_AndABucketConfigIs()
        {
            var sink = new HeldSink();
            using var handler = CreateStartedHandler(sink, out var context);
            handler.SubscribeCluster();
            sink.Release();
            var clusterConfig = ClusterConfigAt(1);
            var bucketConfig = Config("a", 1);

            handler.PublishClusterConfig(clusterConfig);
            handler.PublishBucketConfig(bucketConfig);

            Assert.Same(bucketConfig, await sink.NextAsync());
            Assert.Same(clusterConfig, context.GlobalConfig);
            Assert.False(sink.TryNext(out _));
        }

        // A bucket can have the name CLUSTER. Its config and the cluster config wait in their own slots.
        [Fact]
        public async Task Publish_ClusterConfigAndBucketNamedClusterWhileApplyHeld_BothAreDelivered()
        {
            var sink = new HeldSink();
            using var handler = CreateStartedHandler(sink, out var context);
            handler.SubscribeCluster();
            var held = Config("a", 1);
            handler.PublishBucketConfig(held);
            Assert.Same(held, await sink.NextAsync());

            var clusterConfig = ClusterConfigAt(5);
            var bucketNamedCluster = Config("CLUSTER", 6);
            handler.PublishClusterConfig(clusterConfig);
            handler.PublishBucketConfig(bucketNamedCluster);
            sink.Release();

            Assert.Same(bucketNamedCluster, await sink.NextAsync());
            Assert.Same(clusterConfig, context.GlobalConfig);
            Assert.False(sink.TryNext(out _));
        }

        [Fact]
        public async Task SubscribeCluster_BeforeTheCall_TheContextGetsNoConfig()
        {
            var sink = new HeldSink();
            using var handler = CreateStartedHandler(sink, out var context);
            sink.Release();

            handler.PublishClusterConfig(ClusterConfigAt(1));
            await WaitForWorkerAsync(handler, sink);
            Assert.Null(context.GlobalConfig);

            handler.SubscribeCluster();
            var after = ClusterConfigAt(2);
            handler.PublishClusterConfig(after);
            await WaitForWorkerAsync(handler, sink);
            Assert.Same(after, context.GlobalConfig);
        }

        [Fact]
        public async Task PublishBucketConfig_UpdatesClusterCapabilities_AndKeepsGlobalConfig()
        {
            var sink = new HeldSink();
            using var handler = CreateStartedHandler(sink, out var context);
            handler.SubscribeCluster();
            sink.Release();
            var clusterConfig = ClusterConfigAt(1);
            handler.PublishClusterConfig(clusterConfig);
            await WaitForWorkerAsync(handler, sink);

            var bucketConfig = Config("a", 2);
            bucketConfig.ClusterCapabilities = new Dictionary<string, IEnumerable<string>>
            {
                ["search"] = new[] { "vectorSearch" }
            };
            bucketConfig.OnDeserialized();
            handler.PublishBucketConfig(bucketConfig);

            Assert.Same(bucketConfig, await sink.NextAsync());
            Assert.Same(bucketConfig, context.ClusterCapsConfig);
            Assert.True(context.HasClusterCap(ClusterCapabilities.VECTOR_SEARCH));
            Assert.Same(clusterConfig, context.GlobalConfig);
        }

        [Fact]
        public async Task PublishBucketConfig_DebugOff_MakesNoDebugLogCall()
        {
            // The log call boxes the revision and allocates its arguments even when Debug is off.
            var logger = new Mock<ILogger<ConfigHandler>>();
            logger.Setup(x => x.IsEnabled(LogLevel.Debug)).Returns(false);
            var sink = new ScriptedSink("a", _ => Task.CompletedTask);
            using var handler = CreateHandlerWithListenerPerSink(out _, logger: logger.Object);
            handler.Subscribe(sink);

            handler.PublishBucketConfig(Config("a", 1));
            await sink.NextAsync();
            await WaitForWorkerAsync(handler, sink);

            logger.Verify(
                x => x.Log(
                    LogLevel.Debug,
                    LoggingEvents.ConfigEvent,
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception>(),
                    It.IsAny<Func<It.IsAnyType, Exception, string>>()),
                Times.Never);
        }

        [Fact]
        public void Unsubscribe_ThenSameNameSubscribes_StreamingStartsTheListenerOfTheNewSink()
        {
            using var handler = CreateHandlerWithListenerPerSink(out var listeners);
            var closed = new NamedSink("travel");
            var reopened = new NamedSink("travel");

            handler.Subscribe(closed);
            handler.Unsubscribe(closed);
            handler.Subscribe(reopened);
            handler.StartHttpStreaming("travel");

            Assert.True(listeners[reopened].Started);
            Assert.Throws<ObjectDisposedException>(() => listeners[closed].StartListening());
        }

        [Fact]
        public async Task Unsubscribe_StartedListener_StopsItsLoop()
        {
            var inDelay = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var handler = CreateHandlerWithListenerPerSink(out var listeners, (_, token) =>
            {
                inDelay.TrySetResult(token);
                return Task.Delay(Timeout.Infinite, token);
            });
            var sink = new NamedSink("travel");
            handler.Subscribe(sink);
            handler.StartHttpStreaming("travel");
            var loopToken = await inDelay.Task.WaitAsync(Deadline);
            var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = loopToken.Register(() => stopped.TrySetResult(true));

            handler.Unsubscribe(sink);

            await stopped.Task.WaitAsync(Deadline);
            await listeners[sink].DisposeAsync().AsTask().WaitAsync(Deadline);
        }

        [Fact]
        public void Unsubscribe_LateForAnOldSink_KeepsTheListenerOfTheNewSink()
        {
            using var handler = CreateHandlerWithListenerPerSink(out var listeners);
            var closed = new NamedSink("travel");
            var reopened = new NamedSink("travel");

            handler.Subscribe(closed);
            handler.Unsubscribe(closed);
            handler.Subscribe(reopened);
            handler.Unsubscribe(closed);
            handler.StartHttpStreaming("travel");

            Assert.True(listeners[reopened].Started);
        }

        [Fact]
        public void Subscribe_SameNameBeforeTheOldSinkUnsubscribes_StreamingStartsTheListenerOfTheNewSink()
        {
            // A bucket that closes leaves the open buckets before it unsubscribes, so a reopen can subscribe first.
            using var handler = CreateHandlerWithListenerPerSink(out var listeners);
            var closed = new NamedSink("travel");
            var reopened = new NamedSink("travel");

            handler.Subscribe(closed);
            handler.Subscribe(reopened);
            handler.Unsubscribe(closed);
            handler.StartHttpStreaming("travel");

            Assert.True(listeners[reopened].Started);
            Assert.Throws<ObjectDisposedException>(() => listeners[closed].StartListening());
        }

        [Fact]
        public void Subscribe_SameSinkAgain_KeepsItsListener()
        {
            using var handler = CreateHandlerWithListenerPerSink(out var listeners);
            var sink = new NamedSink("travel");

            handler.Subscribe(sink);
            var first = listeners[sink];
            handler.Subscribe(sink);
            var second = listeners[sink];
            handler.StartHttpStreaming("travel");

            Assert.NotSame(first, second);
            Assert.True(first.Started);
            Assert.Throws<ObjectDisposedException>(() => second.StartListening());
        }

        [Fact]
        public void StartHttpStreaming_WhenOneListenerIsDisposed_StartsTheOthers()
        {
            // A bucket can close while the handler walks the listeners, which disposes its listener.
            using var handler = CreateHandlerWithListenerPerSink(out var listeners);
            var closing = new NamedSink("travel");
            var open = new NamedSink("inventory");
            handler.Subscribe(closing);
            handler.Subscribe(open);
            listeners[closing].Dispose();

            handler.StartHttpStreaming();

            Assert.True(listeners[open].Started);
            Assert.False(listeners[closing].Started);
        }

        /// <summary>
        /// Creates a started handler whose factory builds one listener per sink. The backoff waits until the listener
        /// is disposed, unless <paramref name="delay"/> replaces it.
        /// </summary>
        private static ConfigHandler CreateHandlerWithListenerPerSink(
            out Dictionary<IConfigUpdateEventSink, HttpStreamingConfigListener> listeners,
            Func<TimeSpan, CancellationToken, Task> delay = null, ILogger<ConfigHandler> logger = null)
        {
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            var context = new ClusterContext(new CancellationTokenSource(), options);
            var httpClientFactory = new CouchbaseHttpClientFactory(context,
                new Mock<ILogger<CouchbaseHttpClientFactory>>().Object, new Redactor(RedactionLevel.None),
                new Mock<ICertificateValidationCallbackFactory>().Object);
            var created = new Dictionary<IConfigUpdateEventSink, HttpStreamingConfigListener>();
            var factory = new Mock<IHttpStreamingConfigListenerFactory>();
            factory.Setup(x => x.Create(It.IsAny<IConfigUpdateEventSink>(), It.IsAny<IConfigHandler>()))
                .Returns((IConfigUpdateEventSink sink, IConfigHandler configHandler) =>
                {
                    var listener = new HttpStreamingConfigListener(sink, options, httpClientFactory, configHandler,
                        context.NetworkSelector, new Mock<ILogger<HttpStreamingConfigListener>>().Object,
                        context.ConfigReceiptLog)
                    {
                        Delay = delay ?? (static (_, token) => Task.Delay(Timeout.Infinite, token))
                    };
                    created[sink] = listener;
                    return listener;
                });

            listeners = created;
            var handler = new ConfigHandler(context, factory.Object, logger ?? new Mock<ILogger<ConfigHandler>>().Object);
            handler.Start();
            return handler;
        }

        [Fact]
        public async Task PublishBucketConfig_FirstSubscriberStillApplying_SecondSubscriberGetsTheConfig()
        {
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = new ScriptedSink("first", _ => held.Task);
            var second = new ScriptedSink("second", _ => Task.CompletedTask);
            using var handler = CreateHandlerWithListenerPerSink(out _);
            handler.Subscribe(first);
            handler.Subscribe(second);
            var config = Config("a", 1);

            handler.PublishBucketConfig(config);

            Assert.Same(config, await first.NextAsync());
            Assert.Same(config, await second.NextAsync());
            held.SetResult(true);
        }

        [Fact]
        public async Task PublishBucketConfig_FirstSubscriberFaults_SecondSubscriberGetsTheConfigAndTheFaultIsLogged()
        {
            var fault = new InvalidOperationException("apply failed");
            var first = new ScriptedSink("first", call => call == 1 ? Task.FromException(fault) : Task.CompletedTask);
            var second = new ScriptedSink("second", _ => Task.CompletedTask);
            var logger = new Mock<ILogger<ConfigHandler>>();
            using var handler = CreateHandlerWithListenerPerSink(out _, logger: logger.Object);
            handler.Subscribe(first);
            handler.Subscribe(second);
            var config = Config("a", 1);

            handler.PublishBucketConfig(config);
            Assert.Same(config, await second.NextAsync());
            await WaitForWorkerAsync(handler, second);

            logger.Verify(x => x.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), fault,
                It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.Once);
        }

        private static async Task WaitForWorkerAsync(ConfigHandler handler, ScriptedSink sink)
        {
            var barrier = Config("barrier", 1);
            handler.PublishBucketConfig(barrier);
            Assert.Same(barrier, await sink.NextAsync());
        }

        /// <summary>
        /// Records each config it gets and answers with the task the script gives for the number of the call.
        /// </summary>
        private sealed class ScriptedSink(string name, Func<int, Task> script) : IConfigUpdateEventSink
        {
            private readonly Channel<BucketConfig> _received = Channel.CreateUnbounded<BucketConfig>();
            private int _calls;

            public string Name => name;

            public IEnumerable<IClusterNode> ClusterNodes => Array.Empty<IClusterNode>();

            public async Task<BucketConfig> NextAsync() =>
                await _received.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

            public Task ConfigUpdatedAsync(BucketConfig newConfig)
            {
                _received.Writer.TryWrite(newConfig);
                return script(Interlocked.Increment(ref _calls));
            }
        }

        private sealed class NamedSink(string name) : IConfigUpdateEventSink
        {
            public string Name => name;
            public IEnumerable<IClusterNode> ClusterNodes => Array.Empty<IClusterNode>();
            public Task ConfigUpdatedAsync(BucketConfig newConfig) => Task.CompletedTask;
        }

        private ConfigHandler CreateStartedHandler(IConfigUpdateEventSink sink) => CreateStartedHandler(sink, out _);

        private ConfigHandler CreateStartedHandler(IConfigUpdateEventSink sink, out ClusterContext context)
        {
            var listenerFactory = CreateHttpStreamingConfigListenerFactoryMock(sink, out context);

            // With a newer node view, the context stores a cluster config with no node change. The configs of these
            // tests then need no node list.
            context.Topology.UpdateClusterNodesConfig(ClusterConfigAt(1000));
            var handler = new ConfigHandler(context, listenerFactory.Object, new Mock<ILogger<ConfigHandler>>().Object);
            handler.Start();
            handler.Subscribe(sink);
            return handler;
        }

        /// <summary>
        /// Waits until the worker has processed every config published before, as it processes them in order.
        /// </summary>
        private static async Task WaitForWorkerAsync(ConfigHandler handler, HeldSink sink)
        {
            var barrier = Config("barrier", 1);
            handler.PublishBucketConfig(barrier);
            Assert.Same(barrier, await sink.NextAsync());
        }

        private static BucketConfig Config(string name, ulong rev) => new() { Name = name, Rev = rev };

        private static ClusterConfig ClusterConfigAt(ulong rev)
        {
            var config = new ClusterConfig { Rev = rev };
            config.OnDeserialized();
            return config;
        }

        /// <summary>
        /// Records each config it gets, and holds the first apply until <see cref="Release"/>.
        /// </summary>
        private sealed class HeldSink : IConfigUpdateEventSink
        {
            private readonly Channel<BucketConfig> _received = Channel.CreateUnbounded<BucketConfig>();
            private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _calls;

            public string Name => "sink";

            public IEnumerable<IClusterNode> ClusterNodes => Array.Empty<IClusterNode>();

            public void Release() => _release.TrySetResult(true);

            public async Task<BucketConfig> NextAsync() =>
                await _received.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

            public bool TryNext(out BucketConfig config) => _received.Reader.TryRead(out config);

            public Task ConfigUpdatedAsync(BucketConfig newConfig)
            {
                _received.Writer.TryWrite(newConfig);
                return Interlocked.Increment(ref _calls) == 1 ? _release.Task : Task.CompletedTask;
            }
        }

        internal class FakeBucket : BucketBase
        {
            private SemaphoreSlim _event;
            private ITestOutputHelper _output;

            public FakeBucket(ITestOutputHelper output, SemaphoreSlim eventSlim)
                : base("default", new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), new Mock<IScopeFactory>().Object,
                    new Mock<IRetryOrchestrator>().Object, new Mock<ILogger>().Object, new Redactor(RedactionLevel.None),
                    NoopRequestTracer.Instance,
                    new Mock<IOperationConfigurator>().Object,
                    new BestEffortRetryStrategy(),
                    new BucketConfig())
                    {
                _output = output;
                _event = eventSlim;
            }

            public override IViewIndexManager ViewIndexes => throw new NotImplementedException();

            public override ICouchbaseCollectionManager Collections => throw new NotImplementedException();

            public override IScope Scope(string scopeName) => throw new NotImplementedException();

            public override Task<IViewResult<TKey, TValue>> ViewQueryAsync<TKey, TValue>(string designDocument, string viewName, ViewOptions options = null)
            {
                throw new NotImplementedException();
            }

            public override Task ForceConfigUpdateAsync()
            {
                throw new NotImplementedException();
            }

            internal override Task<ResponseStatus> SendAsync(IOperation op, CancellationTokenPair token = default)
            {
                throw new NotImplementedException();
            }

            internal override Task BootstrapAsync(IClusterNode bootstrapNode)
            {
                throw new NotImplementedException();
            }

            public override Task ConfigUpdatedAsync(BucketConfig newConfig)
            {
                if (newConfig.HasConfigChanges(LatestConfig, Name))
                {
                    LatestConfig = newConfig;
                    _output.WriteLine("received newConfig #: {0}", newConfig.Rev);
                }

                _event.Release();

                return Task.CompletedTask;
            }

            public BucketConfig LatestConfig { get; set; }
        }
    }
}
