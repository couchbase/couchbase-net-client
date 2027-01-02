#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Couchbase.Utils;

internal static class CancellationTokenExtensions
{
    /// <summary>
    /// Returns this CancellationTokenSource's token if it is non-null, or the passed in CancellationToken.
    /// </summary>
    /// <param name="cts">This CancellationTokenSource object.</param>
    /// <param name="token">The fallback CancellationToken.</param>
    /// <returns>Either the CTS's token or the fallback token.></returns>
    public static CancellationToken FallbackToToken(this CancellationTokenSource? cts, CancellationToken token)
    {
        return cts?.Token ?? token;
    }

    /// <summary>
    /// Cancels this CancellationTokenSource, then disposes it.
    /// </summary>
    /// <remarks>
    /// Use this when work that holds the token can still be running, such as the reads a stream
    /// leaves behind when its caller stops early. On .NET Framework, a registration on the token of
    /// a disposed source throws, but a registration on a cancelled token does not.
    /// </remarks>
    /// <param name="cts">This CancellationTokenSource object.</param>
    public static void CancelAndDispose(this CancellationTokenSource cts)
    {
        cts.Cancel();
        cts.Dispose();
    }

    /// <summary>
    /// Throws an <see cref="OperationCanceledException"/> for the first of two caller tokens that is
    /// cancelled.
    /// </summary>
    public static void ThrowIfEitherCancellationRequested(this CancellationToken first, CancellationToken second)
    {
        first.ThrowIfCancellationRequested();
        second.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Whether this exception must be replaced by <see cref="WithCallerToken"/>: one of the two caller
    /// tokens is cancelled, but the exception does not carry a cancelled caller token. It can carry a
    /// token linked from them, or no token, as a task cancelled through TaskCompletionSource.SetCanceled() does.
    /// </summary>
    public static bool NeedsCallerToken(this OperationCanceledException e, CancellationToken first,
        CancellationToken second) =>
        (first.IsCancellationRequested || second.IsCancellationRequested) &&
        !(e.CancellationToken.IsCancellationRequested &&
          (e.CancellationToken == first || e.CancellationToken == second));

    /// <summary>
    /// A copy of this exception that carries the first of two caller tokens that is cancelled, so a
    /// caller can match the exception to its own token. A <see cref="TaskCanceledException"/> stays a
    /// <see cref="TaskCanceledException"/>, so a caller that catches that type still catches it.
    /// The original is the inner exception, except for a <see cref="TaskCanceledException"/> on
    /// netstandard2.0, which has no constructor that takes both.
    /// </summary>
    public static OperationCanceledException WithCallerToken(this OperationCanceledException e,
        CancellationToken first, CancellationToken second)
    {
        var token = first.IsCancellationRequested ? first : second;
        if (e is TaskCanceledException)
        {
#if NETSTANDARD2_0
            // A task cancelled with the token gives the exception that token.
            return new TaskCanceledException(Task.FromCanceled(token));
#else
            return new TaskCanceledException(e.Message, e, token);
#endif
        }

        return new OperationCanceledException(e.Message, e, token);
    }

    /// <summary>
    /// Awaits a task that was given a token linked from the caller's token. If the caller cancelled,
    /// the <see cref="OperationCanceledException"/> carries the caller's token, as for a task given the
    /// caller's token itself.
    /// </summary>
    public static async Task<T> WithCallerCancellation<T>(this Task<T> task, CancellationToken callerToken)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (e.NeedsCallerToken(callerToken, default))
        {
            throw e.WithCallerToken(callerToken, default);
        }
    }
}
