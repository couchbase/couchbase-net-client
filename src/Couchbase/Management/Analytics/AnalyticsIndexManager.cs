#nullable enable
using Couchbase.Core.Diagnostics.PeriodicStats;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.Analytics;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Utils;
using Couchbase.Management.Analytics.Link;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace Couchbase.Management.Analytics
{
    internal class AnalyticsIndexManager : IAnalyticsIndexManager
    {
        /// <summary>
        /// Clock for the deadline of each request. Tests replace it.
        /// </summary>
        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

        private readonly ILogger<AnalyticsIndexManager> _logger;
        private readonly IAnalyticsClient _client;
        private readonly Redactor _redactor;
        private readonly IServiceUriProvider _serviceUriProvider;
        private readonly ICouchbaseHttpClientFactory _httpClientFactory;
        private readonly IRequestTracer _tracer;
        private readonly TimeSpan _managementTimeout;

        public AnalyticsIndexManager(ILogger<AnalyticsIndexManager> logger, IAnalyticsClient client, Redactor redactor,
            IServiceUriProvider serviceUriProvider, ICouchbaseHttpClientFactory httpClientFactory, IRequestTracer? tracer = null,
            ClusterOptions? clusterOptions = null)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
            _serviceUriProvider = serviceUriProvider ?? throw new ArgumentNullException(nameof(serviceUriProvider));
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
            _tracer = tracer ?? NoopRequestTracer.Instance;
            // RFC 0054: a call without a timeout uses the management timeout of the cluster.
            _managementTimeout = (clusterOptions ?? ClusterOptions.Default).ManagementTimeout;
        }

        public async Task CreateDataverseAsync(string dataverseName, CreateAnalyticsDataverseOptions? options = null)
        {
            options ??= new CreateAnalyticsDataverseOptions();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.CreateDataverse, options.RequestSpanValue)
                .WithCommonTags();
            _logger.LogInformation("Attempting to create dataverse with name {dataverseName}",
                _redactor.MetaData(dataverseName));

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.CreateDataverse,
                rootSpan);
            try
            {
                dataverseName = UncompoundName(dataverseName);
                var ignoreStr = options.IgnoreIfExistsValue ? " IF NOT EXISTS" : string.Empty;
                var statement = $"CREATE DATAVERSE {dataverseName}{ignoreStr}";

                await _client
                    .QueryAsync<dynamic>(statement, options.CreateAnalyticsOptions(_managementTimeout))
                    .ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (DataverseExistsException dat)
            {
                tracker.SetError(dat);
                _logger.LogError("Failed to create dataverse with name {dataverseName} because it already exists.",
                    _redactor.MetaData(dataverseName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to create dataverse with name {dataverseName}",
                    _redactor.MetaData(dataverseName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task DropDataverseAsync(string dataverseName, DropAnalyticsDataverseOptions? options = null)
        {
            options ??= new DropAnalyticsDataverseOptions();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.DropDataverse, options.RequestSpanValue)
                .WithCommonTags();
            _logger.LogInformation("Attempting to drop dataverse with name {dataverseName}",
                _redactor.MetaData(dataverseName));
            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.DropDataverse,
                rootSpan);
            try
            {
                dataverseName = UncompoundName(dataverseName);
                var ignoreStr = options.IgnoreIfNotExistsValue ? " IF EXISTS" : string.Empty;
                var statement = $"DROP DATAVERSE {dataverseName}{ignoreStr}";

                await _client.QueryAsync<dynamic>(statement, options.CreateAnalyticsOptions(_managementTimeout))
                    .ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (DataverseNotFoundException dat)
            {
                tracker.SetError(dat);
                _logger.LogError("Failed to drop dataverse with name {dataverseName} because it does not exists.",
                    _redactor.MetaData(dataverseName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to drop dataverse with name {dataverseName}",
                    _redactor.MetaData(dataverseName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task CreateDatasetAsync(string datasetName, string bucketName, CreateAnalyticsDatasetOptions? options = null)
        {
            options ??= new CreateAnalyticsDatasetOptions();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.CreateDataset, options.RequestSpanValue)
                .WithCommonTags();
            _logger.LogInformation("Attempting to create dataSet with name {dataverseName} on {bucketName}",
                _redactor.MetaData(datasetName), _redactor.MetaData(bucketName));
            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.CreateDataset,
                rootSpan);
            try
            {
                datasetName = DataSetWithDataVerse(datasetName, options.DataverseNameValue);

                if (string.IsNullOrWhiteSpace(bucketName))
                {
                    throw new InvalidArgumentException("bucketName is a required parameter");
                }

                var ignoreStr = options.IgnoreIfExistsValue ? "IF NOT EXISTS " : string.Empty;
                var whereStr = string.Empty;
                var conditionValue = options.ConditionValue;
                if (!string.IsNullOrWhiteSpace(conditionValue))
                {
                    if (!conditionValue!.ToLowerInvariant().Trim().StartsWith("where"))
                    {
                        whereStr += " WHERE";
                    }

                    whereStr += conditionValue.StartsWith(" ") ? conditionValue : " " + conditionValue;
                }

                var statement = $"CREATE DATASET {ignoreStr}{datasetName} ON {bucketName.EscapeIfRequired()}{whereStr}";

                await _client
                    .QueryAsync<dynamic>(statement, options.CreateAnalyticsOptions(_managementTimeout))
                    .ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (DatasetExistsException dat)
            {
                tracker.SetError(dat);
                _logger.LogError("Failed to create dataset with name {datasetName} because it already exists on {bucketName}.",
                    _redactor.MetaData(datasetName), _redactor.MetaData(bucketName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to create dataset with name {datasetName} on {bucketName}",
                    _redactor.MetaData(datasetName), _redactor.MetaData(bucketName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task DropDatasetAsync(string datasetName, DropAnalyticsDatasetOptions? options = null)
        {
            options ??= new DropAnalyticsDatasetOptions();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.DropDataset, options.RequestSpanValue)
                .WithCommonTags();
            _logger.LogInformation("attempting to drop dataset {datasetName}", _redactor.MetaData(datasetName));
            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.DropDataset,
                rootSpan);
            try
            {
                datasetName = DataSetWithDataVerse(datasetName, options.DataverseNameValue);

                var ignoreStr = options.IgnoreIfNotExistsValue ? " IF EXISTS" : string.Empty;
                var statement = $"DROP DATASET {datasetName}{ignoreStr}";
                await _client
                    .QueryAsync<dynamic>(statement, options.CreateAnalyticsOptions(_managementTimeout))
                    .ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (DatasetNotFoundException dat)
            {
                tracker.SetError(dat);
                _logger.LogError("Failed to drop dataset with name {datasetName} as it does not exist. ",
                    _redactor.MetaData(datasetName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to drop dataset with name {datasetName} ",
                    _redactor.MetaData(datasetName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task<IEnumerable<AnalyticsDataset>> GetAllDatasetsAsync(GetAllAnalyticsDatasetsOptions? options = null)
        {
            options ??= new GetAllAnalyticsDatasetsOptions();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.GetAllDatasets, options.RequestSpanValue)
                .WithCommonTags();
            _logger.LogInformation("Retrieving all datasets.");
            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.GetAllDatasets,
                rootSpan);
            try
            {
                var statement = "SELECT d.* FROM Metadata.`Dataset` d WHERE d.DataverseName <> \"Metadata\"";
                // Not using the extension method with Action<QueryOptions> as it interferes with unit tests on
                // methods where we care about the result.
                var result = await _client
                    .QueryAsync<AnalyticsDataset>(statement, options.CreateAnalyticsOptions(_managementTimeout))
                    .ConfigureAwait(false);

                var dataSets = new List<AnalyticsDataset>();
                await foreach (var row in result.Rows.ConfigureAwait(false))
                {
                    dataSets.Add(row);
                }

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                return dataSets;
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to retrieve data sets.");

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task CreateIndexAsync(string datasetName, string indexName, Dictionary<string, string> fields, CreateAnalyticsIndexOptions? options = null)
        {
            options ??= new CreateAnalyticsIndexOptions();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.CreateIndex, options.RequestSpanValue)
                .WithCommonTags();
            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.CreateIndex,
                rootSpan);
            try
            {
                datasetName = DataSetWithDataVerse(datasetName, options.DataverseNameValue);

                if (string.IsNullOrWhiteSpace(indexName))
                {
                    throw new InvalidArgumentException("indexName is a required parameter");
                }

                if (!fields.Any())
                {
                    throw new InvalidArgumentException("At least one field is required.");
                }

                var joinedFields = $"({string.Join(", ", fields.Select(x => $"{x.Key}: {x.Value}"))})";
                _logger.LogInformation("Attempting to create index {indexName} on {datasetName} {fields}",
                    _redactor.MetaData(indexName),
                    _redactor.MetaData(datasetName),
                    _redactor.MetaData(joinedFields));
                var ignoreStr = options.IgnoreIfExistsValue ? "IF NOT EXISTS " : string.Empty;
                var statement = $"CREATE INDEX {indexName.EscapeIfRequired()} {ignoreStr}ON {datasetName} {joinedFields}";

                await _client
                    .QueryAsync<dynamic>(statement, options.CreateAnalyticsOptions(_managementTimeout))
                    .ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (IndexExistsException ind)
            {
                tracker.SetError(ind);
                _logger.LogError("Failed to create index with name {indexName} because it already exists on {datasetName}.",
                    _redactor.MetaData(indexName),
                    _redactor.MetaData(datasetName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to create index with name {indexName} on {datasetName}",
                    _redactor.MetaData(indexName),
                    _redactor.MetaData(datasetName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task DropIndexAsync(string datasetName, string indexName, DropAnalyticsIndexOptions? options = null)
        {
            options ??= new DropAnalyticsIndexOptions();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.DropIndex, options.RequestSpanValue)
                .WithCommonTags();
            _logger.LogInformation("Attempting to drop {indexName} on {datasetName}",
                _redactor.MetaData(indexName),
                _redactor.MetaData(datasetName));
            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.DropIndex,
                rootSpan);
            try
            {
                datasetName = DataSetWithDataVerse(datasetName, options.DataverseNameValue);

                if (string.IsNullOrWhiteSpace(indexName))
                {
                    throw new InvalidArgumentException("indexName is a required parameter");
                }

                var ignoreStr = options.IgnoreIfNotExistsValue ? " IF EXISTS" : string.Empty;
                var statement = $"DROP INDEX {datasetName}.{indexName.EscapeIfRequired()}{ignoreStr}";

                await _client
                    .QueryAsync<dynamic>(statement, options.CreateAnalyticsOptions(_managementTimeout))
                    .ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (IndexNotFoundException ind)
            {
                tracker.SetError(ind);
                _logger.LogError("Failed to drop index with name {indexName} because it does not exist on {datasetName}.",
                    _redactor.MetaData(indexName),
                    _redactor.MetaData(datasetName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to drop index with name {indexName} on {datasetName}",
                    _redactor.MetaData(indexName),
                    _redactor.MetaData(datasetName));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task<IEnumerable<AnalyticsIndex>> GetAllIndexesAsync(GetAllAnalyticsIndexesOptions? options = null)
        {
            options ??= new GetAllAnalyticsIndexesOptions();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.GetAllIndexes, options.RequestSpanValue)
                .WithCommonTags();
            _logger.LogInformation("Attempting to retrieve all indexes.");

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.GetAllIndexes,
                rootSpan);
            try
            {
                var statement = "SELECT d.* FROM Metadata.`Index` d WHERE d.DataverseName <> \"Metadata\"";
                // Not using the extension method with Action<QueryOptions> as it interferes with unit tests on
                // methods where we care about the result.
                var result = await _client
                    .QueryAsync<AnalyticsIndex>(statement, options.CreateAnalyticsOptions(_managementTimeout))
                    .ConfigureAwait(false);

                var indexes = new List<AnalyticsIndex>();

                await foreach (var row in result.Rows.ConfigureAwait(false))
                {
                    indexes.Add(row);
                }

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                return indexes;
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to retrieve all indexes.");

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task ConnectLinkAsync(ConnectAnalyticsLinkOptions? options = null)
        {
            options ??= new ConnectAnalyticsLinkOptions();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.ConnectLink, options.RequestSpanValue)
                .WithCommonTags();
            _logger.LogInformation("Attempting to connect link {linkName}", _redactor.MetaData(options.LinkNameValue));

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.ConnectLink,
                rootSpan);
            try
            {
                var statement = $"CONNECT LINK {options.LinkNameValue.EscapeIfRequired()}";

                await _client
                    .QueryAsync<dynamic>(statement, options.CreateAnalyticsOptions(_managementTimeout))
                    .ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (LinkNotFoundException lin)
            {
                tracker.SetError(lin);
                _logger.LogError("Could not find link {linkName}", _redactor.MetaData(options.LinkNameValue));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to create link {linkName}", _redactor.MetaData(options.LinkNameValue));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task DisconnectLinkAsync(DisconnectAnalyticsLinkOptions? options = null)
        {
            options ??= new DisconnectAnalyticsLinkOptions();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.DisconnectLink, options.RequestSpanValue)
                .WithCommonTags();
            _logger.LogInformation("Attempting to disconnect link {linkName}", _redactor.MetaData(options.LinkNameValue));

            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.DisconnectLink,
                rootSpan);
            try
            {
                var statement = $"DISCONNECT LINK {options.LinkNameValue.EscapeIfRequired()}";

                await _client
                    .QueryAsync<dynamic>(statement, options.CreateAnalyticsOptions(_managementTimeout))
                    .ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (LinkNotFoundException lin)
            {
                tracker.SetError(lin);
                _logger.LogError("Could not find link {linkName}", _redactor.MetaData(options.LinkNameValue));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
            catch (Exception exception)
            {
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to disconnect link {linkName}", _redactor.MetaData(options.LinkNameValue));

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task<Dictionary<string, int>> GetPendingMutationsAsync(GetPendingAnalyticsMutationsOptions? options = null)
        {
            options ??= new GetPendingAnalyticsMutationsOptions();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.GetPendingMutations, options.RequestSpanValue)
                .WithCommonTags();
            _logger.LogInformation("Getting pending mutations.");
            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.GetPendingMutations,
                rootSpan);
            try
            {
                var builder = new UriBuilder(_serviceUriProvider.GetRandomManagementUri());
                builder.Path += "analytics/node/agg/stats/remaining";
                var uri = builder.Uri;

                rootSpan.WithRemoteAddress(uri);

                using var cts = CancellationTokenPairSource.FromTimeout(TimeProvider,
                    options.TimeoutValue is { } timeout && timeout != TimeSpan.Zero ? timeout : _managementTimeout,
                    options.TokenValue);
                using var httpClient = _httpClientFactory.Create(StatsService.Management);
                var result = await httpClient.GetAsync(uri, cts.Token).WithCallerCancellation(options.TokenValue).ConfigureAwait(false);
                result.EnsureSuccessStatusCode();
                var content = await result.Content.ReadAsStringAsync().ConfigureAwait(false);
                var json = JToken.Parse(content);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                return parseResult(json);
            }
            catch (Exception exception)
            {
                _httpClientFactory.RecordError(StatsService.Management, exception, options.TokenValue, readOnly: true);
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to retrieve pending mutations.");

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }
        public async Task CreateLinkAsync(AnalyticsLink link, CreateAnalyticsLinkOptions? options = null)
        {
            link.ValidateForRequest();
            options ??= new();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.CreateLink, options.RequestSpanValue)
                .WithCommonTags();
            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.CreateLink,
                rootSpan);
            try
            {
                var builder = new UriBuilder(_serviceUriProvider.GetRandomAnalyticsUri());
                builder.Path = link.ManagementPath;
                var uri = builder.Uri;

                rootSpan.WithRemoteAddress(uri);

                var formContent = new FormUrlEncodedContent(link.FormData);
                using var cts = CancellationTokenPairSource.FromTimeout(TimeProvider, _managementTimeout, options.CancellationToken);
                using var httpClient = _httpClientFactory.Create(StatsService.Analytics);
                var result = await httpClient.PostAsync(uri, formContent, cts.Token).WithCallerCancellation(options.CancellationToken).ConfigureAwait(false);
                await HandleLinkManagementResultErrors(result, link).ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (Exception exception)
            {
                _httpClientFactory.RecordError(StatsService.Analytics, exception, options.CancellationToken, readOnly: false);
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to create link.");

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task ReplaceLinkAsync(AnalyticsLink link, ReplaceAnalyticsLinkOptions? options = null)
        {
            link.ValidateForRequest();
            options ??= new();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.ReplaceLink, options.RequestSpanValue)
                .WithCommonTags();
            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.ReplaceLink,
                rootSpan);
            try
            {
                var builder = new UriBuilder(_serviceUriProvider.GetRandomAnalyticsUri());
                builder.Path = link.ManagementPath;
                var uri = builder.Uri;

                rootSpan.WithRemoteAddress(uri);

                var formContent = new FormUrlEncodedContent(link.FormData);
                using var cts = CancellationTokenPairSource.FromTimeout(TimeProvider, _managementTimeout, options.CancellationToken);
                using var httpClient = _httpClientFactory.Create(StatsService.Analytics);
                var result = await httpClient.PutAsync(uri, formContent, cts.Token).WithCallerCancellation(options.CancellationToken).ConfigureAwait(false);
                var responseBody = await result.Content.ReadAsStringAsync().ConfigureAwait(false);
                await HandleLinkManagementResultErrors(result, link).ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (Exception exception)
            {
                _httpClientFactory.RecordError(StatsService.Analytics, exception, options.CancellationToken, readOnly: false);
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to replace link.");

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task DropLinkAsync(string linkName, string dataverseName, DropAnalyticsLinkOptions? options = null)
        {
            _ = linkName ?? throw new ArgumentNullException(nameof(linkName));
            _ = dataverseName ?? throw new ArgumentNullException(nameof(dataverseName));
            options ??= new();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.DropLink, options.RequestSpanValue)
                .WithCommonTags();
            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.DropLink,
                rootSpan);
            try
            {
                var dummy = new GeneralAnalyticsLinkResponse(linkName, dataverseName);
                var builder = new UriBuilder(_serviceUriProvider.GetRandomAnalyticsUri());
                builder.Path = dummy.ManagementPath;
                var uri = builder.Uri;

                rootSpan.WithRemoteAddress(uri);

                using var cts = CancellationTokenPairSource.FromTimeout(TimeProvider, _managementTimeout, options.CancellationToken);

                using var httpClient = _httpClientFactory.Create(StatsService.Analytics);
                var result = await httpClient.DeleteAsync(uri, cts.Token).WithCallerCancellation(options.CancellationToken).ConfigureAwait(false);
                await HandleLinkManagementResultErrors(result, linkName, dataverseName).ConfigureAwait(false);

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
            }
            catch (Exception exception)
            {
                _httpClientFactory.RecordError(StatsService.Analytics, exception, options.CancellationToken, readOnly: false);
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to delete link.");

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        public async Task<IEnumerable<AnalyticsLink>> GetLinks(GetAnalyticsLinksOptions? options = null)
        {
            options ??= new();

            using var rootSpan = _tracer.RequestSpan(OuterRequestSpans.ManagerSpan.Analytics.GetLinks, options.RequestSpanValue)
                .WithCommonTags();
            using var tracker = MetricTracker.Management.StartOperation(
                OuterRequestSpans.ManagerSpan.Analytics.GetLinks,
                rootSpan);
            try
            {
                var builder = new UriBuilder(_serviceUriProvider.GetRandomAnalyticsUri());
                var sb = new StringBuilder("analytics/link");
                if (!string.IsNullOrEmpty(options.DataverseName))
                {
                    sb.Append("/").Append(Uri.EscapeDataString(UncompoundName(options.DataverseName!)));
                    if (!string.IsNullOrEmpty(options.Name))
                    {
                        sb.Append("/").Append(Uri.EscapeDataString(options.Name!));
                    }
                }

                builder.Path = sb.ToString();
                if (!string.IsNullOrEmpty(options.LinkType))
                {
                    builder.Query = $"type={Uri.EscapeDataString(options.LinkType!)}";
                }

                using var cts = CancellationTokenPairSource.FromTimeout(TimeProvider, _managementTimeout, options.CancellationToken);

                using var httpClient = _httpClientFactory.Create(StatsService.Analytics);
                var uri = builder.Uri;

                rootSpan.WithRemoteAddress(uri);

                var result = await httpClient.GetAsync(uri, cts.Token).WithCallerCancellation(options.CancellationToken).ConfigureAwait(false);
                var responseBody = await result.Content.ReadAsStringAsync().ConfigureAwait(false);
                await HandleLinkManagementResultErrors(result, string.Empty, string.Empty).ConfigureAwait(false);
                var jarray = JArray.Parse(responseBody);
                var typedResults = jarray.Select<JToken, AnalyticsLink?>(token => token["type"]?.Value<string>() switch
                {
                    "s3" => token.ToObject<S3ExternalAnalyticsLinkResponse>()?.AsRequest(),
                    "couchbase" => token.ToObject<CouchbaseRemoteAnalyticsLinkResponse>()?.AsRequest(),
                    "azureblob" => token.ToObject<AzureBlobExternalAnalyticsLinkResponse>()?.AsRequest(),
                    _ => token.ToObject<GeneralAnalyticsLinkResponse>(),
                });

                rootSpan.SetStatus(RequestSpanStatusCode.Ok);
                return typedResults.Where(tr => tr != null).Select(tr => tr!);
            }
            catch (Exception exception)
            {
                _httpClientFactory.RecordError(StatsService.Analytics, exception, options.CancellationToken, readOnly: true);
                tracker.SetError(exception);
                _logger.LogError(exception, "Failed to delete link.");

                rootSpan.SetStatus(RequestSpanStatusCode.Error);

                throw;
            }
        }

        private Task HandleLinkManagementResultErrors(HttpResponseMessage result, AnalyticsLink link) => HandleLinkManagementResultErrors(result, link.Name, link.Dataverse);

        private async Task HandleLinkManagementResultErrors(HttpResponseMessage result, string linkName, string dataverseName)
        {
            if (!result.IsSuccessStatusCode)
            {
                var body = new StringBuilder(await result.Content.ReadAsStringAsync().ConfigureAwait(false));
                body.Replace(linkName, _redactor.MetaData(linkName).ToString())
                    .Replace(dataverseName, _redactor.MetaData(dataverseName).ToString());

                var message = body.ToString();
                switch (result.StatusCode)
                {
                    case System.Net.HttpStatusCode.BadRequest:
                        if (message.StartsWith("24006:"))
                        {
                            throw new LinkNotFoundException(message);
                        }
                        else
                        {
                            throw new InvalidArgumentException(message);
                        }
                    case System.Net.HttpStatusCode.Conflict:
                        throw new LinkExistsException(message);
                    case System.Net.HttpStatusCode.NotFound:
                        if (message.Contains("dataverse") == true)
                        {
                            throw new DataverseNotFoundException(message);
                        }
                        else goto default;
                    default:
                        throw new CouchbaseException($"Create link failed due to {result.StatusCode}");
                }
            }
        }


        private Dictionary<string, int> parseResult(JToken json)
        {
            var dictionary = new Dictionary<string, int>();
            foreach (var token in json.Children())
            {
                foreach (var child in token.Children())
                {
                    foreach (var prop in child.Children<JProperty>())
                    {
                        dictionary.Add(prop.Name, int.Parse(prop.Value.ToString()));
                    }
                }
            }
            return dictionary;
        }


        private string UncompoundName(string dataverseName)
        {
            if (string.IsNullOrWhiteSpace(dataverseName))
            {
                throw new InvalidArgumentException("dataverseName is a required parameter");
            }

            if (!dataverseName.Contains('/'))
            {
                return dataverseName.EscapeIfRequired();
            }

            var pieces = dataverseName.Split('/');
            return string.Join(".", pieces.Select(p => p.EscapeIfRequired()));
        }

        private string DataSetWithDataVerse(string datasetName, string? dataverseName)
        {
            if (string.IsNullOrWhiteSpace(datasetName))
            {
                throw new InvalidArgumentException("datasetName is a required parameter");
            }

            return string.IsNullOrWhiteSpace(dataverseName) ?
                           datasetName.EscapeIfRequired() :
                           $"{UncompoundName(dataverseName!)}.{datasetName.EscapeIfRequired()}";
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
