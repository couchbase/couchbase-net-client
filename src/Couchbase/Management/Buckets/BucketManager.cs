using System;
using Couchbase.Core.Diagnostics.PeriodicStats;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Management.Buckets
{
    internal class BucketManager : IBucketManager
    {
        /// <summary>
        /// Clock for the deadline of each request. Tests replace it.
        /// </summary>
        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

        private readonly IServiceUriProvider _serviceUriProvider;
        private readonly ICouchbaseHttpClientFactory _httpClientFactory;
        private readonly ILogger<BucketManager> _logger;
        private readonly Redactor _redactor;
        private readonly IRequestTracer _tracer;

        public BucketManager(IServiceUriProvider serviceUriProvider,
            ICouchbaseHttpClientFactory httpClientFactory,
            Redactor redactor,
            ILogger<BucketManager> logger,
            IRequestTracer? tracer = null)
        {
            _serviceUriProvider = serviceUriProvider ?? throw new ArgumentNullException(nameof(serviceUriProvider));
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
            _tracer = tracer ?? NoopRequestTracer.Instance;
        }

        private (IClusterNode, Uri) GetUri(string? bucketName = null)
        {
            var mgmtNode = _serviceUriProvider.GetRandomManagementNode();
            var builder = new UriBuilder(mgmtNode.ManagementUri)
            {
                Path = "pools/default/buckets"
            };

            if (!string.IsNullOrWhiteSpace(bucketName))
            {
                builder.Path += $"/{bucketName}";
            }

            return (mgmtNode, builder.Uri);
        }

        public async Task CreateBucketAsync(BucketSettings settings, CreateBucketOptions? options = null)
        {
            options ??= new CreateBucketOptions();
            var (mgmtNode, uri) = GetUri();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Bucket.CreateBucket, options.RequestSpanValue)
                .WithCommonTags()
                .WithRemoteAddress(uri);

            _logger.LogInformation("Attempting to create bucket with name {settings.Name} - {uri}",
                _redactor.MetaData(settings.Name), _redactor.SystemData(uri));

            var requestStopwatch = LightweightStopwatch.StartNew();
            TimeSpan? operationElapsed;

            using var cts = CancellationTokenPairSource.FromTimeout(TimeProvider, options.TimeoutValue, options.TokenValue);

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Bucket.CreateBucket,
                rootSpan,
                settings.Name);
            try
            {
                // create bucket
                var content = new FormUrlEncodedContent(settings!.ToFormValues());
                using var httpClient = _httpClientFactory.Create(StatsService.Management);
                requestStopwatch.Restart();
                var result = await httpClient.PostAsync(uri, content, cts.Token).WithCallerCancellation(options.TokenValue).ConfigureAwait(false);
                operationElapsed = requestStopwatch.Elapsed;

                MetricTracker.AppTelemetry.TrackOperation(
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid,
                    AppTelemetryServiceType.Management,
                    AppTelemetryCounterType.Total);

                if (result.IsSuccessStatusCode)
                {
                    rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                    return;
                }

                var body = await result.Content.ReadAsStringAsync().ConfigureAwait(false);
                var ctx = new ManagementErrorContext
                {
                    HttpStatus  = result.StatusCode,
                    Message = body,
                    Statement = _redactor.SystemDataString(uri.ToString())
                };

                //Throw specific exception if a rate limiting exception is thrown.
                result.ThrowIfRateLimitingError(body, ctx);

                if (result.StatusCode == HttpStatusCode.BadRequest)
                {
                    if (body.IndexOf("Bucket with given name already exists",
                        StringComparison.InvariantCultureIgnoreCase) >= 0)
                    {
                        var ex = new BucketExistsException(settings.Name);
                        rootSpan.SetStatus(RequestSpanStatusCode.Error);

                        throw ex;
                    }
                }

                //Throw any other error cases
                result.ThrowOnError(ctx);

                // fallback for things not caught above
                rootSpan.SetStatus(RequestSpanStatusCode.Error);
            }
            catch (BucketExistsException buc)
            {
                _httpClientFactory.RecordError(StatsService.Management, buc, options.TokenValue, readOnly: false);
                tracker.SetError(buc);
                _logger.LogError("Failed to create bucket with name {settings.Name} because it already exists",
                    _redactor.MetaData(settings.Name));
                rootSpan.SetStatus(RequestSpanStatusCode.Error);
                throw;
            }
            catch (Exception exception)
            {
                _httpClientFactory.RecordError(StatsService.Management, exception, options.TokenValue, readOnly: false);
                operationElapsed = requestStopwatch.Elapsed;
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to create bucket with name {settings.Name} - {uri}",
                    _redactor.MetaData(settings.Name), _redactor.SystemData(uri));

                MetricTracker.AppTelemetry.TrackError(
                    AppTelemetryServiceType.Management,
                    exception,
                    options.TimeoutValue,
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid);

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task UpdateBucketAsync(BucketSettings settings, UpdateBucketOptions? options = null)
        {
            options ??= new UpdateBucketOptions();
            var (mgmtNode, uri) = GetUri(settings.Name);

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Bucket.UpdateBucket, options.RequestSpanValue)
                .WithCommonTags()
                .WithRemoteAddress(uri);

            _logger.LogInformation("Attempting to upsert bucket with name {settings.Name} - {uri}",
                _redactor.MetaData(settings.Name), _redactor.SystemData(uri));
            var requestStopwatch = LightweightStopwatch.StartNew();
            TimeSpan? operationElapsed;

            using var cts = CancellationTokenPairSource.FromTimeout(TimeProvider, options.TimeoutValue, options.TokenValue);

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Bucket.UpdateBucket,
                rootSpan,
                settings.Name);

            try
            {
                // upsert bucket
                var content = new FormUrlEncodedContent(settings!.ToFormValues(isUpdate: true));
                using var httpClient = _httpClientFactory.Create(StatsService.Management);
                requestStopwatch.Restart();
                var result = await httpClient.PostAsync(uri, content, cts.Token).WithCallerCancellation(options.TokenValue).ConfigureAwait(false);
                operationElapsed = requestStopwatch.Elapsed;

                MetricTracker.AppTelemetry.TrackOperation(
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid,
                    AppTelemetryServiceType.Management,
                    AppTelemetryCounterType.Total);

                if (result.IsSuccessStatusCode)
                {
                    rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                    return;
                }

                var body = await result.Content.ReadAsStringAsync().ConfigureAwait(false);
                var ctx = new ManagementErrorContext
                {
                    HttpStatus = result.StatusCode,
                    Message = body,
                    Statement = _redactor.SystemDataString(uri.ToString())
                };

                //Throw specific exception if a rate limiting exception is thrown.
                result.ThrowIfRateLimitingError(body, ctx);

                //Throw any other error cases
                result.ThrowOnError(ctx);

                // fallback for things not caught above
                rootSpan.SetStatus(RequestSpanStatusCode.Error);
            }
            catch (Exception exception)
            {
                _httpClientFactory.RecordError(StatsService.Management, exception, options.TokenValue, readOnly: false);
                tracker.SetError(exception);
                operationElapsed = requestStopwatch.Elapsed;
                _logger.LogError(exception, "Failed to upsert bucket with name {settings.Name} - {uri}",
                    _redactor.MetaData(settings.Name), _redactor.SystemData(uri));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);
                MetricTracker.AppTelemetry.TrackError(
                    AppTelemetryServiceType.Management,
                    exception,
                    options.TimeoutValue,
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid);

                throw;
            }
        }

        public async Task DropBucketAsync(string bucketName, DropBucketOptions? options = null)
        {
            options ??= new DropBucketOptions();
            var (mgmtNode, uri) = GetUri(bucketName);

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Bucket.DropBucket, options.RequestSpanValue)
                .WithCommonTags()
                .WithRemoteAddress(uri);

            _logger.LogInformation("Attempting to drop bucket with name {BucketName} - {Uri}", _redactor.MetaData(bucketName), _redactor.SystemData(uri));

            var requestStopwatch = LightweightStopwatch.StartNew();
            TimeSpan? operationElapsed;
            using var cts = CancellationTokenPairSource.FromTimeout(TimeProvider, options.TimeoutValue, options.TokenValue);

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Bucket.DropBucket,
                rootSpan,
                bucketName);
            try
            {
                using var httpClient = _httpClientFactory.Create(StatsService.Management);
                requestStopwatch.Restart();
                var result = await httpClient.DeleteAsync(uri, cts.Token).WithCallerCancellation(options.TokenValue).ConfigureAwait(false);
                operationElapsed = requestStopwatch.Elapsed;

                MetricTracker.AppTelemetry.TrackOperation(
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid,
                    AppTelemetryServiceType.Management,
                    AppTelemetryCounterType.Total);

                if (result.IsSuccessStatusCode)
                {
                    rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                    return;
                }

                if (result.StatusCode == HttpStatusCode.NotFound)
                {
                    _logger.LogError("Unable to drop bucket with name {bucketName} because it does not exist",
                        _redactor.MetaData(bucketName));
                    var ex = new BucketNotFoundException(bucketName);

                    rootSpan.SetStatus(RequestSpanStatusCode.Error);

                    throw ex;
                }

                var body = await result.Content.ReadAsStringAsync().ConfigureAwait(false);
                var ctx = new ManagementErrorContext
                {
                    HttpStatus = result.StatusCode,
                    Message = body,
                    Statement = _redactor.SystemDataString(uri.ToString())
                };

                //Throw specific exception if a rate limiting exception is thrown.
                result.ThrowIfRateLimitingError(body, ctx);

                //Throw any other error cases
                result.ThrowOnError(ctx);

                // fallback for things not caught above
                rootSpan.SetStatus(RequestSpanStatusCode.Error);
            }
            catch (Exception exception)
            {
                _httpClientFactory.RecordError(StatsService.Management, exception, options.TokenValue, readOnly: false);
                operationElapsed = requestStopwatch.Elapsed;
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to drop bucket with name {bucketName}",
                    _redactor.MetaData(bucketName));

                MetricTracker.AppTelemetry.TrackError(
                    AppTelemetryServiceType.Management,
                    exception, options.TimeoutValue,
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid);

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task FlushBucketAsync(string bucketName, FlushBucketOptions? options = null)
        {
            options ??= new FlushBucketOptions();
            var (mgmtNode, uri) = GetUri(bucketName);
            var builder = new UriBuilder(uri);
            builder.Path = Path.Combine(builder.Path, "controller/doFlush");
            uri = builder.Uri;

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Bucket.FlushBucket, options.RequestSpanValue)
                .WithCommonTags()
                .WithRemoteAddress(uri);

            _logger.LogInformation("Attempting to flush bucket with name {BucketName} - {Uri}", _redactor.MetaData(bucketName), _redactor.SystemData(uri));

            var requestStopwatch = LightweightStopwatch.StartNew();
            TimeSpan? operationElapsed;
            using var cts = CancellationTokenPairSource.FromTimeout(TimeProvider, options.TimeoutValue, options.TokenValue);

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Bucket.FlushBucket,
                rootSpan,
                bucketName);
            try
            {
                using var httpClient = _httpClientFactory.Create(StatsService.Management);
                requestStopwatch.Restart();
                var result = await httpClient.PostAsync(uri, null!, cts.Token).WithCallerCancellation(options.TokenValue).ConfigureAwait(false);
                operationElapsed = requestStopwatch.Elapsed;

                MetricTracker.AppTelemetry.TrackOperation(
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid,
                    AppTelemetryServiceType.Management,
                    AppTelemetryCounterType.Total);

                if (result.IsSuccessStatusCode)
                {
                    rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                    return;
                }

                var body = await result.Content.ReadAsStringAsync().ConfigureAwait(false);
                var ctx = new ManagementErrorContext
                {
                    HttpStatus = result.StatusCode,
                    Message = body,
                    Statement = _redactor.SystemDataString(uri.ToString())
                };

                switch (result.StatusCode)
                {
                    case HttpStatusCode.NotFound:
                    {
                        var ex = new BucketNotFoundException(bucketName);
                        rootSpan.SetStatus(RequestSpanStatusCode.Error);

                        throw ex;
                    }
                    case HttpStatusCode.BadRequest:
                    {
                        var json = await result.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (json.IndexOf("Flush is disabled for the bucket", StringComparison.InvariantCultureIgnoreCase) >= 0)
                        {
                            var ex = new BucketIsNotFlushableException(bucketName);
                            rootSpan.SetStatus(RequestSpanStatusCode.Error);

                            throw ex;
                        }

                        break;
                    }
                }

                //Throw specific exception if a rate limiting exception is thrown.
                result.ThrowIfRateLimitingError(body, ctx);

                //Throw any other error cases
                result.ThrowOnError(ctx);

                // fallback
                rootSpan.SetStatus(RequestSpanStatusCode.Error);
            }
            catch (BucketNotFoundException buc)
            {
                _httpClientFactory.RecordError(StatsService.Management, buc, options.TokenValue, readOnly: false);
                tracker.SetError(buc);
                _logger.LogError("Unable to flush bucket with name {bucketName} because it does not exist",
                    _redactor.MetaData(bucketName));
                rootSpan.SetStatus(RequestSpanStatusCode.Error);
                throw;
            }
            catch (BucketIsNotFlushableException buc)
            {
                _httpClientFactory.RecordError(StatsService.Management, buc, options.TokenValue, readOnly: false);
                tracker.SetError(buc);
                _logger.LogError("Failed to flush bucket with name {bucketName} because it is not flushable",
                    _redactor.MetaData(bucketName));
                rootSpan.SetStatus(RequestSpanStatusCode.Error);
                throw;
            }
            catch (Exception exception)
            {
                _httpClientFactory.RecordError(StatsService.Management, exception, options.TokenValue, readOnly: false);
                tracker.SetError(exception);
                operationElapsed = requestStopwatch.Elapsed;
                _logger.LogError(exception, "Failed to flush bucket with name {bucketName}",
                    _redactor.MetaData(bucketName));

                MetricTracker.AppTelemetry.TrackError(
                    AppTelemetryServiceType.Management,
                    exception,
                    options.TimeoutValue,
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid);

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task<Dictionary<string, BucketSettings>> GetAllBucketsAsync(GetAllBucketsOptions? options = null)
        {
            options ??= new GetAllBucketsOptions();
            var (mgmtNode, uri) = GetUri();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Bucket.GetAllBuckets, options.RequestSpanValue)
                .WithCommonTags()
                .WithRemoteAddress(uri);

            _logger.LogInformation("Attempting to get all buckets - {uri}", _redactor.SystemData(uri));

            var requestStopwatch = LightweightStopwatch.StartNew();
            TimeSpan? operationElapsed;
            using var cts = CancellationTokenPairSource.FromTimeout(TimeProvider, options.TimeoutValue, options.TokenValue);

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Bucket.GetAllBuckets,
                rootSpan);

            try
            {
                using var httpClient = _httpClientFactory.Create(StatsService.Management);
                requestStopwatch.Restart();
                var result = await httpClient.GetAsync(uri, cts.Token).WithCallerCancellation(options.TokenValue).ConfigureAwait(false);
                operationElapsed = requestStopwatch.Elapsed;

                MetricTracker.AppTelemetry.TrackOperation(
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid,
                    AppTelemetryServiceType.Management,
                    AppTelemetryCounterType.Total);

                if (!result.IsSuccessStatusCode)
                {
                    var content = await result.Content.ReadAsStringAsync().ConfigureAwait(false);

                var ctx = new ManagementErrorContext
                {
                    HttpStatus = result.StatusCode,
                    Message = content,
                    Statement = _redactor.SystemDataString(uri.ToString())
                };

                //Throw specific exception if a rate limiting exception is thrown.
                result.ThrowIfRateLimitingError(content, ctx);

                    //Throw any other error cases
                    result.ThrowOnError(ctx);

                    rootSpan.SetStatus(RequestSpanStatusCode.Error);
                }

                using var contentStream = await result.Content.ReadAsStreamAsync().ConfigureAwait(false);
                var buckets = await JsonSerializer.DeserializeAsync(contentStream,
                    ManagementSerializerContext.Default.ListBucketSettings,
                    options.TokenValue).ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);

                return buckets!.ToDictionary(
                    p => p.Name,
                    p => p);
            }
            catch (Exception exception)
            {
                _httpClientFactory.RecordError(StatsService.Management, exception, options.TokenValue, readOnly: true);
                operationElapsed = requestStopwatch.Elapsed;
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to get all buckets - {uri}", _redactor.SystemData(uri));

                MetricTracker.AppTelemetry.TrackError(
                    AppTelemetryServiceType.Management,
                    exception,
                    options.TimeoutValue,
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid);

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task<BucketSettings> GetBucketAsync(string bucketName, GetBucketOptions? options = null)
        {
            if(bucketName == null) throw new ArgumentNullException(nameof(bucketName));
            options ??= new GetBucketOptions();
            var (mgmtNode, uri) = GetUri(bucketName);

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Bucket.GetBucket, options.RequestSpanValue)
                .WithCommonTags()
                .WithRemoteAddress(uri);

            _logger.LogInformation("Attempting to get bucket with name {bucketName} - {uri}",
                _redactor.MetaData(bucketName), _redactor.SystemData(uri));

            var requestStopwatch = LightweightStopwatch.StartNew();
            TimeSpan? operationElapsed;
            using var cts = CancellationTokenPairSource.FromTimeout(TimeProvider, options.TimeoutValue, options.TokenValue);

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Bucket.GetBucket,
                rootSpan,
                bucketName);
            try
            {
                using var httpClient = _httpClientFactory.Create(StatsService.Management);
                requestStopwatch.Restart();
                var result = await httpClient.GetAsync(uri, cts.Token).WithCallerCancellation(options.TokenValue).ConfigureAwait(false);
                operationElapsed = requestStopwatch.Elapsed;

                MetricTracker.AppTelemetry.TrackOperation(
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid,
                    AppTelemetryServiceType.Management,
                    AppTelemetryCounterType.Total);

                if (!result.IsSuccessStatusCode)
                {
                    var content = await result.Content.ReadAsStringAsync().ConfigureAwait(false);

                    var ctx = new ManagementErrorContext
                    {
                        HttpStatus = result.StatusCode,
                        Message = content,
                        Statement = _redactor.SystemDataString(uri.ToString())
                    };

                    if (result.StatusCode == HttpStatusCode.NotFound)
                    {
                        var ex = new BucketNotFoundException(bucketName)
                        {
                            Context = ctx
                        };
                        rootSpan.SetStatus(RequestSpanStatusCode.Error);

                        throw ex;
                    }

                    //Throw specific exception if a rate limiting exception is thrown.
                    result.ThrowIfRateLimitingError(content, ctx);

                    //Throw any other error cases
                    result.ThrowOnError(ctx);

                    rootSpan.SetStatus(RequestSpanStatusCode.Error);
                }

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);

                using var contentStream = await result.Content.ReadAsStreamAsync().ConfigureAwait(false);
                return (await JsonSerializer.DeserializeAsync(contentStream,
                    ManagementSerializerContext.Default.BucketSettings, options.TokenValue).ConfigureAwait(false))!;
            }
            catch (Exception exception)
            {
                _httpClientFactory.RecordError(StatsService.Management, exception, options.TokenValue, readOnly: true);
                operationElapsed = requestStopwatch.Elapsed;
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to get bucket with name {bucketName} - {uri}",
                    _redactor.MetaData(bucketName), _redactor.SystemData(uri));

                MetricTracker.AppTelemetry.TrackError(
                    AppTelemetryServiceType.Management,
                    exception,
                    options.TimeoutValue,
                    operationElapsed,
                    mgmtNode.NodesAdapter.CanonicalHostname,
                    mgmtNode.NodesAdapter.AlternateHostname,
                    mgmtNode.NodeUuid);

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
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
