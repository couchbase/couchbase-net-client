using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.Analytics;
using Couchbase.Core.IO.Serializers;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

#nullable enable

namespace Couchbase.UnitTests.Analytics
{
    /// <summary>
    /// RFC 0057 (request body) and RFC 0058 (errors) for an analytics query over HTTP.
    /// </summary>
    public class AnalyticsQueryWireAndErrorTests
    {
        private const string Statement = "SELECT 1";

        #region Request body (RFC 0057)

        [Fact]
        public void RequestPlus_IsSentAsScanConsistency()
        {
            var body = new AnalyticsOptions().ScanConsistency(AnalyticsScanConsistency.RequestPlus).GetFormValues(Statement);

            Assert.Equal("request_plus", body["scan_consistency"]);
        }

        // RFC 0057: NotBounded "is the default and not sent over the wire".
        [Fact]
        public void NotBounded_IsNotSent()
        {
            var body = new AnalyticsOptions().ScanConsistency(AnalyticsScanConsistency.NotBounded).GetFormValues(Statement);

            Assert.False(body.ContainsKey("scan_consistency"));
        }

        [Fact]
        public void ReadonlyTrue_IsSent()
        {
            var body = new AnalyticsOptions().Readonly(true).GetFormValues(Statement);

            Assert.Equal(true, body["readonly"]);
        }

        [Fact]
        public void ReadonlyFalse_IsNotSent()
        {
            var body = new AnalyticsOptions().Readonly(false).GetFormValues(Statement);

            Assert.False(body.ContainsKey("readonly"));
        }

        [Fact]
        public void NamedParameter_IsDollarPrefixed()
        {
            var body = new AnalyticsOptions().Parameter("name", "x").GetFormValues(Statement);

            Assert.Equal("x", body["$name"]);
            Assert.False(body.ContainsKey("name"));
        }

        [Fact]
        public void NamedParameter_WithDollar_IsNotPrefixedAgain()
        {
            var body = new AnalyticsOptions().Parameter("$name", "x").GetFormValues(Statement);

            Assert.Equal("x", body["$name"]);
            Assert.False(body.ContainsKey("$$name"));
        }

        [Fact]
        public void Raw_IsSentVerbatim()
        {
            var body = new AnalyticsOptions().Raw("scan_wait", "1s").GetFormValues(Statement);

            Assert.Equal("1s", body["scan_wait"]);
            Assert.False(body.ContainsKey("$scan_wait"));
        }

        [Fact]
        public void Raw_SameKeyTwice_LastValueWins()
        {
            var body = new AnalyticsOptions().Raw("k", 1).Raw("k", 2).GetFormValues(Statement);

            Assert.Equal(2, body["k"]);
        }

        [Fact]
        public void RawAndNamedParameter_WithTheSameName_AreBothSent()
        {
            var body = new AnalyticsOptions().Raw("x", "raw").Parameter("x", "named").GetFormValues(Statement);

            Assert.Equal("raw", body["x"]);
            Assert.Equal("named", body["$x"]);
        }

        // A raw value is an option, not a query parameter: it is not in the error context's parameters, and it
        // does not let the statement go on a span (RFC 67).
        [Fact]
        public void Raw_IsNotAParameter()
        {
            var options = new AnalyticsOptions().Raw("scan_wait", "1s");

            Assert.Equal("{}", options.GetParametersAsJson());
            Assert.False(options.AsReadOnly().HasParameters);
        }

        [Fact]
        public void Json_HasTheRfcFieldNames()
        {
            var json = new AnalyticsOptions()
                .ScanConsistency(AnalyticsScanConsistency.RequestPlus)
                .Readonly(true)
                .Parameter("p", 1)
                .Raw("r", 2)
                .GetFormValuesAsJson(Statement);

            var root = JsonDocument.Parse(json).RootElement;
            Assert.Equal("request_plus", root.GetProperty("scan_consistency").GetString());
            Assert.True(root.GetProperty("readonly").GetBoolean());
            Assert.Equal(1, root.GetProperty("$p").GetInt32());
            Assert.Equal(2, root.GetProperty("r").GetInt32());
        }

