using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Test.Common.Utils;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.Configuration
{
    public class HttpStreamingConfigListenerTests
    {
        // Bounds each wait, so a regression fails instead of hanging.
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        [Fact]
        public async Task StreamedConfig_WithAHostPlaceholder_IsPublishedWithTheNodeHost()
        {
            var json = ResourceHelper.ReadResource(@"Documents\Configs\config-localhost.json")
                .Replace("\r", string.Empty).Replace("\n", string.Empty);
            var published = new TaskCompletionSource<BucketConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
            var configHandler = new Mock<IConfigHandler>();
            configHandler.Setup(x => x.PublishBucketConfig(It.IsAny<BucketConfig>()))
                .Callback<BucketConfig>(config => published.TrySetResult(config));
            const string testName = nameof(StreamedConfig_WithAHostPlaceholder_IsPublishedWithTheNodeHost);
            await using var configListener = CreateListener(testName, new StreamsOneLineMessageHandler(json),
                configHandler: configHandler.Object);

            // The stream ends after one line, and the listener then waits here until it is disposed.
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            configListener.Delay = (_, _) => held.Task;
            configListener.StartListening();

            var config = await published.Task.WaitAsync(Deadline);
            configListener.Dispose();
            held.TrySetResult(true);
            await configListener.DisposeAsync();

            var nodeHost = $"NOSUCHHOST{testName}0";
            Assert.Equal(nodeHost, config.NodesExt.Single().Hostname);
            Assert.Equal($"{nodeHost}:8091", config.Nodes.Single().Hostname);
            Assert.Equal(new[] { $"{nodeHost}:11210" }, config.VBucketServerMap.ServerList);
        }

        [Fact]
        public async Task StreamThatEnds_ItsResponseIsDisposed()
        {
            var messageHandler = new TracksDisposeMessageHandler();
            await using var configListener = CreateListener(nameof(StreamThatEnds_ItsResponseIsDisposed), messageHandler);

            // The stream ends at once, and the listener then waits here until it is disposed.
            var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            configListener.Delay = (_, token) =>
            {
                waiting.TrySetResult(true);
                return Task.Delay(Timeout.Infinite, token);
            };
            configListener.StartListening();
            await waiting.Task.WaitAsync(Deadline);

            Assert.True(messageHandler.ContentDisposed);
        }

        [Fact]
        public async Task StreamedConfigs_IgnoredConfigIsNotPublished_NextIsMappedOnTheNetworkOfTheSelector()
        {
            // The first line has no external address and the selector picked external, so only the second line
            // reaches the config handler.
            static string OneLine(string path) =>
                ResourceHelper.ReadResource(path).Replace("\r", string.Empty).Replace("\n", string.Empty);
            var lines = OneLine(@"Documents\Configs\config-localhost.json") + "\n"
                + OneLine(@"Documents\Configs\private-link.json");

            var published = new List<BucketConfig>();
            var configHandler = new Mock<IConfigHandler>();
            configHandler.Setup(x => x.PublishBucketConfig(It.IsAny<BucketConfig>()))
                .Callback<BucketConfig>(config =>
                {
                    lock (published)
                    {
                        published.Add(config);
                    }
                });
            await using var configListener = CreateListener(
                nameof(StreamedConfigs_IgnoredConfigIsNotPublished_NextIsMappedOnTheNetworkOfTheSelector),
                new StreamsOneLineMessageHandler(lines), configHandler: configHandler.Object,
                networkSelector: TestNetworkSelector.PickedExternal());

            // The listener asks for its backoff only after it read every line of the stream.
            var streamRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            configListener.Delay = (_, _) =>
            {
                streamRead.TrySetResult(true);
                return held.Task;
            };
            configListener.StartListening();

            await streamRead.Task.WaitAsync(Deadline);
            configListener.Dispose();
            held.TrySetResult(true);
            await configListener.DisposeAsync();

            BucketConfig config;
            lock (published)
            {
                config = Assert.Single(published);
            }
            Assert.Equal(NetworkResolution.External, config.NetworkResolution);
            Assert.All(config.VBucketServerMap.ServerList,
                server => Assert.StartsWith("private-endpoint.ui0cn1dkh45zmrb.cloud.couchbase.com:", server));
        }

        [Fact]
        public async Task Should_Continue_After_Failures()
        {
            var messageHandler = new ThrowsEveryTimeMessageHandler();

            // await using, not using: the sync Dispose only signals the loop to stop, DisposeAsync
            // waits for it to finish.
            await using var configListener =
                CreateListener(nameof(Should_Continue_After_Failures), messageHandler);

            // Skip the backoff rather than serve it — this test is about carrying on after a failure,
            // not about timing — and hold at the third attempt so the count settles.
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            configListener.Delay = (_, _) => messageHandler.Calls.Count < 3 ? Task.CompletedTask : held.Task;
            configListener.StartListening();

            // Every request throws, so a third attempt is proof it retried. Awaited, not polled: a
            // listener which gives up hangs the test rather than missing a deadline (NCBC-4293).
            await messageHandler.Calls.WaitForAsync(3);

            // DisposeAsync awaits the loop, so its returning is itself proof the loop has exited.
            configListener.Dispose();
            held.TrySetResult(true);
            await configListener.DisposeAsync();

            // Exactly three, not at least three: it retried twice after failing.
            Assert.Equal(3, messageHandler.Calls.Count);
        }

        [Fact]
        public async Task Every_Node_Failing_Backs_Off_Between_Rounds()
        {
            var messageHandler = new ThrowsEveryTimeMessageHandler();
            await using var configListener =
                CreateListener(nameof(Every_Node_Failing_Backs_Off_Between_Rounds), messageHandler);

            // Record what the listener asks to wait for, and hold at the fourth. A zero-length wait
            // never reaches a clock, so the request is the only way to see it did not wait.
            const int rounds = 4;
            var backoffs = new List<TimeSpan>();
            var rounded = new AsyncCounter();
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            configListener.Delay = (duration, _) =>
            {
                lock (backoffs)
                {
                    backoffs.Add(duration);
                }

                rounded.Increment();
                return rounded.Count < rounds ? Task.CompletedTask : held.Task;
            };

            configListener.StartListening();

            // Four rounds is enough to show the wait growing and reaching the cap.
            await rounded.WaitForAsync(rounds);

            List<TimeSpan> waited;
            lock (backoffs)
            {
                waited = new List<TimeSpan>(backoffs);
            }

            // Held at the fourth, so no further round can run while this is read.
            configListener.Dispose();
            held.TrySetResult(true);
            await configListener.DisposeAsync();

            // Ten times longer each round, capped at MaxDelayMs: with every endpoint failing the
            // listener must not reattempt as fast as the failures come back.
            Assert.Equal(
                new[]
                {
                    TimeSpan.FromMilliseconds(100),
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromSeconds(10),
                    TimeSpan.FromSeconds(10)
                },
                waited);
        }

        [Fact]
        public async Task Disposing_During_A_Backoff_Does_Not_Wait_It_Out()
        {
            var messageHandler = new ThrowsEveryTimeMessageHandler();
            await using var configListener =
                CreateListener(nameof(Disposing_During_A_Backoff_Does_Not_Wait_It_Out), messageHandler);

            // Stand in for a backoff just begun: it ends only when the listener's token is cancelled.
            var backingOff = new AsyncCounter();
            var backoffToken = CancellationToken.None;
            configListener.Delay = (_, token) =>
            {
                backoffToken = token;
                backingOff.Increment();

                // Only wait when the token can end it: given one which cannot — the defect this
                // guards — an unending wait would hang the test instead of failing the assert below.
                return token.CanBeCanceled ? Task.Delay(Timeout.InfiniteTimeSpan, token) : Task.CompletedTask;
            };

            configListener.StartListening();
            await backingOff.WaitForAsync(1);

            // Fails here rather than hanging if the listener passes no token at all.
            Assert.True(backoffToken.CanBeCanceled, "The backoff was given a token which can never be cancelled.");

            // Returns only once the loop has finished, which it can only do by abandoning the wait.
            await configListener.DisposeAsync();

            Assert.True(backoffToken.IsCancellationRequested);
        }

        [Fact]
        public async Task Disposing_Mid_Round_Does_Not_Try_The_Remaining_Nodes()
        {
            var messageHandler = new ThrowsEveryTimeMessageHandler();
            await using var configListener = CreateListener(
                nameof(Disposing_Mid_Round_Does_Not_Try_The_Remaining_Nodes), messageHandler, nodeCount: 3);

            // Park the round inside the first node's request, so the close below lands with two nodes
            // still to go. Each one tried would log its cancellation as "HTTP Streaming error." — a
            // failstorm of one entry per management node on an ordinary bucket close.
            var atFirstNode = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            messageHandler.OnCall = () =>
            {
                atFirstNode.TrySetResult(true);
                release.Task.GetAwaiter().GetResult();
            };

            configListener.StartListening();
            await atFirstNode.Task;

            configListener.Dispose();
            release.TrySetResult(true);

            // Returns only once the loop has exited, so the count is final.
            await configListener.DisposeAsync();

            Assert.Equal(1, messageHandler.Calls.Count);
        }

        [Fact]
        public async Task Disposing_During_A_Read_Of_An_Open_Stream_Ends_The_Read()
        {
            // The server keeps the stream open and sends no line, as between two config changes.
            var messageHandler = new OpenStreamMessageHandler();
            var configListener = CreateListener(
                nameof(Disposing_During_A_Read_Of_An_Open_Stream_Ends_The_Read), messageHandler);
            configListener.Delay = (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token);
            try
            {
                configListener.StartListening();
                await messageHandler.Stream.ReadStarted.WaitAsync(Deadline);

                // Returns only once the loop has finished, which needs the read to end.
                await configListener.DisposeAsync().AsTask().WaitAsync(Deadline);
            }
            finally
            {
                // Ends the read when the listener did not, so a failed test leaves no loop behind.
                messageHandler.Stream.Dispose();
            }
        }

        private static HttpStreamingConfigListener CreateListener(string testName,
            HttpMessageHandler messageHandler, int nodeCount = 1, IConfigHandler configHandler = null,
            NetworkSelector networkSelector = null)
        {
#pragma warning disable CS0618 // Type or member is obsolete
            var clusterOptions = new ClusterOptions()
                .WithConnectionString($"couchbases://NOSUCHHOST{testName}")
                .WithCredentials("UnitTestUser", "PasswordDoesn'tMatter");
#pragma warning restore CS0618 // Type or member is obsolete

            var httpClientFactory = new MockHttpClientFactory(() => new HttpClient(messageHandler, false));
            configHandler ??= new Mock<IConfigHandler>(MockBehavior.Loose).Object;
            var mockLogger = new Mock<ILogger<HttpStreamingConfigListener>>(MockBehavior.Loose).Object;
            var mockBucket = new Mock<BucketBase>();

            var nodeList = new BucketNodeList();
            for (var i = 0; i < nodeCount; i++)
            {
                var host = $"NOSUCHHOST{testName}{i}";
                var clusterNode = new Mock<IClusterNode>();
                clusterNode.Setup(x => x.NodesAdapter).Returns(new NodeAdapter
                {
                    MgmtApi = 8091,
                    MgmtApiSsl = 18091
                });

                clusterNode.Setup(x => x.HasManagement).Returns(true);
                clusterNode.Setup(x => x.KeyEndPoints).Returns(new ReadOnlyObservableCollection<HostEndpointWithPort>(new ObservableCollection<HostEndpointWithPort>()));
                clusterNode.Setup(x => x.ManagementUri).Returns(new Uri($"http://{host}:8091"));
                clusterNode.Setup(x => x.EndPoint).Returns(new HostEndpointWithPort(host, 11210));
                nodeList.Add(clusterNode.Object);
                mockBucket.Object.Nodes.Add(clusterNode.Object);
            }

            return new HttpStreamingConfigListener(mockBucket.Object,
                clusterOptions, httpClientFactory, configHandler, networkSelector ?? TestNetworkSelector.Create(),
                mockLogger, TestConfigReceiptLog.Create());
        }

        class StreamsOneLineMessageHandler(string line) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(line + "\n") });
        }

        class TracksDisposeMessageHandler : HttpMessageHandler
        {
            private TracksDisposeContent _content;

            public bool ContentDisposed => _content?.Disposed == true;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                _content = new TracksDisposeContent();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = _content });
            }

            private sealed class TracksDisposeContent() : StringContent(string.Empty)
            {
                public bool Disposed { get; private set; }

                protected override void Dispose(bool disposing)
                {
                    Disposed = true;
                    base.Dispose(disposing);
                }
            }
        }

        class OpenStreamMessageHandler : HttpMessageHandler
        {
            public OpenStream Stream { get; } = new();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(Stream) });
        }

        /// <summary>
        /// A stream whose read ends only when the stream is disposed.
        /// </summary>
        internal sealed class OpenStream : Stream
        {
            private readonly TaskCompletionSource<int> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task ReadStarted => _readStarted.Task;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                _readStarted.TrySetResult(true);
                return _closed.Task;
            }

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                _closed.TrySetException(new ObjectDisposedException(nameof(OpenStream)));
                base.Dispose(disposing);
            }
        }

        class ThrowsEveryTimeMessageHandler : HttpMessageHandler
        {
            /// <summary>
            /// Counted rather than a plain field: the listener calls this from its background loop
            /// while the test reads it.
            /// </summary>
            public AsyncCounter Calls { get; } = new();

            /// <summary>
            /// Runs on each call, before it fails, for a test which needs something to happen while the
            /// listener is part-way through a round.
            /// </summary>
            public Action OnCall { get; set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Calls.Increment();
                OnCall?.Invoke();
                throw new NotImplementedException();
            }
        }
    }
}
