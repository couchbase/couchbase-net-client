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
using Couchbase.Management.Views;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Couchbase.Views;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Management;

#pragma warning disable CS0618 // The view service is deprecated, but its index manager still sends requests.

/// <summary>
/// The SDK's HTTP clients have no <see cref="HttpClient.Timeout"/> (NCBC-4408), so each management request must
/// end at a deadline of its own. These are the requests that had no deadline other than the 100 s default of
/// <see cref="HttpClient"/>.
/// </summary>
public class ManagementRequestDeadlineTests
{
    // Only bounds a test that hangs.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(10);

    // Short enough that a hanging request ends at once.
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(1);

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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InvokeView(manager, call, CancellationToken.None).WaitAsync(Backstop));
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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Backstop));
    }

    private ViewIndexManager CreateViewIndexManager(HttpMessageHandler handler, ClusterOptions clusterOptions)
    {
        var uris = new Mock<IServiceUriProvider>();
        uris.Setup(u => u.GetRandomViewsUri(It.IsAny<string>())).Returns(new Uri("http://localhost:8092"));
        uris.Setup(u => u.GetRandomManagementUri()).Returns(new Uri("http://localhost:8091"));
        return new ViewIndexManager("default", uris.Object, new RecordingHttpClientFactory(handler),
            NullLogger<ViewIndexManager>.Instance, _redactor, clusterOptions: clusterOptions);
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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InvokeAnalytics(manager, call, CancellationToken.None).WaitAsync(Backstop));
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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Backstop));
    }

    [Fact]
    public async Task GetPendingMutations_EndsAtItsOwnTimeout()
    {
        var handler = new HangingHandler();
        var manager = CreateAnalyticsIndexManager(handler, new ClusterOptions());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.GetPendingMutationsAsync(new GetPendingAnalyticsMutationsOptions().Timeout(Short))
                .WaitAsync(Backstop));
    }

    private AnalyticsIndexManager CreateAnalyticsIndexManager(HttpMessageHandler handler, ClusterOptions clusterOptions)
    {
        var uris = new Mock<IServiceUriProvider>();
        uris.Setup(u => u.GetRandomAnalyticsUri()).Returns(new Uri("http://localhost:8095"));
        uris.Setup(u => u.GetRandomManagementUri()).Returns(new Uri("http://localhost:8091"));
        return new AnalyticsIndexManager(NullLogger<AnalyticsIndexManager>.Instance, Mock.Of<IAnalyticsClient>(),
            _redactor, uris.Object, new RecordingHttpClientFactory(handler), clusterOptions: clusterOptions);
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

    #region HTTP cluster map

    [Fact]
    public async Task HttpClusterMap_WithNoToken_EndsAtTheManagementTimeout()
    {
        var handler = new HangingHandler();
        using var context = new ClusterContext(null,
            new ClusterOptions { ManagementTimeout = Short, EnableConfigPolling = false }
                .WithPasswordAuthentication("username", "password"));
        var clusterMap = new HttpClusterMap(new RecordingHttpClientFactory(handler), context);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            clusterMap.GetClusterMapAsync("default", new HostEndpoint("localhost", 8091), CancellationToken.None)
                .WaitAsync(Backstop));
    }

    // A caller token that can be cancelled, but that no one cancels, does not lift the deadline.
    [Fact]
    public async Task HttpClusterMap_WithATokenThatIsNeverCancelled_EndsAtTheManagementTimeout()
    {
        var handler = new HangingHandler();
        using var context = new ClusterContext(null,
            new ClusterOptions { ManagementTimeout = Short, EnableConfigPolling = false }
                .WithPasswordAuthentication("username", "password"));
        var clusterMap = new HttpClusterMap(new RecordingHttpClientFactory(handler), context);
        using var caller = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            clusterMap.GetClusterMapAsync("default", new HostEndpoint("localhost", 8091), caller.Token)
                .WaitAsync(Backstop));
        Assert.False(caller.IsCancellationRequested);
    }

    #endregion
}
