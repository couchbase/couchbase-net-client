using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Core.DI;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.Configuration.Server
{
    internal class ConfigHandler : IConfigHandler
    {
        private readonly ILogger<ConfigHandler> _logger;

        // Holds the bucket name of each pending config in arrival order, or null for the cluster config, and
        // processes them one at a time.
        private ActionBlock<string?>? _configQueue;

        // One cluster config and one config per bucket until the worker takes it. A newer config replaces it and keeps
        // its place. Both are guarded by the lock on _pendingBucketConfigs.
        private ClusterConfig? _pendingClusterConfig;
        private readonly Dictionary<string, BucketConfig> _pendingBucketConfigs = new();

        private readonly CancellationTokenSource _tokenSource = new();
        private readonly ClusterContext _context;
        private readonly IHttpStreamingConfigListenerFactory _configListenerFactory;

        // Will be set to null when disposed
        private volatile ConcurrentDictionary<string, HttpStreamingConfigListener>? _httpConfigListeners = new();

        private readonly HashSet<IConfigUpdateEventSink> _configChangedSubscribers = new();

        // Set once the cluster context takes configs, see SubscribeCluster.
        private volatile bool _clusterSubscribed;
        private volatile bool _running;
        private volatile bool _disposed;

        public ConfigHandler(ClusterContext context, IHttpStreamingConfigListenerFactory configListenerFactory, ILogger<ConfigHandler> logger)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _configListenerFactory = configListenerFactory ?? throw new ArgumentNullException(nameof(configListenerFactory));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public void Start()
        {
            if (_running)
            {
                throw new InvalidOperationException($"{nameof(ConfigHandler)} has already been started.");
            }

            _configQueue = new ActionBlock<string?>(bucketName => bucketName is null
                    ? ProcessClusterConfigAsync(TakePendingClusterConfig())
                    : ProcessBucketConfigAsync(TakePendingBucketConfig(bucketName)),
                new ExecutionDataflowBlockOptions
                {
                    MaxDegreeOfParallelism = 1,
                    CancellationToken = _tokenSource.Token
                });

            _running = true;
        }

        public void StartHttpStreaming(string? name = null)
        {
            var listeners = _httpConfigListeners;
            if (listeners is null)
            {
                return;
            }

            foreach (var listener in listeners)
            {
                if ((name is null || listener.Key == name) && !listener.Value.Started)
                {
                    _logger.LogDebug("Starting the HTTP streaming listener of {name}.", _context.Redactor.MetaData(listener.Key));
                    try
                    {
                        listener.Value.StartListening();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The bucket of this listener closed during the walk. The other listeners still start.
                    }
                }
            }
        }

        private ClusterConfig TakePendingClusterConfig()
        {
            lock (_pendingBucketConfigs)
            {
                var config = _pendingClusterConfig!;
                _pendingClusterConfig = null;
                return config;
            }
        }

        private BucketConfig TakePendingBucketConfig(string bucketName)
        {
            lock (_pendingBucketConfigs)
            {
                var config = _pendingBucketConfigs[bucketName];
                _pendingBucketConfigs.Remove(bucketName);
                return config;
            }
        }

        private async Task ProcessClusterConfigAsync(ClusterConfig config)
        {
            try
            {
                _context.UpdateAppTelemetryClusterConfig(config);

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(LoggingEvents.ConfigEvent, "Receiving new map revision {revision}", config.Rev);
                }

                if (_clusterSubscribed)
                {
                    await _context.ClusterConfigUpdatedAsync(config).ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Error processing new clusterOptions");
            }
        }

        private async Task ProcessBucketConfigAsync(BucketConfig config)
        {
            try
            {
                _context.UpdateAppTelemetryBucketConfig(config);

                IConfigUpdateEventSink[] subscribers;
                lock (_configChangedSubscribers)
                {
                    subscribers = new IConfigUpdateEventSink[_configChangedSubscribers.Count];
                    _configChangedSubscribers.CopyTo(subscribers);
                }

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(LoggingEvents.ConfigEvent, "Receiving new map revision {revision}", config.Rev);
                }

                if (_clusterSubscribed)
                {
                    // A failure here must not keep the config from the buckets.
                    try
                    {
                        _context.BucketConfigUpdated(config);
                    }
                    catch (Exception e)
                    {
                        _logger.LogWarning(e, "Error applying a bucket config to the cluster context");
                    }
                }

                // Every bucket starts its apply of this config before any is awaited.
                var tasks = new Task[subscribers.Length];
                for (var i = 0; i < subscribers.Length; i++)
                {
                    tasks[i] = subscribers[i].ConfigUpdatedAsync(config);
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Error processing new clusterOptions");
            }
        }

        public void PublishClusterConfig(ClusterConfig config)
        {
            //A null config should not make it to the processor
            if (config == null) ThrowHelper.ThrowArgumentNullException(nameof(config));

            var configQueue = GetQueueForPublish();
            lock (_pendingBucketConfigs)
            {
                if (_pendingClusterConfig is { } pending)
                {
                    if (config.IsNewerThan(pending))
                    {
                        _pendingClusterConfig = config;
                    }

                    return;
                }

                _pendingClusterConfig = config;
                if (!configQueue.Post(null))
                {
                    _pendingClusterConfig = null;
                    _logger.LogWarning(LoggingEvents.ConfigEvent, "Failed to queue new cluster configuration.");
                }
            }
        }

        public void PublishBucketConfig(BucketConfig config)
        {
            //A null config should not make it to the processor
            if (config == null) ThrowHelper.ThrowArgumentNullException(nameof(config));

            var configQueue = GetQueueForPublish();
            var name = config.Name;
            lock (_pendingBucketConfigs)
            {
                if (_pendingBucketConfigs.TryGetValue(name, out var pending))
                {
                    if (config.IsNewerThan(pending))
                    {
                        _pendingBucketConfigs[name] = config;
                    }

                    return;
                }

                _pendingBucketConfigs.Add(name, config);
                if (!configQueue.Post(name))
                {
                    _pendingBucketConfigs.Remove(name);
                    _logger.LogWarning(LoggingEvents.ConfigEvent, "Failed to queue new cluster configuration.");
                }
            }
        }

        /// <summary>
        /// Returns the queue, or throws when the handler is stopped.
        /// </summary>
        private ActionBlock<string?> GetQueueForPublish()
        {
            var configQueue = _configQueue;
            if (configQueue?.Completion.IsCompleted ?? true)
            {
                throw new ContextStoppedException("ConfigHandler is in stopped mode.");
            }

            return configQueue;
        }

        public void SubscribeCluster() => _clusterSubscribed = true;

        public void Subscribe(IConfigUpdateEventSink bucket)
        {
            lock (_configChangedSubscribers)
            {
                _configChangedSubscribers.Add(bucket);
            }

            var httpListener = _configListenerFactory.Create(bucket, this);
            if (TryAddListener(bucket, httpListener))
            {
                //always add the listener but only start it for memcached
                //for couchbase buckets start if KV config fails
                if (bucket is MemcachedBucket)
                {
                    httpListener.StartListening();
                }
            }
            else
            {
                httpListener.Dispose();
            }
        }

        /// <summary>
        /// Adds the listener of a bucket. A listener of another bucket with the same name is replaced and disposed: that
        /// bucket closed and has not unsubscribed yet, and its unsubscribe then leaves the new listener in place.
        /// </summary>
        /// <returns>False when the handler is disposed, or when this bucket already has a listener.</returns>
        private bool TryAddListener(IConfigUpdateEventSink bucket, HttpStreamingConfigListener httpListener)
        {
            var listeners = _httpConfigListeners;
            if (listeners is null)
            {
                return false;
            }

            while (true)
            {
                if (listeners.TryAdd(bucket.Name, httpListener))
                {
                    return true;
                }

                if (!listeners.TryGetValue(bucket.Name, out var existing))
                {
                    // The other bucket unsubscribed since the add failed, so the add can go again.
                    continue;
                }

                if (ReferenceEquals(existing.ConfigSubscriber, bucket))
                {
                    return false;
                }

                if (listeners.TryUpdate(bucket.Name, httpListener, existing))
                {
                    existing.Dispose();
                    return true;
                }
            }
        }

        public void Unsubscribe(IConfigUpdateEventSink configSubscriber)
        {
            lock (_configChangedSubscribers)
            {
                _configChangedSubscribers.Remove(configSubscriber);
            }

            var listeners = _httpConfigListeners;
            if (listeners is null
                || !listeners.TryGetValue(configSubscriber.Name, out var listener)
                || !ReferenceEquals(listener.ConfigSubscriber, configSubscriber))
            {
                return;
            }

            // The entry is removed only while it still holds this listener, as a bucket with the same name may have
            // subscribed since.
            var entry = new KeyValuePair<string, HttpStreamingConfigListener>(configSubscriber.Name, listener);
            if (((ICollection<KeyValuePair<string, HttpStreamingConfigListener>>)listeners).Remove(entry))
            {
                listener.Dispose();
            }
        }

        public void Dispose()
        {
            _logger.LogDebug("Disposing ConfigHandler!");
            if (_disposed)
            {
                return;
            }

            _running = false;
            _disposed = true;
            _clusterSubscribed = false;

            _tokenSource.Cancel();
            _tokenSource.Dispose();

            var httpConfigListeners = Interlocked.Exchange(ref _httpConfigListeners, null);
            if (httpConfigListeners is not null)
            {
                foreach (var listener in httpConfigListeners.Values)
                {
                    listener.Dispose();
                }
            }

            _configQueue?.Complete();
            _configQueue = null;

            lock (_configChangedSubscribers)
            {
                _configChangedSubscribers.Clear();
            }
        }
    }
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2021 Couchbase, Inc.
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
