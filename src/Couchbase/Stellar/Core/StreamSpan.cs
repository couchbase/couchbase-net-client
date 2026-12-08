#if NETCOREAPP3_1_OR_GREATER
using System.Diagnostics;
using System.Threading;
using Couchbase.Core.Diagnostics.Tracing;

namespace Couchbase.Stellar.Core;

#nullable enable

/// <summary>
/// The operation span of a streamed result, which ends when the response stream closes (RFC 77).
/// </summary>
internal sealed class StreamSpan
{
    private IRequestSpan? _span;

    /// <summary>
    /// Takes ownership of <paramref name="span"/>, and ends it at once if the stream has already closed.
    /// </summary>
    public void Attach(IRequestSpan span, bool streamClosed)
    {
        Volatile.Write(ref _span, span);
        if (streamClosed)
        {
            End();
        }
    }

    /// <summary>
    /// Ends the span once, and keeps the caller's <see cref="Activity.Current"/>.
    /// </summary>
    public void End()
    {
        var span = Interlocked.Exchange(ref _span, null);
        if (span is null)
        {
            return;
        }

        // Activity.Stop sets Activity.Current to the parent even when the span is not current, for
        // example when the caller disposes the result under an activity of its own.
        var current = Activity.Current;
        span.End();
        if (Activity.Current != current)
        {
            Activity.Current = current;
        }
    }

    /// <summary>
    /// Marks the span as failed. The retry handler set it to Ok when the first response arrived.
    /// </summary>
    public void Fail() => Volatile.Read(ref _span)?.SetStatus(RequestSpanStatusCode.Error);
}
#endif
