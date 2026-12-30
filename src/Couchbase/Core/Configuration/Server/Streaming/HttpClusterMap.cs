using System;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.IO.HTTP;
using Couchbase.Utils;

namespace Couchbase.Core.Configuration.Server.Streaming
{
    /// <summary>
    /// For mocking/testing
    /// </summary>
    internal abstract class HttpClusterMapBase
    {
        /// <summary>
        /// Fetches the config of a bucket over HTTP.
        /// </summary>
        /// <returns>The config, or null when the config is ignored as no node has an address on the picked network.</returns>
        public abstract Task<BucketConfig> GetClusterMapAsync(string bucketName, HostEndpoint hostEndpoint,
            CancellationToken cancellationToken);
    }

    internal class HttpClusterMap : HttpClusterMapBase
    {
        /// <summary>
        /// Clock for the deadline of each request. Tests replace it.
        /// </summary>
        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

        private readonly ICouchbaseHttpClientFactory _httpClientFactory;
        public const string Path = "/pools/default/b/";
        private readonly ClusterContext _context;

        public HttpClusterMap(ICouchbaseHttpClientFactory httpClientFactory, ClusterContext context)
        {
            _httpClientFactory = httpClientFactory;
            _context = context;
        }

        public override async Task<BucketConfig> GetClusterMapAsync(string bucketName, HostEndpoint hostEndpoint,
            CancellationToken cancellationToken)
        {
            var uri = new UriBuilder
            {
                Scheme = _context.ClusterOptions.EffectiveEnableTls ? Uri.UriSchemeHttps : Uri.UriSchemeHttp,
                Host = hostEndpoint.Host,
                Port = _context.ClusterOptions.EffectiveEnableTls
                    ? _context.ClusterOptions.BootstrapHttpPortTls
                    : _context.ClusterOptions.BootstrapHttpPort,
                Path = Path + bucketName
            };

            // The HTTP client has no timeout of its own, and a caller can pass a token that has none either.
            using var deadline = TimeProvider.CreateCancellationTokenPairSource(
                _context.ClusterOptions.ManagementTimeout, cancellationToken);
            cancellationToken = deadline.Token;

            using var httpClient = _httpClientFactory.Create();

            using (var response = await httpClient.GetAsync(uri.Uri, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                return await ConfigParser.ParseBucketConfigAsync(stream, uri.Host, _context.NetworkSelector,
                    _context.ConfigReceiptLog,
                    new ConfigSource(new HostEndpointWithPort(uri.Host, uri.Port), ConfigSourceKind.HttpFetch),
                    bucketName, cancellationToken).ConfigureAwait(false);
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