        #endregion

        #region Errors (RFC 0058)

        private const string RowsThenError =
            "{\"requestID\":\"1\",\"results\":[{\"a\":1}],\"errors\":[{\"code\":24000,\"msg\":\"x\"}],\"status\":\"fatal\"}";

        private const string ErrorWithoutRows =
            "{\"requestID\":\"1\",\"errors\":[{\"code\":24000,\"msg\":\"x\"}],\"status\":\"fatal\"}";

        public static TheoryData<Type> Serializers => new() { typeof(DefaultSerializer), typeof(NonStreamingSerializer) };

        // The server found the error before it sent a row, so the query fails at once.
        [Theory]
        [MemberData(nameof(Serializers))]
        public async Task Http200_ErrorWithoutRows_Throws(Type serializerType)
        {
            var client = CreateClient(serializerType, HttpStatusCode.OK, ErrorWithoutRows);

            var ex = await Assert.ThrowsAsync<ParsingFailureException>(() =>
                client.QueryAsync<Dictionary<string, int>>(Statement, new AnalyticsOptions()));

            var context = Assert.IsType<AnalyticsErrorContext>(ex.Context);
            Assert.Equal(HttpStatusCode.OK, context.HttpStatus);
            Assert.Equal(24000, Assert.Single(context.Errors!).Code);
        }

        // A streamed response gives the rows first, then the error.
        [Fact]
        public async Task Http200_ErrorAfterRows_Streaming_IsThrownAfterTheRows()
        {
            var client = CreateClient(typeof(DefaultSerializer), HttpStatusCode.OK, RowsThenError);
            using var result = await client.QueryAsync<Dictionary<string, int>>(Statement,
                new AnalyticsOptions().ClientContextId("ctx"));

            var rows = 0;
            var ex = await Record.ExceptionAsync(async () =>
            {
                await foreach (var _ in result.Rows)
                {
                    rows++;
                }
            });

            Assert.Equal(1, rows);
            var parsing = Assert.IsType<ParsingFailureException>(ex);
            var context = Assert.IsType<AnalyticsErrorContext>(parsing.Context);
            Assert.Equal(HttpStatusCode.OK, context.HttpStatus);
            Assert.Equal("ctx", context.ClientContextId);
            Assert.Equal(Statement, context.Statement);
            Assert.Equal(24000, Assert.Single(context.Errors!).Code);
        }

        // A buffered response has the error before any row is read, so the query fails at once.
        [Fact]
        public async Task Http200_ErrorAfterRows_Buffered_Throws()
        {
            var client = CreateClient(typeof(NonStreamingSerializer), HttpStatusCode.OK, RowsThenError);

            await Assert.ThrowsAsync<ParsingFailureException>(() =>
                client.QueryAsync<Dictionary<string, int>>(Statement, new AnalyticsOptions()));
        }

        // The server timed out the query after it sent rows.
        [Fact]
        public async Task Http200_TimeoutAfterRows_ThrowsAmbiguousTimeout()
        {
            var client = CreateClient(typeof(DefaultSerializer), HttpStatusCode.OK,
                "{\"requestID\":\"1\",\"results\":[{\"a\":1}],\"errors\":[{\"code\":21002,\"msg\":\"x\"}],\"status\":\"timeout\"}");
            using var result = await client.QueryAsync<Dictionary<string, int>>(Statement, new AnalyticsOptions());

            await Assert.ThrowsAsync<AmbiguousTimeoutException>(async () =>
            {
                await foreach (var _ in result.Rows)
                {
                }
            });
        }

