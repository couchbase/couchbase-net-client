#if NETCOREAPP3_1_OR_GREATER
#nullable enable
using System.Collections.Generic;
using System.Diagnostics;

namespace Couchbase.Stellar.Core;

/// <summary>
/// Propagates the trace context of the SDK's gRPC client span on couchbase2 gRPC requests.
/// </summary>
/// <remarks>
/// RFC 77 sends the trace context to CNG so that its server span joins the SDK trace as a child of the
/// gRPC client span that <see cref="GrpcTracingInterceptor"/> starts. When no listener asks for their
/// spans, Grpc.Net.Client ("Grpc.Net.Client.GrpcOut") and HttpClient ("System.Net.Http.HttpRequestOut")
/// still start activities with no ActivitySource, only to propagate the context. No tracer exports them,
/// so CNG's span would have a parent that is in no trace. This propagator skips such activities and
/// sends the id of the nearest parent. An activity that a listener asked for comes from an ActivitySource,
/// and it is sent as usual.
/// </remarks>
internal sealed class GrpcTraceContextPropagator(DistributedContextPropagator inner) : DistributedContextPropagator
{
    internal const string HttpClientActivityName = "System.Net.Http.HttpRequestOut";
    internal const string GrpcClientActivityName = "Grpc.Net.Client.GrpcOut";

    public override IReadOnlyCollection<string> Fields => inner.Fields;

    public override void Inject(Activity? activity, object? carrier, PropagatorSetterCallback? setter) =>
        inner.Inject(ActivityToPropagate(activity), carrier, setter);

    public override void ExtractTraceIdAndState(object? carrier, PropagatorGetterCallback? getter,
        out string? traceId, out string? traceState) =>
        inner.ExtractTraceIdAndState(carrier, getter, out traceId, out traceState);

    public override IEnumerable<KeyValuePair<string, string?>>? ExtractBaggage(object? carrier,
        PropagatorGetterCallback? getter) =>
        inner.ExtractBaggage(carrier, getter);

    internal static Activity? ActivityToPropagate(Activity? activity)
    {
        // Recorded does not identify a fallback activity: it copies the trace flags of its parent.
        while (activity is { Parent: not null, OperationName: HttpClientActivityName or GrpcClientActivityName }
               && activity.Source.Name.Length == 0)
        {
            activity = activity.Parent;
        }

        return activity;
    }
}
#endif
