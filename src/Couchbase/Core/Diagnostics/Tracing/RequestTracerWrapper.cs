namespace Couchbase.Core.Diagnostics.Tracing;

internal sealed class RequestTracerWrapper(IRequestTracer innerTracer, ClusterContext clusterContext) : IRequestTracer
{
    internal IRequestTracer InnerTracer { get; } = innerTracer;
    internal ClusterContext ClusterContext = clusterContext;
    internal ClusterLabels ClusterLabels => ClusterContext?.ClusterLabels;

    internal ObservabilitySemanticConvention Convention { get; private set; } = ResolveConvention(clusterContext);

    /// <summary>
    /// Wraps <paramref name="innerTracer"/> with <paramref name="convention"/> until a <see cref="ClusterContext"/> is set.
    /// </summary>
    internal RequestTracerWrapper(IRequestTracer innerTracer, ObservabilitySemanticConvention convention)
        : this(innerTracer, null)
    {
        Convention = convention;
    }

    /// <summary>
    /// The tracer for <paramref name="options"/>: the configured tracer wrapped with the configured convention, or
    /// <see cref="NoopRequestTracer"/>. Classic and couchbase2 clusters both use this.
    /// </summary>
    internal static IRequestTracer Create(ClusterOptions options) =>
        options.TracingOptions is { Enabled: true, RequestTracer: not NoopRequestTracer }
            ? new RequestTracerWrapper(options.TracingOptions.RequestTracer, options.ObservabilitySemanticConvention)
            : NoopRequestTracer.Instance;

    /// <summary>
    /// Re-resolves the Convention from ClusterContext. Call once after ClusterContext is assigned.
    /// </summary>
    internal void ResolveAndSetConvention()
    {
        Convention = ResolveConvention(ClusterContext);
    }

    private static ObservabilitySemanticConvention ResolveConvention(ClusterContext clusterContext)
    {
        return clusterContext?.ClusterOptions?.ObservabilitySemanticConvention
            ?? ObservabilitySemanticConventionParser.FromEnvironment();
    }

    public void Dispose()
    {
        InnerTracer.Dispose();
    }

    public IRequestSpan RequestSpan(string name, IRequestSpan parentSpan = null)
    {
        var labels = ClusterLabels;
        var span = new RequestSpanWrapper(InnerTracer.RequestSpan(name, parentSpan), labels, Convention);
        span.SetClusterLabelsIfProvided(labels);
        return span;
    }

    public IRequestTracer Start(TraceListener listener)
    {
        return InnerTracer.Start(listener);
    }
}
