#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Couchbase.Client.Transactions;
using Couchbase.Client.Transactions.Config;
using Couchbase.Client.Transactions.DataAccess;
using Couchbase.Client.Transactions.DataModel;
using Couchbase.Client.Transactions.Error.External;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.KeyValue;
using Couchbase.Query;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Xunit;

namespace Couchbase.UnitTests.Transactions;

/// <summary>
/// NCBC-4344 (CBSE-23823): query-mode transactions.
/// <list type="bullet">
/// <item>The rows of the internal statements (BEGIN WORK, EXECUTE __get/__update/...) are
/// protocol rows. The user's naming policy must not apply to them.</item>
/// <item>The document content in those rows is decoded with the per-operation transcoder.</item>
/// <item>User content sent as a statement parameter is still encoded with the user's serializer.</item>
/// </list>
/// The cluster is mocked. Each query response is a canned HTTP body that is parsed with the
/// serializer the SDK put on the <see cref="QueryOptions"/>, as QueryClient does.
/// </summary>
public class QueryModeTranscoderTests
{
    private const string GetRowBody =
        """{"results":[{"scas":"1234","doc":{"FirstName":"John"},"txnMeta":{"a":1}}],"status":"success"}""";

    private sealed class QueryCall
    {
        public QueryCall(string statement, string requestBody)
        {
            Statement = statement;
            RequestBody = requestBody;
        }

        public string Statement { get; }
        public string RequestBody { get; }
    }

    /// <summary>Upper-cases the first letter, e.g. scas => Scas.</summary>
    private sealed class CapitalizingNamingPolicy : JsonNamingPolicy
    {
        public override string ConvertName(string name) =>
            name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name.Substring(1);
    }

    private sealed class PascalCaseDoc
    {
        public string FirstName { get; set; } = "";
    }

