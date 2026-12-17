#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Sharding;
using Couchbase.KeyValue;
using Couchbase.Management.Collections;
using Couchbase.Management.Views;
using Couchbase.UnitTests.Utils;
using Couchbase.Utils;
using Couchbase.Views;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.KeyValue;

/// <summary>
/// RFC 0087 "Periodic stats": a request that fails is one error. A call that sends several requests, such as
/// GetAnyReplica, counts each that fails, also when the call succeeds. The bucket fails each request with an error that the SDK does not retry, and the orchestrator is real.
/// </summary>
public class CouchbaseCollectionErrorCountTests
{
    private const string Id = "key";

    // Nothing here waits for time to pass. This only bounds a test that hangs.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(10);

    private static readonly LookupInSpec[] Specs = [LookupInSpec.Get("path")];

    [Fact]
    public async Task Get_IsOneError()
    {
        var (collection, bucket) = Create();

        await Assert.ThrowsAsync<AuthenticationFailureException>(() => collection.GetAsync(Id).WaitAsync(Backstop));

        Assert.Equal([("AuthenticationFailure", 1L)], Errors(bucket));
    }

    [Fact]
    public async Task LookupIn_IsOneError()
    {
        var (collection, bucket) = Create();

        await Assert.ThrowsAsync<AuthenticationFailureException>(() => collection.LookupInAsync(Id, Specs).WaitAsync(Backstop));

        Assert.Equal([("AuthenticationFailure", 1L)], Errors(bucket));
    }

    [Fact]
    public async Task AnyReplica_EachFailedReadIsAnError()
    {
        var (collection, bucket) = Create();

        await Assert.ThrowsAsync<DocumentUnretrievableException>(() => collection.GetAnyReplicaAsync(Id).WaitAsync(Backstop));
        await Assert.ThrowsAsync<DocumentUnretrievableException>(() => collection.LookupInAnyReplicaAsync(Id, Specs).WaitAsync(Backstop));

        Assert.Equal(8, bucket.Sent);
        Assert.Equal([("AuthenticationFailure", 8L)], Errors(bucket));
    }

    [Fact]
    public async Task AnyReplica_OneReadSucceeds_TheFailedReadsAreErrors()
    {
        var (collection, bucket) = Create();
        var fail = bucket.Respond;
        bucket.Respond = (op, token) => op.ReplicaIdx is null ? Task.FromResult(ResponseStatus.Success) : fail(op, token);

        await collection.GetAnyReplicaAsync(Id).WaitAsync(Backstop);

        Assert.Equal([("AuthenticationFailure", 3L)], Errors(bucket));
    }

    [Fact]
    public async Task AnyReplica_TheCallersCancelIsAnErrorOfEachRead()
    {
        using var cts = new CancellationTokenSource();
        var (collection, bucket) = Create();
        bucket.Respond = (_, token) =>
        {
            cts.Cancel();
            return Task.FromException<ResponseStatus>(new OperationCanceledException(token.CanceledToken));
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            collection.GetAnyReplicaAsync(Id, new GetAnyReplicaOptions().CancellationToken(cts.Token)).WaitAsync(Backstop));

        Assert.Equal([("RequestCanceled", 4L)], Errors(bucket));
    }

    // A stream leaves out the reads that fail, but each is still a request that failed.
    [Fact]
    public async Task AllReplicasStreams_EachFailedReadIsAnError()
    {
        var (collection, bucket) = Create();

        await ReadAll().WaitAsync(Backstop);

        Assert.Equal([("AuthenticationFailure", 8L)], Errors(bucket));

        async Task ReadAll()
        {
            await foreach (var _ in collection.GetAllReplicasStreamAsync(Id))
            {
                Assert.Fail("Every read fails.");
            }

            await foreach (var _ in collection.LookupInAllReplicasAsync(Id, Specs))
            {
                Assert.Fail("Every read fails.");
            }
        }
    }

    [Fact]
    public async Task AllReplicasTasks_EachFailedReadIsAnError()
    {
        var (collection, bucket) = Create();

        foreach (var read in collection.GetAllReplicasAsync(Id).ToList())
        {
            await Assert.ThrowsAsync<AuthenticationFailureException>(() => read.WaitAsync(Backstop));
        }

        Assert.Equal([("AuthenticationFailure", 4L)], Errors(bucket));
    }

    // The fetch is housekeeping, but the operation that needed the ID fails with its error.
    [Fact]
    public async Task CollectionIdFetchFails_IsOneErrorOfTheOperation()
    {
        var (collection, bucket) = Create(collectionName: "c");

        await Assert.ThrowsAsync<AuthenticationFailureException>(() => collection.GetAsync(Id).WaitAsync(Backstop));

        Assert.Equal([OpCode.GetCidByName], bucket.OpCodes);
        Assert.Equal([("AuthenticationFailure", 1L)], Errors(bucket));
    }

