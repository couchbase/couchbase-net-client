#nullable enable
using Couchbase.Core.Diagnostics.PeriodicStats;
using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using Couchbase.Core;
using Couchbase.Core.DI;
using Couchbase.Core.IO.HTTP;
using Xunit;

namespace Couchbase.UnitTests.Core
{
    // NCBC-4454. RFC 0087: each SDK instance (cluster object) has its own identifier, the first half of each
    // connection ID it sends to the server, so one search finds the instance in the SDK and the server logs.
    public class SdkInstanceIdTests
    {
        [Fact]
        public void FormatConnectionId_IsTheHelloForm()
        {
            var instance = new SdkInstanceId(0x00000f0c1a2b3c4d);

            Assert.Equal("00000f0c1a2b3c4d", instance.Text);
            Assert.Equal("00000f0c1a2b3c4d/000000000000a4f2", instance.FormatConnectionId(0xa4f2));
        }

        // Two cluster objects in one process have their own identifiers, even with the same options, and each
        // cluster's services get its own.
        [Fact]
        public void EachClusterContext_HasItsOwnInstance_InItsServices()
        {
            var options = new ClusterOptions().WithPasswordAuthentication("user", "password");
            using var first = new ClusterContext(new CancellationTokenSource(), options);
            using var second = new ClusterContext(new CancellationTokenSource(), options);

            Assert.NotEqual(first.InstanceId.Value, second.InstanceId.Value);
            Assert.Same(first.InstanceId, first.ServiceProvider.GetRequiredService<SdkInstanceId>());
            Assert.Same(second.InstanceId, second.ServiceProvider.GetRequiredService<SdkInstanceId>());
        }

        // The HTTP services send the same identifier in their connection ID header.
        [Fact]
        public void HttpConnectionIdHeader_HasTheInstance()
        {
            var instance = new SdkInstanceId(0x00000f0c1a2b3c4d);
            var service = new Service(new Factory(instance));

            using var client = service.Client();

            var header = Assert.Single(client.DefaultRequestHeaders.GetValues("cb-client-id"));
            Assert.Equal(instance.FormatConnectionId(service.ConnectionId), header);
        }

        private sealed class Service(ICouchbaseHttpClientFactory factory) : HttpServiceBase(factory)
        {
            protected override StatsService StatsService => StatsService.Query;

            public HttpClient Client() => CreateHttpClient();
        }

        private sealed class Factory(SdkInstanceId instance) : ICouchbaseHttpClientFactory
        {
            public HttpClient Create() => new();
            public HttpClient Create(StatsService service) => new();
            public void RecordError(StatsService service, Type errorType) { }
            public bool CountsErrors => false;
            public SdkInstanceId InstanceId => instance;
            public HttpCompletionOption DefaultCompletionOption => HttpCompletionOption.ResponseContentRead;
            public HttpMessageHandler Handler => throw new NotSupportedException();
        }
    }
}
