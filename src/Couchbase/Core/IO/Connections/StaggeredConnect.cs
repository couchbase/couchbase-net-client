using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace Couchbase.Core.IO.Connections
{
    /// <summary>
    /// Starts one connect attempt, then one more each interval while none has connected, up to a limit.
    /// The first attempt that connects wins. Every other attempt is cancelled, and its result is disposed
    /// if it connects later.
    /// </summary>
    internal static class StaggeredConnect
    {
        /// <summary>
        /// Runs the attempts and returns the winner with its attempt number, which starts at 1.
        /// </summary>
        /// <remarks>
        /// A failed attempt ends the call at once with its error. A cancel of <paramref name="cancellationToken"/>
        /// ends the call at once with an <see cref="OperationCanceledException"/>. The token given to each
        /// attempt is cancelled when the call ends.
        /// </remarks>
        public static async Task<(T Winner, int Attempt)> RunAsync<T, TState>(
            Func<TState, int, CancellationToken, Task<T>> connect,
            TState state,
            int maxAttempts,
            TimeSpan interval,
            TimeProvider timeProvider,
            CancellationToken cancellationToken)
            where T : class, IDisposable
        {
            maxAttempts = Math.Max(1, maxAttempts);
            cancellationToken.ThrowIfCancellationRequested();

            var attempts = new List<Task<T>>(maxAttempts);
            var winner = -1;
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var attemptsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var registration = cancellationToken.Register(
                static s => ((TaskCompletionSource<bool>)s!).TrySetResult(true), cancelled);
            try
            {
                Task? delay = null;
                var waitList = new List<Task>(maxAttempts + 2);
                attempts.Add(Start(connect, state, 1, attemptsCts.Token));

                while (true)
                {
                    // The token comes first, because a cancel also ends the attempts with errors of their own.
                    cancellationToken.ThrowIfCancellationRequested();

                    winner = FindWinnerOrThrow(attempts);
                    if (winner >= 0)
                    {
                        return (attempts[winner].Result, winner + 1);
                    }

                    if (delay is { IsCompleted: true })
                    {
                        delay = null;
                        attempts.Add(Start(connect, state, attempts.Count + 1, attemptsCts.Token));
                        continue;
                    }

                    if (delay is null && attempts.Count < maxAttempts)
                    {
                        delay = timeProvider.Delay(interval, attemptsCts.Token);
                    }

                    waitList.Clear();
                    waitList.AddRange(attempts);
                    if (delay is not null)
                    {
                        waitList.Add(delay);
                    }
                    waitList.Add(cancelled.Task);

                    await Task.WhenAny(waitList).ConfigureAwait(false);
                }
            }
            finally
            {
                registration.Dispose();
                try
                {
                    attemptsCts.Cancel();
                }
                catch
                {
                    // A loser's cancel callback failed. The call result stands.
                }
                attemptsCts.Dispose();

                for (var i = 0; i < attempts.Count; i++)
                {
                    if (i != winner)
                    {
                        _ = attempts[i].ContinueWith(static t => DisposeLoser(t), CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
            }
        }

        private static Task<T> Start<T, TState>(Func<TState, int, CancellationToken, Task<T>> connect, TState state,
            int attempt, CancellationToken token)
        {
            try
            {
                return connect(state, attempt, token);
            }
            catch (Exception e)
            {
                return Task.FromException<T>(e);
            }
        }

        /// <summary>
        /// Returns the index of an attempt that connected, or -1. Throws the error of a failed attempt.
        /// </summary>
        private static int FindWinnerOrThrow<T>(List<Task<T>> attempts)
        {
            Task<T>? failed = null;
            for (var i = 0; i < attempts.Count; i++)
            {
                var attempt = attempts[i];
                if (attempt.Status == TaskStatus.RanToCompletion)
                {
                    return i;
                }

                if (failed is null && (attempt.IsFaulted || attempt.IsCanceled))
                {
                    failed = attempt;
                }
            }

            if (failed is not null)
            {
                if (failed.IsCanceled)
                {
                    throw new OperationCanceledException();
                }

                ExceptionDispatchInfo.Capture(failed.Exception!.InnerException!).Throw();
            }

            return -1;
        }

        private static void DisposeLoser<T>(Task<T> attempt) where T : IDisposable
        {
            if (attempt.Status == TaskStatus.RanToCompletion)
            {
                try
                {
                    attempt.Result.Dispose();
                }
                catch
                {
                    // The loser is dropped either way.
                }
            }
            else
            {
                _ = attempt.Exception;
            }
        }
    }
}
