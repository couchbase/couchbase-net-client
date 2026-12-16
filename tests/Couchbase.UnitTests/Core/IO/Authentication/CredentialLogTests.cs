#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.IO.Authentication.X509;
using Couchbase.Core.Logging;
using Couchbase.UnitTests.Helpers;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Authentication
{
    // NCBC-4454. RFC 0087: an update of the credentials logs one INFO line with the identity, and for a JWT its
    // expiry. It never logs the credential, nor any other claim of a JWT.
    public class CredentialLogTests
    {
        private static readonly Redactor NoRedaction = new(RedactionLevel.None);

        [Fact]
        public void Password_GivesTheUserAsUserData()
        {
            var text = CredentialLog.Identity(new PasswordAuthenticator("app-user", "s3cret"), new Redactor(RedactionLevel.Full));

            Assert.Equal("user [<ud>app-user</ud>]", text);
        }

        [Fact]
        public void Jwt_GivesItsExpiry_AndNoOtherClaim()
        {
            var token = Jwt("{\"sub\":\"alice@example.com\",\"exp\":1796295600,\"name\":\"Alice\"}");

            var text = CredentialLog.Identity(new JwtAuthenticator(token), NoRedaction);

            Assert.Equal("JWT (expires 2026-12-03T11:00:00Z)", text);
        }

        [Theory]
        [InlineData("not-a-jwt")]
        [InlineData("a.b.c")]
        [InlineData("a.e30.c")]
        [InlineData("a.WzFd.c")]
        [InlineData("a.eyJleHAiOiJzb29uIn0.c")]
        public void Jwt_WithNoReadableExpiry_GivesJwt(string token)
        {
            Assert.Equal("JWT", CredentialLog.Identity(new JwtAuthenticator(token), NoRedaction));
        }

        // The payload is base64url, with no padding.
        [Fact]
        public void TryReadExpiry_ReadsBase64Url()
        {
            // "?>" makes '/' and '+' in plain base64, so '_' and '-' in base64url.
            var token = Jwt("{\"exp\":1796295600,\"x\":\"?>?>\"}");
            Assert.Contains("-", token);
            Assert.Contains("_", token.Split('.')[1]);

            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796295600), CredentialLog.TryReadExpiry(token));
        }

        [Fact]
        public void Certificate_GivesTheKindOfCredential()
        {
            var authenticator = new CertificateAuthenticator(Mock.Of<ICertificateFactory>());

            Assert.Equal("client certificate", CredentialLog.Identity(authenticator, NoRedaction));
        }

        [Fact]
        public void Updated_LogsOneInfoLine()
        {
            var logger = new ListLogger<CredentialLogTests>();

            CredentialLog.Updated(logger, NoRedaction, new PasswordAuthenticator("app-user", "s3cret"));

            var entry = Assert.Single(logger.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Equal("Credentials updated: user [app-user]", entry.Message);
        }

        // Logging must never affect the handling of the credentials.
        [Fact]
        public void Updated_LoggerThrows_DoesNotThrow()
        {
            var logger = new Mock<ILogger>();
            logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
            logger.Setup(l => l.Log(It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
                .Throws(new IOException("log sink failed"));

            CredentialLog.Updated(logger.Object, NoRedaction, new PasswordAuthenticator("app-user", "s3cret"));
        }

        internal static string Jwt(string payload) =>
            "eyJhbGciOiJIUzI1NiJ9." +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_') +
            ".c2lnbmF0dXJl";
    }
}
