#if NETCOREAPP3_1_OR_GREATER
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Stellar.Core;
using Couchbase.Test.Common;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Xunit;

namespace Couchbase.UnitTests.Stellar.Core;

[Collection(NonParallelDefinition.Name)]
public class GrpcTracingInterceptorTests : IDisposable
{
    private static readonly ActivitySource CouchbaseSource = new(GrpcTracingInterceptor.CouchbaseSourceName);
    private static readonly ActivitySource AppSource = new(nameof(GrpcTracingInterceptorTests));

    private static readonly Method<string, string> UnaryMethod =
        new(MethodType.Unary, "couchbase.kv.v1.KvService", "Get", Marshallers.StringMarshaller, Marshallers.StringMarshaller);

    private static readonly Method<string, string> StreamingMethod =
        new(MethodType.ServerStreaming, "couchbase.query.v1.QueryService", "Query", Marshallers.StringMarshaller, Marshallers.StringMarshaller);

    private readonly ActivityListener _listener;
    private readonly List<Activity> _stopped = new();
    private readonly GrpcTracingInterceptor _interceptor = new();

    public GrpcTracingInterceptorTests()
    {
        // Create the sources before the listener, so that AddActivityListener sees them.
        var listenTo = new[] { CouchbaseSource.Name, AppSource.Name };
        _listener = new ActivityListener
        {
            ShouldListenTo = s => Array.IndexOf(listenTo, s.Name) >= 0,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { lock (_stopped) _stopped.Add(a); },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();

    private static ClientInterceptorContext<string, string> Context(Method<string, string> method) =>
        new(method, null, new CallOptions());

    private List<Activity> GrpcSpans(ActivityTraceId traceId)
    {
        lock (_stopped)
        {
            return _stopped.FindAll(a => a.TraceId == traceId && a.DisplayName.Contains('/'));
        }
    }

    [Fact]
    public async Task Unary_UnderCouchbaseSpan_RecordsChildSpanNamedAfterMethod_UntilTheResponse()
    {
        var response = new TaskCompletionSource<string>();
        Activity? currentDuringCall = null;
        using var op = CouchbaseSource.StartActivity("get", ActivityKind.Client)!;

        var call = _interceptor.AsyncUnaryCall("req", Context(UnaryMethod), (_, _) =>
        {
            currentDuringCall = Activity.Current;
            return new AsyncUnaryCall<string>(response.Task, Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess, () => new Metadata(), () => { });
        });

        // The caller keeps its own current activity, while the call started under the gRPC span.
        Assert.Same(op, Activity.Current);
        Assert.NotNull(currentDuringCall);
        Assert.Equal("couchbase.kv.v1.KvService/Get", currentDuringCall!.DisplayName);
        Assert.Equal(op.SpanId, currentDuringCall.ParentSpanId);
        Assert.Equal(ActivityKind.Client, currentDuringCall.Kind);
        Assert.Empty(GrpcSpans(op.TraceId));

        response.SetResult("ok");
        await call.ResponseAsync;

        var span = Assert.Single(GrpcSpans(op.TraceId));
        Assert.Same(currentDuringCall, span);
        Assert.Equal("grpc", span.GetTagItem(GrpcTracingInterceptor.RpcSystemTag));
        Assert.Equal("couchbase.kv.v1.KvService", span.GetTagItem(GrpcTracingInterceptor.RpcServiceTag));
        Assert.Equal("Get", span.GetTagItem(GrpcTracingInterceptor.RpcMethodTag));
        Assert.Equal((int)StatusCode.OK, span.GetTagItem(GrpcTracingInterceptor.RpcStatusCodeTag));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    public async Task Unary_RpcError_MarksSpanAsError_WithoutTheDetail()
    {
        using var op = CouchbaseSource.StartActivity("get", ActivityKind.Client)!;

        var call = _interceptor.AsyncUnaryCall("req", Context(UnaryMethod), (_, _) =>
            new AsyncUnaryCall<string>(
                Task.FromException<string>(new RpcException(new Status(StatusCode.NotFound, "secret-doc-key"))),
                Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { }));

        await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);

        var span = Assert.Single(GrpcSpans(op.TraceId));
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Null(span.StatusDescription);
        Assert.Equal((int)StatusCode.NotFound, span.GetTagItem(GrpcTracingInterceptor.RpcStatusCodeTag));
    }

    [Fact]
    public void Unary_ContinuationThrows_EndsSpanAndRestoresCurrent()
    {
        using var op = CouchbaseSource.StartActivity("get", ActivityKind.Client)!;

        Assert.Throws<InvalidOperationException>(() => _interceptor.AsyncUnaryCall("req", Context(UnaryMethod),
            (_, _) => throw new InvalidOperationException()));

        Assert.Same(op, Activity.Current);
        Assert.Equal(ActivityStatusCode.Error, Assert.Single(GrpcSpans(op.TraceId)).Status);
    }

    [Fact]
    public void BlockingUnary_RecordsSpan_AndRestoresCurrent()
    {
        using var op = CouchbaseSource.StartActivity("ping", ActivityKind.Client)!;

        var result = _interceptor.BlockingUnaryCall("req", Context(UnaryMethod), (_, _) => "ok");

        Assert.Equal("ok", result);
        Assert.Same(op, Activity.Current);
        Assert.Single(GrpcSpans(op.TraceId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("app")]
    public async Task NotUnderCouchbaseSpan_RecordsNothing(string? parentSource)
    {
        using var app = parentSource is null ? null : AppSource.StartActivity("app-operation", ActivityKind.Internal);
        Assert.Equal(parentSource is not null, app is not null);
        Activity? currentDuringCall = null;

        var call = _interceptor.AsyncUnaryCall("req", Context(UnaryMethod), (_, _) =>
        {
            currentDuringCall = Activity.Current;
            return new AsyncUnaryCall<string>(Task.FromResult("ok"), Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess, () => new Metadata(), () => { });
        });
        await call.ResponseAsync;

        Assert.Same(app, currentDuringCall);
        lock (_stopped)
        {
            Assert.DoesNotContain(_stopped, a => a.Source == CouchbaseSource);
        }
    }

    [Fact]
    public async Task ServerStreaming_SpanEndsOnlyWhenTheStreamEnds()
    {
        using var op = CouchbaseSource.StartActivity("query", ActivityKind.Client)!;
        var reader = new FakeReader("a", "b");

        using var call = _interceptor.AsyncServerStreamingCall("req", Context(StreamingMethod),
            (_, _) => new AsyncServerStreamingCall<string>(reader, Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess, () => new Metadata(), () => { }));

        Assert.Same(op, Activity.Current);
        Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Empty(GrpcSpans(op.TraceId));

        Assert.False(await call.ResponseStream.MoveNext(CancellationToken.None));

        var span = Assert.Single(GrpcSpans(op.TraceId));
        Assert.Equal("couchbase.query.v1.QueryService/Query", span.DisplayName);
        Assert.Equal((int)StatusCode.OK, span.GetTagItem(GrpcTracingInterceptor.RpcStatusCodeTag));
    }

    [Fact]
    public async Task ServerStreaming_MidStreamError_MarksSpanAsError()
    {
        using var op = CouchbaseSource.StartActivity("query", ActivityKind.Client)!;
        var reader = new FakeReader("a") { Error = new RpcException(new Status(StatusCode.Unavailable, "gone")) };

        using var call = _interceptor.AsyncServerStreamingCall("req", Context(StreamingMethod),
            (_, _) => new AsyncServerStreamingCall<string>(reader, Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess, () => new Metadata(), () => { }));

        Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
        await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));

        var span = Assert.Single(GrpcSpans(op.TraceId));
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal((int)StatusCode.Unavailable, span.GetTagItem(GrpcTracingInterceptor.RpcStatusCodeTag));
    }

    [Fact]
    public async Task ServerStreaming_DisposedEarly_EndsSpanWithoutAStatus()
    {
        using var op = CouchbaseSource.StartActivity("query", ActivityKind.Client)!;
        var disposed = false;

        var call = _interceptor.AsyncServerStreamingCall("req", Context(StreamingMethod),
            (_, _) => new AsyncServerStreamingCall<string>(new FakeReader("a", "b"), Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess, () => new Metadata(), () => disposed = true));

        Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
        call.Dispose();
        call.Dispose();

        Assert.True(disposed);
        var span = Assert.Single(GrpcSpans(op.TraceId));
        Assert.Null(span.GetTagItem(GrpcTracingInterceptor.RpcStatusCodeTag));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    public async Task ServerStreaming_DisposedUnderAnotherActivity_KeepsTheCallersCurrentActivity()
    {
        AsyncServerStreamingCall<string> call;
        using (CouchbaseSource.StartActivity("query", ActivityKind.Client))
        {
            call = _interceptor.AsyncServerStreamingCall("req", Context(StreamingMethod),
                (_, _) => new AsyncServerStreamingCall<string>(new FakeReader("a"), Task.FromResult(new Metadata()),
                    () => Status.DefaultSuccess, () => new Metadata(), () => { }));
        }

        using var later = AppSource.StartActivity("later-app-operation");
        Assert.NotNull(later);
        Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
        call.Dispose();

        Assert.Same(later, Activity.Current);
    }

    [Fact]
    public async Task Unary_ForwardsHeadersStatusTrailersAndDispose_ToTheInnerCall()
    {
        using var op = CouchbaseSource.StartActivity("get", ActivityKind.Client)!;
        var headers = new Metadata();
        var status = new Status(StatusCode.OK, "inner");
        var trailers = new Metadata();
        var disposed = false;

        var call = _interceptor.AsyncUnaryCall("req", Context(UnaryMethod), (_, _) =>
            new AsyncUnaryCall<string>(Task.FromResult("ok"), Task.FromResult(headers),
                () => status, () => trailers, () => disposed = true));

        Assert.Equal("ok", await call.ResponseAsync);
        Assert.Same(headers, await call.ResponseHeadersAsync);
        Assert.Equal(status, call.GetStatus());
        Assert.Same(trailers, call.GetTrailers());
        call.Dispose();
        Assert.True(disposed);
    }

    [Fact]
    public async Task ServerStreaming_ForwardsHeadersStatusAndTrailers_ToTheInnerCall()
    {
        using var op = CouchbaseSource.StartActivity("query", ActivityKind.Client)!;
        var headers = new Metadata();
        var status = new Status(StatusCode.OK, "inner");
        var trailers = new Metadata();

        using var call = _interceptor.AsyncServerStreamingCall("req", Context(StreamingMethod),
            (_, _) => new AsyncServerStreamingCall<string>(new FakeReader("a"), Task.FromResult(headers),
                () => status, () => trailers, () => { }));

        Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal("a", call.ResponseStream.Current);
        Assert.Same(headers, await call.ResponseHeadersAsync);
        Assert.Equal(status, call.GetStatus());
        Assert.Same(trailers, call.GetTrailers());
    }

    private sealed class FakeReader(params string[] items) : IAsyncStreamReader<string>
    {
        private int _index = -1;

        public Exception? Error { get; init; }

        public string Current => items[_index];

        public Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            _index++;
            if (_index < items.Length)
            {
                return Task.FromResult(true);
            }

            return Error is null ? Task.FromResult(false) : Task.FromException<bool>(Error);
        }
    }
}
#endif