        // RFC 0058: a failure the SDK cannot map is still a CouchbaseException.
        [Theory]
        [InlineData(HttpStatusCode.InternalServerError)]
        [InlineData(HttpStatusCode.NotFound)]
        public async Task NonSuccess_UnmappedError_ThrowsCouchbaseException(HttpStatusCode status)
        {
            var client = CreateClient(typeof(DefaultSerializer), status,
                "{\"requestID\":\"1\",\"errors\":[{\"code\":22001,\"msg\":\"x\"}],\"status\":\"fatal\"}");

            var ex = await Assert.ThrowsAsync<CouchbaseException>(() =>
                client.QueryAsync<Dictionary<string, int>>(Statement, new AnalyticsOptions()));

            Assert.Equal(status, Assert.IsType<AnalyticsErrorContext>(ex.Context).HttpStatus);
        }

        [Theory]
        [MemberData(nameof(Serializers))]
        public async Task Http200_NoErrors_ReadsAllRows(Type serializerType)
        {
            var client = CreateClient(serializerType, HttpStatusCode.OK,
                "{\"requestID\":\"1\",\"results\":[{\"a\":1},{\"a\":2}],\"status\":\"success\"}");
            using var result = await client.QueryAsync<Dictionary<string, int>>(Statement, new AnalyticsOptions());

            var rows = 0;
            await foreach (var _ in result.Rows)
            {
                rows++;
            }

            Assert.Equal(2, rows);
        }

        // A query that throws gives the caller no result to dispose, so the client must dispose the response.
        [Theory]
        [InlineData(HttpStatusCode.OK, typeof(DefaultSerializer))]
        [InlineData(HttpStatusCode.OK, typeof(NonStreamingSerializer))]
        [InlineData(HttpStatusCode.BadRequest, typeof(DefaultSerializer))]
        [InlineData(HttpStatusCode.InternalServerError, typeof(NonStreamingSerializer))]
        public async Task Throw_DisposesTheResponseStream(HttpStatusCode status, Type serializerType)
        {
            var stream = new DisposeTrackingStream(Encoding.UTF8.GetBytes(ErrorWithoutRows));
            // Streamed, as by default on .NET 6 and later: the result reads the response stream itself.
            var client = CreateClient(serializerType, status, () => new StreamContent(stream),
                HttpCompletionOption.ResponseHeadersRead);

            await Assert.ThrowsAnyAsync<CouchbaseException>(() =>
                client.QueryAsync<Dictionary<string, int>>(Statement, new AnalyticsOptions()));

            Assert.True(stream.Disposed);
        }

        private sealed class DisposeTrackingStream(byte[] buffer) : MemoryStream(buffer)
        {
            public bool Disposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }

        private static AnalyticsClient CreateClient(Type serializerType, HttpStatusCode status, string body) =>
            CreateClient(serializerType, status, () => new StringContent(body));

        private static AnalyticsClient CreateClient(Type serializerType, HttpStatusCode status, Func<HttpContent> content,
            HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
        {
            var factory = new MockHttpClientFactory(() => new HttpClient(
                FakeHttpMessageHandler.Create(_ => new HttpResponseMessage(status) { Content = content() }),
                disposeHandler: false))
            {
                DefaultCompletionOption = completionOption
            };

            var node = new Mock<IClusterNode>();
            node.Setup(n => n.AnalyticsUri).Returns(new Uri("http://localhost:8095"));
            node.Setup(n => n.NodesAdapter).Returns(new NodeAdapter { CanonicalHostname = "localhost" });

            var uris = new Mock<IServiceUriProvider>();
            uris.Setup(m => m.GetRandomAnalyticsNode(It.IsAny<IList<Uri>>())).Returns(node.Object);

            var serializer = (ITypeSerializer)Activator.CreateInstance(serializerType)!;
            return new AnalyticsClient(factory, uris.Object, serializer, new Mock<ILogger<AnalyticsClient>>().Object,
                NoopRequestTracer.Instance, TestRedactor.None);
        }

        #endregion
    }
}
