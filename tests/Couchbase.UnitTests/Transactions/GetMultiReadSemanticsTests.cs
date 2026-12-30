#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Couchbase.Client.Transactions;
using Couchbase.Client.Transactions.Components;
using Couchbase.Client.Transactions.Config;
using Couchbase.Client.Transactions.DataAccess;
using Couchbase.Client.Transactions.DataModel;
using Couchbase.Client.Transactions.Error.Attempts;
using Couchbase.Client.Transactions.Error.External;
using Couchbase.Client.Transactions.Internal;
using Couchbase.Client.Transactions.Internal.Test;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Retry;
using Couchbase.KeyValue;
using Couchbase.UnitTests.KeyValue;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Transactions;

/// <summary>
/// NCBC-4343: GetMulti read semantics, deadline bounds, replica options, expiry and error handling,
/// and the result API, against the transactions get-multi spec.
/// </summary>
public class GetMultiReadSemanticsTests
{
    private const string OurTxn = "txn-ours";
    private const string OurAttempt = "attempt-ours";
    private const string DocX = "doc-x";
    private const string DocY = "doc-y";

    private class Doc
    {
        public string Name { get; set; } = "";
    }

    private static Mock<ICouchbaseCollection> BuildCollection()
    {
        var bucket = new Mock<IBucket>();
        bucket.Setup(b => b.Name).Returns("b");
        var scope = new Mock<IScope>();
        scope.Setup(s => s.Name).Returns("s");
        scope.Setup(s => s.Bucket).Returns(bucket.Object);
        var collection = new Mock<ICouchbaseCollection>();
        collection.Setup(c => c.Name).Returns("c");
        collection.Setup(c => c.Scope).Returns(scope.Object);
        bucket.Setup(b => b.DefaultCollection()).Returns(collection.Object);
        return collection;
    }

    // The ATR document holds an entry for T1's attempt, in the given state. replacedId, if set, is
    // listed as a document T1 replaced.
    private static ILookupInResult AtrWithT1(string state, string? replacedId = null,
        string replacedCollection = "c", string? insertedId = null)
    {
        var replaced = replacedId == null
            ? ""
            : ",\"rep\":[{\"id\":\"" + replacedId + "\",\"bkt\":\"b\",\"scp\":\"s\",\"col\":\"" +
              replacedCollection + "\"}]";
        var inserted = insertedId == null
            ? ""
            : ",\"ins\":[{\"id\":\"" + insertedId + "\",\"bkt\":\"b\",\"scp\":\"s\",\"col\":\"c\"}]";
        var json = JsonDocument.Parse(
            "{\"attempt-t1\":{\"tid\":\"txn-t1\",\"st\":\"" + state + "\",\"exp\":15000" + replaced + inserted + "}}")
            .RootElement.Clone();
        var atr = new Mock<ILookupInResult>();
        atr.Setup(r => r.Exists(0)).Returns(true);
        atr.Setup(r => r.ContentAs<JsonElement>(0)).Returns(json);
        return atr.Object;
    }

    private static TranscodedContentWrapper Content(string name) =>
        new(new Doc { Name = name }, new JsonTranscoder());

    private static DocumentLookupResult Document(ICouchbaseCollection collection, string id,
        string? body, string? staged = null, bool isDeleted = false,
        string? txn = null, string? attempt = null, string? opType = null)
    {
        var lookupIn = new Mock<ILookupInResult>();
        lookupIn.Setup(r => r.IsDeleted).Returns(isDeleted);
        lookupIn.Setup(r => r.Cas).Returns(1UL);
        var result = new DocumentLookupResult(id,
            unstagedContent: body == null ? null : Content(body),
            stagedContent: staged == null ? null : Content(staged),
            lookupIn.Object,
            documentMetadata: null,
            collection);
        if (txn != null)
        {
            result.TransactionXattrs = new TransactionXattrs
            {
                Id = new CompositeId { Transactionid = txn, AttemptId = attempt, OperationId = "op" },
                AtrRef = new AtrRef { Id = "_txn:atr", BucketName = "b", ScopeName = "s", CollectionName = "c" },
                Operation = new StagedOperation { Type = opType },
            };
        }

        return result;
    }

    private static DocumentLookupResult OurStaged(ICouchbaseCollection collection, string opType,
        string? body, string? staged, bool isDeleted = false) =>
        Document(collection, DocX, body, staged, isDeleted, OurTxn, OurAttempt, opType);

    private static DocumentLookupResult T1Staged(ICouchbaseCollection collection, string opType,
        string? body, string? staged, bool isDeleted = false) =>
        Document(collection, DocX, body, staged, isDeleted, "txn-t1", "attempt-t1", opType);

