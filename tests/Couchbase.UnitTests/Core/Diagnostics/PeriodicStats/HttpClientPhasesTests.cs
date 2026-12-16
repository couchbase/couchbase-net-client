#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Retry;
using Couchbase.Core.Retry.Query;
using Couchbase.Core.Retry.Search;
using Couchbase.Query;
using Couchbase.Search;
using Couchbase.Search.Queries.Simple;
using Couchbase.UnitTests.Utils;
using Couchbase.Views;
using Xunit;

#pragma warning disable CS0618 // The view service is deprecated.

namespace Couchbase.UnitTests.Core.Diagnostics.PeriodicStats;

// RFC 0087 req phases: each service client puts the phases of the request on every message that it sends for it.
public class HttpClientPhasesTests
{
    private readonly List<HttpRequestPhases?> _sent = new();

    [Theory]
    [InlineData(true, false, 1)] // ad hoc
    [InlineData(false, true, 1)] // prepare and execute in one request
    [InlineData(false, false, 2)] // prepare, then execute
    public async Task Query(bool adHoc, bool enhancedPrepared, int messages)
    {
        var client = MockedHttpClients.QueryClient(Responses(messages), enhancedPrepared, onSend: OnSend);
        var options = new QueryOptions().AdHoc(adHoc);
        var request = WithPhases(new QueryRequest { Options = options, Statement = "SELECT 1" });

        using var result = await client.QueryAsync<object>("SELECT 1", options, request);

        AssertSent(request, messages);
    }

    [Fact]
    public async Task Analytics()
    {
        var client = MockedHttpClients.AnalyticsClient(Responses(1), onSend: OnSend);
        var options = new AnalyticsOptions().Timeout(TimeSpan.FromSeconds(75));
        var request = WithPhases((RequestBase) AnalyticsRequest.Create("SELECT 1", options));

        using var result = await client.QueryAsync<object>("SELECT 1", options, request);

        AssertSent(request, 1);
    }

    [Fact]
    public async Task Search()
    {
        var client = MockedHttpClients.SearchClient(Responses(1), onSend: OnSend);
        var request = WithPhases(new FtsSearchRequest
        {
            Index = "index",
            Query = new MatchAllQuery(),
            Options = new SearchOptions(),
        });

        await client.QueryAsync("index", request, null, null, CancellationToken.None);

        AssertSent(request, 1);
    }

    [Fact]
    public async Task Views()
    {
        var client = MockedHttpClients.ViewClient(Responses(1), onSend: OnSend);
        var request = WithPhases(new ViewQuery("bucket", "design", "view"));

        using var result = await client.ExecuteAsync<object, object>(request);

        AssertSent(request, 1);
    }

    private void OnSend(HttpRequestMessage message) => _sent.Add(HttpRequestPhases.Of(message));

    private void AssertSent(RequestBase request, int messages)
    {
        Assert.Equal(messages, _sent.Count);
        Assert.All(_sent, phases => Assert.Same(request.Phases, phases));
    }

    private static T WithPhases<T>(T request) where T : RequestBase
    {
        request.Phases = new HttpRequestPhases(TimeProvider.System, new RequestPhaseRecorder(1));
        return request;
    }

    private static Queue<Task<HttpResponseMessage>> Responses(int count)
    {
        var responses = new Queue<Task<HttpResponseMessage>>();
        for (var i = 0; i < count; i++)
        {
            responses.Enqueue(Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"results":[{"encoded_plan":"p","name":"n"}],"rows":[],"hits":[],"status":"success"}"""),
            }));
        }

        return responses;
    }
}
