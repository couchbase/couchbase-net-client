using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.IO.Connections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.IO.Connections
{
    /// <summary>
    /// NCBC-4448. One KvConnectTimeout deadline bounds a whole connect attempt (RFC 0059), and each step uses the time
    /// that remains.
    /// </summary>
    public class ConnectAttemptDeadlineTests
    {
        // Bounds each wait, so a regression fails instead of hanging.
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

        private const string Bucket = "travel-sample";

        private readonly HostEndpointWithPort _hostEndpoint = new("localhost", 11210);
        private readonly FakeTimeProvider _clock = new();
        private readonly Mock<IConnection> _connection = new();

        // Set when the connect step starts its delay on the fake clock, so a test advances the clock after it.
        private readonly TaskCompletionSource<bool> _connectDelayStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public enum Step
        {
            Connect,
            Initialize,
            SelectBucket
        }

        // A step that never replies fails when the attempt deadline expires, and not before.
        [Theory]
        [InlineData(Step.Connect)]
        [InlineData(Step.Initialize)]
        [InlineData(Step.SelectBucket)]
        public async Task StepThatNeverReplies_FailsAtTheDeadlineWithAConnectTimeout(Step hangingStep)
        {
            var pool = CreatePool(hangingStep, out var reached);

            var initialize = pool.InitializeAsync();
            await reached.Task.WaitAsync(Deadline);

            _clock.Advance(ConnectTimeout - TimeSpan.FromTicks(1));
            Assert.False(initialize.IsCompleted);

            _clock.Advance(TimeSpan.FromTicks(1));
            var thrown = await Assert.ThrowsAsync<SocketException>(() => initialize.WaitAsync(Deadline));
            Assert.Equal(SocketError.TimedOut, thrown.SocketErrorCode);
            Assert.True(pool.HasFailedFirstConnect);
            if (hangingStep != Step.Connect)
            {
                _connection.Verify(c => c.Dispose(), Times.Once);
            }
        }

        // The steps share one deadline: time spent in the connect step is not given again to select bucket.
        [Fact]
        public async Task SlowSteps_ShareOneDeadline()
        {
            var pool = CreatePool(Step.SelectBucket, out var reached, connectDelay: TimeSpan.FromSeconds(6));

            var initialize = pool.InitializeAsync();
            await _connectDelayStarted.Task.WaitAsync(Deadline);
            _clock.Advance(TimeSpan.FromSeconds(6));
            await reached.Task.WaitAsync(Deadline);

            _clock.Advance(TimeSpan.FromSeconds(4));
            await Assert.ThrowsAsync<SocketException>(() => initialize.WaitAsync(Deadline));
        }

        // A cancel by the caller is not a connect timeout.
        [Fact]
        public async Task CallerCancels_ThrowsOperationCanceled()
        {
            var pool = CreatePool(Step.Initialize, out var reached);
            using var cts = new CancellationTokenSource();

            var initialize = pool.InitializeAsync(cts.Token);
            await reached.Task.WaitAsync(Deadline);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initialize.WaitAsync(Deadline));
            Assert.False(pool.HasFailedFirstConnect);
        }

        // RFC 0087: every connect failure is a Warning, repeats too, with the attempt number. A connect that succeeds
        // starts the count again.
        [Fact]
        public async Task RepeatedTimeouts_EachLogsAWarning()
        {
            var logger = new RecordingLogger();
            var hang = true;
            TaskCompletionSource<bool> reached = null;

            var connectionFactory = new Mock<IConnectionFactory>();
            connectionFactory
                .Setup(m => m.CreateAndConnectAsync(_hostEndpoint, It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
                .Returns(async (HostEndpointWithPort _, KvConnectAttempt _, CancellationToken token) =>
                {
                    if (hang)
                    {
                        reached.TrySetResult(true);
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }

                    return _connection.Object;
                });
            var connectionInitializer = new Mock<IConnectionInitializer>();
            connectionInitializer.SetupGet(m => m.EndPoint).Returns(_hostEndpoint);
            connectionInitializer
                .Setup(m => m.InitializeConnectionAsync(It.IsAny<IConnection>(), It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            var pool = new SingleConnectionPool(connectionInitializer.Object, connectionFactory.Object, logger)
            {
                ConnectTimeout = ConnectTimeout,
                ConnectClock = _clock
            };

            async Task TimeOut()
            {
                reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var initialize = pool.InitializeAsync();
                await reached.Task.WaitAsync(Deadline);
                _clock.Advance(ConnectTimeout);
                await Assert.ThrowsAsync<SocketException>(() => initialize.WaitAsync(Deadline));
            }

            await TimeOut();
            await TimeOut();
            Assert.Equal(new[] { LogLevel.Warning, LogLevel.Warning }, logger.TimeoutLevels);
            Assert.Contains("attempt 1 after", logger.TimeoutMessages[0]);
            Assert.Contains("attempt 2 after", logger.TimeoutMessages[1]);

            hang = false;
            await pool.InitializeAsync().WaitAsync(Deadline);
            _connection.SetupGet(c => c.IsDead).Returns(true);
            hang = true;

            await TimeOut();
            Assert.Equal(new[] { LogLevel.Warning, LogLevel.Warning, LogLevel.Warning }, logger.TimeoutLevels);
            Assert.Contains("attempt 1 after", logger.TimeoutMessages[2]);
        }

        private sealed class RecordingLogger : ILogger<IConnectionPool>
        {
            private readonly List<LogLevel> _timeoutLevels = new();
            private readonly List<string> _timeoutMessages = new();

            public string[] TimeoutMessages
            {
                get
                {
                    lock (_timeoutLevels)
                    {
                        return _timeoutMessages.ToArray();
                    }
                }
            }

            public LogLevel[] TimeoutLevels
            {
                get
                {
                    lock (_timeoutLevels)
                    {
                        return _timeoutLevels.ToArray();
                    }
                }
            }

            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
            {
                var message = formatter(state, exception);
                if (message.Contains("connect timed out"))
                {
                    lock (_timeoutLevels)
                    {
                        _timeoutLevels.Add(logLevel);
                        _timeoutMessages.Add(message);
                    }
                }
            }
        }

        private async Task DelayOnTheClock(TimeSpan delay, CancellationToken token)
        {
            var elapsed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timer = _clock.CreateTimer(_ => elapsed.TrySetResult(true), null, delay, Timeout.InfiniteTimeSpan);
            _connectDelayStarted.TrySetResult(true);
            using (token.Register(() => elapsed.TrySetCanceled(token)))
            {
                await elapsed.Task.ConfigureAwait(false);
            }
        }

        private SingleConnectionPool CreatePool(Step hangingStep, out TaskCompletionSource<bool> reached,
            TimeSpan connectDelay = default)
        {
            var reachedStep = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            reached = reachedStep;

            Task Hang(CancellationToken token)
            {
                reachedStep.TrySetResult(true);
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            var connectionFactory = new Mock<IConnectionFactory>();
            connectionFactory
                .Setup(m => m.CreateAndConnectAsync(_hostEndpoint, It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
                .Returns(async (HostEndpointWithPort _, KvConnectAttempt _, CancellationToken token) =>
                {
                    if (hangingStep == Step.Connect)
                    {
                        await Hang(token);
                    }

                    if (connectDelay > TimeSpan.Zero)
                    {
                        await DelayOnTheClock(connectDelay, token);
                    }

                    return _connection.Object;
                });

            var connectionInitializer = new Mock<IConnectionInitializer>();
            connectionInitializer.SetupGet(m => m.EndPoint).Returns(_hostEndpoint);
            connectionInitializer
                .Setup(m => m.InitializeConnectionAsync(It.IsAny<IConnection>(), It.IsAny<KvConnectAttempt>(), It.IsAny<CancellationToken>()))
                .Returns((IConnection _, KvConnectAttempt _, CancellationToken token) =>
                    hangingStep == Step.Initialize ? Hang(token) : Task.CompletedTask);
            connectionInitializer
                .Setup(m => m.SelectBucketAsync(It.IsAny<IConnection>(), Bucket, It.IsAny<CancellationToken>()))
                .Returns((IConnection _, string _, CancellationToken token) =>
                    hangingStep == Step.SelectBucket ? Hang(token) : Task.CompletedTask);

            return new SingleConnectionPool(connectionInitializer.Object, connectionFactory.Object,
                NullLogger<IConnectionPool>.Instance, Bucket)
            {
                ConnectTimeout = ConnectTimeout,
                ConnectClock = _clock
            };
        }
    }
}
