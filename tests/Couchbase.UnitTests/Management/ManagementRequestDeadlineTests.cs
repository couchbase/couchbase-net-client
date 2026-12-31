#nullable enable
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Core.Logging;
using Couchbase.Management.Analytics;
using Couchbase.Management.Analytics.Link;
using Couchbase.Management.Buckets;
using Couchbase.Management.Collections;
using Couchbase.Management.Search;
using Couchbase.Management.Users;
using Couchbase.Management.Views;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Couchbase.Views;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Management;

#pragma warning disable CS0618 // The view service is deprecated, but its index manager still sends requests.

/// <summary>
/// The SDK's HTTP clients have no <see cref="HttpClient.Timeout"/> (NCBC-4408), so each management request must
/// end at a deadline of its own. The timeout always applies, and a caller's token can only end a request sooner.
/// </summary>
public class ManagementRequestDeadlineTests
{
    // Only bounds a test that hangs.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(10);

    // The timeout of the tests that end at a timeout. The fake clock reaches it, so its length does not matter.
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(1);

    // Every deadline in these tests runs on this clock, so no test waits on a real timer.
    private readonly FakeTimeProvider _time = new();

    private readonly Redactor _redactor = new(RedactionLevel.None);

    #region View index manager

    public static IEnumerable<object[]> ViewCalls() =>
    [
        ["GetDesignDocument"],
        ["GetAllDesignDocuments"],
        ["UpsertDesignDocument"],
        ["DropDesignDocument"],
        ["PublishDesignDocument"],
    ];

    [Theory]
    [MemberData(nameof(ViewCalls))]
    public async Task ViewIndexManager_WithNoToken_EndsAtTheManagementTimeout(string call)
    {
        var handler = new HangingHandler();
        var manager = CreateViewIndexManager(handler, new ClusterOptions { ManagementTimeout = Short });

        await AssertEndsAtTheTimeout(InvokeView(manager, call, CancellationToken.None), handler, Short);
        Assert.Single(handler.Tokens);
    }

    [Theory]
    [MemberData(nameof(ViewCalls))]
    public async Task ViewIndexManager_WithAToken_EndsWhenTheTokenIsCancelled(string call)
    {
        var handler = new HangingHandler();
        var manager = CreateViewIndexManager(handler, new ClusterOptions());
        using var caller = new CancellationTokenSource();

        var task = InvokeView(manager, call, caller.Token);
        await handler.Calls.WaitForAsync(1).WaitAsync(Backstop);
        caller.Cancel();

        var ex = await AssertCanceled(task);
        Assert.IsAssignableFrom<TaskCanceledException>(ex);
        Assert.Equal(caller.Token, ex.CancellationToken);
    }

