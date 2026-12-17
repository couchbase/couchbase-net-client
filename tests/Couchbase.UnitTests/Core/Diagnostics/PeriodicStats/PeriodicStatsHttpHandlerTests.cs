#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Couchbase.UnitTests.Core.Diagnostics.PeriodicStats;

// RFC 0087: an HTTP attempt is counted at the end of its stream, and its latency runs to there.
public class PeriodicStatsHttpHandlerTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public bool Disposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(respond(request));

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    // A body that moves the clock on each read, so the latency shows when the attempt ended.
    // Not a MemoryStream: .NET Framework copies one MemoryStream to another with no read, so the clock would not move.
    private sealed class SlowStream(FakeTimeProvider clock, int length) : Stream
    {
        private int _left = length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            clock.Advance(TimeSpan.FromMilliseconds(10));
            var read = Math.Min(Math.Min(count, 4), _left);
            _left -= read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            Task.FromResult(Read(buffer, offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static (HttpClient Client, PeriodicStatsCollector Collector, FakeTimeProvider Clock, StubHandler Shared)
        Create(Func<FakeTimeProvider, HttpResponseMessage> respond)
    {
        var clock = new FakeTimeProvider();
        var collector = new PeriodicStatsCollector(clock);
        var shared = new StubHandler(_ => respond(clock));
        var client = new HttpClient(new PeriodicStatsHttpHandler(shared, collector, StatsService.Query), true);
        return (client, collector, clock, shared);
    }

    private static ServiceWindow Query(PeriodicStatsCollector collector) =>
        collector.Collect().Services.Single(s => s.Service == StatsService.Query);

    [Fact]
    public async Task StreamedBody_CountsTheAttemptAtTheEndOfTheStream()
    {
        var (client, collector, _, _) = Create(c => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new SlowStream(c, 12)),
        });

        using var response = await client.GetAsync("http://node:8093/query/service",
            HttpCompletionOption.ResponseHeadersRead);
        var stream = await response.Content.ReadAsStreamAsync();
        Assert.Equal(1, collector.HttpInFlight);
        Assert.Equal(0, Query(collector).Attempts.Count);

        var buffer = new byte[64];
        while (await stream.ReadAsync(buffer, 0, buffer.Length) > 0)
        {
        }

        var window = Query(collector);
        Assert.Equal(1, window.Attempts.Count);
        Assert.Equal(40_000, window.Attempts.Max);
        Assert.Equal(0, collector.HttpInFlight);
    }

    [Fact]
    public async Task BufferedBody_CountsTheAttemptOnceItIsRead()
    {
        var (client, collector, _, _) = Create(c => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new SlowStream(c, 8)),
        });

        using var response = await client.GetAsync("http://node:8093/query/service");
        await response.Content.ReadAsStringAsync();

        var window = Query(collector);
        Assert.Equal(1, window.Attempts.Count);
        // The latency includes the body reads, each of which moves the clock 10 ms.
        Assert.True(window.Attempts.Max >= 20_000, $"{window.Attempts.Max} us");
    }

    [Fact]
    public async Task UnreadBody_CountsTheAttemptWhenTheResponseIsDisposed()
    {
        var (client, collector, _, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(new byte[100])),
        });

        var response = await client.GetAsync("http://node:8093/query/service",
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(1, collector.HttpInFlight);

        response.Dispose();

        Assert.Equal(1, Query(collector).Attempts.Count);
        Assert.Equal(0, collector.HttpInFlight);
    }

    [Fact]
    public async Task FailedSend_CountsTheAttempt()
    {
        var (client, collector, _, _) = Create(_ => throw new HttpRequestException("refused"));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://node:8093/query/service"));

        Assert.Equal(1, Query(collector).Attempts.Count);
        Assert.Equal(0, collector.HttpInFlight);
    }

    [Fact]
    public async Task ReadToTheEndAndDispose_CountsOnce()
    {
        var (client, collector, _, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(new byte[10])),
        });

        using (var response = await client.GetAsync("http://node:8093/query/service",
                   HttpCompletionOption.ResponseHeadersRead))
        {
            using var stream = await response.Content.ReadAsStreamAsync();
            await stream.CopyToAsync(Stream.Null);
        }

        Assert.Equal(1, Query(collector).Attempts.Count);
        Assert.Equal(0, collector.HttpInFlight);
    }

    [Fact]
    public async Task Headers_AreKept()
    {
        var (client, _, _, _) = Create(_ =>
        {
            var content = new StringContent("{}");
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        using var response = await client.GetAsync("http://node:8093/query/service");

        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("{}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public void Dispose_LeavesTheSharedHandlerOpen()
    {
        var (client, _, _, shared) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK));

        client.Dispose();

        Assert.False(shared.Disposed);
    }

    // RFC 0087 req phases of an HTTP attempt: net to the response headers, then stream to the end of the stream.
    [Fact]
    public async Task OutsideTheOrchestrator_RecordsNetAndStream()
    {
        var (client, collector, _, _) = Create(c =>
        {
            c.Advance(TimeSpan.FromMilliseconds(7));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(c, 8)) };
        });

        using var response = await client.GetAsync("http://node:8093/query/service",
            HttpCompletionOption.ResponseHeadersRead);
        var stream = await response.Content.ReadAsStreamAsync();
        await stream.CopyToAsync(Stream.Null);

        var window = Query(collector);
        var requests = window.Requests;
        Assert.Equal(7_000, requests[RequestPhase.Net]);
        // The reads move the clock; the stream phase is the rest of the attempt.
        Assert.True(requests[RequestPhase.Stream] >= 30_000, $"{requests[RequestPhase.Stream]} us");
        Assert.Equal(window.Attempts.Max - 7_000, requests[RequestPhase.Stream]);
        Assert.Null(requests[RequestPhase.Sdk]);
    }

    // The orchestrator can return before the stream ends: the request is recorded when both are done.
    [Fact]
    public async Task InTheOrchestrator_TheRequestIsRecordedAtTheEndOfItsStream()
    {
        var (client, collector, clock, _) = Create(c =>
        {
            c.Advance(TimeSpan.FromMilliseconds(7));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(c, 8)) };
        });
        var request = new HttpRequestPhases(clock, collector.For(StatsService.Query).Requests);
        clock.Advance(TimeSpan.FromMilliseconds(1));

        using var response = await client.SendAsync(Message(request), HttpCompletionOption.ResponseHeadersRead);
        clock.Advance(TimeSpan.FromMilliseconds(2));
        request.Finish();
        Assert.False(collector.For(StatsService.Query).Requests.Collect().HasAny);

        var stream = await response.Content.ReadAsStreamAsync();
        await stream.CopyToAsync(Stream.Null);

        var window = Query(collector);
        var requests = window.Requests;
        Assert.Equal(7_000, requests[RequestPhase.Net]);
        // The 2 ms before the orchestrator returned are in the stream: the response was still open.
        Assert.Equal(window.Attempts.Max - 7_000, requests[RequestPhase.Stream]);
        Assert.True(requests[RequestPhase.Stream] >= 32_000, $"{requests[RequestPhase.Stream]} us");
        Assert.Equal(1_000, requests[RequestPhase.Sdk]);
    }

    [Fact]
    public async Task InTheOrchestrator_NotSampled_IsCountedNotTimed()
    {
        var (client, collector, _, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("x"),
        });

        using var response = await client.SendAsync(Message(HttpRequestPhases.NotTimed));
        await response.Content.ReadAsStringAsync();

        var window = Query(collector);
        Assert.Equal(1, window.Attempts.Count);
        Assert.Equal(0, window.Attempts.Recorded);
        Assert.False(window.Requests.HasAny);
    }

    // A request is recorded once: a later HTTP call by the same code is not part of it.
    [Fact]
    public async Task AfterTheRequest_AnotherCallDoesNotRecordItAgain()
    {
        var (client, collector, clock, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var request = new HttpRequestPhases(clock, collector.For(StatsService.Query).Requests);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        using var first = await client.SendAsync(Message(request));
        request.Finish();
        Assert.Equal(1_000, Query(collector).Requests[RequestPhase.Sdk]);

        clock.Advance(TimeSpan.FromSeconds(5));
        using var second = await client.GetAsync("http://node:8093/admin/ping");

        Assert.Null(Query(collector).Requests[RequestPhase.Sdk]);
    }

    private static HttpRequestMessage Message(HttpRequestPhases phases)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "http://node:8093/query/service");
        HttpRequestPhases.Attach(message, phases);
        return message;
    }

    // Sampling counts on each thread, so every attempt starts on one new thread.
    [Fact]
    public async Task WithSampling_CountsEveryAttemptButTimesSome()
    {
        var clock = new FakeTimeProvider();
        var collector = new PeriodicStatsCollector(clock, sampleEvery: 4);
        var shared = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new PeriodicStatsHttpHandler(shared, collector, StatsService.Search), true);

        var sends = new Task<HttpResponseMessage>[8];
        var thread = new Thread(() =>
        {
            for (var i = 0; i < sends.Length; i++)
            {
                sends[i] = client.GetAsync("http://node:8094/api/index/x/query");
            }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        foreach (var send in sends)
        {
            using var response = await send;
        }

        var search = collector.Collect().Services.Single(s => s.Service == StatsService.Search);
        Assert.Equal(8, search.Attempts.Count);
        Assert.Equal(2, search.Attempts.Recorded);
    }
}
