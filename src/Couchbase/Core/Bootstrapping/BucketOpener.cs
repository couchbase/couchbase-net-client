using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Core.DI;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.Logging;
using Couchbase.Core.RateLimiting;
using Couchbase.Management.Buckets;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Couchbase.Core.Bootstrapping
{
    /// <summary>
    /// Opens one bucket. It walks the hosts until one gives a bucket config, waits for a vBucket map, then creates the
    /// bucket. It walks the hosts again while KV refuses the bucket. One open runs at a time.
    /// </summary>
    internal sealed class BucketOpener : IDisposable
    {
        private readonly ClusterOptions _clusterOptions;
        private readonly ILogger<BucketOpener> _logger;
        private readonly Redactor _redactor;
        private readonly IClusterNodeFactory _clusterNodeFactory;
        private readonly TimeProvider _timeProvider;
        private readonly SemaphoreSlim _semaphore = new(1);
        private readonly HttpClusterMapBase _httpClusterMap;
        private readonly ClusterTopology _topology;
        private readonly Func<CancellationToken> _getContextToken;
        private readonly Func<bool> _isDisposed;
        private readonly TryGetBucket _tryGetBucket;
        private readonly Action<BucketBase> _registerBucket;
        private readonly Action<BucketConfig> _updateAppTelemetryConfig;
        private readonly Func<IBucketFactory> _getBucketFactory;

        internal BucketOpener(ClusterOptions clusterOptions, Func<CancellationToken> getContextToken,
            Func<bool> isDisposed, TryGetBucket tryGetBucket, Action<BucketBase> registerBucket,
            Action<BucketConfig> updateAppTelemetryConfig, ClusterTopology topology,
            IClusterNodeFactory clusterNodeFactory, Func<IBucketFactory> getBucketFactory,
            HttpClusterMapBase httpClusterMap, TimeProvider timeProvider, ILogger<BucketOpener> logger,
            Redactor redactor)
        {
            _clusterOptions = clusterOptions;
            _getContextToken = getContextToken;
            _isDisposed = isDisposed;
            _tryGetBucket = tryGetBucket;
            _registerBucket = registerBucket;
            _updateAppTelemetryConfig = updateAppTelemetryConfig;
            _topology = topology;
            _clusterNodeFactory = clusterNodeFactory;
            _getBucketFactory = getBucketFactory;
            _httpClusterMap = httpClusterMap;
            _timeProvider = timeProvider;
            _logger = logger;
            _redactor = redactor;
        }

        /// <summary>
        /// Looks up an open bucket by name.
        /// </summary>
        internal delegate bool TryGetBucket(string name, out BucketBase bucket);

        // When KV refuses the bucket, the open walks the seeds again after a wait that doubles from the first wait up
        // to the max wait, until KvConnectTimeout.
        private const int RefusedBucketFirstWaitMilliseconds = 32;
        private const int RefusedBucketMaxWaitMilliseconds = 4096;

        // The retry limit when KvConnectTimeout is infinite, which means a wrong bucket name does not wait forever.
        private static readonly TimeSpan RefusedBucketRetryLimit = TimeSpan.FromSeconds(10);

        internal async Task<IBucket> OpenAsync(string name)
        {
            // Read once, because the property throws after the context is disposed.
            var token = _getContextToken();
            var started = _timeProvider.GetTimestamp();
            var limit = _clusterOptions.KvConnectTimeout == Timeout.InfiniteTimeSpan
                ? RefusedBucketRetryLimit
                : _clusterOptions.KvConnectTimeout;
            var waitMilliseconds = RefusedBucketFirstWaitMilliseconds;

            while (true)
            {
                var walk = await OpenBucketOnSeedsAsync(name, token).ConfigureAwait(false);
                if (walk.Bucket != null)
                {
                    return walk.Bucket;
                }

                var left = limit - _timeProvider.GetElapsedTime(started);
                if (!walk.CanRetry || left <= TimeSpan.Zero)
                {
                    if (walk.Error != null)
                    {
                        throw walk.Error;
                    }
                    throw new BucketNotFoundException(name);
                }

                // The wait runs outside the open lock, so the opens of other buckets go on meanwhile.
                var wait = TimeSpan.FromMilliseconds(waitMilliseconds);
                if (wait > left)
                {
                    wait = left;
                }

                _logger.LogInformation(LoggingEvents.BootstrapEvent,
                    "Bootstrapping: KV refused bucket {name} and no seed opened it. Trying again in {wait}.",
                    _redactor.MetaData(name), wait);
                await _timeProvider.Delay(wait, token).ConfigureAwait(false);
                waitMilliseconds = Math.Min(waitMilliseconds * 2, RefusedBucketMaxWaitMilliseconds);
            }
        }

        /// <summary>
        /// Walks the seeds once under the open lock and tries to open the bucket on each of them.
        /// </summary>
        private async Task<SeedWalk> OpenBucketOnSeedsAsync(string name, CancellationToken token)
        {
            Exception lastException = null;
            var refused = false;
            var denied = false;

            await _semaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                //Bucket was already created by the previously waiting thread
                if (_tryGetBucket(name, out var bucket))
                {
                    return new SeedWalk(bucket);
                }

                // One map wait for the whole walk, so the open lock is not held once per endpoint.
                var mapWait = new MapWaitBudget(_timeProvider, _clusterOptions.KvTimeout);
                foreach (var server in GetHostEndpointWithPorts(_clusterOptions.EnableTls))
                {
                    try
                    {
                        bucket = await CreateAndBootStrapBucketAsync(name, server, mapWait)
                            .ConfigureAwait(false);

                        if (_isDisposed())
                        {
                            // Some awaits in CreateAndBootStrapBucketAsync do not observe cancellation, for
                            // example the node connect and BootstrapAsync. So a bucket can bootstrap after
                            // Dispose() emptied Buckets. DisposeAsync() removes it from Buckets and the config
                            // handler. The check also stops the next endpoint from running on a disposed context.
                            await bucket.DisposeAsync().ConfigureAwait(false);
                            throw new ObjectDisposedException(nameof(ClusterContext));
                        }

                        return new SeedWalk(bucket);
                    }
                    catch (RateLimitedException)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        _logger.LogInformation(LoggingEvents.BootstrapEvent, e,
                            "Bootstrapping: cannot bootstrap bucket {name}.", name);
                        lastException = e;
                        // KV answers the bucket select with KeyNotFound when it has no ready bucket of that name,
                        // as for a bucket that was just created.
                        refused |= e is BucketNotFoundException { InnerException: DocumentNotFoundException };
                        denied |= e is AuthenticationFailureException;
                        if (_isDisposed())
                        {
                            // The context is disposed - whatever just failed, retrying another
                            // endpoint against a disposed context wastes work and risks surfacing an
                            // unrelated ObjectDisposedException (e.g. from touching the already-disposed
                            // _tokenSource) in place of this exception, which is the meaningful one.
                            throw;
                        }
                        if (e is System.Security.Authentication.AuthenticationException authException
                            && authException.Message.Contains("certificate"))
                        {
                            if (_clusterOptions.EffectiveEnableTls
                                && !_clusterOptions.TlsSettings.KvIgnoreRemoteCertificateNameMismatch
                                && _clusterOptions.TlsSettings.KvCertificateValidationCallback == null
                                && !_clusterOptions.IsCapella)
                            {
                                throw new Exceptions.InvalidArgumentException("When TLS is enabled, the cluster environment's security config must specify" +
                                          $" the {nameof(ClusterOptions.TlsSettings.KvCertificateValidationCallback)}" +
                                          $" or use {nameof(ClusterOptions.TlsSettings.KvIgnoreRemoteCertificateNameMismatch)}" +
                                          " (Unless connecting to cloud.couchbase.com.)", authException);
                            }
                        }
                    }
                }
            }
            finally
            {
                try
                {
                    _semaphore.Release();
                }
                catch (ObjectDisposedException)
                {
                    // The context was disposed while this call was in flight. There's no one left
                    // to release the semaphore for, and rethrowing here would mask the bucket or
                    // exception the try block above already produced.
                }
            }

            return new SeedWalk(lastException, canRetry: refused && !denied);
        }

        /// <summary>
        /// The outcome of one walk over the seeds. It holds the opened bucket, or the last error and whether the open
        /// may walk the seeds again.
        /// </summary>
        private sealed class SeedWalk
        {
            public SeedWalk(IBucket bucket)
            {
                Bucket = bucket;
            }

            public SeedWalk(Exception error, bool canRetry)
            {
                Error = error;
                CanRetry = canRetry;
            }

            public IBucket Bucket { get; }

            public Exception Error { get; }

            public bool CanRetry { get; }
        }

        /// <summary>
        /// The KV nodes of <see cref="ClusterTopology.ClusterNodesConfig"/>, the newest config of any kind. Without it, the KV nodes
        /// of <see cref="ClusterTopology.GlobalConfig"/>, and without that, the hosts of the connection string.
        /// </summary>
        private IEnumerable<HostEndpointWithPort> GetHostEndpointWithPorts(bool? enableTls)
        {
            var config = _topology.ClusterNodesConfig ?? _topology.GlobalConfig;
            if (config != null)
            {
                return config.GetBootstrapEndpoints(enableTls);
            }
            return _clusterOptions.ConnectionStringValue.GetBootstrapEndpoints(enableTls);
        }

        /// <param name="name">The name of the bucket.</param>
        /// <param name="endpoint">The node to bootstrap from.</param>
        /// <param name="mapWait">The time the walk over the seeds may still wait for a vBucket map. All endpoints of
        /// one walk share it.</param>
        /// <remarks>
        /// The open creates a node of its own on the endpoint, which selects the bucket on each connection. A refused
        /// bucket or a failed connect fails this endpoint. The other nodes of the bucket join and connect in the
        /// background, so the open waits only for this one. A failed open disposes only what it created.
        /// </remarks>
        private async Task<BucketBase> CreateAndBootStrapBucketAsync(string name, HostEndpointWithPort endpoint,
            MapWaitBudget mapWait)
        {
            // Read once, because the property throws after the context is disposed.
            var token = _getContextToken();
            var node = await _clusterNodeFactory.CreateAndConnectAsync(endpoint, null, name, token)
                .ConfigureAwait(false);

            BucketConfig config;
            BucketType type;
            BucketBase bucket;
            try
            {
                _logger.LogDebug("Bootstrapping {bucket}", name);
                config = await FetchBucketConfigAsync(node, name, token).ConfigureAwait(false);

                //Determine the bucket type to create based off the bucket capabilities
                type = config.BucketCapabilities.Contains("cccp") ? BucketType.Couchbase : BucketType.Memcached;

                // A Memcached bucket has no vBucket map.
                if (type == BucketType.Couchbase && !config.HasVBucketMap())
                {
                    config = await WaitForVBucketMapAsync(node, name, config, mapWait, token)
                        .ConfigureAwait(false);
                }

                var nodeAdapter = config.GetNodes().Find(x=>HostEndpointWithPort.Create(x, _clusterOptions) == endpoint);
                node.NodesAdapter = nodeAdapter ??
                                    throw new NullReferenceException($"Could not find an adapter for {endpoint}.");

                var bucketFactory = _getBucketFactory();
                bucket = bucketFactory.Create(name, type, config);
            }
            catch
            {
                node.Dispose();
                throw;
            }

            var bootstrapped = false;
            try
            {
                node.Owner = bucket;
                bucket.Nodes.Add(node);

                _logger.LogInformation("Bootstrapping: created a {bucketType} bucket for {name}.",
                    type.GetDescription(), _redactor.MetaData(name));

                await bucket.BootstrapAsync(node).ConfigureAwait(false);
                _registerBucket(bucket);
                _updateAppTelemetryConfig(bucket.CurrentConfig);
                bootstrapped = true;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Bootstrapping: could not bootstrap bucket {name}.",
                    _redactor.MetaData(name));
                throw;
            }
            finally
            {
                // Dispose removes the bucket and its nodes, and stops its config refresher.
                if (!bootstrapped)
                {
                    await bucket.DisposeAsync().ConfigureAwait(false);
                }
            }
            return bucket;
        }

        /// <summary>
        /// Fetches the config of a bucket from a node of the bucket over KV, or over HTTP when KV does not serve it, as
        /// for a Memcached bucket.
        /// </summary>
        private async Task<BucketConfig> FetchBucketConfigAsync(IClusterNode node, string name, CancellationToken token)
        {
            try
            {
                _logger.LogDebug("Bootstrapping: fetching the config using CCCP for bucket {name}.",
                    _redactor.MetaData(name));
                return await node.GetClusterMap(cancellationToken: token).ConfigureAwait(false);
            }
            catch (DocumentNotFoundException)
            {
                // KV does not serve the config, so the fetch goes on over HTTP.
            }

            _logger.LogInformation("Bootstrapping: switching to HTTP Streaming for bucket {name}.",
                _redactor.MetaData(name));
            return await _httpClusterMap.GetClusterMapAsync(name, node.EndPoint, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Fetches the config of a new bucket again until it has a vBucket map, or until <paramref name="mapWait"/>
        /// has no time left. With no map by then it throws <see cref="BucketNotFoundException"/>, so the open creates no
        /// bucket on this node. A failed fetch is retried while time is left.
        /// </summary>
        /// <remarks>
        /// Before 7.6.2 the server can send the config of a new bucket before it has built the map (MB-60405).
        /// The caller holds the open lock, so other bucket opens wait too.
        /// The budget limits the delays between fetches. Each fetch keeps its own timeout, so the last fetch can
        /// end after the budget.
        /// </remarks>
        private async Task<BucketConfig> WaitForVBucketMapAsync(IClusterNode node, string name, BucketConfig config,
            MapWaitBudget mapWait, CancellationToken token)
        {
            var left = mapWait.Start();
            if (left > TimeSpan.Zero)
            {
                _logger.LogInformation(
                    "Bootstrapping: the config of bucket {name} has no vBucket map yet. Waiting for it.",
                    _redactor.MetaData(name));

                var interval = _clusterOptions.ConfigPollFloorInterval > TimeSpan.Zero
                    ? _clusterOptions.ConfigPollFloorInterval
                    : ClusterOptions.DefaultConfigPollFloorInterval;
                do
                {
                    await _timeProvider.Delay(interval < left ? interval : left, token).ConfigureAwait(false);
                    try
                    {
                        config = await FetchBucketConfigAsync(node, name, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested && mapWait.Left > TimeSpan.Zero)
                    {
                        _logger.LogDebug(ex, "Bootstrapping: a config fetch for bucket {name} failed while " +
                            "waiting for a vBucket map. Trying again.", _redactor.MetaData(name));
                    }

                    left = mapWait.Left;
                }
                while (!config.HasVBucketMap() && left > TimeSpan.Zero);
            }

            if (!config.HasVBucketMap())
            {
                _logger.LogWarning("Bootstrapping: the config of bucket {name} has no vBucket map after the " +
                    "KvTimeout of {kvTimeout}. The bootstrap from this node fails.",
                    _redactor.MetaData(name), _clusterOptions.KvTimeout);
                throw new BucketNotFoundException(name);
            }

            return config;
        }

        /// <summary>
        /// The time one walk over the seeds may wait for a vBucket map, shared by every endpoint of the walk. It counts
        /// from the first config of the walk that has no map, so a slow failing endpoint before it does not use it.
        /// </summary>
        private sealed class MapWaitBudget(TimeProvider timeProvider, TimeSpan budget)
        {
            private long? _started;

            /// <summary>
            /// The time left. It is the full budget until <see cref="Start"/> runs.
            /// </summary>
            public TimeSpan Left
            {
                get
                {
                    if (_started is not { } started)
                    {
                        return budget;
                    }

                    var left = budget - timeProvider.GetElapsedTime(started);
                    return left > TimeSpan.Zero ? left : TimeSpan.Zero;
                }
            }

            /// <summary>
            /// Starts the budget on the first call, then returns the time left.
            /// </summary>
            public TimeSpan Start()
            {
                _started ??= timeProvider.GetTimestamp();
                return Left;
            }
        }

        public void Dispose() => _semaphore.Dispose();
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