    private static AttemptContext BuildContext(Mock<ICouchbaseCollection> collection,
        params DocumentLookupResult[] documents) =>
        BuildContext(collection, new FakeTimeProvider(DateTimeOffset.UtcNow), documents);

    // GetMulti deadlines use timeProvider, which moves only when a test moves it. It starts at the real
    // time because the transaction expiry is computed from the real clock.
    private static AttemptContext BuildContext(Mock<ICouchbaseCollection> collection,
        FakeTimeProvider timeProvider, params DocumentLookupResult[] documents) =>
        BuildContext(collection, timeProvider, testHooks: null, documents);

    private static AttemptContext BuildContext(Mock<ICouchbaseCollection> collection,
        FakeTimeProvider timeProvider, ITestHooks? testHooks, params DocumentLookupResult[] documents)
    {
        var docs = new Mock<IDocumentRepository>();
        foreach (var document in documents)
        {
            docs.Setup(d => d.LookupDocumentAsync(
                    It.IsAny<ICouchbaseCollection>(), document.Id, It.IsAny<DateTimeOffset>(),
                    It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()))
                .ReturnsAsync(document);
        }

        var overallContext = new TransactionContext(OurTxn, timeProvider.GetUtcNow(), new TransactionsConfig(), null);
        var atr = new AtrRepository(OurAttempt, overallContext, collection.Object, "_txn:atr-ours",
            atrDurability: null, NullLoggerFactory.Instance, new Redactor(RedactionLevel.None));

        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(ITypeTranscoder))).Returns(new JsonTranscoder());
        var cluster = new Mock<ICluster>();
        cluster.Setup(c => c.ClusterServices).Returns(services.Object);

        return new AttemptContext(
            overallContext: overallContext,
            attemptId: OurAttempt,
            testHooks: testHooks,
            redactor: new Redactor(RedactionLevel.None),
            loggerFactory: NullLoggerFactory.Instance,
            cluster: cluster.Object,
            documentRepository: docs.Object,
            atrRepository: atr,
            timeProvider: timeProvider);
    }

    private static List<TransactionGetMultiSpec> Specs(ICouchbaseCollection collection, params string[] ids)
    {
        var specs = new List<TransactionGetMultiSpec>();
        foreach (var id in ids) specs.Add(new(collection, id, null));
        return specs;
    }

    private static TransactionGetMultiOptionsBuilder Mode(TransactionGetMultiMode mode)
    {
        var builder = TransactionGetMultiOptionsBuilder.Create();
        builder.Mode(mode);
        return builder;
    }

    [Fact]
    public async Task GetMulti_OneDocument_OwnStagedReplace_ReturnsStagedContent()
    {
        var collection = BuildCollection();
        var ctx = BuildContext(collection, OurStaged(collection.Object, "replace", body: "before", staged: "ours"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX));

        Assert.True(result.Exists(0));
        Assert.Equal("ours", result.ContentAs<Doc>(0)!.Name);
    }

    [Fact]
    public async Task GetMulti_OneDocument_OwnStagedRemove_IsNotFound()
    {
        var collection = BuildCollection();
        var ctx = BuildContext(collection, OurStaged(collection.Object, "remove", body: "before", staged: null));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX));

        Assert.False(result.Exists(0));
        Assert.Throws<DocumentNotFoundException>(() => result.ContentAs<Doc>(0));
    }

    [Fact]
    public async Task GetMulti_OneDocument_OwnStagedInsert_ReturnsStagedContent()
    {
        // A staged insert is a tombstone that holds the transaction's metadata and staged content.
        var collection = BuildCollection();
        var ctx = BuildContext(collection,
            OurStaged(collection.Object, "insert", body: null, staged: "inserted", isDeleted: true));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX));

        Assert.True(result.Exists(0));
        Assert.Equal("inserted", result.ContentAs<Doc>(0)!.Name);
    }

    [Fact]
    public async Task GetMulti_OneDocument_Tombstone_IsNotFound()
    {
        var collection = BuildCollection();
        var ctx = BuildContext(collection, Document(collection.Object, DocX, body: "", isDeleted: true));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX));

        Assert.False(result.Exists(0));
        Assert.Throws<DocumentNotFoundException>(() => result.ContentAs<Doc>(0));
    }

    [Fact]
    public async Task GetMulti_OneDocument_NotInTransaction_ReturnsBody()
    {
        var collection = BuildCollection();
        var ctx = BuildContext(collection, Document(collection.Object, DocX, body: "plain"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX));

        Assert.True(result.Exists(0));
        Assert.Equal("plain", result.ContentAs<Doc>(0)!.Name);
    }

    [Fact]
    public async Task GetMulti_OneDocument_StagedInsertOfPendingTransaction_IsNotFound()
    {
        var collection = BuildCollection();
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ReturnsAsync(AtrWithT1("PENDING"));
        var ctx = BuildContext(collection,
            T1Staged(collection.Object, "insert", body: null, staged: "T1", isDeleted: true));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX));

        Assert.False(result.Exists(0));
        Assert.Throws<DocumentNotFoundException>(() => result.ContentAs<Doc>(0));
    }

    [Fact]
    public async Task GetMulti_OneDocument_StagedReplaceOfCommittedTransaction_ReturnsStagedContent()
    {
        var collection = BuildCollection();
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ReturnsAsync(AtrWithT1("COMMITTED"));
        var ctx = BuildContext(collection, T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX));

        Assert.Equal("T1", result.ContentAs<Doc>(0)!.Name);
    }

    [Fact]
    public async Task GetMulti_AtrFetchTimesOut_PrioritizeLatency_ReturnsDocumentsFetched()
    {
        var collection = BuildCollection();
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ThrowsAsync(new UnambiguousTimeoutException("ATR read timed out"));
        var ctx = BuildContext(collection,
            T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"),
            Document(collection.Object, DocY, body: "y"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY),
            Mode(TransactionGetMultiMode.PrioritizeLatency));

        Assert.Equal("pre-T1", result.ContentAs<Doc>(0)!.Name);
        Assert.Equal("y", result.ContentAs<Doc>(1)!.Name);
    }

    [Fact]
    public async Task GetMulti_AtrFetchTimesOut_PrioritizeReadSkewDetection_RetriesTheAtrFetch()
    {
        var collection = BuildCollection();
        collection.SetupSequence(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ThrowsAsync(new UnambiguousTimeoutException("ATR read timed out"))
            .ReturnsAsync(AtrWithT1("PENDING"));
        var ctx = BuildContext(collection,
            T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"),
            Document(collection.Object, DocY, body: "y"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY),
            Mode(TransactionGetMultiMode.PrioritizeReadSkewDetection));

        Assert.Equal("pre-T1", result.ContentAs<Doc>(0)!.Name);
        collection.Verify(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task GetMulti_AtrFetch_HasTheKvReadTimeoutAtMost()
    {
        // The ATR entry fetch gets the smaller of what is left of the deadline and the KV read timeout
        // (2.5 s). Here the deadline is the transaction expiry, so the KV read timeout applies.
        var collection = BuildCollection();
        LookupInOptions? atrOptions = null;
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .Callback<string, IEnumerable<LookupInSpec>, LookupInOptions?>((_, _, options) => atrOptions = options)
            .ReturnsAsync(AtrWithT1("PENDING"));
        var ctx = BuildContext(collection,
            T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"),
            Document(collection.Object, DocY, body: "y"));

        await ctx.GetMulti(Specs(collection.Object, DocX, DocY),
            Mode(TransactionGetMultiMode.PrioritizeReadSkewDetection));

        Assert.NotNull(atrOptions?.TimeoutValue);
        Assert.InRange(atrOptions!.TimeoutValue!.Value, TimeSpan.FromTicks(1), TimeSpan.FromSeconds(2.5));
    }

    [Fact]
    public async Task GetMulti_DisableReadSkewDetection_DoesNotReadTheAtr()
    {
        var collection = BuildCollection();
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ReturnsAsync(AtrWithT1("COMMITTED"));
        var ctx = BuildContext(collection,
            T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"),
            Document(collection.Object, DocY, body: "y"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY),
            Mode(TransactionGetMultiMode.DisableReadSkewDetection));

        Assert.Equal("pre-T1", result.ContentAs<Doc>(0)!.Name);
        collection.Verify(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()),
            Times.Never);
    }

    [Fact]
    public async Task GetMulti_DocumentRefetch_HasTheKvReadTimeoutAtMost()
    {
        // In PrioritizeReadSkewDetection mode the deadline becomes the transaction expiry after the first
        // fetch. T1's ATR entry is missing, so X is read again: that read still gets at most the KV read
        // timeout (2.5 s).
        var collection = BuildCollection();
        var missingEntry = new Mock<ILookupInResult>();
        missingEntry.Setup(r => r.Exists(0)).Returns(false);
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ReturnsAsync(missingEntry.Object);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var ctx = BuildContext(collection, clock,
            T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"),
            Document(collection.Object, DocY, body: "y"));
        var deadlines = new List<DateTimeOffset>();
        var docs = (Mock<IDocumentRepository>)Mock.Get(ctx._docs);
        docs.Setup(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), DocX, It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()))
            .Callback<ICouchbaseCollection, string, DateTimeOffset, ITypeTranscoder?, bool>(
                (_, _, deadline, _, _) => deadlines.Add(deadline))
            .ReturnsAsync(T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"));

        await ctx.GetMulti(Specs(collection.Object, DocX, DocY),
            Mode(TransactionGetMultiMode.PrioritizeReadSkewDetection));

        Assert.Equal(2, deadlines.Count);
        Assert.True(deadlines[1] <= clock.GetUtcNow() + TimeSpan.FromSeconds(2.5),
            $"The second read of X had deadline {deadlines[1]:O}, past the KV read timeout.");
    }

    [Fact]
    public async Task GetMulti_ContentAs_DocumentNotFound_Throws()
    {
        var collection = BuildCollection();
        var ctx = BuildContext(collection);
        var docs = (Mock<IDocumentRepository>)Mock.Get(ctx._docs);
        docs.Setup(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), DocX, It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()))
            .ThrowsAsync(new DocumentNotFoundException());

        var result = await ctx.GetMulti(Specs(collection.Object, DocX));

        Assert.False(result.Exists(0));
        Assert.Throws<DocumentNotFoundException>(() => result.ContentAs<Doc>(0));
    }

    [Fact]
    public async Task GetMulti_SpecIndexOutOfRange_ThrowsInvalidArgumentException()
    {
        var collection = BuildCollection();
        var ctx = BuildContext(collection, Document(collection.Object, DocX, body: "plain"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX));

        Assert.Throws<InvalidArgumentException>(() => result.Exists(1));
        Assert.Throws<InvalidArgumentException>(() => result.ContentAs<Doc>(-1));
    }

    [Fact]
    public async Task GetMulti_T1Committed_PostTransactionVersionOnlyForT1Documents()
    {
        // X is staged by T1, which has committed: X's post-T1 version is returned. Y is staged by this
        // transaction, which is not T1, so Y keeps its body. This is the spec as written (it does not
        // cover a transaction's own writes when GetMulti fetches two or more documents).
        var collection = BuildCollection();
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ReturnsAsync(AtrWithT1("COMMITTED"));
        var ctx = BuildContext(collection,
            T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"),
            Document(collection.Object, DocY, body: "before", staged: "ours", txn: OurTxn, attempt: OurAttempt,
                opType: "replace"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY));

        Assert.Equal("T1", result.ContentAs<Doc>(0)!.Name);
        Assert.Equal("before", result.ContentAs<Doc>(1)!.Name);
    }

    // T1 has committed and lists Y, which had no metadata when it was fetched. So GetMulti reads Y again,
    // then reads T1's ATR entry a second time. onSecondReadOfY runs during that second read of Y.
    private static (AttemptContext ctx, Mock<ICouchbaseCollection> collection) T1CommittedListsY(
        FakeTimeProvider clock, Action? onAtrRead = null, Action? onSecondReadOfY = null)
    {
        var collection = BuildCollection();
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .Callback(() => onAtrRead?.Invoke())
            .ReturnsAsync(AtrWithT1("COMMITTED", replacedId: DocY));
        var ctx = BuildContext(collection, clock,
            T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"));
        var readsOfY = 0;
        Mock.Get(ctx._docs).Setup(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), DocY, It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()))
            .Callback(() => { if (++readsOfY == 2) onSecondReadOfY?.Invoke(); })
            .ReturnsAsync(() => Document(collection.Object, DocY, body: "y"));
        return (ctx, collection);
    }

    [Fact]
    public async Task GetMulti_PrioritizeLatency_BoundIsSetOnceAfterTheFirstFetch()
    {
        // The 100 ms bound runs from the first fetch. The clock passes it during the second read of Y,
        // so the second ATR read must not happen, and GetMulti returns the documents it has.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (ctx, collection) = T1CommittedListsY(clock,
            onSecondReadOfY: () => clock.Advance(TimeSpan.FromMilliseconds(150)));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY),
            Mode(TransactionGetMultiMode.PrioritizeLatency));

        Assert.Equal("pre-T1", result.ContentAs<Doc>(0)!.Name);
        Assert.Equal("y", result.ContentAs<Doc>(1)!.Name);
        collection.Verify(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()),
            Times.Once);
    }

    [Fact]
    public async Task GetMulti_BoundExceededBeforeEveryDocumentIsRead_FailsTheAttempt()
    {
        // The clock passes the 100 ms bound during the first ATR read, so the second read of Y cannot
        // start. GetMulti has no current result for Y: per the spec it must fail the attempt (retry),
        // not report Y as missing.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (ctx, collection) = T1CommittedListsY(clock,
            onAtrRead: () => clock.Advance(TimeSpan.FromMilliseconds(150)));

        var ex = await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.GetMulti(Specs(collection.Object, DocX, DocY), Mode(TransactionGetMultiMode.PrioritizeLatency)));

        Assert.True(ex.RetryTransaction);
    }
    [Fact]
    public async Task GetMulti_ReplicaFetch_DoesNotSendAccessDeleted()
    {
        // The get-multi spec: in replica mode, the fetch does not send accessDeleted (MB-63241), even
        // on a server that supports it. GetMulti is the only caller of the deadline overload.
        var collection = BuildCollection();
        LookupInAnyReplicaOptions? sent = null;
        collection.Setup(c => c.LookupInAnyReplicaAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInAnyReplicaOptions?>()))
            .Callback<string, IEnumerable<LookupInSpec>, LookupInAnyReplicaOptions?>((_, _, o) => sent = o)
            .ThrowsAsync(new DocumentUnretrievableException(new AggregateException()));
        var docs = new DocumentRepository(null!, TimeSpan.FromSeconds(2.5), DurabilityLevel.None, OurAttempt,
            new DefaultSerializer());

        await Assert.ThrowsAsync<DocumentUnretrievableException>(() => docs.LookupDocumentAsync(
            collection.Object, DocX, DateTimeOffset.UtcNow.AddSeconds(2), transcoder: null, allowReplica: true));

        Assert.NotNull(sent);
        Assert.False(sent!.AccessDeletedValue);
    }

    [Fact]
    public async Task GetMulti_T1Committed_DocumentInAnotherCollection_IsNotFetchedAgain()
    {
        // T1's ATR entry lists a document with Y's key in another collection. That is not Y, so Y is
        // not one of the documents that were in T1, and GetMulti must not read it again.
        var collection = BuildCollection();
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ReturnsAsync(AtrWithT1("COMMITTED", replacedId: DocY, replacedCollection: "other"));
        var ctx = BuildContext(collection,
            T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"),
            Document(collection.Object, DocY, body: "y"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY));

        Assert.Equal("T1", result.ContentAs<Doc>(0)!.Name);
        Assert.Equal("y", result.ContentAs<Doc>(1)!.Name);
        Mock.Get(ctx._docs).Verify(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), DocY, It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()),
            Times.Once);
    }

    private class ExpiresAt(string stage) : DefaultTestHooks
    {
        public override bool HasExpiredClientSideHook(AttemptContext self, string place, string? docId) =>
            place == stage;
    }

    [Theory]
    [InlineData("getMulti")]
    [InlineData("getMultiIndividualDocument")]
    public async Task GetMulti_Expired_FailsWithoutRollback(string stage)
    {
        // The get-multi spec: TransactionOperationFailed(cause=AttemptExpired, rollback=false,
        // raise=TRANSACTION_EXPIRED).
        var collection = BuildCollection();
        var ctx = BuildContext(collection, new FakeTimeProvider(DateTimeOffset.UtcNow), new ExpiresAt(stage),
            Document(collection.Object, DocX, body: "x"), Document(collection.Object, DocY, body: "y"));

        var ex = await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.GetMulti(Specs(collection.Object, DocX, DocY)));

        Assert.IsType<AttemptExpiredException>(ex.Cause);
        Assert.False(ex.AutoRollbackAttempt);
        Assert.False(ex.RetryTransaction);
        Assert.Equal(TransactionOperationFailedException.FinalError.TransactionExpired, ex.FinalErrorToRaise);
    }

    [Fact]
    public async Task GetMulti_ReadSkewResolutionWithoutAttemptId_ResetsAndRetries()
    {
        // X has metadata of another transaction but no attempt id, so read skew resolution cannot find
        // T1's ATR entry. The spec treats that as an internal bug: warn, then reset and retry. On the
        // second pass X has no metadata, and GetMulti returns it.
        var collection = BuildCollection();
        var ctx = BuildContext(collection, Document(collection.Object, DocY, body: "y"));
        Mock.Get(ctx._docs).SetupSequence(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), DocX, It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()))
            .ReturnsAsync(Document(collection.Object, DocX, body: "x", staged: "T1", txn: "txn-t1",
                attempt: null, opType: "replace"))
            .ReturnsAsync(Document(collection.Object, DocX, body: "x"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY));

        Assert.Equal("x", result.ContentAs<Doc>(0)!.Name);
        Assert.Equal("y", result.ContentAs<Doc>(1)!.Name);
        collection.Verify(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()),
            Times.Never);
    }

    private static Mock<ILookupInResult> MissingAtrEntry()
    {
        var missing = new Mock<ILookupInResult>();
        missing.Setup(r => r.Exists(0)).Returns(false);
        return missing;
    }

    [Fact]
    public async Task GetMulti_OneDocument_MavRereadIsForwardCompatibilityChecked()
    {
        // T1's ATR entry is missing, so MAV reads X again. The version read again carries forward
        // compatibility data that this client cannot meet: GetMulti must check it, as get() does.
        var collection = BuildCollection();
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ReturnsAsync(MissingAtrEntry().Object);
        var ctx = BuildContext(collection);
        var reread = T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1");
        reread.TransactionXattrs!.ForwardCompatibility =
            JsonDocument.Parse("""{"GM_G": [{"p": 99.0, "b": "f"}]}""").RootElement.Clone();
        Mock.Get(ctx._docs).SetupSequence(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), DocX, It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()))
            .ReturnsAsync(T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"))
            .ReturnsAsync(reread);

        await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.GetMulti(Specs(collection.Object, DocX)));
    }

    [Fact]
    public async Task GetMulti_OneDocument_MavReread_KeepsTheReplicaRead()
    {
        // GetMulti from replicas, one document, T1's ATR entry missing: MAV reads X again. That read must
        // also be a replica read, and without accessDeleted (GetMulti's lookup).
        var collection = BuildCollection();
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ReturnsAsync(MissingAtrEntry().Object);
        var ctx = BuildContext(collection,
            T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"));

        var result = await ctx.GetMultiReplicaFromPreferredServerGroup(
            [new TransactionGetMultiReplicaFromPreferredServerGroupSpec(collection.Object, DocX, null)]);

        Assert.Equal("pre-T1", result.ContentAs<Doc>(0)!.Name);
        var docs = Mock.Get(ctx._docs);
        docs.Verify(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), DocX, It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), true),
            Times.Exactly(2));
        docs.Verify(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()),
            Times.Never);
    }

    [Fact]
    public async Task GetMulti_ResetAndRetry_KeepsTheModeBound()
    {
        // X and Y are staged by two other transactions, so GetMulti resets and retries. The 100 ms bound
        // of PrioritizeLatency, set after the first fetch, still applies to the second fetch.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var start = clock.GetUtcNow();
        var collection = BuildCollection();
        var ctx = BuildContext(collection, clock);
        var deadlinesOfX = new List<DateTimeOffset>();
        var docs = Mock.Get(ctx._docs);
        docs.Setup(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), DocX, It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()))
            .Callback<ICouchbaseCollection, string, DateTimeOffset, ITypeTranscoder?, bool>(
                (_, _, deadline, _, _) => deadlinesOfX.Add(deadline))
            .ReturnsAsync(() => deadlinesOfX.Count == 1
                ? T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1")
                : Document(collection.Object, DocX, body: "x"));
        var readsOfY = 0;
        docs.Setup(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), DocY, It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()))
            .ReturnsAsync(() => ++readsOfY == 1
                ? Document(collection.Object, DocY, body: "pre-T2", staged: "T2", txn: "txn-t2",
                    attempt: "attempt-t2", opType: "replace")
                : Document(collection.Object, DocY, body: "y"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY),
            Mode(TransactionGetMultiMode.PrioritizeLatency));

        Assert.Equal("x", result.ContentAs<Doc>(0)!.Name);
        Assert.Equal(2, deadlinesOfX.Count);
        Assert.True(deadlinesOfX[1] <= start + TimeSpan.FromMilliseconds(100),
            $"The read after the reset had deadline {deadlinesOfX[1]:O}, past the 100 ms bound.");
    }

    [Fact]
    public async Task GetMulti_AtrInAnotherBucket_TimeoutIsWorkedOutAfterOpeningTheBucket()
    {
        // T1's ATR is in another bucket. Opening that bucket takes the clock past the 100 ms bound, so the
        // ATR entry must not be read, and GetMulti returns the documents it has.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var collection = BuildCollection();
        var atrCollection = new Mock<ICouchbaseCollection>();
        var otherScope = new Mock<IScope>();
        otherScope.Setup(s => s.Collection("c")).Returns(atrCollection.Object);
        var otherBucket = new Mock<IBucket>();
        otherBucket.Setup(b => b.Scope("s")).Returns(otherScope.Object);
        var cluster = new Mock<ICluster>();
        cluster.Setup(c => c.BucketAsync("b2"))
            .Callback(() => clock.Advance(TimeSpan.FromMilliseconds(150)))
            .Returns(new ValueTask<IBucket>(otherBucket.Object));
        Mock.Get(collection.Object.Scope.Bucket).Setup(b => b.Cluster).Returns(cluster.Object);
        var x = T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1");
        x.TransactionXattrs!.AtrRef = new AtrRef
            { Id = "_txn:atr", BucketName = "b2", ScopeName = "s", CollectionName = "c" };
        var ctx = BuildContext(collection, clock, x, Document(collection.Object, DocY, body: "y"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY),
            Mode(TransactionGetMultiMode.PrioritizeLatency));

        Assert.Equal("pre-T1", result.ContentAs<Doc>(0)!.Name);
        atrCollection.Verify(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()),
            Times.Never);
    }

    [Fact]
    public async Task GetMulti_PrioritizeReadSkewDetection_FirstReadTimesOut_RetryGetsAFullTimeout()
    {
        // The first read of X times out after 3 s, past the first fetch's 2.5 s deadline. In
        // PrioritizeReadSkewDetection mode the read is retried, and the retry must still get a timeout.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var collection = BuildCollection();
        var ctx = BuildContext(collection, clock, Document(collection.Object, DocY, body: "y"));
        var deadlinesOfX = new List<DateTimeOffset>();
        Mock.Get(ctx._docs).Setup(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), DocX, It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()))
            .Returns<ICouchbaseCollection, string, DateTimeOffset, ITypeTranscoder?, bool>((_, _, deadline, _, _) =>
            {
                deadlinesOfX.Add(deadline);
                if (deadlinesOfX.Count == 1)
                {
                    clock.Advance(TimeSpan.FromSeconds(3));
                    throw new UnambiguousTimeoutException("read of X timed out");
                }

                return Task.FromResult(Document(collection.Object, DocX, body: "x"));
            });

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY),
            Mode(TransactionGetMultiMode.PrioritizeReadSkewDetection));

        Assert.Equal("x", result.ContentAs<Doc>(0)!.Name);
        Assert.Equal(2, deadlinesOfX.Count);
        Assert.True(deadlinesOfX[1] > clock.GetUtcNow(), "The retry was given no time.");
    }


    // Review of #341.

    [Fact]
    public async Task GetMulti_OneDocument_AtrLookupTimesOut_RetriesTheTransaction()
    {
        // The ATR read of T1 times out. As in a get(), the error is triaged, which sets retry for a
        // transient error, so the transaction retries instead of failing.
        var collection = BuildCollection();
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ThrowsAsync(new UnambiguousTimeoutException("ATR read timed out"));
        var ctx = BuildContext(collection, T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"));

        var ex = await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.GetMulti(Specs(collection.Object, DocX)));

        Assert.True(ex.RetryTransaction);
    }

    [Fact]
    public async Task GetMulti_T1Committed_DocumentAbsentOnFirstFetch_IsFetchedAgain()
    {
        // Y is read before T1 inserts it, so it is absent. T1 then commits, and its ATR entry lists Y as
        // inserted. GetMulti must read Y again, or it returns T1's X with no Y: read skew.
        var collection = BuildCollection();
        collection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ReturnsAsync(AtrWithT1("COMMITTED", insertedId: DocY));
        var ctx = BuildContext(collection, T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1"));
        Mock.Get(ctx._docs).SetupSequence(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), DocY, It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()))
            .ThrowsAsync(new DocumentNotFoundException())
            .ReturnsAsync(Document(collection.Object, DocY, body: "inserted by T1"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY));

        Assert.Equal("T1", result.ContentAs<Doc>(0)!.Name);
        Assert.True(result.Exists(1));
        Assert.Equal("inserted by T1", result.ContentAs<Doc>(1)!.Name);
    }

    [Fact]
    public async Task GetMulti_TwoDocuments_FailureIsSaved_SoTheNextOperationFails()
    {
        // Standard error handling: an error from GetMulti is saved before it is raised, so the
        // transaction cannot go on (or commit) even if the caller catches the error.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (ctx, collection) = T1CommittedListsY(clock,
            onAtrRead: () => clock.Advance(TimeSpan.FromMilliseconds(150)));
        await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.GetMulti(Specs(collection.Object, DocX, DocY), Mode(TransactionGetMultiMode.PrioritizeLatency)));

        var next = await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.GetMulti(Specs(collection.Object, DocX, DocY)));

        Assert.IsType<PreviousOperationFailedException>(next.Cause);
    }

    [Fact]
    public async Task GetMultiReplica_NoPreferredServerGroup_FailsWithFailOther()
    {
        // The get-multi spec: without a preferred server group in the cluster options, raise FAIL_OTHER
        // with a cause that names the user error. Before, every document read as absent.
        var collection = CollectionWithoutPreferredServerGroup();
        var ctx = BuildContext(BuildCollection());

        var ex = await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.GetMultiReplicaFromPreferredServerGroup(
                [new TransactionGetMultiReplicaFromPreferredServerGroupSpec(collection, DocX, null)]));

        Assert.IsType<InvalidArgumentException>(ex.Cause);
        Assert.False(ex.RetryTransaction);
        Mock.Get(ctx._docs).Verify(d => d.LookupDocumentAsync(
                It.IsAny<ICouchbaseCollection>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<ITypeTranscoder?>(), It.IsAny<bool>()),
            Times.Never);
    }

    private static CouchbaseCollection CollectionWithoutPreferredServerGroup() =>
        new(new Mock<CouchbaseCollectionTests.FakeBucket>().Object,
            new OperationConfigurator(new LegacyTranscoder(), Mock.Of<Couchbase.Core.IO.Compression.IOperationCompressor>(),
                new DefaultObjectPool<OperationBuilder>(new OperationBuilderPoolPolicy()), new BestEffortRetryStrategy()),
            new Mock<ILogger<CouchbaseCollection>>().Object,
            new Mock<ILogger<GetResult>>().Object,
            new Redactor(RedactionLevel.None),
            CouchbaseCollection.DefaultCollectionName,
            Mock.Of<IScope>(scope => scope.IsDefaultScope == true && scope.Name == Scope.DefaultScopeName),
            new Couchbase.Core.Diagnostics.Tracing.NoopRequestTracer(),
            NullFallbackTypeSerializerProvider.Instance,
            new Mock<IServiceProvider>().Object);

    [Fact]
    public async Task GetMultiReplica_OneDocument_OwnStagedRemoveOnStaleReplica_IsNotFound()
    {
        // This transaction staged a remove of X, but the replica still has the old X with no metadata.
        // As in a get(), X is absent.
        var collection = BuildCollection();
        var ctx = BuildContext(collection, Document(collection.Object, DocX, body: "old"));
        var doc = TransactionGetResult.FromNonTransactionDoc(collection.Object, DocX, Content("old"), 1,
            documentMetadata: null, isDeleted: false, transactionXattrs: null);
        ctx.StagedMutations.Add(new StagedMutation(doc, content: null, flags: null, StagedMutationType.Remove));

        var result = await ctx.GetMultiReplicaFromPreferredServerGroup(
            [new TransactionGetMultiReplicaFromPreferredServerGroupSpec(collection.Object, DocX, null)]);

        Assert.False(result.Exists(0));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.5)]
    [InlineData(-1.0)]
    [InlineData(-5.0)]
    public async Task GetMulti_DocumentRead_WithLessThanOneMillisecondLeft_TimesOut(double msLeft)
    {
        // A timeout under 1 ms is not reported as a timeout by the SDK (it becomes 0 ms, or no limit),
        // so the read must time out at once, without a KV call.
        var collection = BuildCollection();
        var docs = new DocumentRepository(null!, TimeSpan.FromSeconds(2.5), DurabilityLevel.None, OurAttempt,
            new DefaultSerializer());

        await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => docs.LookupDocumentAsync(
            collection.Object, DocX, DateTimeOffset.UtcNow + TimeSpan.FromTicks((long)(msLeft * 10_000)),
            transcoder: null, allowReplica: false));

        collection.Verify(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()),
            Times.Never);
    }

    [Fact]
    public async Task GetMulti_PrioritizeLatency_LessThanOneMillisecondLeftForTheAtrRead_ReturnsTheDocuments()
    {
        // Opening T1's ATR bucket leaves 0.5 ms of the 100 ms bound. That is too short for a KV timeout,
        // so the ATR entry is not read, and GetMulti returns the documents it has.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var collection = BuildCollection();
        var atrCollection = new Mock<ICouchbaseCollection>();
        atrCollection.Setup(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()))
            .ReturnsAsync(AtrWithT1("PENDING"));
        var otherScope = new Mock<IScope>();
        otherScope.Setup(s => s.Collection("c")).Returns(atrCollection.Object);
        var otherBucket = new Mock<IBucket>();
        otherBucket.Setup(b => b.Scope("s")).Returns(otherScope.Object);
        var cluster = new Mock<ICluster>();
        cluster.Setup(c => c.BucketAsync("b2"))
            .Callback(() => clock.Advance(TimeSpan.FromTicks(995_000))) // 99.5 ms
            .Returns(new ValueTask<IBucket>(otherBucket.Object));
        Mock.Get(collection.Object.Scope.Bucket).Setup(b => b.Cluster).Returns(cluster.Object);
        var x = T1Staged(collection.Object, "replace", body: "pre-T1", staged: "T1");
        x.TransactionXattrs!.AtrRef = new AtrRef
            { Id = "_txn:atr", BucketName = "b2", ScopeName = "s", CollectionName = "c" };
        var ctx = BuildContext(collection, clock, x, Document(collection.Object, DocY, body: "y"));

        var result = await ctx.GetMulti(Specs(collection.Object, DocX, DocY),
            Mode(TransactionGetMultiMode.PrioritizeLatency));

        Assert.Equal("pre-T1", result.ContentAs<Doc>(0)!.Name);
        atrCollection.Verify(c => c.LookupInAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<LookupInSpec>>(), It.IsAny<LookupInOptions?>()),
            Times.Never);
    }
}
