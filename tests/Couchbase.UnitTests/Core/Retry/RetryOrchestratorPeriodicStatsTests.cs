#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.Retry;

// RFC 0087 "Periodic stats": retries by reason, and the failure the user sees as one error.
public class RetryOrchestratorPeriodicStatsTests
{
    // Nothing here waits for time to pass. This only bounds a test that hangs.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Retry_IsCountedByReason_AndASuccessIsNoError()
    {
        var (orchestrator, collector, clock) = Create();
        var op = new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() };
        var statuses = new[] { ResponseStatus.TemporaryFailure, ResponseStatus.Success };
        var bucket = CreateBucket(orchestrator, op, () => statuses[Math.Min((int) op.Attempts, 1)]);

        using var tokenPair = CancellationTokenPairSource.FromTimeout(clock, TimeSpan.FromSeconds(10));
        await orchestrator.RetryAsync(bucket, op, tokenPair.TokenPair).WaitAsync(Backstop);

        var window = collector.Collect();
        Assert.Equal(1, window.Retries[RetryReason.KvTemporaryFailure]);
        Assert.Empty(window.Services.Single(s => s.Service == StatsService.Kv).Errors);
    }

    [Fact]
    public async Task DocumentNotFound_IsNotAnError()
    {
        var (orchestrator, collector, clock) = Create();
        var op = new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() };
        var bucket = CreateBucket(orchestrator, op, () => ResponseStatus.KeyNotFound);

        using var tokenPair = CancellationTokenPairSource.FromTimeout(clock, TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<DocumentNotFoundException>(() =>
            orchestrator.RetryAsync(bucket, op, tokenPair.TokenPair).WaitAsync(Backstop));

        Assert.Empty(collector.Collect().Services.Single(s => s.Service == StatsService.Kv).Errors);
    }

    [Fact]
    public async Task OtherFailure_IsOneErrorByName()
    {
        var (orchestrator, collector, clock) = Create();
        var op = new Set<dynamic>("fake", "key") { RetryStrategy = new BestEffortRetryStrategy() };
        var bucket = CreateBucket(orchestrator, op, () => ResponseStatus.ValueTooLarge);

        using var tokenPair = CancellationTokenPairSource.FromTimeout(clock, TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<ValueToolargeException>(() =>
            orchestrator.RetryAsync(bucket, op, tokenPair.TokenPair).WaitAsync(Backstop));

        var errors = collector.Collect().Services.Single(s => s.Service == StatsService.Kv).Errors;
        Assert.Equal(1, Assert.Single(errors).Value);
        Assert.Equal("ValueToolarge", errors.Keys.Single());
    }

    // A failed fetch counts for the request that needed the ID, not for itself.
    [Fact]
    public async Task CollectionIdFetchFails_IsNotAnErrorOfItsOwn()
    {
        var (orchestrator, collector, clock) = Create();
        var op = new Couchbase.Core.IO.Operations.Collections.GetCid { RetryStrategy = new BestEffortRetryStrategy() };
        var bucket = CreateBucket(orchestrator, op, () => ResponseStatus.ValueTooLarge);

        using var tokenPair = CancellationTokenPairSource.FromTimeout(clock, TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<ValueToolargeException>(() =>
            orchestrator.RetryAsync(bucket, op, tokenPair.TokenPair).WaitAsync(Backstop));

        Assert.Empty(collector.Collect().Services.Single(s => s.Service == StatsService.Kv).Errors);
    }

    // Both retry paths of the HTTP services: a reason that always retries, and one that the strategy decides.
    [Theory]
    [InlineData(RetryReason.ViewsNoActivePartition)]
    [InlineData(RetryReason.QueryPreparedStatementFailure)]
    public async Task HttpRetry_IsCountedOnce(RetryReason reason)
    {
        var (orchestrator, collector, _) = Create();
        var request = new Couchbase.Core.Retry.Query.QueryRequest
        {
            Options = new Couchbase.Query.QueryOptions().Readonly(true),
            Statement = "SELECT 1",
            Timeout = TimeSpan.FromSeconds(10),
            RetryStrategy = new BestEffortRetryStrategy(),
        };
        var reasons = new System.Collections.Generic.Queue<RetryReason>(new[] { reason, RetryReason.NoRetry });

        await orchestrator.RetryAsync(() =>
        {
            var next = reasons.Dequeue();
            return Task.FromResult(Mock.Of<IServiceResult>(r => r.RetryReason == next));
        }, request).WaitAsync(Backstop);

        var retry = Assert.Single(collector.Collect().Retries);
        Assert.Equal((reason, 1L), (retry.Key, retry.Value));
    }

    // Each HTTP service's request type has a service line.
    public static TheoryData<Func<IRequest>, int> HttpRequestTypes => new()
    {
        { () => new Couchbase.Core.Retry.Query.QueryRequest(), (int) StatsService.Query },
        { () => AnalyticsRequest.Create("SELECT 1", new AnalyticsOptions().Timeout(TimeSpan.FromSeconds(10))),
            (int) StatsService.Analytics },
        { () => new Couchbase.Core.Retry.Search.FtsSearchRequest(), (int) StatsService.Search },
#pragma warning disable CS0618 // The view service is deprecated, but still has a line.
        { () => new Couchbase.Views.ViewQuery("default", "beers", "brewery_beers"), (int) StatsService.Views },
#pragma warning restore CS0618
    };

    [Theory]
    [MemberData(nameof(HttpRequestTypes))]
    // StatsService is internal, so the theory takes it as an int.
    public void HttpRequest_HasAService(Func<IRequest> request, int service) =>
        Assert.Equal((StatsService) service, RetryOrchestrator.ServiceOf(request()));

    // A query through the cluster: its failure is one analytics error, and its phases are timed.
    [Fact]
    public async Task AnalyticsRequest_FailureIsOneError_AndItsPhasesAreTimed()
    {
        var (orchestrator, collector, _) = Create();
        var request = AnalyticsRequest.Create("SELECT 1",
            new AnalyticsOptions().Timeout(TimeSpan.FromSeconds(10)));
        HttpRequestPhases? phases = null;

        await Assert.ThrowsAsync<ParsingFailureException>(() => orchestrator.RetryAsync<FakeResult>(() =>
        {
            phases = request.Phases;
            throw new ParsingFailureException();
        }, request).WaitAsync(Backstop));

        Assert.True(phases?.IsTimed);
        var errors = collector.Collect().Services.Single(s => s.Service == StatsService.Analytics).Errors;
        Assert.Equal(1, Assert.Single(errors).Value);
        Assert.Equal("ParsingFailure", errors.Keys.Single());
    }

    // RFC 0087 net line: the in-flight peak shows how many requests wait on a retry backoff.
    [Fact]
    public async Task RetryBackoff_IsCountedWhileItWaits()
    {
        var (orchestrator, collector, clock) = Create();
        long waiting = -1;
        orchestrator.Delay = (_, _) =>
        {
            waiting = collector.RetryWaiting;
            return Task.CompletedTask;
        };
        var op = new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() };
        var statuses = new[] { ResponseStatus.TemporaryFailure, ResponseStatus.Success };
        var bucket = CreateBucket(orchestrator, op, () => statuses[Math.Min((int) op.Attempts, 1)]);

        using var tokenPair = CancellationTokenPairSource.FromTimeout(clock, TimeSpan.FromSeconds(10));
        await orchestrator.RetryAsync(bucket, op, tokenPair.TokenPair).WaitAsync(Backstop);

        Assert.Equal(1, waiting);
        Assert.Equal(0, collector.RetryWaiting);
    }

    // RFC 0087 sampling: a request is sampled once, so all its attempts and its req phases are timed, or none.
    [Fact]
    public async Task KvRequest_IsSampledOnce_AndItsPhasesAreRecorded()
    {
        var (orchestrator, collector, clock) = Create(sampleEvery: 2);
        orchestrator.Delay = (delay, _) =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(30));
            return Task.CompletedTask;
        };

        var phases = new System.Collections.Generic.List<PhaseTiming>();
        for (var i = 0; i < 2; i++)
        {
            var op = new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() };
            var statuses = new[] { ResponseStatus.TemporaryFailure, ResponseStatus.Success };
            var bucket = CreateBucket(orchestrator, op, () => statuses[Math.Min((int) op.Attempts, 1)]);
            using var tokenPair = CancellationTokenPairSource.FromTimeout(clock, TimeSpan.FromSeconds(10));
            await orchestrator.RetryAsync(bucket, op, tokenPair.TokenPair).WaitAsync(Backstop);
            phases.Add(op.PhaseTiming);
        }

        // The sampler counts on each thread: the first request is skipped and the second is timed.
        Assert.Equal(new[] { PhaseTiming.NotTimed, PhaseTiming.Timed }, phases);
        var requests = collector.Collect().Services.Single(s => s.Service == StatsService.Kv).Requests;
        Assert.Equal(30_000, requests[RequestPhase.Retry]);
    }

    [Fact]
    public async Task KvRequest_NoStats_IsNotDecided()
    {
        var clock = new FakeTimeProvider();
        var orchestrator = new RetryOrchestrator(clock, NullLogger<RetryOrchestrator>.Instance,
            new Redactor(RedactionLevel.None), null) { Delay = (_, _) => Task.CompletedTask };
        var op = new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() };
        var bucket = CreateBucket(orchestrator, op, () => ResponseStatus.Success);

        using var tokenPair = CancellationTokenPairSource.FromTimeout(clock, TimeSpan.FromSeconds(10));
        await orchestrator.RetryAsync(bucket, op, tokenPair.TokenPair).WaitAsync(Backstop);

        Assert.Equal(PhaseTiming.Unknown, op.PhaseTiming);
    }

    private sealed class FakeResult(RetryReason reason) : IServiceResult
    {
        public RetryReason RetryReason { get; } = reason;
    }

    // The request keeps its phases for all its attempts, and is recorded when the orchestrator is done with it.
    [Fact]
    public async Task HttpRequest_HasItsPhasesOnEveryAttempt_AndIsRecorded()
    {
        var (orchestrator, collector, clock) = Create();
        orchestrator.Delay = (_, _) =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(30));
            return Task.CompletedTask;
        };
        var request = new Couchbase.Core.Retry.Query.QueryRequest
        {
            Statement = "SELECT 1",
            Timeout = TimeSpan.FromSeconds(10),
            Options = new Couchbase.Query.QueryOptions(),
        };
        var seen = new System.Collections.Generic.List<HttpRequestPhases?>();
        var reasons = new[] { RetryReason.SocketNotAvailable, RetryReason.NoRetry };

        Task<FakeResult> Send()
        {
            seen.Add(request.Phases);
            clock.Advance(TimeSpan.FromMilliseconds(2));
            return Task.FromResult(new FakeResult(reasons[seen.Count - 1]));
        }

        await orchestrator.RetryAsync(Send, request).WaitAsync(Backstop);

        Assert.Equal(2, seen.Count);
        Assert.True(seen[0]!.IsTimed);
        Assert.Same(seen[0], seen[1]);
        var requests = collector.Collect().Services.Single(s => s.Service == StatsService.Query).Requests;
        Assert.Equal(30_000, requests[RequestPhase.Retry]);
        // No attempt went through the handler here, so all the time outside the backoff is SDK time.
        Assert.Equal(4_000, requests[RequestPhase.Sdk]);
    }

    // The SDK gets a new collection ID or config between two attempts. That is a wait on the server, so it counts as
    // retry: sdk and io_wait are the phases that point to a slow SDK.
    [Theory]
    [InlineData(ResponseStatus.UnknownCollection, true)]
    [InlineData(ResponseStatus.UnknownCollection, false)]
    [InlineData(ResponseStatus.EConfigOnly, true)]
    public async Task RoundTripBetweenAttempts_IsRetryTime(ResponseStatus first, bool refreshed)
    {
        var clock = new FakeTimeProvider();
        var collector = new PeriodicStatsCollector(clock);
        var orchestrator = new SlowRefreshOrchestrator(clock, collector, refreshed)
        {
            Delay = (_, _) => Task.CompletedTask,
        };
        var op = new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() };
        var attempts = 0;
        var bucket = CreateBucket(orchestrator, op, () => attempts++ == 0 ? first : ResponseStatus.Success, () =>
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            return Task.CompletedTask;
        });

        using var tokenPair = CancellationTokenPairSource.FromTimeout(clock, TimeSpan.FromSeconds(10));
        await orchestrator.RetryAsync(bucket, op, tokenPair.TokenPair).WaitAsync(Backstop);

        var requests = collector.Collect().Services.Single(s => s.Service == StatsService.Kv).Requests;
        Assert.Equal(2, attempts);
        Assert.Equal(2_000_000, requests[RequestPhase.Retry]);
        Assert.Equal(0, requests[RequestPhase.Sdk]);
    }

    private sealed class SlowRefreshOrchestrator(FakeTimeProvider clock, PeriodicStatsCollector collector, bool refreshed)
        : RetryOrchestrator(clock, NullLogger<RetryOrchestrator>.Instance, new Redactor(RedactionLevel.None),
            new PeriodicStatsSource { Collector = collector })
    {
        protected internal override Task<bool> RefreshCollectionId(BucketBase bucket, IOperation op)
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            op.Reset();
            return Task.FromResult(refreshed);
        }
    }

    private static (RetryOrchestrator, PeriodicStatsCollector, FakeTimeProvider) Create(int sampleEvery = 1)
    {
        var clock = new FakeTimeProvider();
        var collector = new PeriodicStatsCollector(clock, sampleEvery);
        var orchestrator = new RetryOrchestrator(clock, NullLogger<RetryOrchestrator>.Instance,
            new Redactor(RedactionLevel.None), new PeriodicStatsSource { Collector = collector })
        {
            Delay = (_, _) => Task.CompletedTask,
        };
        return (orchestrator, collector, clock);
    }

    private static BucketBase CreateBucket(IRetryOrchestrator orchestrator, OperationBase op, Func<ResponseStatus> status,
        Func<Task>? forceConfigUpdate = null)
    {
        // These tests read their own collector, so the one of the cluster, and its timers, are off.
        var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
        options.PeriodicStats.Mode = PeriodicStatsMode.Disabled;
        var bucket = new Mock<BucketBase>("fake", new ClusterContext(null, options),
            new Mock<Couchbase.Core.DI.IScopeFactory>().Object, orchestrator, new Mock<ILogger>().Object,
            new Redactor(RedactionLevel.None), NoopRequestTracer.Instance,
            new Mock<IOperationConfigurator>().Object, new BestEffortRetryStrategy(), new BucketConfig());
        bucket.Setup(b => b.SendAsync(op, It.IsAny<CancellationTokenPair>()))
            .Returns(() =>
            {
                var result = status();
                op.HandleOperationCompleted(AsyncState.BuildErrorResponse(op.Opaque, result));
                return Task.FromResult(result);
            });
        bucket.Setup(b => b.ForceConfigUpdateAsync()).Returns(forceConfigUpdate ?? (() => Task.CompletedTask));
        return bucket.Object;
    }
}
