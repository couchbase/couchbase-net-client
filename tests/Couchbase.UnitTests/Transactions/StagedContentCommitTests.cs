#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Couchbase.Client.Transactions;
using Couchbase.Client.Transactions.Cleanup;
using Couchbase.Client.Transactions.Config;
using Couchbase.Client.Transactions.DataAccess;
using Couchbase.Client.Transactions.DataModel;
using Couchbase.Client.Transactions.Internal;
using Couchbase.Core;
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
/// NCBC-4329: a commit must write the staged content exactly as it was staged.
/// The tests check the bytes that reach KV on each path that does not use ReplaceBodyWithXattr:
/// lost-transaction cleanup (all server versions) and the commit fallbacks for buckets without
/// subdoc.ReviveDocument (servers older than 7.1).
/// </summary>
public class StagedContentCommitTests
{
    // Valid JSON that DefaultSerializer (Newtonsoft) does not write back unchanged: the
    // whitespace, "1.10", the large float and the date with an offset all change if the
    // content is decoded and encoded again.
    private const string StagedJson =
        "{ \"price\" : 1.10, \"id\" : 123456789012345678.0, \"when\" : \"2024-01-01T00:00:00+02:00\" }";

    private static readonly byte[] StagedBytes = Encoding.UTF8.GetBytes(StagedJson);

    private static Mock<ICouchbaseCollection> BuildCollection()
    {
        // IBucket is not a CouchbaseBucket, so SupportsReplaceBodyWithXattr is false and the
        // repository takes the fallback paths.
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

    private static Func<InsertOptions?> CaptureInsert(Mock<ICouchbaseCollection> collection, Action<byte[]> onContent)
    {
        InsertOptions? captured = null;
        var result = new Mock<IMutationResult>();
        result.Setup(r => r.Cas).Returns(1UL);
        collection.Setup(c => c.InsertAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<InsertOptions?>()))
            .Callback<string, byte[], InsertOptions?>((_, content, opts) =>
            {
                onContent(content);
                captured = opts;
            })
            .ReturnsAsync(result.Object);
        return () => captured;
    }

