using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Analytics;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.Exceptions.Query;
using Couchbase.Core.Exceptions.View;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.Errors;
using Couchbase.Core.IO.Operations.SubDocument;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.Core.Retry.Query;
using Couchbase.Core.Retry.Search;
using Couchbase.KeyValue;
using Couchbase.Query;
using Couchbase.Search;
using Couchbase.Test.Common.Utils;
using Couchbase.UnitTests.Utils;
using Couchbase.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;
using Xunit.Abstractions;
using static Couchbase.UnitTests.Utils.HttpFixtures;

namespace Couchbase.UnitTests.Core.Retry
{
    public class RetryOrchestratorTests(ITestOutputHelper testOutputHelper)
    {
        public class RetryTestData : IEnumerable<object[]>
        {
            public IEnumerator<object[]> GetEnumerator()
            {
                yield return [ new Get<dynamic> {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.VBucketBelongsToAnotherServer];
                yield return [ new Set<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.VBucketBelongsToAnotherServer];
                yield return [ new ReplicaRead<dynamic>("key", 1) {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.VBucketBelongsToAnotherServer];
                yield return [ new GetL<dynamic> {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.VBucketBelongsToAnotherServer];
                yield return [ new GetL<dynamic> {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.VBucketBelongsToAnotherServer];
                yield return [ new MultiLookup<dynamic>("key", Array.Empty<LookupInSpec>()) {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.VBucketBelongsToAnotherServer];
                yield return [ new BucketConfigOperation {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.VBucketBelongsToAnotherServer];
                yield return [ new Observe {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.VBucketBelongsToAnotherServer];
                yield return [ new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.TemporaryFailure];
                yield return [ new Set<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.TemporaryFailure];
                yield return [ new ReplicaRead<dynamic>("key", 1) { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.TemporaryFailure];
                yield return [ new GetL<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.TemporaryFailure];
                yield return [ new GetL<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.TemporaryFailure];
                yield return [ new MultiLookup<dynamic>("key", Array.Empty<LookupInSpec>()) { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.TemporaryFailure];
                yield return [ new BucketConfigOperation { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.TemporaryFailure];
                yield return [ new Observe { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.TemporaryFailure];
                yield return [ new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.CircuitBreakerOpen];
                yield return [ new Set<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.CircuitBreakerOpen];
                yield return [ new ReplicaRead<dynamic>("key", 1) { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.CircuitBreakerOpen];
                yield return [ new GetL<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.CircuitBreakerOpen];
                yield return [ new GetL<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.CircuitBreakerOpen];
                yield return [ new MultiLookup<dynamic>("key", Array.Empty<LookupInSpec>()) { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.CircuitBreakerOpen];
                yield return [ new BucketConfigOperation { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.CircuitBreakerOpen];
                yield return [ new Observe { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.CircuitBreakerOpen];
                yield return [ new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.UnknownCollection];
                yield return [ new Set<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.UnknownCollection];
                yield return [ new ReplicaRead<dynamic>("key", 1) { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.UnknownCollection];
                yield return [ new GetL<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.UnknownCollection];
                yield return [ new GetL<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.UnknownCollection];
                yield return [ new MultiLookup<dynamic>("key", Array.Empty<LookupInSpec>()) { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.UnknownCollection];
                yield return [ new BucketConfigOperation { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.UnknownCollection];
                yield return [ new Observe { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.UnknownCollection];
                yield return [ new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.Locked];
                yield return [ new Set<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.Locked];
                yield return [ new ReplicaRead<dynamic>("key", 1) { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.Locked];
                yield return [ new GetL<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.Locked];
                yield return [ new GetL<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.Locked];
                yield return [ new MultiLookup<dynamic>("key", Array.Empty<LookupInSpec>()) { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.Locked];
                yield return [ new BucketConfigOperation { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.Locked];
                yield return [ new Observe { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.Locked];
                yield return [ new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteInProgress];
                yield return [ new Set<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteInProgress];
                yield return [ new Add<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteInProgress];
                yield return [ new Replace<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteInProgress];
                yield return [ new Delete { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteInProgress];
                yield return [ new Increment("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteInProgress];
                yield return [ new Decrement("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteInProgress];
                yield return [ new Append<byte[]>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteInProgress];
                yield return [ new Prepend<byte>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteInProgress];
                yield return [ new MultiMutation<object>("key", Array.Empty<MutateInSpec>()) { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteInProgress];
                yield return [ new Set<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteReCommitInProgress];
                yield return [ new Add<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteReCommitInProgress];
                yield return [ new Replace<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteReCommitInProgress];
                yield return [ new Delete { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteReCommitInProgress];
                yield return [ new Increment("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteReCommitInProgress];
                yield return [ new Decrement("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteReCommitInProgress];
                yield return [ new Append<byte[]>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteReCommitInProgress];
                yield return [ new Prepend<byte>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteReCommitInProgress];
                yield return [ new MultiMutation<object>("key", Array.Empty<MutateInSpec>()) { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.SyncWriteReCommitInProgress];

                //BucketNotConnected
                yield return [ new Get<dynamic> {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.BucketNotConnected];
                yield return [ new Set<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.BucketNotConnected];
                yield return [ new ReplicaRead<dynamic>("key", 1) {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.BucketNotConnected];
                yield return [ new GetL<dynamic> {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.BucketNotConnected];
                yield return [ new GetL<dynamic> {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.BucketNotConnected];
                yield return [ new MultiLookup<dynamic>("key", Array.Empty<LookupInSpec>()) {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.BucketNotConnected];
                yield return [ new BucketConfigOperation {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.BucketNotConnected];
                yield return [ new Observe {RetryStrategy = new BestEffortRetryStrategy()}, ResponseStatus.BucketNotConnected];
                yield return [ new Set<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.BucketNotConnected];
                yield return [ new Add<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.BucketNotConnected];
                yield return [ new Replace<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.BucketNotConnected];
                yield return [ new Delete { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.BucketNotConnected];
                yield return [ new Increment("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.BucketNotConnected];
                yield return [ new Decrement("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.BucketNotConnected];
                yield return [ new Append<byte[]>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.BucketNotConnected];
                yield return [ new Prepend<byte>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.BucketNotConnected];
                yield return [ new MultiMutation<object>("key", Array.Empty<MutateInSpec>()) { RetryStrategy = new BestEffortRetryStrategy() }, ResponseStatus.BucketNotConnected];
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }
        }

        public class NotRetryTestData : IEnumerable<object[]>
        {
            public IEnumerator<object[]> GetEnumerator()
            {
                yield return [new Set<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy()}, new SocketClosedException()];
                yield return [new Delete {RetryStrategy = new BestEffortRetryStrategy()}, new SocketClosedException()];
                yield return [new Append<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy()}, new SocketClosedException()];
                yield return [new Prepend<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy()}, new SocketClosedException()];
                yield return [new MultiMutation<dynamic>("key", Array.Empty<MutateInSpec>()) {RetryStrategy = new BestEffortRetryStrategy()}, new SocketClosedException()];
                yield return [new Unlock {RetryStrategy = new BestEffortRetryStrategy()}, new SocketClosedException()];
                yield return [new Touch {RetryStrategy = new BestEffortRetryStrategy()}, new SocketClosedException()];
                yield return [new GetT<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy()}, new SocketClosedException()];
                yield return [new GetL<dynamic> {RetryStrategy = new BestEffortRetryStrategy()}, new SocketClosedException()];
                yield return [new Unlock { RetryStrategy = new BestEffortRetryStrategy() }, new DocumentLockedException()];
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }
        }

        [Theory]
        [ClassData(typeof(RetryTestData))]
        public async Task Operation_Succeeds_After_N_Retries_Using_BestEffort_When_TemporaryFailure(
            object operation, ResponseStatus status)
        {
            await AssertRetryThenSuccessAsync((OperationBase)operation, status);
        }

        private async Task AssertRetryThenSuccessAsync(OperationBase op, ResponseStatus status)
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);

            var bucketMock = new Mock<BucketBase>("fake", new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), new Mock<Couchbase.Core.DI.IScopeFactory>().Object,
                retryOrchestrator, new Mock<ILogger>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance, new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(), new BucketConfig());

            bucketMock
                .Setup(x => x.SendAsync(op, It.IsAny<CancellationTokenPair>()))
                .Callback((IOperation op1, CancellationTokenPair ct) =>
                {
                    if (op1.Completed.IsCompleted && status != ResponseStatus.CircuitBreakerOpen)
                        Assert.Fail("operation result should be reset before retry");

                    // complete the operation if circuit breaker is not open
                    if (op1.Attempts != 0)
                    {
                        op1.Reset();
                        status = ResponseStatus.Success;
                    }

                    op1.HandleOperationCompleted(AsyncState.BuildErrorResponse(op1.Opaque, status));

                    timeProvider.Advance(TimeSpan.FromMilliseconds(100));
                })
                .Returns(() => Task.FromResult(status));

            using (var tokenPair = CancellationTokenPairSource.FromTimeout(timeProvider, TimeSpan.FromMilliseconds(2500000)))
            {
                try
                {
                   await retryOrchestrator.RetryAsync(bucketMock.Object, op, tokenPair.TokenPair);
                }
                catch (Exception ex)
                {
                    var msg = ex.Message;
                    Assert.Fail($"Expected operation to succeed after retry: {ex.Message}");
                }
            }
            Assert.True(op.Attempts > 0);
        }

        [Theory(Skip = "test race condition needs debugging NCBC-2935")]
        [ClassData(typeof(RetryTestData))]
        public async Task Operation_Throws_Timeout_After_N_Retries_Using_BestEffort_When_NotMyVBucket(
            object operation, Exception exception)
        {
            await AssertRetryAsync<UnambiguousTimeoutException>((IOperation)operation, exception);
        }

        [Fact]
        public async Task Operation_Throws_UnambiguousTimeout_When_ReadOnly_Op_Sent()
        {
            var operation = new Get<dynamic>
            {
                RetryStrategy = new BestEffortRetryStrategy()
            };

            var exception = new OperationCanceledException();

            await AssertRetryAsync<UnambiguousTimeoutException>(operation, exception, minAttempts: 0)
                ;
        }

        // The KV streams depend on this: an external cancel must throw OperationCanceledException, not a
        // CouchbaseException, which the streams leave out of their results. The send stays pending until
        // the test cancels, and the internal timeout runs on a fake clock, so no timer decides the result.
        [Fact]
        public async Task Operation_Throws_OperationCanceledException_When_Externally_Cancelled_During_Send()
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);
            var op = new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() };
            var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var bucketMock = CreateBucketMock(retryOrchestrator);
            bucketMock.Setup(x => x.SendAsync(op, It.IsAny<CancellationTokenPair>()))
                .Returns((IOperation _, CancellationTokenPair pair) =>
                {
                    var response = new TaskCompletionSource<ResponseStatus>();
                    pair.Register(() => response.TrySetCanceled(pair.CanceledToken));
                    sent.TrySetResult(true);
                    return response.Task;
                });

            using var cts = new CancellationTokenSource();
            using var tokenPair = CancellationTokenPairSource.FromTimeout(timeProvider, TimeSpan.FromSeconds(10), cts.Token);

            var retry = retryOrchestrator.RetryAsync(bucketMock.Object, op, tokenPair.TokenPair);
            await sent.Task;
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry);
        }

        [Fact]
        public async Task Operation_Throws_OperationCanceledException_When_Externally_Cancelled_Before_A_Retry()
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);
            var op = new Get<dynamic> { RetryStrategy = new BestEffortRetryStrategy() };
            using var cts = new CancellationTokenSource();

            // The first send asks for a retry, and the caller cancels before the retry is sent.
            var bucketMock = CreateBucketMock(retryOrchestrator);
            bucketMock.Setup(x => x.SendAsync(op, It.IsAny<CancellationTokenPair>()))
                .Returns(() =>
                {
                    cts.Cancel();
                    return Task.FromResult(ResponseStatus.TemporaryFailure);
                });

            using var tokenPair = CancellationTokenPairSource.FromTimeout(timeProvider, TimeSpan.FromSeconds(10), cts.Token);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                retryOrchestrator.RetryAsync(bucketMock.Object, op, tokenPair.TokenPair));
            bucketMock.Verify(x => x.SendAsync(op, It.IsAny<CancellationTokenPair>()), Times.Once);
        }

        private static Mock<BucketBase> CreateBucketMock(IRetryOrchestrator retryOrchestrator) =>
            new("fake", new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")),
                new Mock<Couchbase.Core.DI.IScopeFactory>().Object,
                retryOrchestrator, new Mock<ILogger>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                new BucketConfig());

        [Fact]
        public async Task Operation_Throws_UnambiguousTimeout_After_Timeout_When_Mutation_Op_Not_Sent()
        {
            var operation = new Set<dynamic>("fake", "fakeKey")
            {
                RetryStrategy = new BestEffortRetryStrategy(),
                IsSent = false
            };

            var exception = new OperationCanceledException();

            await AssertRetryAsync<UnambiguousTimeoutException>(operation, exception, minAttempts: 0);
        }

        [Fact]
        public async Task Operation_Throws_AmbiguousTimeout_After_Timeout_When_Mutation_Op_Sent()
        {
            var operation = new Set<dynamic>("fake", "fakeKey")
            {
                RetryStrategy = new BestEffortRetryStrategy(),
                IsSent = true
            };

            var exception = new OperationCanceledException();

            await AssertRetryAsync<AmbiguousTimeoutException>(operation, exception, minAttempts: 0);
        }

        private async Task AssertRetryAsync<TExpected>(IOperation op, Exception exp, int minAttempts = 2,
            CancellationToken externalCancellationToken = default)
            where TExpected : Exception
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);

            var bucketMock = new Mock<BucketBase>("fake", new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), new Mock<Couchbase.Core.DI.IScopeFactory>().Object,
                retryOrchestrator, new Mock<ILogger>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                new BucketConfig());

            bucketMock.Setup(x => x.SendAsync(op, It.IsAny<CancellationTokenPair>())).Throws(exp);

            using var tokenPair = CancellationTokenPairSource.FromTimeout(timeProvider, TimeSpan.FromMilliseconds(10000), externalCancellationToken);
            try
            {
                await retryOrchestrator.RetryAsync(bucketMock.Object, op, tokenPair.TokenPair);
            }
            catch (Exception e)
            {
                Assert.IsAssignableFrom<TExpected>(e);

                Assert.True(op.Attempts >= minAttempts, $"Got {op.Attempts} but expected {minAttempts}");
            }
        }

        [Fact]
        public async Task Operation_Succeeds_Without_Retry()
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);

            var op = new Get<dynamic> {RetryStrategy = new BestEffortRetryStrategy()};
            var bucketMock = new Mock<BucketBase>("fake", new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), new Mock<Couchbase.Core.DI.IScopeFactory>().Object,
                retryOrchestrator, new Mock<ILogger>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                new BucketConfig());

            bucketMock.Setup(x => x.SendAsync(op, It.IsAny<CancellationTokenPair>()))
                .Returns(Task.FromResult(ResponseStatus.Success));

            using var tokenPair = CancellationTokenPairSource.FromTimeout(timeProvider, TimeSpan.FromMilliseconds(2500));

            await retryOrchestrator.RetryAsync(bucketMock.Object, op, tokenPair.TokenPair);

            Assert.Equal(0u, op.Attempts);
        }

        [Theory]
        [InlineData(ResponseStatus.Busy)]
        [InlineData(ResponseStatus.TemporaryFailure)]
        [InlineData(ResponseStatus.Locked)]
        [InlineData(ResponseStatus.EConfigOnly)]
        [InlineData(ResponseStatus.Cancelled)]
        [InlineData(ResponseStatus.BucketNotConnected)]
        public async Task Operation_Retries_Until_Timeout_With_RetryNow(ResponseStatus responseStatus)
        {
            //Couchbase.UnitTests.Documents.kv-error-map-7.6.0.json
            var errorMap = new ErrorMap(JsonSerializer.Deserialize(ResourceHelper.ReadResource("kv-error-map-7-6-0.json"),
                InternalSerializationContext.Default.ErrorMapDto)!);

            errorMap.TryGetGetErrorCode((short)responseStatus, out var errorCode);

            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);

            var op = new Add<dynamic>("default", "key1")
            {
                LastErrorCode = errorCode
            };

            var bucketMock = new Mock<BucketBase>("fake", new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), new Mock<Couchbase.Core.DI.IScopeFactory>().Object,
                retryOrchestrator, new Mock<ILogger>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                new BucketConfig());

            bucketMock.Setup(x => x.SendAsync(op, It.IsAny<CancellationTokenPair>()))
                .Returns(Task.FromResult(responseStatus));

            using var tokenPair = CancellationTokenPairSource.FromTimeout(timeProvider, TimeSpan.FromMilliseconds(2500));

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(async () =>
            {
                await retryOrchestrator.RetryAsync(bucketMock.Object, op, tokenPair.TokenPair);
            });
        }

        [Fact]
        public async Task Operation_Retries_Calls_StopRecording_Once()
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);

            var op = new Mock<OperationBase>();

            var bucketMock = new Mock<BucketBase>("fake", new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), new Mock<Couchbase.Core.DI.IScopeFactory>().Object,
                retryOrchestrator, new Mock<ILogger>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                new BucketConfig());

            bucketMock.Setup(x => x.SendAsync(op.Object, It.IsAny<CancellationTokenPair>()))
                .Returns(Task.FromResult(ResponseStatus.Busy));

            using var tokenPair = CancellationTokenPairSource.FromTimeout(timeProvider, TimeSpan.FromMilliseconds(2500));

            await Assert.ThrowsAsync<UnambiguousTimeoutException>(async () =>
            {
                await retryOrchestrator.RetryAsync(bucketMock.Object, op.Object, tokenPair.TokenPair);
            });

            op.Verify(x => x.StopRecording(It.IsAny<Type>()), Times.Once);
        }

        [Theory]
        [ClassData(typeof(NotRetryTestData))]
        public async Task Non_Idempotent_Fails_Without_Retry(object operation, Exception exception)
        {
            await AssertDoesNotRetryAsync((IOperation) operation, exception);
        }

        private async Task AssertDoesNotRetryAsync(IOperation op, Exception exp)
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);

            var bucketMock = new Mock<BucketBase>("name", new ClusterContext(null, new ClusterOptions().WithPasswordAuthentication("username", "password")), new Mock<Couchbase.Core.DI.IScopeFactory>().Object,
                retryOrchestrator, new Mock<ILogger>().Object, new Redactor(RedactionLevel.None),
                NoopRequestTracer.Instance,
                new Mock<IOperationConfigurator>().Object,
                new BestEffortRetryStrategy(),
                new BucketConfig())
            {
                CallBase = true
            };
            bucketMock.Setup(x => x.SendAsync(op, It.IsAny<CancellationTokenPair>())).Throws(exp);

            using var tokenPair = CancellationTokenPairSource.FromTimeout(timeProvider, TimeSpan.FromMilliseconds(250000));

            try
            {
                await bucketMock.Object.RetryAsync(op, tokenPair.TokenPair);
            }
            catch (Exception e)
            {
                if (e.GetType() == exp.GetType())
                {
                    //expected
                }
                else
                {
                    throw;
                }
            }

            Assert.True(op.Attempts == 0);
        }

        [Fact(Skip = "Test incomplete")]
        public void Add_DoesNot_Retry_When_KeyExists()
        {
            var op = new Add<dynamic>("fake", "fakeKey") { RetryStrategy = new BestEffortRetryStrategy() };
        }

        [Theory]
        [InlineData("query-success.json", HttpStatusCode.OK, null)]
        [InlineData("query-facets.json", HttpStatusCode.OK, null)]
        [InlineData("query-error.json", HttpStatusCode.OK, null)]
        public async Task Test_Search(string file, HttpStatusCode httpStatusCode, Type errorType)
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);
            var buffer = Fixture(@"Documents\Search\" + file);

            var responses = Responses(buffer, httpStatusCode);
            var client = MockedHttpClients.SearchClient(responses);

            var searchRequest = new FtsSearchRequest
            {
                Timeout = TimeSpan.FromMilliseconds(1000),
                Options = new SearchOptions(),
                Index = nameof(Test_Search)
            };

            async Task<ISearchResult> Func()
            {
                var client1 = client;
                return await client1.QueryAsync(
                    indexName: searchRequest.Index,
                    ftsSearchRequest: searchRequest,
                    vectorSearchRequest: null,
                    scope: null,
                    cancellationToken: default);
            }

            await AssertThrowsIfExpectedAsync(errorType, () => retryOrchestrator.RetryAsync(Func, searchRequest));
        }

        [Theory]
        [InlineData("200-success.json", HttpStatusCode.OK, null)]
        [InlineData("404-designdoc-notfound.json", HttpStatusCode.NotFound, typeof(ViewNotFoundException))]
        [InlineData("404-view-notfound.json", HttpStatusCode.NotFound, typeof(ViewNotFoundException))]
        public async Task Test_Views(string file, HttpStatusCode httpStatusCode, Type errorType)
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);
            var buffer = Fixture(@"Documents\Views\" + file);

            var responses = Responses(buffer, httpStatusCode);
            var client = MockedHttpClients.ViewClient(responses);

#pragma warning disable CS0618 // Type or member is obsolete
            var viewQuery = new ViewQuery("default", "beers", "brewery_beers")
#pragma warning restore CS0618 // Type or member is obsolete
            {
                Timeout = TimeSpan.FromMilliseconds(1000)
            };

#pragma warning disable CS0618 // Type or member is obsolete
            async Task<IViewResult<dynamic, dynamic>> Func()
#pragma warning restore CS0618 // Type or member is obsolete
            {
                var client1 = client;
                return await client1.ExecuteAsync<dynamic, dynamic>(viewQuery);
            }

            await AssertThrowsIfExpectedAsync(errorType, () => retryOrchestrator.RetryAsync(Func, viewQuery));
        }

        [Theory]
        [InlineData("good-request.json", HttpStatusCode.OK, null, true)]
        [InlineData("syntax-24000.json", HttpStatusCode.BadRequest, typeof(ParsingFailureException), true)]
        [InlineData("temp-23000.json", HttpStatusCode.BadRequest, typeof(UnambiguousTimeoutException), true)]
        [InlineData("temp-23003.json", HttpStatusCode.BadRequest, typeof(UnambiguousTimeoutException), true)]
        [InlineData("temp-23007.json", HttpStatusCode.BadRequest, typeof(UnambiguousTimeoutException), true)]
        [InlineData("temp-23000.json", HttpStatusCode.BadRequest, typeof(AmbiguousTimeoutException), false)]
        [InlineData("temp-23003.json", HttpStatusCode.BadRequest, typeof(AmbiguousTimeoutException), false)]
        [InlineData("temp-23007.json", HttpStatusCode.BadRequest, typeof(AmbiguousTimeoutException), false)]
        [InlineData("timeout.json", HttpStatusCode.RequestTimeout, typeof(AmbiguousTimeoutException), false)]
        public async Task Test_Analytics(string file, HttpStatusCode httpStatusCode, Type errorType, bool readOnly)
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);
            var buffer = Fixture(@"Documents\Analytics\" + file);

            var responses = Responses(buffer, httpStatusCode);
            var client = MockedHttpClients.AnalyticsClient(responses);

            var statement = "SELECT * FROM `bar`;";
            var options = new AnalyticsOptions();
            options.Timeout(TimeSpan.FromSeconds(900));
            options.Readonly(readOnly);

            async Task<IAnalyticsResult<dynamic>> Send()
            {
                var client1 = client;
                return await client1.QueryAsync<dynamic>(statement, options);
            }

            var meter = NoopMeter.Instance;
            await AssertThrowsIfExpectedAsync(errorType, () => retryOrchestrator.RetryAsync(Send, AnalyticsRequest.Create(statement, options)));
        }

        [Theory]
        //only retry 4040 when enhanced prepared statements is enabled
        [InlineData(@"Documents\Query\Retrys\4040.json", HttpStatusCode.BadRequest, typeof(PreparedStatementException), true, false, false)]
        [InlineData(@"Documents\Query\Retrys\4050.json", HttpStatusCode.BadRequest, typeof(UnambiguousTimeoutException), true, true, false)]
        [InlineData(@"Documents\Query\Retrys\4070.json", HttpStatusCode.BadRequest, typeof(UnambiguousTimeoutException), true, true, false)]
        [InlineData(@"Documents\Query\Retrys\5000.json", HttpStatusCode.BadRequest, typeof(UnambiguousTimeoutException), true, true, false)]
        //only retry 4040 when enhanced prepared statements is enabled
        [InlineData(@"Documents\Query\Retrys\4040.json", HttpStatusCode.BadRequest, typeof(AmbiguousTimeoutException), false, true, true)]
        [InlineData(@"Documents\Query\Retrys\4050.json", HttpStatusCode.BadRequest, typeof(PreparedStatementException), false, false, true)]
        [InlineData(@"Documents\Query\Retrys\4070.json", HttpStatusCode.BadRequest, typeof(PreparedStatementException), false, false, true)]
        [InlineData(@"Documents\Query\Retrys\5000.json", HttpStatusCode.BadRequest, typeof(InternalServerFailureException), false, false, true)]
        [InlineData(@"Documents\Query\Retrys\retry_true.json", HttpStatusCode.BadRequest, typeof(UnambiguousTimeoutException), true, true, true)]
        [InlineData(@"Documents\Query\Retrys\retry_false.json", HttpStatusCode.BadRequest, typeof(DocumentNotFoundException), true, false, true)]
        public async Task Test_Query(string file, HttpStatusCode httpStatusCode, Type errorType, bool readOnly, bool canRetry, bool enableEnhancedPreparedStatements)
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);

            var buffer = Fixture(file);

            var responses = Responses(buffer, httpStatusCode);
            var client = MockedHttpClients.QueryClient(responses, enableEnhancedPreparedStatements);

            var queryOptions = new QueryOptions().
                Readonly(readOnly).
                Timeout(TimeSpan.FromSeconds(900));

            var request = new QueryRequest
            {
                Options = queryOptions,
                Statement = "SELECT * FROM `default`",
                Timeout = TimeSpan.FromSeconds(900)
            };

            async Task<IQueryResult<dynamic>> Func()
            {
                var client1 = client;
                return await client1.QueryAsync<dynamic>(request.Statement, queryOptions);
            }

            var e = await AssertThrowsIfExpectedAsync(errorType, () => retryOrchestrator.RetryAsync(Func, request));

            if (e != null)
            {
                // Did throw exception, as expected, now validate the exception

                if (canRetry)
                {
                    Assert.True(request.Attempts > 0, "Attempts: " + request.Attempts);
                }
                else
                {
                    Assert.True(request.Attempts == 0, "Attempts: " + request.Attempts);
                }

                if (e is InvalidOperationException)
                {
                    throw new Exception($"Failed after {request.Attempts} retries.");
                }

                Assert.Equal(errorType, e.GetType());
            }
        }

        #region Attempt token

        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        private static QueryRequest IdempotentQueryRequest(TimeSpan timeout, CancellationToken token = default) =>
            new()
            {
                Options = new QueryOptions().Readonly(true),
                Statement = "SELECT 1",
                Timeout = timeout,
                Token = token
            };

        private static async Task<IQueryResult<dynamic>> HangUntilCancelled(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Not reached.");
        }

        [Fact]
        public async Task RetryAsync_AttemptToken_EndsAtRequestTimeout()
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);
            var request = IdempotentQueryRequest(TimeSpan.FromSeconds(10));
            var attemptToken = default(CancellationToken);

            var retry = retryOrchestrator.RetryAsync(token =>
            {
                attemptToken = token;
                return HangUntilCancelled(token);
            }, request);

            timeProvider.Advance(TimeSpan.FromSeconds(9));
            Assert.False(attemptToken.IsCancellationRequested);

            timeProvider.Advance(TimeSpan.FromSeconds(1));
            Assert.True(attemptToken.IsCancellationRequested);
            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => retry.WaitAsync(Deadline));
        }

        [Fact]
        public async Task RetryAsync_AttemptToken_EndsWhenCallerTokenIsCancelled()
        {
            var retryOrchestrator = CreateRetryOrchestrator(out _);
            using var caller = new CancellationTokenSource();
            var request = IdempotentQueryRequest(TimeSpan.FromSeconds(10), caller.Token);
            var attemptToken = default(CancellationToken);

            var retry = retryOrchestrator.RetryAsync(token =>
            {
                attemptToken = token;
                return HangUntilCancelled(token);
            }, request);

            Assert.False(attemptToken.IsCancellationRequested);
            caller.Cancel();

            Assert.True(attemptToken.IsCancellationRequested);
            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => retry.WaitAsync(Deadline));
        }

        [Fact]
        public async Task RetryAsync_AttemptToken_IsTheSameOnEachAttempt()
        {
            var retryOrchestrator = CreateRetryOrchestrator(out var timeProvider);
            var request = IdempotentQueryRequest(TimeSpan.FromSeconds(10));
            var tokens = new List<CancellationToken>();
            var retriable = new Mock<IQueryResult<dynamic>>();
            retriable.SetupGet(r => r.RetryReason).Returns(RetryReason.ServiceNotAvailable);

            var retry = retryOrchestrator.RetryAsync(token =>
            {
                tokens.Add(token);
                if (tokens.Count == 1)
                {
                    // The first attempt fails after 6 s, so a new full timeout would end at 16 s.
                    timeProvider.Advance(TimeSpan.FromSeconds(6));
                    return Task.FromResult(retriable.Object);
                }

                return HangUntilCancelled(token);
            }, request);

            Assert.Equal(2, tokens.Count);
            Assert.Equal(tokens[0], tokens[1]);

            // The retry delay also moves the clock, so advance to the deadline itself.
            var remaining = TimeSpan.FromSeconds(10) - (timeProvider.GetUtcNow() - timeProvider.Start);
            timeProvider.Advance(remaining);
            await Assert.ThrowsAsync<UnambiguousTimeoutException>(() => retry.WaitAsync(Deadline));
        }

        #endregion

        #region Retry reasons on a timeout from send

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RetryAsync_TimeoutFromSendAfterARetry_CarriesTheRetryReasons(bool ambiguous)
        {
            var timeout = ClientTimeout(ambiguous);
            var retryOrchestrator = CreateRetryOrchestrator(out _);
            var request = IdempotentQueryRequest(TimeSpan.FromSeconds(10));
            var retriable = new Mock<IQueryResult<dynamic>>();
            retriable.SetupGet(r => r.RetryReason).Returns(RetryReason.ServiceNotAvailable);
            var calls = 0;

            var ex = await Assert.ThrowsAsync(timeout.GetType(), () => retryOrchestrator.RetryAsync(_ =>
                ++calls == 1 ? Task.FromResult(retriable.Object) : throw timeout, request).WaitAsync(Deadline));

            Assert.Same(timeout, ex);
            Assert.Equal(new[] { RetryReason.ServiceNotAvailable }, RetryReasonsOf(ex));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RetryAsync_TimeoutFromSendOnTheFirstAttempt_HasNoRetryReasons(bool ambiguous)
        {
            var timeout = ClientTimeout(ambiguous);
            var retryOrchestrator = CreateRetryOrchestrator(out _);
            var request = IdempotentQueryRequest(TimeSpan.FromSeconds(10));

            var ex = await Assert.ThrowsAsync(timeout.GetType(), () => retryOrchestrator.RetryAsync(
                Task<IQueryResult<dynamic>> (_) => throw timeout, request).WaitAsync(Deadline));

            Assert.Same(timeout, ex);
            Assert.Empty(RetryReasonsOf(ex));
        }

        private static CouchbaseException ClientTimeout(bool ambiguous) => ambiguous
            ? new AmbiguousTimeoutException("The query was timed out via the Token.")
            : new UnambiguousTimeoutException("The query was timed out via the Token.");

        private static List<RetryReason> RetryReasonsOf(Exception ex) => ex switch
        {
            UnambiguousTimeoutException e => e.RetryReasons,
            AmbiguousTimeoutException e => e.RetryReasons,
            _ => throw new ArgumentException("Not a timeout.", nameof(ex))
        };

        #endregion

        private static async Task<Exception> AssertThrowsIfExpectedAsync(Type exceptionType, Func<Task> action)
        {
            if (exceptionType != null)
            {
                return await Assert.ThrowsAsync(exceptionType, action);
            }
            else
            {
                await action();

                return null;
            }
        }

        private RetryOrchestrator CreateRetryOrchestrator(out FakeTimeProvider timeProvider)
        {
            timeProvider = new FakeTimeProvider();

            return CreateRetryOrchestratorWithTimeProvider(timeProvider);
        }

        private RetryOrchestrator CreateRetryOrchestratorWithTimeProvider(FakeTimeProvider timeProvider)
        {
            IServiceCollection serviceCollection = new ServiceCollection();
            serviceCollection.AddLogging(builder => builder
                .AddFilter(level => level >= LogLevel.Debug)
            );
            var loggerFactory = new TestOutputLoggerFactory(testOutputHelper);
            var logger = loggerFactory.CreateLogger<RetryOrchestrator>();

            var mock = new Mock<RetryOrchestrator>(
                timeProvider,
                logger,
                new Redactor(RedactionLevel.None))
            {
                CallBase = true
            };

            mock
                .Setup(m => m.RefreshCollectionId(It.IsAny<BucketBase>(), It.IsAny<IOperation>()))
                .ReturnsAsync(false);

            mock.Object.Delay = (delay, cancellationToken) =>
            {
                // For some retry reasons this is zero, but we need to simulate some time moving forward
                // so the test eventually times out
                timeProvider.Advance(delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(1));

                if (cancellationToken.IsCancellationRequested)
                {
                    return Task.FromCanceled(cancellationToken);
                }

                return Task.CompletedTask;
            };

            return mock.Object;
        }
    }
}
