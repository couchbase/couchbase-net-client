using System;
using System.Linq;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Test.Common.Fixtures;
using Couchbase.Utils;
using DnsClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Moq;
using Xunit;

namespace Couchbase.IntegrationTests.Core.IO.Authentication
{
    public class SaslTests : IClassFixture<ClusterFixture>
    {
        public SaslTests(ClusterFixture fixture)
        {
            _fixture = fixture;
        }

        private readonly ClusterFixture _fixture;

        [Fact]
        public async Task Authenticate_Connection()
        {
            var options = ClusterFixture.GetClusterOptions();
            options.WithConnectionString(ClusterFixture.GetSettings().ConnectionString);

            var ipEndPointService = new IpEndPointService(
                new DnsClientDnsResolver(new LookupClient(), new DotNetDnsClient(), new Mock<ILogger<DnsClientDnsResolver>>().Object));
            var factory = new ConnectionFactory(options, ipEndPointService,
                new Mock<ILogger<MultiplexingConnection>>().Object,
                new Mock<ILogger<SslConnection>>().Object,
                new Redactor(RedactionLevel.None),
                new Mock<CertificateValidationCallbackFactory>().Object,
                TimeProvider.System,
                new Couchbase.Core.SdkInstanceId());

            var endPoint = options.ConnectionStringValue.GetBootstrapEndpoints().First();

            var connection = await factory
                .CreateAndConnectAsync(endPoint, null)
                ;

            // config.json binds its username/password straight onto these two properties, and
            // nothing in the file supplies an Authenticator, so reading one here would get null.
            // The obsolete properties are the only place the raw credentials exist for this test.
#pragma warning disable CS0618
            var sha256Mechanism = new ScramShaMechanism(MechanismType.ScramSha256, options.Password,
                options.UserName, new Mock<ILogger<ScramShaMechanism>>().Object, NoopRequestTracer.Instance,
                new OperationConfigurator(new JsonTranscoder(), Mock.Of<IOperationCompressor>(),
                    new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                    new BestEffortRetryStrategy()));


#pragma warning restore CS0618

            await sha256Mechanism.AuthenticateAsync(connection);
        }
    }
}
