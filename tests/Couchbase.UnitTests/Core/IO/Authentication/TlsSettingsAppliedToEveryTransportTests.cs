#nullable enable

using System;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.IO.Authentication.X509;
using Couchbase.Core.IO.Connections;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Authentication;

/// <summary>
/// NCBC-4338 (CBSE-23828): every TlsSettings member applies to KV and HTTP on every target framework.
/// </summary>
public class TlsSettingsAppliedToEveryTransportTests
{
    /// <summary>
    /// The KV connection must use TlsSettings' KV callback on every target framework. The meaningful run is
    /// net48 (the netstandard2.0 build), where AuthenticateAsClientAsync takes no callback: before the fix the
    /// handshake ran with no callback, and the self-signed certificate below was rejected by the OS.
    /// </summary>
    [Fact]
    public async Task KvSslStream_UsesTheKvCertificateCallback()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Re-import from PFX so that SChannel (Windows) has a usable private key for the server side.
        var pfx = ephemeral.Export(X509ContentType.Pfx);
#if NET9_0_OR_GREATER
        using var serverCert = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
#else
        using var serverCert = new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.Exportable);
#endif

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            using var serverSsl = new SslStream(accepted.GetStream(), false);
            try
            {
                await serverSsl.AuthenticateAsServerAsync(serverCert, false, SslProtocols.Tls12, false).ConfigureAwait(false);
            }
            catch
            {
                // The client may abort the handshake. That is reported by the client side below.
            }
        });

        var invoked = false;
        var callbackFactory = new Mock<ICertificateValidationCallbackFactory>();
        callbackFactory.Setup(f => f.CreateForKv())
            .Returns(new RemoteCertificateValidationCallback((_, _, _, _) =>
            {
                invoked = true;
                return true;
            }));

        var options = new ClusterOptions();
        options.TlsSettings.EnabledSslProtocols = SslProtocols.Tls12;

        Exception? handshakeError = null;
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var ssl = ConnectionFactory.CreateKvSslStream(client.GetStream(), callbackFactory.Object);
            try
            {
                await new PasswordAuthenticator("u", "p")
                    .AuthenticateSslStream(ssl, "localhost", options, callbackFactory.Object, CancellationToken.None);
            }
            catch (Exception e)
            {
                handshakeError = e;
            }
        }

        listener.Stop();
        await serverTask;

        Assert.True(invoked, $"The KV certificate validation callback was not invoked. Handshake error: {handshakeError}");
        Assert.Null(handshakeError);
    }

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
