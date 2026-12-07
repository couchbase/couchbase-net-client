#nullable enable
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Couchbase.Extensions.Tracing.Otel.Tracing;
using Couchbase.Stellar.Core;
using Couchbase.Test.Common;
using Grpc.Core;
using Grpc.Core.Interceptors;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Xunit;

namespace Couchbase.Extensions.Tracing.Otel.UnitTests
{
    [Collection(NonParallelDefinition.Name)]
    public class GrpcTracingTests
    {
        [Fact]
        public void Interceptor_ParentsUnderTheSourceOfThisTracer() =>
            Assert.Equal(OpenTelemetryRequestTracer.SourceName, GrpcTracingInterceptor.CouchbaseSourceName);

        [Fact]
        public async Task GrpcSpan_UnderCouchbaseSpan_IsExported_AsChildNamedAfterMethod()
        {
            var exported = new List<Activity>();
            using var tracerProvider = Sdk.CreateTracerProviderBuilder()
                .SetSampler(new AlwaysOnSampler())
                .AddCouchbaseInstrumentation()
                .AddInMemoryExporter(exported)
                .Build();
            using var tracer = new OpenTelemetryRequestTracer();
            var method = new Method<string, string>(MethodType.Unary, "couchbase.kv.v1.KvService", "Get",
                Marshallers.StringMarshaller, Marshallers.StringMarshaller);

            string? opSpanId;
            using (tracer.RequestSpan("get"))
            {
                opSpanId = Activity.Current?.SpanId.ToHexString();
                var call = new GrpcTracingInterceptor().AsyncUnaryCall("req",
                    new ClientInterceptorContext<string, string>(method, null, new CallOptions()),
                    (_, _) => new AsyncUnaryCall<string>(Task.FromResult("ok"), Task.FromResult(new Metadata()),
                        () => Grpc.Core.Status.DefaultSuccess, () => new Metadata(), () => { }));
                await call.ResponseAsync;
            }

            var grpcSpan = Assert.Single(exported, a => a.DisplayName == "couchbase.kv.v1.KvService/Get");
            Assert.Equal(opSpanId, grpcSpan.ParentSpanId.ToHexString());
            Assert.Equal(ActivityKind.Client, grpcSpan.Kind);
        }
    }
}
