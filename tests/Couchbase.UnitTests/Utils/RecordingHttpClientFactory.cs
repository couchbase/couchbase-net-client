#nullable enable
using System.Collections.Generic;
using System.Net.Http;
using Couchbase.Core.IO.HTTP;

namespace Couchbase.UnitTests.Utils;

/// <summary>
/// Gives a new <see cref="HttpClient"/> over the same handler for each call and records each client.
/// </summary>
internal sealed class RecordingHttpClientFactory(HttpMessageHandler handler) : ICouchbaseHttpClientFactory
{
    private readonly List<HttpClient> _clients = new();

    public IReadOnlyList<HttpClient> Clients
    {
        get
        {
            lock (_clients)
            {
                return _clients.ToArray();
            }
        }
    }

    public HttpClient Create()
    {
        var client = new HttpClient(handler, disposeHandler: false);
        lock (_clients)
        {
            _clients.Add(client);
        }

        return client;
    }

    public HttpCompletionOption DefaultCompletionOption => HttpCompletionOption.ResponseContentRead;
    public HttpMessageHandler Handler => handler;
}
