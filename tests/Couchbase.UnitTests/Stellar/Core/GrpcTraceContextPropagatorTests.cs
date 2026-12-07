#if NETCOREAPP3_1_OR_GREATER
#nullable enable
using System.Collections.Generic;
using System.Diagnostics;
using Couchbase.Stellar.Core;
using Couchbase.Test.Common;
using Xunit;

namespace Couchbase.UnitTests.Stellar.Core;

[Collection(NonParallelDefinition.Name)]
public class GrpcTraceContextPropagatorTests
{
    // Any named source marks an activity that a listener asked for; the real ones are "System.Net.Http"
    // and "Grpc.Net.Client".
    private const string ListenedSourceName = "Couchbase.UnitTests.FakeListenedSource";
    private static readonly ActivitySource ListenedSource = new(ListenedSourceName);

    private static Dictionary<string, string?> Inject(Activity? activity)
    {
        var headers = new Dictionary<string, string?>();
        new GrpcTraceContextPropagator(DistributedContextPropagator.CreateDefaultPropagator())
            .Inject(activity, headers, static (carrier, key, value) => ((Dictionary<string, string?>)carrier!)[key] = value);
        return headers;
    }

    private static Activity StartFallback(string name) => new Activity(name).SetIdFormat(ActivityIdFormat.W3C).Start();

    [Fact]
    public void Inject_SkipsFallbackGrpcAndHttpClientActivities_SendsTheSdkGrpcSpan()
    {
        // The SDK's gRPC span, then the propagation-only activities of Grpc.Net.Client and HttpClient.
        var sdkGrpcSpan = StartFallback("couchbase.kv.v1.KvService/Get");
        var grpcActivity = StartFallback(GrpcTraceContextPropagator.GrpcClientActivityName);
        var httpActivity = StartFallback(GrpcTraceContextPropagator.HttpClientActivityName);
        try
        {
            Assert.Equal(sdkGrpcSpan.Id, Inject(httpActivity)["traceparent"]);
            Assert.Equal(sdkGrpcSpan.Id, Inject(grpcActivity)["traceparent"]);
        }
        finally
        {
            httpActivity.Stop();
            grpcActivity.Stop();
            sdkGrpcSpan.Stop();
        }
    }

    [Theory]
    [InlineData(GrpcTraceContextPropagator.GrpcClientActivityName)]
    [InlineData(GrpcTraceContextPropagator.HttpClientActivityName)]
    public void Inject_ListenedActivity_IsSent(string name)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == ListenedSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        var sdkGrpcSpan = StartFallback("couchbase.kv.v1.KvService/Get");
        var listened = ListenedSource.StartActivity(name, ActivityKind.Client)!;
        try
        {
            Assert.Equal(listened.Id, Inject(listened)["traceparent"]);
        }
        finally
        {
            listened.Stop();
            sdkGrpcSpan.Stop();
        }
    }

    [Fact]
    public void Inject_OtherActivity_IsSentUnchanged()
    {
        var activity = StartFallback("some_operation");
        try
        {
            Assert.Equal(activity.Id, Inject(activity)["traceparent"]);
        }
        finally
        {
            activity.Stop();
        }
    }

    [Fact]
    public void Inject_FallbackActivityWithNoParent_IsSent()
    {
        var previous = Activity.Current;
        Activity.Current = null;
        var httpActivity = StartFallback(GrpcTraceContextPropagator.HttpClientActivityName);
        try
        {
            Assert.Equal(httpActivity.Id, Inject(httpActivity)["traceparent"]);
        }
        finally
        {
            httpActivity.Stop();
            Activity.Current = previous;
        }
    }
}
#endif