    private static ITypeSerializer StjSnakeCase() => SystemTextJsonSerializer.Create(
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });

    private static ITypeSerializer StjCapitalizing() => SystemTextJsonSerializer.Create(
        new JsonSerializerOptions { PropertyNamingPolicy = new CapitalizingNamingPolicy() });

    private static ITypeSerializer NewtonsoftSnakeCase()
    {
        var settings = new JsonSerializerSettings
        {
            ContractResolver = new DefaultContractResolver { NamingStrategy = new SnakeCaseNamingStrategy() }
        };
        return new DefaultSerializer(settings, settings);
    }

    private static ITypeSerializer NewtonsoftPascalCase()
    {
        var settings = new JsonSerializerSettings { ContractResolver = new DefaultContractResolver() };
        return new DefaultSerializer(settings, settings);
    }

    private static ICouchbaseCollection BuildCollection()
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
        return collection.Object;
    }

    private static Mock<ICluster> BuildCluster(ITypeSerializer userSerializer, List<QueryCall> calls)
    {
        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(ITypeTranscoder)))
            .Returns(new JsonTranscoder(userSerializer));
        var cluster = new Mock<ICluster>();
        cluster.Setup(c => c.ClusterServices).Returns(services.Object);

        // Moq matches a generic type argument by assignability and the last setup wins, so the
        // object setup must come first.
        SetupQuery<object>(cluster, userSerializer, calls);
        SetupQuery<QueryBeginWorkResponse>(cluster, userSerializer, calls);
        SetupQuery<QueryGetResult>(cluster, userSerializer, calls);
        SetupQuery<QueryInsertResult>(cluster, userSerializer, calls);
        return cluster;
    }

    private static void SetupQuery<T>(Mock<ICluster> cluster, ITypeSerializer userSerializer, List<QueryCall> calls)
    {
        cluster.Setup(c => c.QueryAsync<T>(It.IsAny<string>(), It.IsAny<QueryOptions?>()))
            .Returns(async (string statement, QueryOptions? options) =>
            {
                var serializer = options?.Serializer ?? userSerializer;
                // QueryClient sets the statement before it writes the request body.
                options!.Statement(statement);
                var requestBody = await RequestBody(options, serializer);
                calls.Add(new QueryCall(statement, requestBody));

                var responseBody = statement switch
                {
                    "BEGIN WORK" => """{"results":[{"txid":"attempt-1"}],"status":"success"}""",
                    "EXECUTE __get" => GetRowBody,
                    // Like the server, __update returns the content it was sent.
                    "EXECUTE __update" =>
                        $$$"""{"results":[{"scas":"1234","doc":{{{SentContent(requestBody)}}},"txnMeta":{"a":1}}],"status":"success"}""",
                    "EXECUTE __insert" => """{"results":[{"scas":"5678"}],"status":"success"}""",
                    _ => """{"results":[],"status":"success"}""",
                };

                IQueryResult<T> result = new BlockQueryResult<T>(
                    new MemoryStream(Encoding.UTF8.GetBytes(responseBody)), serializer);
                await ((BlockQueryResult<T>)result).InitializeAsync();
                return result;
            });
    }

    /// <summary>The raw JSON of the content parameter (args[2]) of an __update or __insert.</summary>
    private static string SentContent(string requestBody)
    {
        using var body = JsonDocument.Parse(requestBody);
        return body.RootElement.GetProperty("args")[2].GetRawText();
    }

    private static async Task<string> RequestBody(QueryOptions options, ITypeSerializer serializer)
    {
        using var content = options.GetRequestBody(serializer, NullFallbackTypeSerializerProvider.Instance);
        return await content.ReadAsStringAsync();
    }

    private static AttemptContext BuildContext(Mock<ICluster> cluster)
    {
        var collection = BuildCollection();
        // Injecting an ATR repository short-circuits InitAtrIfNeeded.
        var atr = new Mock<IAtrRepository>(collection, "atr-id");
        return new AttemptContext(
            overallContext: new TransactionContext("txn-1", DateTimeOffset.UtcNow, new TransactionsConfig(), null),
            attemptId: "attempt-1",
            testHooks: null,
            redactor: new Redactor(RedactionLevel.None),
            loggerFactory: NullLoggerFactory.Instance,
            cluster: cluster.Object,
            documentRepository: new Mock<IDocumentRepository>().Object,
            atrRepository: atr.Object);
    }

    private static async Task<(AttemptContext ctx, ICouchbaseCollection collection)> EnterQueryMode(
        ITypeSerializer userSerializer, List<QueryCall> calls)
    {
        var ctx = BuildContext(BuildCluster(userSerializer, calls));
        // Any transactional query moves the attempt to query mode (BEGIN WORK).
        using var _ = await ctx.QueryAsync<object>("SELECT 1");
        return (ctx, BuildCollection());
    }

    public static IEnumerable<object[]> NamingPolicySerializers()
    {
        yield return new object[] { "STJ SnakeCaseLower", StjSnakeCase() };
        yield return new object[] { "STJ capitalizing", StjCapitalizing() };
        yield return new object[] { "Newtonsoft SnakeCaseNamingStrategy", NewtonsoftSnakeCase() };
    }

    [Theory]
    [MemberData(nameof(NamingPolicySerializers))]
    public async Task QueryModeGet_ProtocolRowBindsUnderUserNamingPolicy(string name, ITypeSerializer userSerializer)
    {
        _ = name;
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(userSerializer, calls);

        var result = await ctx.GetOptionalAsync(collection, "doc-1", TransactionGetOptionsBuilder.Create());

        Assert.NotNull(result);
        Assert.Equal(1234UL, result!.Cas);
        Assert.NotNull(result.TxnMeta);
    }

    [Theory]
    [MemberData(nameof(NamingPolicySerializers))]
    public async Task QueryModeReplace_SendsTxnMetaFromTheGetRow(string name, ITypeSerializer userSerializer)
    {
        _ = name;
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(userSerializer, calls);

        var doc = await ctx.GetAsync(collection, "doc-1");
        await ctx.ReplaceAsync(doc, new Dictionary<string, string> { ["k"] = "v" });

        var update = Assert.Single(calls, c => c.Statement == "EXECUTE __update");
        Assert.Contains("\"txnMeta\":{\"a\":1}", update.RequestBody);
        Assert.Contains("\"scas\":\"1234\"", update.RequestBody);
    }

    [Fact]
    public async Task QueryModeReplace_UserContentParameterUsesUserSerializer()
    {
        // Rows are bound with the metadata serializer, but user content must still be encoded
        // with the cluster serializer (PascalCase here, CBSE-22995).
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(NewtonsoftPascalCase(), calls);

        var doc = await ctx.GetAsync(collection, "doc-1");
        await ctx.ReplaceAsync(doc, new PascalCaseDoc { FirstName = "Jane" });

        var update = Assert.Single(calls, c => c.Statement == "EXECUTE __update");
        Assert.Contains("\"FirstName\":\"Jane\"", update.RequestBody);
        Assert.DoesNotContain("\"firstName\"", update.RequestBody);
    }

    [Fact]
    public async Task QueryModeGet_UsesPerOperationJsonTranscoder()
    {
        // Newtonsoft cluster, STJ transcoder on this GET.
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(new DefaultSerializer(), calls);

        var result = await ctx.GetAsync(collection, "doc-1",
            TransactionGetOptionsBuilder.Create().Transcoder(new JsonTranscoder(SystemTextJsonSerializer.Create())));

        var element = result.ContentAs<JsonElement>();
        Assert.Equal(JsonValueKind.Object, element.ValueKind);
        Assert.Equal("John", element.GetProperty("FirstName").GetString());
    }

    [Fact]
    public async Task QueryModeGet_UsesPerOperationRawJsonTranscoder()
    {
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(new DefaultSerializer(), calls);

        var result = await ctx.GetAsync(collection, "doc-1",
            TransactionGetOptionsBuilder.Create().Transcoder(new RawJsonTranscoder()));

        Assert.Equal("""{"FirstName":"John"}""", result.ContentAs<string>());
    }

    [Fact]
    public async Task QueryModeGet_WithoutTranscoder_UsesClusterSerializer()
    {
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(NewtonsoftPascalCase(), calls);

        var result = await ctx.GetAsync(collection, "doc-1");

        Assert.Equal("John", result.ContentAs<PascalCaseDoc>()!.FirstName);
    }

    // The cluster serializer is STJ camelCase and the operation transcoder is STJ snake_case, so
    // content that is encoded with one and decoded with the other loses FirstName.
    private static ITypeSerializer StjCamelCase() => SystemTextJsonSerializer.Create(
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    [Fact]
    public async Task QueryModeReplace_EncodesContentWithPerOperationTranscoder()
    {
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(StjCamelCase(), calls);

        var doc = await ctx.GetAsync(collection, "doc-1");
        var result = await ctx.ReplaceAsync(doc, new PascalCaseDoc { FirstName = "Jane" },
            TransactionReplaceOptionsBuilder.Create().Transcoder(new JsonTranscoder(StjSnakeCase())));

        var update = Assert.Single(calls, c => c.Statement == "EXECUTE __update");
        Assert.Equal("""{"first_name":"Jane"}""", SentContent(update.RequestBody));
        Assert.Equal("Jane", result.ContentAs<PascalCaseDoc>()!.FirstName);
    }

    [Fact]
    public async Task QueryModeInsert_EncodesContentWithPerOperationTranscoder()
    {
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(StjCamelCase(), calls);

        var result = await ctx.InsertAsync(collection, "doc-2", new PascalCaseDoc { FirstName = "Jane" },
            TransactionInsertOptionsBuilder.Create().Transcoder(new JsonTranscoder(StjSnakeCase())));

        var insert = Assert.Single(calls, c => c.Statement == "EXECUTE __insert");
        Assert.Equal("""{"first_name":"Jane"}""", SentContent(insert.RequestBody));
        Assert.Equal("Jane", result.ContentAs<PascalCaseDoc>()!.FirstName);
    }

    private const string RawJsonContent = """{"first_name":"Jane"}""";

    [Fact]
    public async Task QueryModeReplace_RawJsonTranscoderTakesAString()
    {
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(StjCamelCase(), calls);

        var doc = await ctx.GetAsync(collection, "doc-1");
        var result = await ctx.ReplaceAsync(doc, RawJsonContent,
            TransactionReplaceOptionsBuilder.Create().Transcoder(new RawJsonTranscoder()));

        var update = Assert.Single(calls, c => c.Statement == "EXECUTE __update");
        Assert.Equal(RawJsonContent, SentContent(update.RequestBody));
        Assert.Equal(RawJsonContent, result.ContentAs<string>());
    }

    [Fact]
    public async Task QueryModeInsert_RawJsonTranscoderTakesAString()
    {
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(StjCamelCase(), calls);

        var result = await ctx.InsertAsync(collection, "doc-2", RawJsonContent,
            TransactionInsertOptionsBuilder.Create().Transcoder(new RawJsonTranscoder()));

        var insert = Assert.Single(calls, c => c.Statement == "EXECUTE __insert");
        Assert.Equal(RawJsonContent, SentContent(insert.RequestBody));
        Assert.Equal(RawJsonContent, result.ContentAs<string>());
    }

    [Fact]
    public async Task QueryModeReplace_RawJsonTranscoderTakesAByteArray()
    {
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(StjCamelCase(), calls);

        var doc = await ctx.GetAsync(collection, "doc-1");
        var result = await ctx.ReplaceAsync(doc, Encoding.UTF8.GetBytes(RawJsonContent),
            TransactionReplaceOptionsBuilder.Create().Transcoder(new RawJsonTranscoder()));

        var update = Assert.Single(calls, c => c.Statement == "EXECUTE __update");
        Assert.Equal(RawJsonContent, SentContent(update.RequestBody));
        Assert.Equal(RawJsonContent, result.ContentAs<string>());
    }

    [Fact]
    public async Task QueryModeInsert_RawJsonTranscoderTakesAByteArray()
    {
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(StjCamelCase(), calls);

        var result = await ctx.InsertAsync(collection, "doc-2", Encoding.UTF8.GetBytes(RawJsonContent),
            TransactionInsertOptionsBuilder.Create().Transcoder(new RawJsonTranscoder()));

        var insert = Assert.Single(calls, c => c.Statement == "EXECUTE __insert");
        Assert.Equal(RawJsonContent, SentContent(insert.RequestBody));
        Assert.Equal(RawJsonContent, result.ContentAs<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryModeWrites_ByteArrayWithJsonTranscoder_IsRefusedAsBinary(bool perOperationTranscoder)
    {
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(StjCamelCase(), calls);
        var doc = await ctx.GetAsync(collection, "doc-1");
        var content = Encoding.UTF8.GetBytes(RawJsonContent);
        var insertOptions = TransactionInsertOptionsBuilder.Create();
        var replaceOptions = TransactionReplaceOptionsBuilder.Create();
        if (perOperationTranscoder)
        {
            insertOptions.Transcoder(new JsonTranscoder());
            replaceOptions.Transcoder(new JsonTranscoder());
        }

        var insertError = await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.InsertAsync(collection, "doc-2", content, insertOptions));

        // The insert error is recorded in its attempt, so the replace needs a new one.
        var (replaceCtx, _) = await EnterQueryMode(StjCamelCase(), calls);
        var replaceError = await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            replaceCtx.ReplaceAsync(doc, content, replaceOptions));

        Assert.IsType<FeatureNotAvailableException>(insertError.Cause);
        Assert.IsType<FeatureNotAvailableException>(replaceError.Cause);
        Assert.DoesNotContain(calls, c => c.Statement is "EXECUTE __insert" or "EXECUTE __update");
    }

    /// <summary>
    /// Writes valid JSON, but reports the content as binary.
    /// </summary>
    private sealed class BinaryFlagsJsonTranscoder : JsonTranscoder
    {
        public override Couchbase.Core.IO.Operations.Flags GetFormat<T>(T value) =>
            new() { DataFormat = Couchbase.Core.IO.Operations.DataFormat.Binary };

        public override void Encode<T>(Stream stream, T value, Couchbase.Core.IO.Operations.Flags flags,
            Couchbase.Core.IO.Operations.OpCode opcode) =>
            base.Encode(stream, value, base.GetFormat(value), opcode);
    }

    [Fact]
    public async Task QueryModeReplace_BinaryFlagsFromTranscoder_IsRefusedBeforeDispatch()
    {
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(StjCamelCase(), calls);

        var doc = await ctx.GetAsync(collection, "doc-1");
        var ex = await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.ReplaceAsync(doc, new PascalCaseDoc { FirstName = "Jane" },
                TransactionReplaceOptionsBuilder.Create().Transcoder(new BinaryFlagsJsonTranscoder())));

        Assert.IsType<FeatureNotAvailableException>(ex.Cause);
        Assert.DoesNotContain(calls, c => c.Statement == "EXECUTE __update");
    }

    [Fact]
    public async Task QueryModeInsert_BinaryFlagsFromTranscoder_IsRefusedBeforeDispatch()
    {
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(StjCamelCase(), calls);

        var ex = await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.InsertAsync(collection, "doc-2", new PascalCaseDoc { FirstName = "Jane" },
                TransactionInsertOptionsBuilder.Create().Transcoder(new BinaryFlagsJsonTranscoder())));

        Assert.IsType<FeatureNotAvailableException>(ex.Cause);
        Assert.DoesNotContain(calls, c => c.Statement == "EXECUTE __insert");
    }

    public static IEnumerable<object[]> BinaryContent()
    {
        yield return new object[] { "transcoder reports binary flags", "{}", new BinaryFlagsJsonTranscoder() };
        yield return new object[] { "byte array", new byte[] { 1, 2 }, new RawBinaryTranscoder() };
    }

    [Theory]
    [MemberData(nameof(BinaryContent))]
    public async Task QueryModeInsert_CaughtBinaryRefusal_PreventsCommit(string name, object content, ITypeTranscoder transcoder)
    {
        _ = name;
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(StjCamelCase(), calls);

        // The application catches the error and lets the transaction commit.
        await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.InsertAsync(collection, "doc-2", content,
                TransactionInsertOptionsBuilder.Create().Transcoder(transcoder)));

        await Assert.ThrowsAsync<TransactionOperationFailedException>(() => ctx.CommitAsync());
        Assert.DoesNotContain(calls, c => c.Statement == "COMMIT");
    }

    [Theory]
    [MemberData(nameof(BinaryContent))]
    public async Task QueryModeReplace_CaughtBinaryRefusal_PreventsCommit(string name, object content, ITypeTranscoder transcoder)
    {
        _ = name;
        var calls = new List<QueryCall>();
        var (ctx, collection) = await EnterQueryMode(StjCamelCase(), calls);
        var doc = await ctx.GetAsync(collection, "doc-1");

        // The application catches the error and lets the transaction commit.
        await Assert.ThrowsAsync<TransactionOperationFailedException>(() =>
            ctx.ReplaceAsync(doc, content,
                TransactionReplaceOptionsBuilder.Create().Transcoder(transcoder)));

        await Assert.ThrowsAsync<TransactionOperationFailedException>(() => ctx.CommitAsync());
        Assert.DoesNotContain(calls, c => c.Statement == "COMMIT");
    }
}
