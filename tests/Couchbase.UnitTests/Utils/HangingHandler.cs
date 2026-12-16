#nullable enable
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.UnitTests.Helpers;

namespace Couchbase.UnitTests.Utils;

/// <summary>
/// Records each call's token and URI. A call that <c>respond</c> does not answer waits until its token is
/// cancelled.
/// </summary>
internal sealed class HangingHandler(
    Func<int, CancellationToken, Task<HttpResponseMessage>?>? respond = null) : HttpMessageHandler
{
    private readonly List<CancellationToken> _tokens = new();
    private readonly List<Uri?> _uris = new();

    public AsyncCounter Calls { get; } = new();

    public IReadOnlyList<CancellationToken> Tokens
    {
        get
        {
            lock (_tokens)
            {
                return _tokens.ToArray();
            }
        }
    }

    public IReadOnlyList<Uri?> Uris
    {
        get
        {
            lock (_tokens)
            {
                return _uris.ToArray();
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        int call;
        lock (_tokens)
        {
            _tokens.Add(cancellationToken);
            _uris.Add(request.RequestUri);
            call = _tokens.Count;
        }

        Calls.Increment();

        var reply = respond?.Invoke(call, cancellationToken);
        if (reply is not null)
        {
            return await reply.ConfigureAwait(false);
        }

        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException("Not reached.");
    }
}
