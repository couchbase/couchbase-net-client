#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Moq;
using Xunit;
using static Couchbase.UnitTests.Core.ClusterContextTestHelpers;

namespace Couchbase.UnitTests.Core.IO.Authentication
{
    // NCBC-4454. RFC 0087: when the server rejects the credentials, the log line gives the identity, the mechanism,
    // the status and the server's error ref and context. It never gives the credentials.
    public class SaslAuthenticationFailedTests
    {
        private const string ServerError =
            "{\"error\":{\"context\":\"Authentication failed.\",\"ref\":\"3b1f8e2a-6c4d-4b7e-9a51-2f0c7d8e6a14\"}}";

        private static readonly Redactor Full = new(RedactionLevel.Full);

        [Fact]
        public async Task Plain_Rejected_GivesTheUserAndTheMechanism()
        {
            var mechanism = new PlainSaslMechanism("app-user", "s3cret", NullLogger<PlainSaslMechanism>.Instance,
                NoopRequestTracer.Instance, Configurator());

            var authenticate = AssertCompleted(mechanism.AuthenticateAsync(RejectingConnection(ServerError)));
            var error = await Assert.ThrowsAsync<SaslAuthenticationFailedException>(() => authenticate);

            Assert.Equal(
                "user [<ud>app-user</ud>] using PLAIN: AUTH_ERROR (0x20), server ref 3b1f8e2a-6c4d-4b7e-9a51-2f0c7d8e6a14, server context \"Authentication failed.\"",
                error.Describe(Full));
            Assert.DoesNotContain("s3cret", error.Describe(new Redactor(RedactionLevel.None)));
            Assert.DoesNotContain("s3cret", error.Message);
        }

        // A JWT has no username, so the line gives the kind of credential, and never the token.
        [Fact]
        public async Task OAuthBearer_Rejected_GivesJwtAndTheMechanism()
        {
            const string token = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJhcHAifQ.c2lnbmF0dXJl";
            var mechanism = new OAuthBearerSaslMechanism(token, NullLogger<OAuthBearerSaslMechanism>.Instance,
                NoopRequestTracer.Instance, Configurator());

            var authenticate = AssertCompleted(mechanism.AuthenticateAsync(RejectingConnection(ServerError)));
            var error = await Assert.ThrowsAsync<SaslAuthenticationFailedException>(() => authenticate);

            var text = error.Describe(new Redactor(RedactionLevel.None));
            Assert.StartsWith("JWT using OAUTHBEARER: AUTH_ERROR (0x20), server ref 3b1f8e2a-", text);
            Assert.DoesNotContain("eyJ", text);
            Assert.DoesNotContain("eyJ", error.Message);
        }

        [Theory]
        [InlineData(null, null, null)]
        [InlineData("", null, null)]
        [InlineData("not json", null, null)]
        [InlineData("[1]", null, null)]
        [InlineData("{\"error\":\"text\"}", null, null)]
        [InlineData("{\"error\":{\"ref\":42,\"context\":\"\"}}", null, null)]
        [InlineData("{\"error\":{\"ref\":\"r1\"}}", "r1", null)]
        [InlineData("{\"error\":{\"context\":\"line\\n[INFO] forged\"}}", null, "line?[INFO] forged")]
        public void ParseServerError_ReadsOnlyAKvErrorAndMakesItSafe(string? reply, string? expectedRef,
            string? expectedContext)
        {
            var (serverRef, context) = SaslAuthenticationFailedException.ParseServerError(reply);

            Assert.Equal(expectedRef, serverRef);
            Assert.Equal(expectedContext, context);
        }

        [Fact]
        public void Describe_NoServerError_GivesTheStatusOnly()
        {
            var error = new SaslAuthenticationFailedException("m", "u", "SCRAM-SHA512", ResponseStatus.AuthStale, null);

            Assert.Equal("user [u] using SCRAM-SHA512: AUTH_STALE (0x1f)", error.Describe(new Redactor(RedactionLevel.None)));
        }

        private static IConnection RejectingConnection(string body)
        {
            var connection = new Mock<IConnection>();
            connection.SetupGet(c => c.ServerFeatures).Returns(ServerFeatureSet.Empty);
            connection.SetupProperty(c => c.EndpointState);
            connection
                .Setup(c => c.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IOperation>(),
                    It.IsAny<CancellationToken>()))
                .Returns((ReadOnlyMemory<byte> _, IOperation op, CancellationToken _) =>
                {
                    op.HandleOperationCompleted(Response(op, ResponseStatus.AuthenticationError, body));
                    return default;
                });
            return connection.Object;
        }

        private static SlicedMemoryOwner<byte> Response(IOperation op, ResponseStatus status, string body)
        {
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            var response = MemoryPool<byte>.Shared.RentAndSlice(HeaderOffsets.HeaderLength + bodyBytes.Length);
            var span = response.Memory.Span;
            span.Clear();
            span[HeaderOffsets.Magic] = (byte) Magic.ClientResponse;
            span[HeaderOffsets.Opcode] = (byte) op.OpCode;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(HeaderOffsets.Status), (ushort) status);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(HeaderOffsets.BodyLength), (uint) bodyBytes.Length);
            bodyBytes.CopyTo(span.Slice(HeaderOffsets.HeaderLength));
            return response;
        }

        private static OperationConfigurator Configurator() =>
            new(new LegacyTranscoder(), Mock.Of<IOperationCompressor>(),
                new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()), new BestEffortRetryStrategy());
    }
}
