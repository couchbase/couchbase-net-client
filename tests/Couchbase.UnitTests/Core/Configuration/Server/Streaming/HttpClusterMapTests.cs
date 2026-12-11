using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Xunit;

namespace Couchbase.UnitTests.Core.Configuration.Server.Streaming
{
    public class HttpClusterMapTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        private const string PrivateLinkHost = "private-endpoint.ui0cn1dkh45zmrb.cloud.couchbase.com";

        [Fact]
        public async Task GetClusterMapAsync_GivesTheConfigOnTheNetworkOfTheSelector()
        {
            using var context = CreateContext();
            var clusterMap = CreateClusterMap(context, @"Documents\Configs\private-link.json");

            var config = await clusterMap.GetClusterMapAsync("default", new HostEndpoint("10.0.0.5", 8091),
                CancellationToken.None).WaitAsync(Deadline);

            Assert.Equal(NetworkResolution.External, config.NetworkResolution);
            Assert.Equal(new[] { $"{PrivateLinkHost}:11209", $"{PrivateLinkHost}:11210", $"{PrivateLinkHost}:11208" },
                config.VBucketServerMap.ServerList);
        }

        // The selector picked external, and no node of the fetched config has an external address.
        [Fact]
        public async Task GetClusterMapAsync_WithAnIgnoredConfig_GivesNull()
        {
            using var context = CreateContext();
            context.NetworkSelector.Select(ResourceHelper.ReadResource(@"Documents\Configs\private-link.json",
                InternalSerializationContext.Default.BucketConfig));
            var clusterMap = CreateClusterMap(context, @"Documents\Configs\config-with-ffmaps.json");

            var config = await clusterMap.GetClusterMapAsync("default", new HostEndpoint("10.0.0.5", 8091),
                CancellationToken.None).WaitAsync(Deadline);

            Assert.Null(config);
        }

        private static ClusterContext CreateContext()
        {
            var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
            options.NetworkResolution = NetworkResolution.External;
            options.EnableConfigPolling = false;
            return new ClusterContext(null, options);
        }

        private static HttpClusterMap CreateClusterMap(ClusterContext context, string configPath)
        {
            var json = ResourceHelper.ReadResource(configPath);
            var handler = FakeHttpMessageHandler.Create(_ =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            return new HttpClusterMap(new MockHttpClientFactory(() => new HttpClient(handler, false)), context);
        }
    }
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2026 Couchbase, Inc.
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
