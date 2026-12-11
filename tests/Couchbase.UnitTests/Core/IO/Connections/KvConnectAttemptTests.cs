#nullable enable
using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Connections;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Connections
{
    // NCBC-4454. The RFC 0087 connection failure categories.
    public class KvConnectAttemptTests
    {
        public static TheoryData<Exception, string, string> Errors => new()
        {
            { new SocketException((int)SocketError.ConnectionRefused), "Tcp", "ConnectionRefused" },
            { new SocketException((int)SocketError.TimedOut), "Tcp", "ConnectTimeout" },
            { new SocketException((int)SocketError.HostUnreachable), "Tcp", "Other" },
            { new AuthenticationException("bad certificate"), "Tls", "TlsFailure" },
            { new IOException("handshake ended"), "Tls", "TlsFailure" },
            { new IOException("reset"), "Hello", "Other" },
            // A TLS 1.3 alert for a rejected client certificate arrives when HELLO reads.
            { new IOException("alert", new AuthenticationException("bad_certificate")), "Hello", "TlsFailure" },
            { new UnambiguousTimeoutException("hello"), "Hello", "ConnectTimeout" },
            { new AuthenticationFailureException("AUTH_ERROR"), "Auth", "AuthenticationFailure" },
            { new AuthenticationFailureException("NO_ACCESS"), "SelectBucket", "BucketNotAccessible" },
            { new Couchbase.Management.Buckets.BucketNotFoundException("b"), "SelectBucket", "BucketNotOnNode" },
            { new AggregateException(new SocketException((int)SocketError.ConnectionRefused)), "Tcp", "ConnectionRefused" },
            { new InvalidOperationException("other"), "Hello", "Other" },
        };

        [Theory]
        [MemberData(nameof(Errors))]
        public void Classify_GivesTheRfcCategory(Exception error, string stage, string expected)
        {
            var category = KvConnectAttempt.Classify(error, Stage(stage), deadlineExpired: false);
            Assert.Equal(expected, category.ToString());
        }

        // The shapes of a TLS 1.3 client certificate rejection at the HELLO read: the handshake has completed, and the
        // read cannot decrypt the server's alert. Seen on Linux (OpenSSL) against a server that requires a client
        // certificate from another CA. Windows gives a Win32Exception as the inner error.
        public static TheoryData<Exception, string, bool, string> TlsErrors => new()
        {
            { OpenSslAlert(), "Hello", true, "TlsFailure" },
            { new IOException("The decryption operation failed, see inner exception.",
                new System.ComponentModel.Win32Exception(-2146893018)), "Hello", true, "TlsFailure" },
            { OpenSslAlert(), "Auth", true, "TlsFailure" },
            // Without TLS there is no TLS layer, whatever the inner error is.
            { OpenSslAlert(), "Hello", false, "Other" },
            // A reset or a closed stream is not a TLS failure.
            { new IOException("reset", new SocketException((int)SocketError.ConnectionReset)), "Hello", true, "Other" },
            { new IOException("closed", new ObjectDisposedException("stream")), "Hello", true, "Other" },
            { new IOException("no inner error"), "Hello", true, "Other" },
        };

        [Theory]
        [MemberData(nameof(TlsErrors))]
        public void Classify_LateTlsAlert_IsTlsFailure(Exception error, string stage, bool usesTls, string expected)
        {
            var category = KvConnectAttempt.Classify(error, Stage(stage), deadlineExpired: false, usesTls);
            Assert.Equal(expected, category.ToString());
        }

        // The outer errors say only "see inner exception". The innermost names the server's alert.
        [Fact]
        public void TlsErrorText_IsTheInnermostError()
        {
            Assert.Equal("error:0A000418:SSL routines::tlsv1 alert unknown ca",
                KvConnectAttempt.TlsErrorText(OpenSslAlert(), new Couchbase.Core.Logging.Redactor(
                    Couchbase.Core.Logging.RedactionLevel.None)));
        }

        [Fact]
        public void TlsErrorText_RedactsTheHost()
        {
            var error = new AuthenticationException("Authentication failed, see inner exception.",
                new Exception("The remote certificate for db1.example.com is invalid."));

            Assert.Equal("The remote certificate for <sd>db1.example.com</sd> is invalid.",
                KvConnectAttempt.TlsErrorText(error, new Couchbase.Core.Logging.Redactor(
                    Couchbase.Core.Logging.RedactionLevel.Full), "db1.example.com"));
        }

        internal static IOException OpenSslAlert() =>
            new("The decryption operation failed, see inner exception.",
                new Exception("Decrypt failed with OpenSSL error - SSL_ERROR_SSL.",
                    new System.Security.Cryptography.CryptographicException(
                        "error:0A000418:SSL routines::tlsv1 alert unknown ca")));

        // When the attempt's deadline ends it, the category is ConnectTimeout, whatever error the cancel caused.
        [Fact]
        public void Classify_DeadlineExpired_IsConnectTimeout()
        {
            Assert.Equal(KvConnectFailureCategory.ConnectTimeout,
                KvConnectAttempt.Classify(new OperationCanceledException(), KvConnectStage.SelectBucket, deadlineExpired: true));
        }

        [Theory]
        [InlineData("Tcp", "tcp")]
        [InlineData("Tls", "tls")]
        [InlineData("Hello", "hello")]
        [InlineData("Auth", "auth")]
        [InlineData("SelectBucket", "select_bucket")]
        public void StageName_IsTheRfcName(string stage, string expected)
        {
            Assert.Equal(expected, KvConnectAttempt.StageName(Stage(stage)));
        }

        [Theory]
        [InlineData(12288, "TLSv1.3")]
        [InlineData(3072, "TLSv1.2")]
        [InlineData(768, "TLSv1.1")]
        [InlineData(192, "TLSv1.0")]
        [InlineData(0, "None")]
        public void ProtocolName_IsTheRfcName(int protocol, string expected)
        {
            Assert.Equal(expected, KvConnectAttempt.ProtocolName((System.Security.Authentication.SslProtocols)protocol));
        }

        // The enums are internal and test methods are public, so the theories pass their names.
        private static KvConnectStage Stage(string name) => (KvConnectStage)Enum.Parse(typeof(KvConnectStage), name);
    }
}
