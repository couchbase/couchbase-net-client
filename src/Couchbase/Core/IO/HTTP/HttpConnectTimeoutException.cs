using System;
using System.Net.Http;

#nullable enable

namespace Couchbase.Core.IO.HTTP
{
    /// <summary>
    /// The HTTP handler did not set up a new connection within <see cref="ClusterOptions.HttpConnectTimeout"/>.
    /// The server has not processed the request.
    /// </summary>
    internal sealed class HttpConnectTimeoutException : HttpRequestException
    {
        /// <param name="innerException">The cancel that the handler threw.</param>
        public HttpConnectTimeoutException(OperationCanceledException innerException)
            : base("The connection to the node was not set up within ClusterOptions.HttpConnectTimeout.",
                innerException)
        {
        }
    }
}
