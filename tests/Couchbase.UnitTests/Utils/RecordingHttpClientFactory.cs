#nullable enable
using System;
using System.Collections.Generic;
using System.Net.Http;
using Couchbase.Core;
using Couchbase.Core.Diagnostics.PeriodicStats;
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

    public HttpClient Create(StatsService service) => Create();

    public void RecordError(StatsService service, Type errorType)
    {
    }

    public bool CountsErrors => false;

    public SdkInstanceId InstanceId => SdkInstanceId.Standalone;

    public HttpCompletionOption DefaultCompletionOption => HttpCompletionOption.ResponseContentRead;
    public HttpMessageHandler Handler => handler;
}
