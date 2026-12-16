#nullable enable
using System;

namespace Couchbase.Core.Diagnostics.Metrics.AppTelemetry;

/// <summary>
/// The text of an App Telemetry endpoint for a log line. An application can configure the endpoint, so it can hold a
/// password or a token.
/// </summary>
internal static class AppTelemetryEndpointText
{
    /// <summary>
    /// Gives the scheme, host, port and path. It leaves out the user info and the query, which can hold secrets. Text
    /// that is not a WebSocket URI is not given at all, as its parts cannot be told apart.
    /// </summary>
    public static string? For(Uri? endpoint)
    {
        if (endpoint is null)
        {
            return null;
        }

        return endpoint.IsAbsoluteUri && endpoint.Scheme is "ws" or "wss"
            ? endpoint.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
            : "(not a ws:// or wss:// URI)";
    }
}
