using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.CircuitBreakers;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.RangeScan;
using Couchbase.Core.IO.Operations.SubDocument;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Sharding;
using Couchbase.KeyValue;
using Couchbase.KeyValue.RangeScan;
using Couchbase.Management.Collections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.KeyValue;

/// <summary>
/// A collection and the collection manager live as long as the bucket. These tests change the
/// capabilities of a real bucket after the object exists and check that the next call sees the change.
/// </summary>
public class BucketCapabilityChangeTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    // Each operation sent through the bucket, and the doc flags it had when it was sent.
    private readonly List<(IOperation Operation, SubdocDocFlags DocFlags)> _sent = new();

    [Fact]
    public async Task ScanAsync_AfterConfigAddsRangeScan_SendsRangeScanCreate()
    {
        var bucket = await CreateBucketWithKeyMapperAsync();
        var collection = CreateCollection(bucket);

        var incoming = CreateConfig(rev: 3, activeNode: 1);
        incoming.BucketCapabilities = [BucketCapabilities.RANGE_SCAN];
        await bucket.ConfigUpdatedAsync(incoming).WaitAsync(Deadline);
        Assert.Same(incoming, bucket.CurrentConfig);

        // The mock retry orchestrator fails the first create, and the scan throws that error.
        var enumerator = collection.ScanAsync(new RangeScan()).GetAsyncEnumerator();
        try
        {
            await Assert.ThrowsAsync<TemporaryFailureException>(
                () => enumerator.MoveNextAsync().AsTask().WaitAsync(Deadline));
        }
        finally
        {
            await enumerator.DisposeAsync().AsTask().WaitAsync(Deadline);
        }

        var sent = Assert.Single(_sent);
        Assert.IsType<RangeScanCreate>(sent.Operation);
    }

    [Fact]
    public async Task ScanAsync_AfterConfigRemovesRangeScan_ThrowsFeatureNotAvailable()
    {
        var bucket = await CreateBucketWithKeyMapperAsync(BucketCapabilities.RANGE_SCAN);
        var collection = CreateCollection(bucket);

        await bucket.ConfigUpdatedAsync(CreateConfig(rev: 3, activeNode: 1)).WaitAsync(Deadline);

        var enumerator = collection.ScanAsync(new RangeScan()).GetAsyncEnumerator();
        try
        {
            await Assert.ThrowsAsync<FeatureNotAvailableException>(
                () => enumerator.MoveNextAsync().AsTask().WaitAsync(Deadline));
        }
        finally
        {
            await enumerator.DisposeAsync().AsTask().WaitAsync(Deadline);
        }

        Assert.Empty(_sent);
    }

    [Fact]
    public async Task SubdocAccessDeleted_FollowsTheCurrentConfig()
    {
        var bucket = await CreateBucketWithKeyMapperAsync();
        var collection = CreateCollection(bucket);
        Assert.False(collection.SubdocAccessDeleted);

        var withCapability = CreateConfig(rev: 3, activeNode: 1);
        withCapability.BucketCapabilities = [BucketCapabilities.SUBDOC_ACCESS_DELETED];
        await bucket.ConfigUpdatedAsync(withCapability).WaitAsync(Deadline);
        Assert.True(collection.SubdocAccessDeleted);

        await bucket.ConfigUpdatedAsync(CreateConfig(rev: 4, activeNode: 1)).WaitAsync(Deadline);
        Assert.False(collection.SubdocAccessDeleted);
    }

    [Fact]
    public async Task LookupInAnyReplica_AccessDeleted_AfterConfigAddsCapability_KeepsTheDocFlag()
    {
        var bucket = await CreateBucketWithKeyMapperAsync(BucketCapabilities.SUBDOC_REPLICA_READ);
        var collection = CreateCollection(bucket);

        var incoming = CreateConfig(rev: 3, activeNode: 1);
        incoming.BucketCapabilities = [BucketCapabilities.SUBDOC_REPLICA_READ, BucketCapabilities.SUBDOC_ACCESS_DELETED];
        await bucket.ConfigUpdatedAsync(incoming).WaitAsync(Deadline);

        var replicaFlags = await LookupInAnyReplicaAccessDeletedAsync(collection);

        Assert.NotEmpty(replicaFlags);
        Assert.All(replicaFlags, flags =>
        {
            Assert.True((flags & SubdocDocFlags.AccessDeleted) != 0);
            Assert.True((flags & SubdocDocFlags.ReplicaRead) != 0);
        });
    }

    [Fact]
    public async Task LookupInAnyReplica_AccessDeleted_WithoutCapability_DropsTheDocFlag()
    {
        var bucket = await CreateBucketWithKeyMapperAsync(BucketCapabilities.SUBDOC_REPLICA_READ);
        var collection = CreateCollection(bucket);

        var replicaFlags = await LookupInAnyReplicaAccessDeletedAsync(collection);

        Assert.NotEmpty(replicaFlags);
        Assert.All(replicaFlags, flags =>
        {
            Assert.True((flags & SubdocDocFlags.AccessDeleted) == 0);
            Assert.True((flags & SubdocDocFlags.ReplicaRead) != 0);
        });
    }

    [Theory]
    [InlineData(BucketCapabilities.CREATE_AS_DELETED)]
    [InlineData(BucketCapabilities.SUBDOC_REVIVE_DOCUMENT)]
    public async Task MutateIn_CreateAsDeletedOrReviveDocument_FollowsTheCurrentConfig(string capability)
    {
        var bucket = await CreateBucketWithKeyMapperAsync();
        var collection = CreateCollection(bucket);
        MutateInSpec[] specs = [MutateInSpec.Upsert("name", "value", isXattr: true)];

        await Assert.ThrowsAsync<FeatureNotAvailableException>(
            () => collection.MutateInAsync("key", specs, OptionsThatNeed(capability)).WaitAsync(Deadline));
        Assert.Empty(_sent);

        var incoming = CreateConfig(rev: 3, activeNode: 1);
        incoming.BucketCapabilities = [capability];
        await bucket.ConfigUpdatedAsync(incoming).WaitAsync(Deadline);

        // The mock retry orchestrator fails each operation that is sent.
        await Assert.ThrowsAsync<TemporaryFailureException>(
            () => collection.MutateInAsync("key", specs, OptionsThatNeed(capability)).WaitAsync(Deadline));
        Assert.Single(_sent);
    }

    [Theory]
    [InlineData(BucketCapabilities.CREATE_AS_DELETED)]
    [InlineData(BucketCapabilities.SUBDOC_REVIVE_DOCUMENT)]
    public async Task MutateIn_CreateAsDeletedOrReviveDocument_BucketWithNoConfig_SendsTheOperation(string capability)
    {
        // A fake bucket, as a real bucket always has a config. It records each operation and fails it.
        var bucket = new CouchbaseCollectionZoneAwareTests.ZoneAwareFakeBucket(CreateConfig(rev: 1, activeNode: 0),
            preferredServerGroup: null);
        bucket.ReplaceConfigSnapshot(ConfigSnapshot.Empty);
        var collection = CreateCollection(bucket);
        MutateInSpec[] specs = [MutateInSpec.Upsert("name", "value", isXattr: true)];

        await Assert.ThrowsAsync<TemporaryFailureException>(
            () => collection.MutateInAsync("key", specs, OptionsThatNeed(capability)).WaitAsync(Deadline));

        Assert.Single(bucket.DispatchedReplicaIndexes);
    }

    [Fact]
    public async Task Collections_CreatedBeforeConfigWithHistory_AcceptsHistoryAfterIt()
    {
        var bucket = await CreateBucketWithKeyMapperAsync();
        var manager = bucket.Collections;

        var incoming = CreateConfig(rev: 3, activeNode: 1);
        incoming.BucketCapabilities = [BucketCapabilities.NON_DEDUPED_HISTORY];
        await bucket.ConfigUpdatedAsync(incoming).WaitAsync(Deadline);

        // The create passes the capability check and then fails, as the test cluster has no management node.
        await Assert.ThrowsAsync<ServiceNotAvailableException>(() => manager
            .CreateCollectionAsync("scope", "collection", new CreateCollectionSettings(history: true))
            .WaitAsync(Deadline));
    }

    private static MutateInOptions OptionsThatNeed(string capability) =>
        capability == BucketCapabilities.CREATE_AS_DELETED
            ? new MutateInOptions().CreateAsDeleted(true)
            : new MutateInOptions().ReviveDocument(true);

    /// <summary>
    /// Runs a replica lookup with access deleted, which fails as every read fails, and returns the doc
    /// flags of each replica read.
    /// </summary>
    private async Task<List<SubdocDocFlags>> LookupInAnyReplicaAccessDeletedAsync(ICouchbaseCollection collection)
    {
        LookupInSpec[] specs = [LookupInSpec.Get("name")];
        await Assert.ThrowsAsync<DocumentUnretrievableException>(() => collection
            .LookupInAnyReplicaAsync("key", specs, new LookupInAnyReplicaOptions().AccessDeleted(true))
            .WaitAsync(Deadline));

        var replicaFlags = new List<SubdocDocFlags>();
        foreach (var (operation, docFlags) in _sent)
        {
            if (operation is MultiLookup<byte[]> { ReplicaIdx: not null })
            {
                replicaFlags.Add(docFlags);
            }
        }
        return replicaFlags;
    }

    /// <summary>
    /// A bucket at rev 2 with <paramref name="capabilities"/>. The new vbucket map of rev 2 gives the bucket a
    /// real key mapper, which reads and scans need.
    /// </summary>
    private async Task<CouchbaseBucket> CreateBucketWithKeyMapperAsync(params string[] capabilities)
    {
        var retryOrchestrator = new Mock<IRetryOrchestrator>();
        retryOrchestrator.Setup(x => x.RetryAsync(It.IsAny<BucketBase>(), It.IsAny<IOperation>(),
                It.IsAny<CancellationTokenPair>()))
            .Callback((BucketBase _, IOperation op, CancellationTokenPair _) =>
            {
                lock (_sent)
                {
                    var docFlags = op switch
                    {
                        MultiLookup<byte[]> lookup => lookup.DocFlags,
                        MultiMutation<byte[]> mutation => mutation.DocFlags,
                        _ => SubdocDocFlags.None
                    };
                    _sent.Add((op, docFlags));
                }
            })
            .Returns(() => Task.FromException<ResponseStatus>(new TemporaryFailureException()));

        var bucket = CreateBucket(CreateConfig(rev: 1, activeNode: 0), CreateKeyMapperFactory(), retryOrchestrator.Object);
        var current = CreateConfig(rev: 2, activeNode: 1);
        current.BucketCapabilities = [..capabilities];
        await bucket.ConfigUpdatedAsync(current).WaitAsync(Deadline);
        Assert.Same(current, bucket.CurrentConfig);
        Assert.NotNull(bucket.KeyMapper);
        return bucket;
    }

    private static IVBucketKeyMapperFactory CreateKeyMapperFactory() =>
        new VBucketKeyMapperFactory(new VBucketFactory(new Mock<ILogger<VBucket>>().Object));

    private static CouchbaseCollection CreateCollection(BucketBase bucket) =>
        new(bucket, new Mock<IOperationConfigurator>().Object, new Mock<ILogger<CouchbaseCollection>>().Object,
            new Mock<ILogger<GetResult>>().Object, new Redactor(RedactionLevel.None),
            CouchbaseCollection.DefaultCollectionName,
            Mock.Of<IScope>(scope => scope.IsDefaultScope && scope.Name == Scope.DefaultScopeName),
            NoopRequestTracer.Instance, NullFallbackTypeSerializerProvider.Instance, Mock.Of<IServiceProvider>());

    /// <summary>
    /// Two data nodes and four vbuckets, all active on <paramref name="activeNode"/>.
    /// </summary>
    private static BucketConfig CreateConfig(ulong rev, short activeNode)
    {
        var config = new BucketConfig
        {
            Rev = rev,
            Name = "default",
            Nodes = new List<Node>
            {
                new() { Hostname = "nodeA:8091", Ports = new Ports { Direct = 11210 } },
                new() { Hostname = "nodeB:8091", Ports = new Ports { Direct = 11210 } }
            },
            NodesExt = new List<NodesExt>
            {
                new() { Hostname = "nodeA", Services = new Services { Kv = 11210 } },
                new() { Hostname = "nodeB", Services = new Services { Kv = 11210 } }
            },
            VBucketServerMap = new VBucketServerMapDto
            {
                HashAlgorithm = "CRC",
                NumReplicas = 1,
                ServerList = new[] { "nodeA:11210", "nodeB:11210" },
                VBucketMap = new[]
                {
                    new[] { activeNode, (short)(1 - activeNode) },
                    new[] { activeNode, (short)(1 - activeNode) },
                    new[] { activeNode, (short)(1 - activeNode) },
                    new[] { activeNode, (short)(1 - activeNode) }
                }
            }
        };
        config.OnDeserialized();
        return config;
    }

    private static CouchbaseBucket CreateBucket(BucketConfig bootstrapConfig, IVBucketKeyMapperFactory keyMapperFactory,
        IRetryOrchestrator retryOrchestrator)
    {
        ClusterContext clusterCtx = null;

        var nodeFactory = new Mock<IClusterNodeFactory>();
        nodeFactory.Setup(x => x.CreateClusterNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>()))
            .Returns((HostEndpointWithPort ep, NodeAdapter nodeAdapter) => CreateNode(clusterCtx, ep, nodeAdapter));
        nodeFactory.Setup(x => x.CreateBucketNode(It.IsAny<HostEndpointWithPort>(), It.IsAny<NodeAdapter>(),
                It.IsAny<IBucket>()))
            .Returns((HostEndpointWithPort ep, NodeAdapter nodeAdapter, IBucket owner) =>
            {
                var node = CreateNode(clusterCtx, ep, nodeAdapter);
                node.Owner = owner;
                return node;
            });

        var options = new ClusterOptions().AddClusterService(nodeFactory.Object).WithPasswordAuthentication("username", "password");
        clusterCtx = new ClusterContext(new CancellationTokenSource(), options);

        var bucket = new CouchbaseBucket("default",
            clusterCtx,
            new Mock<IScopeFactory>().Object,
            retryOrchestrator,
            keyMapperFactory,
            new Mock<ILogger<CouchbaseBucket>>().Object,
            new Redactor(RedactionLevel.None),
            NoopRequestTracer.Instance,
            new Mock<IOperationConfigurator>().Object,
            new BestEffortRetryStrategy(),
            bootstrapConfig,
            clusterCtx.ServiceProvider.GetRequiredService<IConfigRefresherFactory>());

        // Like a bootstrapped bucket, it has a node of its own for each KV node of its config.
        foreach (var nodeAdapter in bootstrapConfig.GetNodes())
        {
            if (!nodeAdapter.IsKvNode)
            {
                continue;
            }

            var bucketNode = CreateNode(clusterCtx, HostEndpointWithPort.Create(nodeAdapter, options), nodeAdapter);
            bucketNode.Owner = bucket;
            bucket.Nodes.Add(bucketNode);
        }

        foreach (var nodeAdapter in bootstrapConfig.GetClusterNodes())
        {
            clusterCtx.Topology.AddNode(CreateNode(clusterCtx, HostEndpointWithPort.Create(nodeAdapter, options), nodeAdapter));
        }

        return bucket;
    }

    /// <summary>
    /// A node with a mock connection pool, so it opens no connection.
    /// </summary>
    private static ClusterNode CreateNode(ClusterContext context, HostEndpointWithPort endPoint, NodeAdapter nodeAdapter)
    {
        var poolFactory = new Mock<IConnectionPoolFactory>();
        poolFactory.Setup(x => x.Create(It.IsAny<IConnectionInitializer>(), It.IsAny<string>())).Returns(new Mock<IConnectionPool>().Object);

        return new ClusterNode(context, poolFactory.Object,
            new Mock<ILogger<ClusterNode>>().Object,
            new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()),
            new Mock<ICircuitBreaker>().Object,
            new Mock<ISaslMechanismFactory>().Object,
            new Redactor(RedactionLevel.None),
            endPoint,
            nodeAdapter,
            NoopRequestTracer.Instance,
            new Mock<IOperationConfigurator>().Object,
            new Mock<ILogger<KvConnectionInitializer>>().Object);
    }
}
