#if NETCOREAPP3_1_OR_GREATER
#nullable enable
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace Couchbase.Stellar.Core;

/// <summary>
/// Records a client span for each couchbase2 gRPC call, as a child of the Couchbase operation span (RFC 77).
/// </summary>
/// <remarks>
/// Only the SDK's own channel uses this interceptor, and it records a span only under a span of the
/// Couchbase OpenTelemetry tracer, so gRPC calls made by other code in the application are not traced.
/// </remarks>
internal sealed class GrpcTracingInterceptor : Interceptor
{
    /// <summary>
    /// The ActivitySource name of <c>OpenTelemetryRequestTracer</c> in Couchbase.Extensions.OpenTelemetry.
    /// </summary>
    internal const string CouchbaseSourceName = "Couchbase.DotnetSdk.OpenTelemetryRequestTracer";

    internal const string RpcSystemTag = "rpc.system";
    internal const string RpcServiceTag = "rpc.service";
    internal const string RpcMethodTag = "rpc.method";
    internal const string RpcStatusCodeTag = "rpc.grpc.status_code";

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context, BlockingUnaryCallContinuation<TRequest, TResponse> continuation)
    {
        var span = GrpcSpan.Start(context.Method);
        if (span is null)
        {
            return continuation(request, context);
        }

        try
        {
            var response = continuation(request, context);
            span.End(null);
            return response;
        }
        catch (Exception e)
        {
            span.End(e);
            throw;
        }
        finally
        {
            span.RestoreCurrent();
        }
    }

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context, AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
    {
        var span = GrpcSpan.Start(context.Method);
        if (span is null)
        {
            return continuation(request, context);
        }

        AsyncUnaryCall<TResponse> call;
        try
        {
            // The span is current here, so the HTTP request sends its trace context to CNG.
            call = continuation(request, context);
        }
        catch (Exception e)
        {
            span.RestoreCurrent();
            span.End(e);
            throw;
        }

        span.RestoreCurrent();

        // The inner call is the state, so the static lambdas allocate no delegates per call. Dispose
        // need not end the span: it cancels ResponseAsync, and EndWhenDone ends the span then.
        return new AsyncUnaryCall<TResponse>(EndWhenDone(call.ResponseAsync, span),
            static state => ((AsyncUnaryCall<TResponse>)state).ResponseHeadersAsync,
            static state => ((AsyncUnaryCall<TResponse>)state).GetStatus(),
            static state => ((AsyncUnaryCall<TResponse>)state).GetTrailers(),
            static state => ((AsyncUnaryCall<TResponse>)state).Dispose(),
            call);
    }

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncServerStreamingCallContinuation<TRequest, TResponse> continuation)
    {
        var span = GrpcSpan.Start(context.Method);
        if (span is null)
        {
            return continuation(request, context);
        }

        AsyncServerStreamingCall<TResponse> call;
        try
        {
            call = continuation(request, context);
        }
        catch (Exception e)
        {
            span.RestoreCurrent();
            span.End(e);
            throw;
        }

        span.RestoreCurrent();

        // The reader holds the call and the span and is the state, so the static lambdas allocate no delegates.
        var reader = new TracingStreamReader<TResponse>(call, span);
        return new AsyncServerStreamingCall<TResponse>(reader,
            static state => ((TracingStreamReader<TResponse>)state).Call.ResponseHeadersAsync,
            static state => ((TracingStreamReader<TResponse>)state).Call.GetStatus(),
            static state => ((TracingStreamReader<TResponse>)state).Call.GetTrailers(),
            static state => ((TracingStreamReader<TResponse>)state).Dispose(),
            reader);
    }

    private static async Task<TResponse> EndWhenDone<TResponse>(Task<TResponse> response, GrpcSpan span)
    {
        try
        {
            var result = await response.ConfigureAwait(false);
            span.End(null);
            return result;
        }
        catch (Exception e)
        {
            span.End(e);
            throw;
        }
    }

    private sealed class TracingStreamReader<T>(AsyncServerStreamingCall<T> call, GrpcSpan span) : IAsyncStreamReader<T>
    {
        public AsyncServerStreamingCall<T> Call => call;

        public T Current => call.ResponseStream.Current;

        public void Dispose()
        {
            call.Dispose();
            span.EndAbandoned();
        }

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            try
            {
                var hasNext = await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false);
                if (!hasNext)
                {
                    span.End(null);
                }

                return hasNext;
            }
            catch (Exception e)
            {
                span.End(e);
                throw;
            }
        }
    }

    private sealed class GrpcSpan
    {
        private readonly Activity _activity;
        private readonly Activity _parent;
        private int _ended;

        private GrpcSpan(Activity activity, Activity parent)
        {
            _activity = activity;
            _parent = parent;
        }

        /// <summary>
        /// Starts the span and makes it current, or returns <c>null</c> when there is no Couchbase span to parent it.
        /// </summary>
        public static GrpcSpan? Start(IMethod method)
        {
            var parent = Activity.Current;
            if (parent is null || parent.Source.Name != CouchbaseSourceName)
            {
                return null;
            }

            var activity = parent.Source.StartActivity(method.FullName.TrimStart('/'), ActivityKind.Client);
            if (activity is null)
            {
                return null;
            }

            activity.SetTag(RpcSystemTag, "grpc");
            activity.SetTag(RpcServiceTag, method.ServiceName);
            activity.SetTag(RpcMethodTag, method.Name);
            return new GrpcSpan(activity, parent);
        }

        /// <summary>
        /// Gives the caller back its own current activity once the call has started.
        /// </summary>
        public void RestoreCurrent() => Activity.Current = _parent;

        /// <summary>
        /// Ends the span when the caller disposes the call before it completed. The outcome is unknown, so no status is set.
        /// </summary>
        public void EndAbandoned()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                Stop();
            }
        }

        public void End(Exception? exception)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0)
            {
                return;
            }

            if (exception is null)
            {
                _activity.SetTag(RpcStatusCodeTag, (int)StatusCode.OK);
            }
            else
            {
                if (exception is RpcException rpc)
                {
                    _activity.SetTag(RpcStatusCodeTag, (int)rpc.StatusCode);
                }

                // No description: the gateway's detail can contain document keys.
                _activity.SetStatus(ActivityStatusCode.Error);
            }

            Stop();
        }

        // Activity.Stop sets Activity.Current to the parent even when this span is not current, and
        // Dispose runs in the caller's context, so keep whatever the caller has current.
        private void Stop()
        {
            var current = Activity.Current;
            _activity.Stop();
            if (Activity.Current != current)
            {
                Activity.Current = current;
            }
        }
    }
}
#endif
