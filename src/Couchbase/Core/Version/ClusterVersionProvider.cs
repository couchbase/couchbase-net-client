using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.IO.HTTP;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.Version
{
    /// <summary>
    /// Default implementation of <see cref="IClusterVersionProvider"/>.
    /// </summary>
    internal class ClusterVersionProvider : IClusterVersionProviderCancellable
    {
        /// <summary>
        /// Clock for the deadline of each request. Tests replace it.
        /// </summary>
        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

        private readonly ClusterContext _clusterContext;
        private readonly ILogger<ClusterVersionProvider> _logger;

        private ClusterVersion? _cachedVersion;

        public ClusterVersionProvider(ClusterContext clusterContext, ILogger<ClusterVersionProvider> logger)
        {
            _clusterContext = clusterContext ?? throw new ArgumentNullException(nameof(clusterContext));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <inheritdoc />
        public ValueTask<ClusterVersion?> GetVersionAsync() => GetVersionAsync(CancellationToken.None);

        /// <inheritdoc />
        public async ValueTask<ClusterVersion?> GetVersionAsync(CancellationToken cancellationToken)
        {
            var version = _cachedVersion;
            if (version != null)
            {
                return version;
            }

            var httpClient = _clusterContext.ServiceProvider.GetRequiredService<ICouchbaseHttpClientFactory>().Create();

            version = await GetVersionAsync(_clusterContext.Nodes.Select(p => p.ManagementUri).Distinct(), httpClient, cancellationToken)
                .ConfigureAwait(false);

            if (version != null)
            {
                _cachedVersion = version;
            }

            return version;
        }

        /// <inheritdoc />
        public void ClearCache()
        {
            _cachedVersion = null;
        }

        private async Task<ClusterVersion?> GetVersionAsync(IEnumerable<Uri> servers, HttpClient httpClient, CancellationToken cancellationToken)
        {
            if (servers == null)
            {
                throw new ArgumentNullException(nameof(servers));
            }

            foreach (var server in servers.ToList().Shuffle())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    _logger.LogTrace("Getting cluster version from {server}", server);

                    // The HTTP client has no timeout of its own, so a node that stalls ends at this deadline and
                    // the next node is tried.
                    using var attempt = TimeProvider.CreateCancellationTokenPairSource(
                        _clusterContext.ClusterOptions.ManagementTimeout, cancellationToken);
                    var config = await DownloadConfigAsync(httpClient, server, attempt.Token).ConfigureAwait(false);
                    if (config != null && config.Nodes != null)
                    {
                        ClusterVersion? compatibilityVersion = null;
                        foreach (var node in config.Nodes)
                        {
                            if (ClusterVersion.TryParse(node.Version, out ClusterVersion version) &&
                                (compatibilityVersion == null || version < compatibilityVersion))
                            {
                                compatibilityVersion = version;
                            }
                        }

                        if (compatibilityVersion != null)
                        {
                            return compatibilityVersion;
                        }
                    }
                }
                // Our own cancellation must propagate, not be swallowed as "couldn't reach this server"
                // and silently return null from the servers loop below.
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Unable to load config from {server}", server);
                }
            }

            // No version information could be loaded from any node
            _logger.LogDebug("Unable to get cluster version");
            return null;
        }

        protected virtual async Task<Pools> DownloadConfigAsync(HttpClient httpClient, Uri server, CancellationToken cancellationToken)
        {
            try
            {
                var uri = new Uri(server, "/pools/default");

                var response = await httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                using var responseBody = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

                return (await JsonSerializer.DeserializeAsync(responseBody, InternalSerializationContext.Default.Pools, cancellationToken)
                    .ConfigureAwait(false))!;
            }
            catch (AggregateException ex)
            {
                // Unwrap the aggregate exception
                throw new HttpRequestException(ex.InnerException?.Message, ex.InnerException);
            }
        }

        internal sealed class Pools
        {
            [JsonPropertyName("nodes")]
            public Node[]? Nodes { get; set; }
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
