using System;
using System.Net.Http;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.IO.HTTP;

namespace Couchbase.UnitTests.Helpers
{
    public class MockHttpClientFactory : ICouchbaseHttpClientFactory
    {
        private readonly Func<HttpClient> _httpClientFactory;

        public MockHttpClientFactory(HttpClient httpClient)
            : this(() => httpClient)
        {
        }

        public MockHttpClientFactory(Func<HttpClient> httpClientFactory)
        {
            _httpClientFactory = httpClientFactory;
        }

        public HttpClient Create() => _httpClientFactory();

        // The stats service is internal, so this member is explicit.
        HttpClient ICouchbaseHttpClientFactory.Create(StatsService service) => _httpClientFactory();

        // The errors that the code under test counted, when a test sets a collector.
        internal PeriodicStatsCollector PeriodicStats { get; set; }

        void ICouchbaseHttpClientFactory.RecordError(StatsService service, Type errorType) =>
            PeriodicStats?.RecordError(service, errorType);

        bool ICouchbaseHttpClientFactory.CountsErrors => PeriodicStats is not null;

        public HttpCompletionOption DefaultCompletionOption { get; set; } = HttpCompletionOption.ResponseContentRead;
        public HttpMessageHandler Handler { get; }
        Couchbase.Core.SdkInstanceId ICouchbaseHttpClientFactory.InstanceId { get; } = new();
    }
}
