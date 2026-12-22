#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Couchbase.Client.Transactions;
using Couchbase.Client.Transactions.Config;
using Couchbase.Client.Transactions.DataAccess;
using Couchbase.Client.Transactions.DataModel;
using Couchbase.Client.Transactions.Internal;
using Couchbase.Client.Transactions.Support;
using Couchbase.Core;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.KeyValue;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Couchbase.UnitTests.Transactions;

/// <summary>
/// NCBC-4334: the expiry rules of the transactional insert and replace options. Zero means
/// "no expiry", as in the KV API. The transactions spec does not define zero; like the Java SDK,
/// a commit with zero removes the expiry that the document has.
/// </summary>
public class TransactionExpiryTests
{
    private static TimeSpan? Build(bool insert, TimeSpan expiry) => insert
        ? TransactionInsertOptionsBuilder.Create().Expiry(expiry).Build().Expiry
        : TransactionReplaceOptionsBuilder.Create().Expiry(expiry).Build().Expiry;

    #region Option builders

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Expiry_Zero_IsKept(bool insert) => Assert.Equal(TimeSpan.Zero, Build(insert, TimeSpan.Zero));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Expiry_NotSet_IsNull(bool insert) => Assert.Null(insert
        ? TransactionInsertOptionsBuilder.Create().Build().Expiry
        : TransactionReplaceOptionsBuilder.Create().Build().Expiry);

    [Fact]
    public void Expiry_Zero_ReplacesAnEarlierExpiry()
    {
        Assert.Equal(TimeSpan.Zero, TransactionInsertOptionsBuilder.Create()
            .Expiry(TimeSpan.FromMinutes(1)).Expiry(TimeSpan.Zero).Build().Expiry);
        Assert.Equal(TimeSpan.Zero, TransactionReplaceOptionsBuilder.Create()
            .Expiry(TimeSpan.FromMinutes(1)).Expiry(TimeSpan.Zero).Build().Expiry);
    }

    public static IEnumerable<object[]> ValidExpiries()
    {
        foreach (var insert in new[] { true, false })
        {
            yield return new object[] { insert, TimeSpan.FromSeconds(1) };
            yield return new object[] { insert, TimeSpan.FromMinutes(10) };
            yield return new object[] { insert, TimeSpan.FromDays(365) };
            // The end time is only checked at staging.
            yield return new object[] { insert, TimeSpan.FromSeconds(uint.MaxValue) };
            yield return new object[] { insert, TimeSpan.MaxValue };
        }
    }

    [Theory]
    [MemberData(nameof(ValidExpiries))]
    public void Expiry_AtLeastOneSecond_IsKept(bool insert, TimeSpan expiry) =>
        Assert.Equal(expiry, Build(insert, expiry));

    public static IEnumerable<object[]> InvalidExpiries()
    {
        foreach (var insert in new[] { true, false })
        {
            yield return new object[] { insert, TimeSpan.FromTicks(1) };
            yield return new object[] { insert, TimeSpan.FromMilliseconds(999) };
            yield return new object[] { insert, TimeSpan.FromTicks(-1) };
            yield return new object[] { insert, TimeSpan.FromSeconds(-1) };
            yield return new object[] { insert, TimeSpan.MinValue };
        }
    }

    [Theory]
    [MemberData(nameof(InvalidExpiries))]
    public void Expiry_OutOfRange_Throws(bool insert, TimeSpan expiry) =>
        Assert.Throws<InvalidArgumentException>(() => Build(insert, expiry));

    #endregion

    #region ToAbsolute

    // The server stores the expiry as an unsigned 32-bit number of seconds since the Unix epoch.
    private static readonly DateTimeOffset LatestExpiry = DateTimeOffset.FromUnixTimeSeconds(uint.MaxValue);
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ToAbsolute_AddsTheExpiryToNow() =>
        Assert.Equal(Now.AddMinutes(10), TransactionExpiry.ToAbsolute(TimeSpan.FromMinutes(10), Now));

    [Fact]
    public void ToAbsolute_Zero_IsNoExpiry()
    {
        Assert.Equal(TransactionExpiry.NoExpiry, TransactionExpiry.ToAbsolute(TimeSpan.Zero, Now));
        Assert.Equal(0, TransactionExpiry.NoExpiry.ToUnixTimeSeconds());
    }

