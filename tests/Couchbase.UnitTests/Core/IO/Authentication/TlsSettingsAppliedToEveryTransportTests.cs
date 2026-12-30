#nullable enable

using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.IO.Authentication.X509;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Authentication;

/// <summary>
/// NCBC-4338 (CBSE-23828): every TlsSettings member applies to HTTP as it does to KV. The KV side is in
/// ConnectionFactoryTests.
/// </summary>
public class TlsSettingsAppliedToEveryTransportTests
{
#if NET8_0_OR_GREATER
    [Fact]
    public void PasswordAuthenticator_HttpHandler_UsesEnabledSslProtocols()
    {
        var options = new ClusterOptions().WithTlsSettings(s => s.EnabledSslProtocols = SslProtocols.Tls13);
        using var handler = new SocketsHttpHandler();

        new PasswordAuthenticator("u", "p")
            .AuthenticateHttpHandler(handler, options, Mock.Of<ICertificateValidationCallbackFactory>());

        Assert.Equal(SslProtocols.Tls13, handler.SslOptions.EnabledSslProtocols);
    }

    [Fact]
    public void CertificateAuthenticator_WithoutClientCertificates_HttpHandler_UsesEnabledSslProtocols()
    {
        var options = new ClusterOptions().WithTlsSettings(s => s.EnabledSslProtocols = SslProtocols.Tls13);
        var certificates = new Mock<ICertificateFactory>();
        certificates.Setup(f => f.GetCertificates()).Returns(new X509Certificate2Collection());
        using var handler = new SocketsHttpHandler();

        new CertificateAuthenticator(certificates.Object)
            .AuthenticateHttpHandler(handler, options, Mock.Of<ICertificateValidationCallbackFactory>());

        Assert.Equal(SslProtocols.Tls13, handler.SslOptions.EnabledSslProtocols);
    }
#endif
}