    private static Func<(IEnumerable<MutateInSpec>? specs, MutateInOptions? opts)> CaptureMutateIn(Mock<ICouchbaseCollection> collection)
    {
        IEnumerable<MutateInSpec>? specs = null;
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

    // Encodes the content the way the KV insert does: flags from GetFormat, body from Encode.
    private static (byte[] body, Flags flags) EncodeForInsert(InsertOptions options, byte[] content)
    {
        var transcoder = options.TranscoderValue!;
        var flags = transcoder.GetFormat(content);
        using var stream = new MemoryStream();
        transcoder.Encode(stream, content, flags, OpCode.Add);
        return (stream.ToArray(), flags);
    }

    private static byte[] SetDocValue(IEnumerable<MutateInSpec> specs)
    {
        var setDoc = specs.Single(s => s.OpCode == OpCode.Set && s.Path == "");
        return Assert.IsType<byte[]>(setDoc.Value);
    }

    private static DocumentRepository BuildRepository() => new(
        new TransactionContext("txn-1", DateTimeOffset.UtcNow, new TransactionsConfig(), null),
        keyValueTimeout: TimeSpan.FromSeconds(10),
        durability: DurabilityLevel.None,
        attemptId: "attempt-1",
        userDataSerializer: new DefaultSerializer());

    #region DocumentRepository fallbacks (no subdoc.ReviveDocument)

    [Fact]
    public async Task UnstageInsert_Fallback_WritesStagedJsonBytesUnchanged()
    {
        var collection = BuildCollection();
        byte[]? passed = null;
        var options = CaptureInsert(collection, c => passed = c);

        await BuildRepository().UnstageInsertOrReplace(collection.Object, "doc-1", cas: 0,
            StagedBytes, insertMode: true, Flags.JsonCommonFlags);

        Assert.Same(StagedBytes, passed);
        var (body, flags) = EncodeForInsert(options()!, passed!);
        // Before NCBC-4329 the JSON transcoder wrote the byte[] as a Base64 JSON string.
        Assert.Equal(StagedJson, Encoding.UTF8.GetString(body));
        Assert.Equal(Flags.JsonCommonFlags, flags);
    }

    [Fact]
    public async Task UnstageInsert_Fallback_BinaryStillWrittenUnchanged()
    {
        var collection = BuildCollection();
        byte[]? passed = null;
        var options = CaptureInsert(collection, c => passed = c);
        var binary = new byte[] { 0x00, 0xFF, 0x10, 0x7B };

        await BuildRepository().UnstageInsertOrReplace(collection.Object, "doc-1", cas: 0,
            binary, insertMode: true, Flags.BinaryCommonFlags);

        var (body, flags) = EncodeForInsert(options()!, passed!);
        Assert.Equal(binary, body);
        Assert.Equal(Flags.BinaryCommonFlags, flags);
    }

    [Fact]
    public async Task UnstageInsert_Fallback_SliceOfLargerBuffer_WritesOnlyTheSlice()
    {
        var collection = BuildCollection();
        byte[]? passed = null;
        var options = CaptureInsert(collection, c => passed = c);
        var buffer = new byte[StagedBytes.Length + 2];
        StagedBytes.CopyTo(buffer, 1);

        await BuildRepository().UnstageInsertOrReplace(collection.Object, "doc-1", cas: 0,
            buffer.AsMemory(1, StagedBytes.Length), insertMode: true, Flags.JsonCommonFlags);

        var (body, _) = EncodeForInsert(options()!, passed!);
        Assert.Equal(StagedBytes, body);
    }

    [Fact]
    public async Task UnstageReplace_Fallback_WritesStagedBytesAndStagedFlags()
    {
        var collection = BuildCollection();
        var captured = CaptureMutateIn(collection);
        var stagedFlags = new Flags { DataFormat = DataFormat.Json, TypeCode = TypeCode.Object };

        await BuildRepository().UnstageInsertOrReplace(collection.Object, "doc-1", cas: 42,
            StagedBytes, insertMode: false, stagedFlags);

        var (specs, opts) = captured();
        Assert.Equal(StagedBytes, SetDocValue(specs!));
        // Before NCBC-4329 the fallback replace did not set flags, so the document kept its old ones.
        Assert.Equal(stagedFlags, opts!.FlagsValue);
    }

    #endregion

    #region Lost-transaction cleanup (all server versions)

    /// <summary>
    /// Behaves like the staged-content wrapper that LookupDocumentAsync builds: raw bytes for
    /// byte[], and anything else decoded with the cleaner's JSON transcoder.
    /// </summary>
    private sealed class StagedLookupContent : IContentAsWrapper
    {
        private readonly byte[] _bytes;

        public StagedLookupContent(byte[] bytes, Flags flags)
        {
            _bytes = bytes;
            Flags = flags;
        }

        public ITypeTranscoder Transcoder { get; } = new JsonTranscoder(new DefaultSerializer());
        public Flags Flags { get; }
        public bool IsBinary => Flags.DataFormat == DataFormat.Binary;

        public T? ContentAs<T>() => typeof(T) == typeof(byte[])
            ? (T)(object)_bytes.ToArray()
            : Transcoder.Decode<T>(_bytes, Flags, OpCode.Get);
    }

    private static DocumentLookupResult StagedDoc(ICouchbaseCollection collection, bool isDeleted)
    {
        var lookupIn = new Mock<ILookupInResult>();
        lookupIn.Setup(l => l.IsDeleted).Returns(isDeleted);
        lookupIn.Setup(l => l.Cas).Returns(42UL);
        // DocumentLookupResult.Expiry reads the txn xattr; no docexpiry means no expiry.
        lookupIn.Setup(l => l.ContentAs<JsonElement>(0)).Returns(JsonDocument.Parse("{}").RootElement);
        return new DocumentLookupResult("doc-1", unstagedContent: null,
            stagedContent: new StagedLookupContent(StagedBytes, Flags.JsonCommonFlags),
            lookupIn.Object, documentMetadata: null, collection);
    }

    private static Cleaner BuildCleaner() =>
        new(Mock.Of<ICluster>(), TimeSpan.FromSeconds(10), NullLoggerFactory.Instance);

    [Fact]
    public async Task Cleanup_CommitStagedInsert_WritesStagedJsonBytesUnchanged()
    {
        var collection = BuildCollection();
        byte[]? passed = null;
        var options = CaptureInsert(collection, c => passed = c);

        await BuildCleaner().CommitStagedDoc(StagedDoc(collection.Object, isDeleted: true), DurabilityLevel.None);

        var (body, flags) = EncodeForInsert(options()!, passed!);
        Assert.Equal(StagedJson, Encoding.UTF8.GetString(body));
        Assert.Equal(Flags.JsonCommonFlags, flags);
    }

    [Fact]
    public async Task Cleanup_CommitStagedReplace_WritesStagedJsonBytesUnchanged()
    {
        var collection = BuildCollection();
        var captured = CaptureMutateIn(collection);

        await BuildCleaner().CommitStagedDoc(StagedDoc(collection.Object, isDeleted: false), DurabilityLevel.None);

        var (specs, opts) = captured();
        Assert.Equal(StagedJson, Encoding.UTF8.GetString(SetDocValue(specs!)));
        Assert.Equal(Flags.JsonCommonFlags, opts!.FlagsValue);
    }

    #endregion

    #region AttemptContext keeps the staged bytes

    [Fact]
    public async Task Replace_CommitsStagedBytes_NotTheCallersLaterChanges()
    {
        var collection = BuildCollection();
        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(ITypeTranscoder)))
            .Returns(new JsonTranscoder(new DefaultSerializer()));
        var cluster = new Mock<ICluster>();
        cluster.Setup(c => c.ClusterServices).Returns(services.Object);