    [Fact]
    public void ToServerExpiry_NoExpiry_IsZero() =>
        Assert.Equal(TimeSpan.Zero, TransactionExpiry.ToServerExpiry(TransactionExpiry.NoExpiry));

    [Fact]
    public void ToServerExpiry_PastTime_IsAtLeastOneSecond() =>
        // Zero would mean "no expiry", so an end time that has passed must still expire the document.
        Assert.Equal(TimeSpan.FromSeconds(1), TransactionExpiry.ToServerExpiry(Now));

    [Fact]
    public void ToAbsolute_EndingAtTheLatestTime_IsKept() =>
        Assert.Equal(LatestExpiry, TransactionExpiry.ToAbsolute(LatestExpiry - Now, Now));

    public static IEnumerable<object[]> TooLongExpiries()
    {
        yield return new object[] { LatestExpiry - Now + TimeSpan.FromSeconds(1) };
        yield return new object[] { TimeSpan.FromSeconds(uint.MaxValue) };
        yield return new object[] { TimeSpan.MaxValue };
    }

    [Theory]
    [MemberData(nameof(TooLongExpiries))]
    public void ToAbsolute_EndingAfterTheLatestTime_Throws(TimeSpan expiry) =>
        Assert.Throws<InvalidArgumentException>(() => TransactionExpiry.ToAbsolute(expiry, Now));

    [Fact]
    public void ToAbsolute_ChecksTheLimitAgainstTheTimeOfStaging()
    {
        // Valid when the option is set, but no longer at a later staging time: the check must use the staging time.
        var expiry = LatestExpiry - Now;
        Assert.Equal(expiry, TransactionInsertOptionsBuilder.Create().Expiry(expiry).Build().Expiry);
        Assert.Throws<InvalidArgumentException>(() => TransactionExpiry.ToAbsolute(expiry, Now.AddSeconds(2)));
    }

    #endregion

    #region AttemptContext

    /// <summary>The absolute expiry that one mutation staged, and the one that it committed.</summary>
    private static Task<(DateTimeOffset? staged, DateTimeOffset? committed)> StageAndCommit(bool insert, TimeSpan expiry) =>
        StageAndCommit(insert ? Mutation.Insert : Mutation.Replace, expiry);

    public enum Mutation
    {
        Insert,
        Replace,
        // The replace expiry is the one that counts, and the commit is an insert.
        InsertThenReplace,
    }

