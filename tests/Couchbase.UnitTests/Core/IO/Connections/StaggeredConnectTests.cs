#nullable enable
using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.IO.Connections;
using Couchbase.Test.Common.Utils;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Connections
{
    public class StaggeredConnectTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

        private readonly SteppableClock _clock = new();

        [Fact]
        public async Task FirstAttemptConnectsAtOnce_ReturnsItWithNoTimer()
        {
            var script = new Script();
            script.Respond[1] = static _ => Task.FromResult(new Conn());

            var (winner, attempt) = await Run(script, 5).WaitAsync(Deadline);

            Assert.Equal(1, attempt);
            Assert.False(winner.IsDisposed);
            Assert.Equal(1, script.Count);
            Assert.Equal(0, _clock.TimersCreated);
        }

        [Fact]
        public async Task FirstAttemptConnectsLater_LeavesNoTimerAndStartsNoOther()
        {
            var script = new Script();
            var run = Run(script, 5);
            await _clock.WaitForSleepAsync(Interval).WaitAsync(Deadline);

            var conn = new Conn();
            script[1].Result.SetResult(conn);
            var (winner, attempt) = await run.WaitAsync(Deadline);

            Assert.Same(conn, winner);
            Assert.Equal(1, attempt);
            Assert.Equal(0, _clock.LiveTimers);
            _clock.Advance(Interval);
            Assert.Equal(1, script.Count);
        }

        [Fact]
        public async Task FirstAttemptSilent_SecondStartsAtOneSecondAndWins()
        {
            var script = new Script();
            var run = Run(script, 5);
            await _clock.WaitForSleepAsync(Interval).WaitAsync(Deadline);

            _clock.Advance(Interval - TimeSpan.FromMilliseconds(1));
            Assert.Equal(1, script.Count);

            _clock.Advance(TimeSpan.FromMilliseconds(1));
            await script.Started.WaitForAsync(2).WaitAsync(Deadline);
            var conn = new Conn();
            script[2].Result.SetResult(conn);
            var (winner, attempt) = await run.WaitAsync(Deadline);

            Assert.Same(conn, winner);
            Assert.Equal(2, attempt);
            Assert.True(script[1].Token.IsCancellationRequested);
            Assert.True(script[1].Result.Task.IsCanceled);
            Assert.False(conn.IsDisposed);
            Assert.Equal(0, _clock.LiveTimers);
        }

        [Fact]
        public async Task LoserConnectsAfterTheWin_IsDisposed()
        {
            var script = new Script { OnCancel = CancelBehavior.Ignore };
            var run = Run(script, 5);
            await StepToAttempt(script, 2);
            var winner = new Conn();
            script[2].Result.SetResult(winner);
            await run.WaitAsync(Deadline);

            var loser = new Conn();
            script[1].Result.SetResult(loser);

            await loser.Disposed.WaitAsync(Deadline);
            Assert.False(winner.IsDisposed);
        }

        [Fact]
        public async Task AllSilent_StartsAtMostNAttemptsUntilTheTokenEnds()
        {
            using var cts = new CancellationTokenSource();
            var script = new Script();
            var run = Run(script, 3, cts.Token);
            await StepToAttempt(script, 2);
            await StepToAttempt(script, 3);

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Deadline));

            Assert.Equal(3, script.Count);
            Assert.Equal(2, _clock.TimersCreated);
            Assert.Equal(0, _clock.LiveTimers);
            for (var i = 1; i <= 3; i++)
            {
                Assert.True(script[i].Token.IsCancellationRequested);
            }
        }

        [Fact]
        public async Task LaterAttemptFails_EndsAtOnceWithItsErrorAndCancelsTheOthers()
        {
            var script = new Script();
            var run = Run(script, 5);
            await StepToAttempt(script, 2);

            script[2].Result.SetException(new SocketException((int)SocketError.ConnectionRefused));

            var error = await Assert.ThrowsAsync<SocketException>(() => run.WaitAsync(Deadline));
            Assert.Equal(SocketError.ConnectionRefused, error.SocketErrorCode);
            Assert.True(script[1].Token.IsCancellationRequested);
            Assert.Equal(0, _clock.LiveTimers);
        }

        [Fact]
        public async Task FirstAttemptFails_EndsAtOnceWithNoTimer()
        {
            var script = new Script();
            script.Respond[1] = static _ => Task.FromException<Conn>(new SocketException((int)SocketError.ConnectionRefused));

            await Assert.ThrowsAsync<SocketException>(() => Run(script, 5).WaitAsync(Deadline));

            Assert.Equal(1, script.Count);
            Assert.Equal(0, _clock.TimersCreated);
        }

        [Theory]
        [InlineData(CancelBehavior.Cancel)]
        [InlineData(CancelBehavior.Fault)]
        public async Task CallerCancels_EndsAtOnceWithCancelAndCancelsAll(CancelBehavior onCancel)
        {
            using var cts = new CancellationTokenSource();
            var script = new Script { OnCancel = onCancel };
            var run = Run(script, 5, cts.Token);
            await StepToAttempt(script, 2);

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Deadline));
            Assert.True(script[1].Token.IsCancellationRequested);
            Assert.True(script[2].Token.IsCancellationRequested);
            Assert.Equal(0, _clock.LiveTimers);
        }

        [Fact]
        public async Task CallerCancelsWhileAttemptsIgnoreIt_EndsAtOnce()
        {
            using var cts = new CancellationTokenSource();
            var script = new Script { OnCancel = CancelBehavior.Ignore };
            // All attempts are started, so no stagger sleep is left to wake the call.
            var run = Run(script, 2, cts.Token);
            await StepToAttempt(script, 2);

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Deadline));
            var late = new Conn();
            script[1].Result.SetResult(late);
            await late.Disposed.WaitAsync(Deadline);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(0)]
        [InlineData(-3)]
        public async Task OneOrFewerAttempts_MakesOneConnectWithNoTimer(int maxAttempts)
        {
            using var cts = new CancellationTokenSource();
            var script = new Script();
            var run = Run(script, maxAttempts, cts.Token);
            await script.Started.WaitForAsync(1).WaitAsync(Deadline);

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Deadline));

            Assert.Equal(1, script.Count);
            Assert.Equal(0, _clock.TimersCreated);
        }

        [Fact]
        public async Task CancelCallbackOfALoserThrows_TheWinnerIsStillReturned()
        {
            var script = new Script { OnCancel = CancelBehavior.Throw };
            var run = Run(script, 5);
            await StepToAttempt(script, 2);
            var conn = new Conn();
            script[2].Result.SetResult(conn);

            var (winner, attempt) = await run.WaitAsync(Deadline);

            Assert.Same(conn, winner);
            Assert.Equal(2, attempt);
        }

        [Fact]
        public async Task DisposeOfALateLoserThrows_TheWinnerIsKept()
        {
            var script = new Script { OnCancel = CancelBehavior.Ignore };
            var run = Run(script, 5);
            await StepToAttempt(script, 2);
            var conn = new Conn();
            script[2].Result.SetResult(conn);
            await run.WaitAsync(Deadline);

            var loser = new Conn { ThrowOnDispose = true };
            script[1].Result.SetResult(loser);

            await loser.Disposed.WaitAsync(Deadline);
            Assert.False(conn.IsDisposed);
        }

        private Task<(Conn Winner, int Attempt)> Run(Script script, int maxAttempts,
            CancellationToken cancellationToken = default) =>
            StaggeredConnect.RunAsync(static (s, attempt, token) => s.Connect(attempt, token), script,
                maxAttempts, Interval, _clock, cancellationToken);

        /// <summary>
        /// Waits for the stagger sleep before <paramref name="attempt"/>, ends it, and waits for the attempt to start.
        /// </summary>
        private async Task StepToAttempt(Script script, int attempt)
        {
            await _clock.WaitForSleepAsync(Interval).WaitAsync(Deadline);
            Assert.Equal(attempt - 1, script.Count);
            _clock.Advance(Interval);
            await script.Started.WaitForAsync(attempt).WaitAsync(Deadline);
        }

        public enum CancelBehavior
        {
            Cancel,
            Fault,
            Ignore,
            Throw
        }

        private sealed class Conn : IDisposable
        {
            private readonly TaskCompletionSource<bool> _disposed =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool ThrowOnDispose { get; init; }
            public Task Disposed => _disposed.Task;
            public bool IsDisposed => _disposed.Task.IsCompleted;

            public void Dispose()
            {
                _disposed.TrySetResult(true);
                if (ThrowOnDispose)
                {
                    throw new InvalidOperationException("dispose failed");
                }
            }
        }

        private sealed class Attempt
        {
            public TaskCompletionSource<Conn> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken Token { get; init; }
        }

        /// <summary>
        /// Plays the connect function. Each attempt stays pending until the test completes it, and reacts to
        /// its token as <see cref="OnCancel"/> says.
        /// </summary>
        private sealed class Script
        {
            private readonly object _lock = new();
            private readonly List<Attempt> _attempts = new();

            public CancelBehavior OnCancel { get; init; } = CancelBehavior.Cancel;
            public Dictionary<int, Func<CancellationToken, Task<Conn>>> Respond { get; } = new();
            public AsyncCounter Started { get; } = new();

            public int Count
            {
                get
                {
                    lock (_lock)
                    {
                        return _attempts.Count;
                    }
                }
            }

            public Attempt this[int attempt]
            {
                get
                {
                    lock (_lock)
                    {
                        return _attempts[attempt - 1];
                    }
                }
            }

            public Task<Conn> Connect(int attempt, CancellationToken token)
            {
                var entry = new Attempt { Token = token };
                lock (_lock)
                {
                    Assert.Equal(_attempts.Count + 1, attempt);
                    _attempts.Add(entry);
                }

                var task = Respond.TryGetValue(attempt, out var respond) ? respond(token) : entry.Result.Task;
                switch (OnCancel)
                {
                    case CancelBehavior.Cancel:
                        token.Register(static s => ((Attempt)s!).Result.TrySetCanceled(), entry);
                        break;
                    case CancelBehavior.Fault:
                        token.Register(static s => ((Attempt)s!).Result.TrySetException(
                            new ObjectDisposedException("socket")), entry);
                        break;
                    case CancelBehavior.Throw:
                        token.Register(static () => throw new InvalidOperationException("close failed"));
                        break;
                }

                Started.Increment();
                return task;
            }
        }
    }
}