        byte[]? staged = null;
        byte[]? committed = null;
        var docs = new Mock<IDocumentRepository>();
        docs.Setup(d => d.MutateStagedReplace(It.IsAny<TransactionGetResult>(), It.IsAny<IContentAsWrapper>(),
                It.IsAny<string>(), It.IsAny<IAtrRepository>(), It.IsAny<bool>(), It.IsAny<DateTimeOffset?>()))
            .Callback<TransactionGetResult, IContentAsWrapper, string, IAtrRepository, bool, DateTimeOffset?>(
                (_, content, _, _, _, _) => staged = content.ContentAs<byte[]>())
            .ReturnsAsync((43UL, MutationToken.Empty));
        docs.Setup(d => d.UnstageInsertOrReplace(It.IsAny<ICouchbaseCollection>(), It.IsAny<string>(),
                It.IsAny<ulong>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<bool>(), It.IsAny<Flags>(), It.IsAny<DateTimeOffset?>()))
            .Callback<ICouchbaseCollection, string, ulong, ReadOnlyMemory<byte>, bool, Flags, DateTimeOffset?>(
                (_, _, _, finalDoc, _, _, _) => committed = finalDoc.ToArray())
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

        var doc = TransactionGetResult.FromNonTransactionDoc(collection.Object, "doc-1",
            new TranscodedContentWrapper(new JObject { ["name"] = "before" }),
            cas: 42, documentMetadata: null, isDeleted: false, transactionXattrs: null);

        var content = new JObject { ["name"] = "staged" };
        await ctx.ReplaceAsync(doc, content);
        // The caller changes its object after the replace. That change was never staged.
        content["name"] = "changed after staging";
        await ctx.CommitAsync();

        Assert.NotNull(staged);
        Assert.Equal(staged, committed);
        Assert.Contains("\"staged\"", Encoding.UTF8.GetString(committed!));
    }

    #endregion
}