    // A publish reads the design document, then writes it. One deadline covers both, so a slow read leaves
    // the write only the rest of the management timeout.
    [Fact]
    public async Task ViewIndexManager_Publish_ReadAndWriteShareOneDeadline()
    {
        var readDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new HangingHandler((call, _) => call == 1
            ? ReplyAfter(readDone.Task, """{"views":{}}""")
            : null);
        var manager = CreateViewIndexManager(handler, new ClusterOptions { ManagementTimeout = TimeSpan.FromSeconds(10) });

        var task = manager.PublishDesignDocumentAsync("doc");
        await handler.Calls.WaitForAsync(1).WaitAsync(Backstop);
        _time.Advance(TimeSpan.FromSeconds(6));
        readDone.SetResult(true);
        await handler.Calls.WaitForAsync(2).WaitAsync(Backstop);

        // 11 s in all: past the one deadline, but not past a new one for the write.
        _time.Advance(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Backstop));
    }

    // Backstop only bounds a hang. On .NET Framework, WaitAsync (Microsoft.Bcl.TimeProvider) ends a cancelled task
    // with no token, so the exception is read from the task itself.
    private static async Task<OperationCanceledException> AssertCanceled(Task task)
    {
        try
        {
            await task.WaitAsync(Backstop);
        }
        catch (OperationCanceledException)
        {
        }

        return await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    // The request stays open until the clock reaches the timeout, then it ends with a cancel.
    private async Task AssertEndsAtTheTimeout(Task task, HangingHandler handler, TimeSpan timeout)
    {
        await handler.Calls.WaitForAsync(1).WaitAsync(Backstop);
        _time.Advance(timeout - TimeSpan.FromTicks(1));
        Assert.False(task.IsCompleted);

        _time.Advance(TimeSpan.FromTicks(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Backstop));
    }

    private static async Task<HttpResponseMessage> ReplyAfter(Task signal, string json)
    {
        await signal.ConfigureAwait(false);
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) };
    }

    private ViewIndexManager CreateViewIndexManager(HttpMessageHandler handler, ClusterOptions clusterOptions)
    {
        var uris = new Mock<IServiceUriProvider>();
        uris.Setup(u => u.GetRandomViewsUri(It.IsAny<string>())).Returns(new Uri("http://localhost:8092"));
        uris.Setup(u => u.GetRandomManagementUri()).Returns(new Uri("http://localhost:8091"));
        return new ViewIndexManager("default", uris.Object, new RecordingHttpClientFactory(handler),
            NullLogger<ViewIndexManager>.Instance, _redactor, clusterOptions: clusterOptions)
        {
            TimeProvider = _time
        };
    }

    private static Task InvokeView(ViewIndexManager manager, string call, CancellationToken token) => call switch
    {
        "GetDesignDocument" => manager.GetDesignDocumentAsync("doc", DesignDocumentNamespace.Production,
            new GetDesignDocumentOptions().CancellationToken(token)),
        "GetAllDesignDocuments" => manager.GetAllDesignDocumentsAsync(DesignDocumentNamespace.Production,
            new GetAllDesignDocumentsOptions().CancellationToken(token)),
        "UpsertDesignDocument" => manager.UpsertDesignDocumentAsync(new DesignDocument { Name = "doc" },
            DesignDocumentNamespace.Production, new UpsertDesignDocumentOptions().CancellationToken(token)),
        "DropDesignDocument" => manager.DropDesignDocumentAsync("doc", DesignDocumentNamespace.Production,
            new DropDesignDocumentOptions().CancellationToken(token)),
        "PublishDesignDocument" => manager.PublishDesignDocumentAsync("doc",
            new PublishDesignDocumentOptions().CancellationToken(token)),
        _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
    };

    #endregion

    #region Analytics index manager

    public static IEnumerable<object[]> AnalyticsHttpCalls() =>
    [
        ["GetPendingMutations"],
        ["CreateLink"],
        ["ReplaceLink"],
        ["DropLink"],
        ["GetLinks"],
    ];

    [Theory]
    [MemberData(nameof(AnalyticsHttpCalls))]
    public async Task AnalyticsIndexManager_WithNoToken_EndsAtTheManagementTimeout(string call)
    {
        var handler = new HangingHandler();
        var manager = CreateAnalyticsIndexManager(handler, new ClusterOptions { ManagementTimeout = Short });

        await AssertEndsAtTheTimeout(InvokeAnalytics(manager, call, CancellationToken.None), handler, Short);
        Assert.Single(handler.Tokens);
    }

    [Theory]
    [MemberData(nameof(AnalyticsHttpCalls))]
    public async Task AnalyticsIndexManager_WithAToken_EndsWhenTheTokenIsCancelled(string call)
    {
        var handler = new HangingHandler();
        var manager = CreateAnalyticsIndexManager(handler, new ClusterOptions());
        using var caller = new CancellationTokenSource();

        var task = InvokeAnalytics(manager, call, caller.Token);
        await handler.Calls.WaitForAsync(1).WaitAsync(Backstop);
        caller.Cancel();

        var ex = await AssertCanceled(task);
        Assert.IsAssignableFrom<TaskCanceledException>(ex);
        Assert.Equal(caller.Token, ex.CancellationToken);
    }

    [Fact]
    public async Task GetPendingMutations_EndsAtItsOwnTimeout()
    {
        var handler = new HangingHandler();
        var manager = CreateAnalyticsIndexManager(handler, new ClusterOptions());

        await AssertEndsAtTheTimeout(
            manager.GetPendingMutationsAsync(new GetPendingAnalyticsMutationsOptions().Timeout(Short)), handler, Short);
    }

    private AnalyticsIndexManager CreateAnalyticsIndexManager(HttpMessageHandler handler, ClusterOptions clusterOptions)
    {
        var uris = new Mock<IServiceUriProvider>();
        uris.Setup(u => u.GetRandomAnalyticsUri()).Returns(new Uri("http://localhost:8095"));
        uris.Setup(u => u.GetRandomManagementUri()).Returns(new Uri("http://localhost:8091"));
        return new AnalyticsIndexManager(NullLogger<AnalyticsIndexManager>.Instance, Mock.Of<IAnalyticsClient>(),
            _redactor, uris.Object, new RecordingHttpClientFactory(handler), clusterOptions: clusterOptions)
        {
            TimeProvider = _time
        };
    }

    private static Task InvokeAnalytics(AnalyticsIndexManager manager, string call, CancellationToken token)
    {
        var link = new S3ExternalAnalyticsLink("link", "Default", "key", "secret", "us-east-1");
        return call switch
        {
            "GetPendingMutations" => manager.GetPendingMutationsAsync(
                new GetPendingAnalyticsMutationsOptions().CancellationToken(token)),
            "CreateLink" => manager.CreateLinkAsync(link, new CreateAnalyticsLinkOptions().WithCancellationToken(token)),
            "ReplaceLink" => manager.ReplaceLinkAsync(link, new ReplaceAnalyticsLinkOptions().WithCancellationToken(token)),
            "DropLink" => manager.DropLinkAsync("link", "Default", new DropAnalyticsLinkOptions().WithCancellationToken(token)),
            "GetLinks" => manager.GetLinks(new GetAnalyticsLinksOptions().WithCancellationToken(token)),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
        };
    }

    #endregion

    #region Token and timeout together

    public static IEnumerable<object[]> ManagerCalls() =>
    [
        ["BucketManager.GetAllBuckets"],
        ["UserManager.GetAllUsers"],
        ["SearchIndexManager.GetAllIndexes"],
        ["CollectionManager.GetAllScopes"],
        ["ViewIndexManager.GetDesignDocument"],
        ["AnalyticsIndexManager.GetLinks"],
        ["AnalyticsIndexManager.GetPendingMutations"],
    ];

    // A caller's token does not turn off the timeout. A token that no one cancels, such as an application shutdown
    // token, must not keep a request open after its timeout.
    [Theory]
    [MemberData(nameof(ManagerCalls))]
    public async Task Manager_WithATokenThatIsNeverCancelled_EndsAtTheTimeout(string call)
    {
        var handler = new HangingHandler();
        using var caller = new CancellationTokenSource();

        await AssertEndsAtTheTimeout(InvokeManager(handler, call, caller.Token, Short), handler, Short);
        Assert.False(caller.IsCancellationRequested);
        Assert.Single(handler.Tokens);
    }

    // The exception carries the caller's token, so a caller can tell its own cancellation from a timeout.
    [Theory]
    [MemberData(nameof(ManagerCalls))]
    public async Task Manager_WithATokenAndALongTimeout_EndsWhenTheTokenIsCancelled(string call)
    {
        var handler = new HangingHandler();
        using var caller = new CancellationTokenSource();

        var task = InvokeManager(handler, call, caller.Token, TimeSpan.FromHours(1));
        await handler.Calls.WaitForAsync(1).WaitAsync(Backstop);
        caller.Cancel();

        var ex = await AssertCanceled(task);
        Assert.IsAssignableFrom<TaskCanceledException>(ex);
        Assert.Equal(caller.Token, ex.CancellationToken);
    }

    // A timer refuses a delay over about 49.7 days. A longer timeout, such as TimeSpan.MaxValue, means no timeout,
    // so the request is sent and only the caller's token ends it.
    [Theory]
    [MemberData(nameof(ManagerCalls))]
    public async Task Manager_WithATokenAndATimeoutPastTheTimerLimit_EndsOnlyWhenTheTokenIsCancelled(string call)
    {
        var handler = new HangingHandler();
        using var caller = new CancellationTokenSource();

        var task = InvokeManager(handler, call, caller.Token, TimeSpan.MaxValue);
        await handler.Calls.WaitForAsync(1).WaitAsync(Backstop);
        _time.Advance(TimeSpan.FromDays(60));
        Assert.False(task.IsCompleted);
        caller.Cancel();

        var ex = await AssertCanceled(task);
        Assert.IsAssignableFrom<TaskCanceledException>(ex);
        Assert.Equal(caller.Token, ex.CancellationToken);
    }

    public static IEnumerable<object[]> ScopeLookupCalls() =>
    [
        ["CollectionExists"],
        ["ScopeExists"],
        ["GetScope"],
    ];

    // These calls read all scopes. That read must use the caller's timeout, not the 75 s default.
    [Theory]
    [MemberData(nameof(ScopeLookupCalls))]
    public async Task CollectionManager_ScopeLookup_EndsAtItsOwnTimeout(string call)
    {
        var handler = new HangingHandler();
        var manager = new CollectionManager(
            new Couchbase.UnitTests.KeyValue.CouchbaseCollectionZoneAwareTests.ZoneAwareFakeBucket(CollectionBucketConfig(), null),
            ManagementUris(), new RecordingHttpClientFactory(handler), NullLogger<CollectionManager>.Instance, _redactor)
        {
            TimeProvider = _time
        };

        Task task = call switch
        {
            "CollectionExists" => manager.CollectionExistsAsync(new CollectionSpec("s", "c"),
                new CollectionExistsOptions().Timeout(Short)),
            "ScopeExists" => manager.ScopeExistsAsync("s", new ScopeExistsOptions().Timeout(Short)),
            "GetScope" => manager.GetScopeAsync("s", new GetScopeOptions().Timeout(Short)),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
        };

        await AssertEndsAtTheTimeout(task, handler, Short);
    }

    // The view and analytics link calls have no Timeout option, so they use the management timeout.
    private Task InvokeManager(HttpMessageHandler handler, string call, CancellationToken token, TimeSpan timeout)
    {
        var factory = new RecordingHttpClientFactory(handler);
        switch (call)
        {
            case "BucketManager.GetAllBuckets":
                return new BucketManager(ManagementUris(), factory, _redactor, NullLogger<BucketManager>.Instance)
                    { TimeProvider = _time }
                    .GetAllBucketsAsync(new GetAllBucketsOptions().CancellationToken(token).Timeout(timeout));
            case "UserManager.GetAllUsers":
                return new UserManager(ManagementUris(), factory, NullLogger<UserManager>.Instance, _redactor)
                    { TimeProvider = _time }
                    .GetAllUsersAsync(new GetAllUsersOptions().CancellationToken(token).Timeout(timeout));
            case "SearchIndexManager.GetAllIndexes":
            {
                var context = new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("u", "p"));
                return new SearchIndexManager(ManagementUris(), factory, NullLogger<SearchIndexManager>.Instance,
                        _redactor, context)
                    { TimeProvider = _time }
                    .GetAllIndexesAsync(new GetAllSearchIndexesOptions().CancellationToken(token).Timeout(timeout));
            }
            case "CollectionManager.GetAllScopes":
                return new CollectionManager(
                        new Couchbase.UnitTests.KeyValue.CouchbaseCollectionZoneAwareTests.ZoneAwareFakeBucket(CollectionBucketConfig(), null),
                        ManagementUris(), factory, NullLogger<CollectionManager>.Instance, _redactor)
                    { TimeProvider = _time }
                    .GetAllScopesAsync(new GetAllScopesOptions().CancellationToken(token).Timeout(timeout));
            case "ViewIndexManager.GetDesignDocument":
                return CreateViewIndexManager(handler, new ClusterOptions { ManagementTimeout = timeout })
                    .GetDesignDocumentAsync("doc", DesignDocumentNamespace.Production,
                        new GetDesignDocumentOptions().CancellationToken(token));
            case "AnalyticsIndexManager.GetLinks":
                return CreateAnalyticsIndexManager(handler, new ClusterOptions { ManagementTimeout = timeout })
                    .GetLinks(new GetAnalyticsLinksOptions().WithCancellationToken(token));
            case "AnalyticsIndexManager.GetPendingMutations":
                return CreateAnalyticsIndexManager(handler, new ClusterOptions())
                    .GetPendingMutationsAsync(new GetPendingAnalyticsMutationsOptions().CancellationToken(token)
                        .Timeout(timeout));
            default:
                throw new ArgumentOutOfRangeException(nameof(call), call, null);
        }
    }

    private static IServiceUriProvider ManagementUris()
    {
        var uri = new Uri("http://localhost:8091");
        var node = new Mock<IClusterNode>();
        node.Setup(n => n.ManagementUri).Returns(uri);
        node.Setup(n => n.SearchUri).Returns(new Uri("http://localhost:8094"));
        node.Setup(n => n.NodesAdapter).Returns(new Couchbase.Core.Configuration.Server.NodeAdapter { CanonicalHostname = "localhost" });
        var uris = new Mock<IServiceUriProvider>();
        uris.Setup(u => u.GetRandomManagementUri()).Returns(uri);
        uris.Setup(u => u.GetRandomManagementNode()).Returns(node.Object);
        uris.Setup(u => u.GetRandomSearchUri()).Returns(new Uri("http://localhost:8094"));
        uris.Setup(u => u.GetRandomSearchNode()).Returns(node.Object);
        return uris.Object;
    }

    private static Couchbase.Core.Configuration.Server.BucketConfig CollectionBucketConfig()
    {
        var config = ResourceHelper.ReadResource(@"Documents\Configs\configWithReplicasAndServerGroups.json",
            InternalSerializationContext.Default.BucketConfig);
        config.Name = "default";
        return config;
    }

    #endregion

    #region HTTP cluster map

    [Fact]
    public async Task HttpClusterMap_WithNoToken_EndsAtTheManagementTimeout()
    {
        var handler = new HangingHandler();
        using var context = new ClusterContext(null,
            new ClusterOptions { ManagementTimeout = Short, EnableConfigPolling = false }
                .WithPasswordAuthentication("username", "password"));
        var clusterMap = new HttpClusterMap(new RecordingHttpClientFactory(handler), context) { TimeProvider = _time };

        await AssertEndsAtTheTimeout(
            clusterMap.GetClusterMapAsync("default", new HostEndpoint("localhost", 8091), CancellationToken.None),
            handler, Short);
    }

    // A caller token that can be cancelled, but that no one cancels, does not lift the deadline.
    [Fact]
    public async Task HttpClusterMap_WithATokenThatIsNeverCancelled_EndsAtTheManagementTimeout()
    {
        var handler = new HangingHandler();
        using var context = new ClusterContext(null,
            new ClusterOptions { ManagementTimeout = Short, EnableConfigPolling = false }
                .WithPasswordAuthentication("username", "password"));
        var clusterMap = new HttpClusterMap(new RecordingHttpClientFactory(handler), context) { TimeProvider = _time };
        using var caller = new CancellationTokenSource();

        await AssertEndsAtTheTimeout(
            clusterMap.GetClusterMapAsync("default", new HostEndpoint("localhost", 8091), caller.Token),
            handler, Short);
        Assert.False(caller.IsCancellationRequested);
    }

    #endregion
}
