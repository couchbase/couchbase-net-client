#nullable enable
using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.IO.HTTP;
using Microsoft.Extensions.Logging;

namespace Couchbase.Test.Common.Configuration
{
    /// <summary>
    /// The config handler of the SDK, with a gate that can hold the next unsubscribe of a bucket.
    /// </summary>
    /// <remarks>
    /// A bucket that closes leaves the open buckets of the context first and unsubscribes from the handler after.
    /// A test holds the unsubscribe to run other work, such as a reopen of the same bucket, between the two steps.
    /// </remarks>
    internal sealed class HarnessConfigHandler(IConfigHandler inner) : IConfigHandler
    {
        private UnsubscribeHold? _hold;

        /// <summary>
        /// Holds the next unsubscribe of a bucket named <paramref name="bucketName"/> until the hold is released.
        /// </summary>
        public UnsubscribeHold HoldNextUnsubscribe(string bucketName)
        {
            var hold = new UnsubscribeHold(bucketName);
            if (Interlocked.CompareExchange(ref _hold, hold, null) is not null)
            {
                throw new InvalidOperationException("An unsubscribe is already held.");
            }

            return hold;
        }

        public void Unsubscribe(IConfigUpdateEventSink configSubscriber)
        {
            var hold = Volatile.Read(ref _hold);
            if (hold is not null && hold.BucketName == configSubscriber.Name
                && Interlocked.CompareExchange(ref _hold, null, hold) == hold)
            {
                hold.WaitForRelease();
            }

            inner.Unsubscribe(configSubscriber);
        }

        public void Start() => inner.Start();

        public void StartHttpStreaming(string? name = null) => inner.StartHttpStreaming(name);

        public void PublishClusterConfig(ClusterConfig config) => inner.PublishClusterConfig(config);

        public void PublishBucketConfig(BucketConfig config) => inner.PublishBucketConfig(config);

        public void SubscribeCluster() => inner.SubscribeCluster();

        public void Subscribe(IConfigUpdateEventSink configSubscriber) => inner.Subscribe(configSubscriber);

        public void Dispose() => inner.Dispose();
    }

    /// <summary>
    /// An unsubscribe held by <see cref="HarnessConfigHandler.HoldNextUnsubscribe"/>. Disposing it releases it.
    /// </summary>
    public sealed class UnsubscribeHold : IDisposable
    {
        // Bounds the wait of the thread that unsubscribes, so a test that does not release does not hang.
        private static readonly TimeSpan ReleaseLimit = TimeSpan.FromSeconds(10);

        private readonly TaskCompletionSource<bool> _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new();

        internal UnsubscribeHold(string bucketName) => BucketName = bucketName;

        internal string BucketName { get; }

        /// <summary>
        /// Completes when the unsubscribe reaches the hold. The bucket has then left the open buckets of the context.
        /// </summary>
        public Task Reached => _reached.Task;

        /// <summary>
        /// Lets the held unsubscribe go on.
        /// </summary>
        public void Release() => _released.Set();

        public void Dispose() => Release();

        internal void WaitForRelease()
        {
            _reached.TrySetResult(true);
            _released.Wait(ReleaseLimit);
        }
    }

    /// <summary>
    /// Makes the HTTP streaming listeners as the SDK does, on <see cref="HangingHttpClientFactory"/> so they stay off
    /// the network. It keeps the listener it made for each bucket instance.
    /// </summary>
    internal sealed class RecordingListenerFactory(ClusterOptions options, ClusterContext context,
        ILogger<HttpStreamingConfigListener> logger) : IHttpStreamingConfigListenerFactory
    {
        private readonly ConcurrentDictionary<IConfigUpdateEventSink, HttpStreamingConfigListener> _created = new();
        private readonly HangingHttpClientFactory _httpClientFactory = new(context.InstanceId);

        public HttpStreamingConfigListener Create(IConfigUpdateEventSink configSubscriber, IConfigHandler configHandler)
        {
            var listener = new HttpStreamingConfigListener(configSubscriber, options, _httpClientFactory, configHandler,
                context.NetworkSelector, logger, context.ConfigReceiptLog);
            _created[configSubscriber] = listener;
            return listener;
        }

        /// <summary>
        /// The last listener made for <paramref name="bucket"/>, or null.
        /// </summary>
        public HttpStreamingConfigListener? For(IConfigUpdateEventSink bucket) =>
            _created.TryGetValue(bucket, out var listener) ? listener : null;
    }

    /// <summary>
    /// HTTP clients whose requests never get an answer. They end only when the request is cancelled. A started
    /// HTTP streaming listener then waits on its first request and does not go to the network.
    /// </summary>
    internal sealed class HangingHttpClientFactory(SdkInstanceId instanceId) : ICouchbaseHttpClientFactory
    {
        public HttpClient Create() => new(new HangingHandler(), disposeHandler: true);

        public HttpClient Create(StatsService service) => Create();

        public void RecordError(StatsService service, Type errorType)
        {
        }

        public bool CountsErrors => false;

        public SdkInstanceId InstanceId => instanceId;

        public HttpCompletionOption DefaultCompletionOption => HttpCompletionOption.ResponseHeadersRead;

        public HttpMessageHandler Handler { get; } = new HangingHandler();

        private sealed class HangingHandler : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                throw new OperationCanceledException(cancellationToken);
            }
        }
    }
}
