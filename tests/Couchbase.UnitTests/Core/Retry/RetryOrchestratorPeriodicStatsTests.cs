#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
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

    private static (RetryOrchestrator, PeriodicStatsCollector, FakeTimeProvider) Create()
    {
        var clock = new FakeTimeProvider();
        var collector = new PeriodicStatsCollector(clock);
        var orchestrator = new RetryOrchestrator(clock, NullLogger<RetryOrchestrator>.Instance,
            new Redactor(RedactionLevel.None), new PeriodicStatsSource { Collector = collector })
        {
            Delay = (_, _) => Task.CompletedTask,
        };
        return (orchestrator, collector, clock);
    }

    private static BucketBase CreateBucket(IRetryOrchestrator orchestrator, OperationBase op, Func<ResponseStatus> status)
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
        return bucket.Object;
    }
}