    private static async Task<(DateTimeOffset? staged, DateTimeOffset? committed)> StageAndCommit(Mutation mutation, TimeSpan expiry)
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

        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(ITypeTranscoder)))
            .Returns(new JsonTranscoder(new DefaultSerializer()));
        var cluster = new Mock<ICluster>();
        cluster.Setup(c => c.ClusterServices).Returns(services.Object);

        var staged = new List<DateTimeOffset?>();
        var committed = new List<DateTimeOffset?>();
        var docs = new Mock<IDocumentRepository>();
        docs.Setup(d => d.MutateStagedInsert(It.IsAny<ICouchbaseCollection>(), It.IsAny<string>(), It.IsAny<IContentAsWrapper>(),
                It.IsAny<string>(), It.IsAny<IAtrRepository>(), It.IsAny<ulong?>(), It.IsAny<DateTimeOffset?>()))
            .Callback<ICouchbaseCollection, string, IContentAsWrapper, string, IAtrRepository, ulong?, DateTimeOffset?>(
                (_, _, _, _, _, _, e) => staged.Add(e))
            .ReturnsAsync((43UL, MutationToken.Empty));
        docs.Setup(d => d.MutateStagedReplace(It.IsAny<TransactionGetResult>(), It.IsAny<IContentAsWrapper>(),
                It.IsAny<string>(), It.IsAny<IAtrRepository>(), It.IsAny<bool>(), It.IsAny<DateTimeOffset?>()))
            .Callback<TransactionGetResult, IContentAsWrapper, string, IAtrRepository, bool, DateTimeOffset?>(
                (_, _, _, _, _, e) => staged.Add(e))
            .ReturnsAsync((43UL, MutationToken.Empty));
        docs.Setup(d => d.UnstageInsertOrReplace(It.IsAny<ICouchbaseCollection>(), It.IsAny<string>(),
                It.IsAny<ulong>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<bool>(), It.IsAny<Flags>(), It.IsAny<DateTimeOffset?>()))
            .Callback<ICouchbaseCollection, string, ulong, ReadOnlyMemory<byte>, bool, Flags, DateTimeOffset?>(
                (_, _, _, _, _, _, e) => committed.Add(e))
            .ReturnsAsync((44UL, (MutationToken?)MutationToken.Empty));

        var ctx = new AttemptContext(
            overallContext: new TransactionContext("txn-1", DateTimeOffset.UtcNow, new TransactionsConfig(), null),
            attemptId: "attempt-1",
            testHooks: null,
            redactor: new Redactor(RedactionLevel.None),
            loggerFactory: NullLoggerFactory.Instance,
            cluster: cluster.Object,
            documentRepository: docs.Object,
            atrRepository: new Mock<IAtrRepository>(collection.Object, "atr-id").Object);

        var content = new JObject { ["name"] = "staged" };
        if (mutation == Mutation.InsertThenReplace)
        {
            var inserted = await ctx.InsertAsync(collection.Object, "doc-1", content,
                TransactionInsertOptionsBuilder.Create().Expiry(TimeSpan.FromDays(1)));
            staged.Clear();
            await ctx.ReplaceAsync(inserted, content, TransactionReplaceOptionsBuilder.Create().Expiry(expiry));
        }
        else if (mutation == Mutation.Insert)
        {
            await ctx.InsertAsync(collection.Object, "doc-1", content,
                TransactionInsertOptionsBuilder.Create().Expiry(expiry));
        }
        else
        {
            var doc = TransactionGetResult.FromNonTransactionDoc(collection.Object, "doc-1",
                new TranscodedContentWrapper(new JObject { ["name"] = "before" }),
                cas: 42, documentMetadata: null, isDeleted: false, transactionXattrs: null);
            await ctx.ReplaceAsync(doc, content, TransactionReplaceOptionsBuilder.Create().Expiry(expiry));
        }
        await ctx.CommitAsync();

        return (Assert.Single(staged), Assert.Single(committed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ZeroExpiry_StagesAndCommitsNoExpiry(bool insert)
    {
        var (staged, committed) = await StageAndCommit(insert, TimeSpan.Zero);

        // Before NCBC-4334 both were "now", and the server deleted the document 1 s after the commit.
        Assert.Equal(TransactionExpiry.NoExpiry, staged);
        Assert.Equal(TransactionExpiry.NoExpiry, committed);
    }

    [Fact]
    public async Task InsertThenReplace_StagesAndCommitsTheReplaceExpiry()
    {
        var expiry = TimeSpan.FromMinutes(10);
        var before = DateTimeOffset.UtcNow;
        var (staged, committed) = await StageAndCommit(Mutation.InsertThenReplace, expiry);
        var after = DateTimeOffset.UtcNow;

        // Before, the replace of a staged insert dropped its expiry, and the document did not expire.
        Assert.NotNull(staged);
        Assert.InRange(staged!.Value, before + expiry, after + expiry);
        Assert.Equal(staged, committed);
    }

    [Fact]
    public async Task InsertThenReplace_WithZero_CommitsNoExpiry()
    {
        var (staged, committed) = await StageAndCommit(Mutation.InsertThenReplace, TimeSpan.Zero);

        Assert.Equal(TransactionExpiry.NoExpiry, staged);
        Assert.Equal(TransactionExpiry.NoExpiry, committed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PositiveExpiry_StagesAndCommitsTheSameAbsoluteExpiry(bool insert)
    {
        var expiry = TimeSpan.FromMinutes(10);
        var before = DateTimeOffset.UtcNow;
        var (staged, committed) = await StageAndCommit(insert, expiry);
        var after = DateTimeOffset.UtcNow;

        Assert.NotNull(staged);
        Assert.InRange(staged!.Value, before + expiry, after + expiry);
        Assert.Equal(staged, committed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TooLongExpiry_ThrowsWhenStaged(bool insert)
    {
        var ex = await Record.ExceptionAsync(() => StageAndCommit(insert, TimeSpan.MaxValue));

        Assert.IsType<InvalidArgumentException>(ex);
    }

    #endregion

    #region DocumentRepository

    private static Mock<ICouchbaseCollection> BuildCollection()
    {
        // A mocked IBucket is not a CouchbaseBucket: the repository takes the paths without
        // ReplaceBodyWithXattr, and SupportsPreserveTtl is true (the bucket supports collections).
        var bucket = new Mock<IBucket>();
        bucket.Setup(b => b.Name).Returns("b");
        bucket.Setup(b => b.SupportsCollections).Returns(true);
        var scope = new Mock<IScope>();
        scope.Setup(s => s.Name).Returns("s");
        scope.Setup(s => s.Bucket).Returns(bucket.Object);
        var collection = new Mock<ICouchbaseCollection>();
        collection.Setup(c => c.Name).Returns("c");
        collection.Setup(c => c.Scope).Returns(scope.Object);
        bucket.Setup(b => b.DefaultCollection()).Returns(collection.Object);
        return collection;
    }

    private static Func<(List<MutateInSpec>? specs, MutateInOptions? opts)> CaptureMutateIn(Mock<ICouchbaseCollection> collection)
    {
        List<MutateInSpec>? specs = null;
        MutateInOptions? opts = null;
        var result = new Mock<IMutateInResult>();
        result.Setup(r => r.Cas).Returns(1UL);
        result.Setup(r => r.MutationToken).Returns(MutationToken.Empty);
        collection.Setup(c => c.MutateInAsync(It.IsAny<string>(), It.IsAny<IEnumerable<MutateInSpec>>(), It.IsAny<MutateInOptions?>()))
            .Callback<string, IEnumerable<MutateInSpec>, MutateInOptions?>((_, s, o) =>
            {
                specs = s.ToList();
                opts = o;
            })
            .ReturnsAsync(result.Object);
        return () => (specs, opts);
    }

    private static DocumentRepository BuildRepository() => new(
        new TransactionContext("txn-1", DateTimeOffset.UtcNow, new TransactionsConfig(), null),
        keyValueTimeout: TimeSpan.FromSeconds(10),
        durability: DurabilityLevel.None,
        attemptId: "attempt-1",
        userDataSerializer: new DefaultSerializer());

    private static async Task<List<MutateInSpec>> StageReplace(DateTimeOffset? expiry)
    {
        var collection = BuildCollection();
        var captured = CaptureMutateIn(collection);
        var doc = TransactionGetResult.FromNonTransactionDoc(collection.Object, "doc-1",
            new TranscodedContentWrapper(new JObject { ["name"] = "before" }),
            cas: 42, documentMetadata: null, isDeleted: false, transactionXattrs: null);

        await BuildRepository().MutateStagedReplace(doc,
            new TranscodedContentWrapper(new JObject { ["name"] = "staged" }), "op-1",
            new Mock<IAtrRepository>(collection.Object, "atr-id").Object, accessDeleted: false, expiry);

        return captured().specs!;
    }

    [Fact]
    public async Task StagedReplace_WithExpiry_WritesDocExpiry()
    {
        var expiry = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);

        var specs = await StageReplace(expiry);

        var docExpiry = Assert.Single(specs, s => s.Path == TransactionFields.DocExpiry);
        Assert.Equal(2_000_000_000L, docExpiry.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StagedReplace_WithNoExpiryOrNone_WritesNoDocExpiry(bool noExpiry)
    {
        // Like Java, zero is not written, so a cleanup keeps the expiry of the document.
        var specs = await StageReplace(noExpiry ? TransactionExpiry.NoExpiry : null);

        Assert.DoesNotContain(specs, s => s.Path == TransactionFields.DocExpiry);
    }

    [Fact]
    public async Task UnstageReplace_NoExpiry_SendsZeroWithoutPreserveTtl()
    {
        var collection = BuildCollection();
        var captured = CaptureMutateIn(collection);

        await BuildRepository().UnstageInsertOrReplace(collection.Object, "doc-1", cas: 42,
            new byte[] { 0x7B, 0x7D }, insertMode: false, Flags.JsonCommonFlags, TransactionExpiry.NoExpiry);

        // Before, zero kept the expiry of the document. Now, as in Java, the commit removes it.
        var opts = captured().opts!;
        Assert.Equal(TimeSpan.Zero, opts.ExpiryValue);
        Assert.False(opts.PreserveTtlValue);
    }

    [Fact]
    public async Task UnstageReplace_NotSet_PreservesTtl()
    {
        var collection = BuildCollection();
        var captured = CaptureMutateIn(collection);

        await BuildRepository().UnstageInsertOrReplace(collection.Object, "doc-1", cas: 42,
            new byte[] { 0x7B, 0x7D }, insertMode: false, Flags.JsonCommonFlags, expiry: null);

        Assert.True(captured().opts!.PreserveTtlValue);
    }

    #endregion
}