    [Fact]
    public async Task CollectionIdFetchFails_InAnyReplica_IsAnErrorOfEachRead()
    {
        var (collection, bucket) = Create(collectionName: "c");

        await Assert.ThrowsAsync<DocumentUnretrievableException>(() => collection.GetAnyReplicaAsync(Id).WaitAsync(Backstop));

        Assert.Equal([("AuthenticationFailure", 4L)], Errors(bucket));
    }

    private static IEnumerable<(string, long)> Errors(FailingBucket bucket) =>
        bucket.Context.PeriodicStats.Collect().Services.Single(s => s.Service == StatsService.Kv).Errors
            .Select(e => (e.Key, e.Value));

    private static (CouchbaseCollection, FailingBucket) Create(string? collectionName = null)
    {
        var config = ResourceHelper.ReadResource(@"Documents\Configs\configWithReplicasAndServerGroups.json",
            InternalSerializationContext.Default.BucketConfig);

        // The primary is node 1, and the replicas are nodes 0, 2 and 3.
        config.VBucketServerMap.VBucketMap = Enumerable.Repeat<short[]>([1, 0, 2, 3], 1024).ToArray();
        config.BucketCapabilities = [BucketCapabilities.COLLECTIONS, BucketCapabilities.SUBDOC_REPLICA_READ];
        // The stats run on a clock that does not move, so no window can end between the act and the assert.
        var clock = new FakeTimeProvider();
        var options = new ClusterOptions().WithPasswordAuthentication("username", "password");
        options.AddClusterService<TimeProvider>(clock);
        var context = new ClusterContext(null, options);
        var bucket = new FailingBucket(config, context, clock);
        var collection = new CouchbaseCollection(bucket,
            new OperationConfigurator(new LegacyTranscoder(), Mock.Of<IOperationCompressor>(),
                new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
                new BestEffortRetryStrategy()),
            NullLogger<CouchbaseCollection>.Instance, NullLogger<GetResult>.Instance,
            new Redactor(RedactionLevel.None), collectionName ?? CouchbaseCollection.DefaultCollectionName,
            Mock.Of<IScope>(scope => scope.IsDefaultScope == (collectionName == null)
                                     && scope.Name == (collectionName == null ? Scope.DefaultScopeName : "s")),
            new NoopRequestTracer(), NullFallbackTypeSerializerProvider.Instance, Mock.Of<IServiceProvider>());
        return (collection, bucket);
    }

    private sealed class FailingBucket : BucketBase
    {
        public FailingBucket(BucketConfig config, ClusterContext context, TimeProvider clock)
            : base(config.Name, context, Mock.Of<IScopeFactory>(),
                new RetryOrchestrator(clock, NullLogger<RetryOrchestrator>.Instance,
                    new Redactor(RedactionLevel.None), new PeriodicStatsSource { Collector = context.PeriodicStats }),
                NullLogger.Instance, new Redactor(RedactionLevel.None), NoopRequestTracer.Instance,
                Mock.Of<IOperationConfigurator>(), new BestEffortRetryStrategy(), null!)
        {
            ConfigSnapshot = new ConfigSnapshot(config, new VBucketKeyMapper(config,
                new VBucketServerMap(config.VBucketServerMap), new VBucketFactory(Mock.Of<ILogger<VBucket>>())));
        }

        public List<OpCode> OpCodes { get; } = new();

        public int Sent => OpCodes.Count;

        public Func<IOperation, CancellationTokenPair, Task<ResponseStatus>> Respond { get; set; } =
            (_, _) => Task.FromException<ResponseStatus>(new AuthenticationFailureException("No access."));

        internal override Task<ResponseStatus> SendAsync(IOperation op, CancellationTokenPair token = default)
        {
            OpCodes.Add(op.OpCode);
            return Respond(op, token);
        }

        public override ICouchbaseCollectionManager Collections => throw new NotImplementedException();

#pragma warning disable CS0618, CS0672 // Obsolete View service members
        public override IViewIndexManager ViewIndexes => throw new NotImplementedException();

        public override Task<IViewResult<TKey, TValue>> ViewQueryAsync<TKey, TValue>(string designDocument,
            string viewName, ViewOptions? options = null) => throw new NotImplementedException();
#pragma warning restore CS0618, CS0672

        public override Task ForceConfigUpdateAsync() => throw new NotImplementedException();

        public override IScope Scope(string scopeName) => throw new NotImplementedException();

        internal override Task BootstrapAsync(IClusterNode bootstrapNodes) => throw new NotImplementedException();

        public override Task ConfigUpdatedAsync(BucketConfig newConfig) => throw new NotImplementedException();
    }
}
