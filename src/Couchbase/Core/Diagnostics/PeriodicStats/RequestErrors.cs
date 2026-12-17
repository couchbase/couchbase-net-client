#nullable enable
using System;
using System.Threading;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.HTTP;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// The error the periodic stats count for a request that does not go through the retry orchestrator (RFC 0087).
    /// </summary>
    internal static class RequestErrors
    {
        /// <summary>
        /// The type to count for <paramref name="error"/>. A cancel that the caller did not ask for is a timeout of the
        /// SDK, which has its own name and its own breakdown trigger.
        /// </summary>
        /// <param name="error">The error.</param>
        /// <param name="callerToken">The token that the caller gave, not one that has the timeout.</param>
        /// <param name="readOnly">True when the request changes nothing, so that its timeout is unambiguous.</param>
        internal static Type TypeOf(Exception error, CancellationToken callerToken, bool readOnly)
        {
            if (error is not OperationCanceledException || callerToken.IsCancellationRequested)
            {
                return error.GetType();
            }

            return readOnly ? typeof(UnambiguousTimeoutException) : typeof(AmbiguousTimeoutException);
        }

        /// <summary>
        /// Counts a failed request, with the rule of <see cref="TypeOf"/>.
        /// </summary>
        internal static void RecordError(this ICouchbaseHttpClientFactory factory, StatsService service,
            Exception error, CancellationToken callerToken, bool readOnly) =>
            factory.RecordError(service, TypeOf(error, callerToken, readOnly));
    }
}
