using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Retry;
using Couchbase.KeyValue;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.KeyValue
{
    public class CollectionExtensionsTests
    {
        private const string DocId = "test-doc-id";

        #region TryGetAndLockAsync

        [Fact]
        public async Task TryGetAndLockAsync_WithConfigureOptions_ForwardsNewConfiguredOptionsAndLeavesStaticDefaultUnchanged()
        {
            var captured = new List<GetAndLockOptions>();
            var collection = new Mock<ICouchbaseCollection>();
            collection
                .Setup(c => c.GetAndLockAsync(DocId, It.IsAny<TimeSpan>(), It.IsAny<GetAndLockOptions>()))
                .Callback<string, TimeSpan, GetAndLockOptions>((_, _, opts) => captured.Add(opts))
                .ReturnsAsync(() => CreateGetResult(ResponseStatus.Success));

            using var cts = new CancellationTokenSource();
            var timeout = TimeSpan.FromSeconds(12);
            var transcoder = new LegacyTranscoder();
            var retryStrategy = new BestEffortRetryStrategy();
            var span = NoopRequestTracer.Instance.RequestSpan("test");
            var lockTime = TimeSpan.FromSeconds(5);

            var result1 = await collection.Object.TryGetAndLockAsync(DocId, lockTime, options => options
                .Timeout(timeout)
                .CancellationToken(cts.Token)
                .Transcoder(transcoder)
                .RetryStrategy(retryStrategy)
                .RequestSpan(span));

            var result2 = await collection.Object.TryGetAndLockAsync(DocId, lockTime);
            var result3 = await collection.Object.TryGetAndLockAsync(DocId, lockTime, _ => { });

            Assert.True(result1.DocumentExists);
            Assert.True(result2.DocumentExists);
            Assert.True(result3.DocumentExists);

            Assert.Equal(3, captured.Count);

            var configured = captured[0];
            var staticDefault = captured[1];
            var emptyAction = captured[2];

            Assert.NotSame(staticDefault, configured);
            Assert.NotSame(staticDefault, emptyAction);
            Assert.NotSame(configured, emptyAction);

            Assert.True(configured.PreferReturn);
            Assert.Equal(timeout, configured.TimeoutValue);
            Assert.Equal(cts.Token, configured.TokenValue);
            Assert.Same(transcoder, configured.TranscoderValue);
            Assert.Same(retryStrategy, configured.RetryStrategyValue);
            Assert.Same(span, configured.RequestSpanValue);

            AssertDefaultGetAndLockOptions(staticDefault);
            AssertDefaultGetAndLockOptions(emptyAction);
        }

        [Fact]
        public async Task TryGetAndLockAsync_WithNullConfigureOptions_CreatesNewOptionsWithPreferReturn()
        {
            var captured = new List<GetAndLockOptions>();
            var collection = new Mock<ICouchbaseCollection>();
            collection
                .Setup(c => c.GetAndLockAsync(DocId, It.IsAny<TimeSpan>(), It.IsAny<GetAndLockOptions>()))
                .Callback<string, TimeSpan, GetAndLockOptions>((_, _, opts) => captured.Add(opts))
                .ReturnsAsync(() => CreateGetResult(ResponseStatus.KeyNotFound));

            var result = await collection.Object.TryGetAndLockAsync(DocId, TimeSpan.FromSeconds(5), null);
            await collection.Object.TryGetAndLockAsync(DocId, TimeSpan.FromSeconds(5));

            Assert.False(result.DocumentExists);
            Assert.Equal(2, captured.Count);
            Assert.NotSame(captured[1], captured[0]);
            AssertDefaultGetAndLockOptions(captured[0]);
        }

        private static void AssertDefaultGetAndLockOptions(GetAndLockOptions options)
        {
            Assert.True(options.PreferReturn);
            Assert.Null(options.TimeoutValue);
            Assert.Equal(default, options.TokenValue);
            Assert.Null(options.TranscoderValue);
            Assert.Null(options.RetryStrategyValue);
            Assert.Null(options.RequestSpanValue);
        }

        #endregion

        #region TryGetAndTouchAsync

        [Fact]
        public async Task TryGetAndTouchAsync_WithConfigureOptions_ForwardsNewConfiguredOptionsAndLeavesStaticDefaultUnchanged()
        {
            var captured = new List<GetAndTouchOptions>();
            var collection = new Mock<ICouchbaseCollection>();
            collection
                .Setup(c => c.GetAndTouchAsync(DocId, It.IsAny<TimeSpan>(), It.IsAny<GetAndTouchOptions>()))
                .Callback<string, TimeSpan, GetAndTouchOptions>((_, _, opts) => captured.Add(opts))
                .ReturnsAsync(() => CreateGetResult(ResponseStatus.Success));

            using var cts = new CancellationTokenSource();
            var timeout = TimeSpan.FromSeconds(15);
            var transcoder = new LegacyTranscoder();
            var retryStrategy = new BestEffortRetryStrategy();
            var span = NoopRequestTracer.Instance.RequestSpan("test");
            var expiry = TimeSpan.FromMinutes(1);

            var result1 = await collection.Object.TryGetAndTouchAsync(DocId, expiry, options => options
                .Timeout(timeout)
                .CancellationToken(cts.Token)
                .Transcoder(transcoder)
                .RetryStrategy(retryStrategy)
                .RequestSpan(span));

            var result2 = await collection.Object.TryGetAndTouchAsync(DocId, expiry);
            var result3 = await collection.Object.TryGetAndTouchAsync(DocId, expiry, _ => { });

            Assert.True(result1.DocumentExists);
            Assert.True(result2.DocumentExists);
            Assert.True(result3.DocumentExists);

            Assert.Equal(3, captured.Count);

            var configured = captured[0];
            var staticDefault = captured[1];
            var emptyAction = captured[2];

            Assert.NotSame(staticDefault, configured);
            Assert.NotSame(staticDefault, emptyAction);
            Assert.NotSame(configured, emptyAction);

            Assert.True(configured.PreferReturn);
            Assert.Equal(timeout, configured.TimeoutValue);
            Assert.Equal(cts.Token, configured.TokenValue);
            Assert.Same(transcoder, configured.TranscoderValue);
            Assert.Same(retryStrategy, configured.RetryStrategyValue);
            Assert.Same(span, configured.RequestSpanValue);

            AssertDefaultGetAndTouchOptions(staticDefault);
            AssertDefaultGetAndTouchOptions(emptyAction);
        }

        [Fact]
        public async Task TryGetAndTouchAsync_WithNullConfigureOptionsAction_CreatesNewOptionsWithPreferReturn()
        {
            var captured = new List<GetAndTouchOptions>();
            var collection = new Mock<ICouchbaseCollection>();
            collection
                .Setup(c => c.GetAndTouchAsync(DocId, It.IsAny<TimeSpan>(), It.IsAny<GetAndTouchOptions>()))
                .Callback<string, TimeSpan, GetAndTouchOptions>((_, _, opts) => captured.Add(opts))
                .ReturnsAsync(() => CreateGetResult(ResponseStatus.KeyNotFound));

            Action<GetAndTouchOptions> nullConfigure = null;
            var result = await collection.Object.TryGetAndTouchAsync(DocId, TimeSpan.FromSeconds(5), nullConfigure);
            await collection.Object.TryGetAndTouchAsync(DocId, TimeSpan.FromSeconds(5));

            Assert.False(result.DocumentExists);
            Assert.Equal(2, captured.Count);
            Assert.NotSame(captured[1], captured[0]);
            AssertDefaultGetAndTouchOptions(captured[0]);
        }

        private static void AssertDefaultGetAndTouchOptions(GetAndTouchOptions options)
        {
            Assert.True(options.PreferReturn);
            Assert.Null(options.TimeoutValue);
            Assert.Equal(default, options.TokenValue);
            Assert.Null(options.TranscoderValue);
            Assert.Null(options.RetryStrategyValue);
            Assert.Null(options.RequestSpanValue);
        }

        #endregion

        #region TryTouchAsync

        [Fact]
        public async Task TryTouchAsync_WithConfigureOptions_CreatesNewOptionsPerCallWithoutMutatingSharedState()
        {
            var captured = new List<TouchOptions>();
            var statuses = new Queue<ResponseStatus>(new[]
            {
                ResponseStatus.Success,
                ResponseStatus.KeyNotFound,
                ResponseStatus.Success
            });

            var collection = new Mock<ICouchbaseCollection>();
            collection
                .Setup(c => c.TouchWithCasAsync(DocId, It.IsAny<TimeSpan>(), It.IsAny<TouchOptions>()))
                .ReturnsAsync((string _, TimeSpan _, TouchOptions opts) =>
                {
                    captured.Add(opts);
                    var status = statuses.Dequeue();
                    opts.Status = status;
                    return status == ResponseStatus.Success
                        ? CreateMutationResult(status, 123ul)
                        : null;
                });

            using var cts = new CancellationTokenSource();
            var timeout = TimeSpan.FromSeconds(20);
            var retryStrategy = new BestEffortRetryStrategy();
            var span = NoopRequestTracer.Instance.RequestSpan("test");
            var expiry = TimeSpan.FromMinutes(2);

            var result1 = await collection.Object.TryTouchAsync(DocId, expiry, options => options
                .Timeout(timeout)
                .CancellationToken(cts.Token)
                .RetryStrategy(retryStrategy)
                .RequestSpan(span));

            var result2 = await collection.Object.TryTouchAsync(DocId, expiry, _ => { });
            var result3 = await collection.Object.TryTouchAsync(DocId, expiry);

            Assert.True(result1.DocumentExists);
            Assert.Equal(123ul, result1.MutationResult?.Cas);
            Assert.False(result2.DocumentExists);
            Assert.Null(result2.MutationResult);
            Assert.True(result3.DocumentExists);

            Assert.Equal(3, captured.Count);
            Assert.NotSame(captured[0], captured[1]);
            Assert.NotSame(captured[0], captured[2]);
            Assert.NotSame(captured[1], captured[2]);

            var configured = captured[0];
            Assert.True(configured.PreferReturn);
            Assert.Equal(timeout, configured.TimeoutValue);
            Assert.Equal(cts.Token, configured.TokenValue);
            Assert.Same(retryStrategy, configured.RetryStrategyValue);
            Assert.Same(span, configured.RequestSpanValue);
            Assert.Equal(ResponseStatus.Success, configured.Status);

            AssertDefaultTouchOptions(captured[1], ResponseStatus.KeyNotFound);
            AssertDefaultTouchOptions(captured[2], ResponseStatus.Success);
        }

        [Fact]
        public async Task TryTouchAsync_WithNullConfigureOptions_CreatesNewOptionsWithPreferReturn()
        {
            TouchOptions capturedOptions = null;
            var collection = new Mock<ICouchbaseCollection>();
            collection
                .Setup(c => c.TouchWithCasAsync(DocId, It.IsAny<TimeSpan>(), It.IsAny<TouchOptions>()))
                .ReturnsAsync((string _, TimeSpan _, TouchOptions opts) =>
                {
                    capturedOptions = opts;
                    opts.Status = ResponseStatus.KeyNotFound;
                    return null;
                });

            var result = await collection.Object.TryTouchAsync(DocId, TimeSpan.FromSeconds(5), null);

            Assert.False(result.DocumentExists);
            Assert.NotNull(capturedOptions);
            AssertDefaultTouchOptions(capturedOptions, ResponseStatus.KeyNotFound);
        }

        private static void AssertDefaultTouchOptions(TouchOptions options, ResponseStatus expectedStatus)
        {
            Assert.True(options.PreferReturn);
            Assert.Null(options.TimeoutValue);
            Assert.Equal(default, options.TokenValue);
            Assert.Null(options.RetryStrategyValue);
            Assert.Null(options.RequestSpanValue);
            Assert.Equal(expectedStatus, options.Status);
        }

        #endregion

        #region TryReplaceAsync

        [Fact]
        public async Task TryReplaceAsync_WithConfigureOptions_CreatesNewConfiguredOptionsAndLeavesStaticDefaultUnchanged()
        {
            var captured = new List<ReplaceOptions>();
            var collection = new Mock<ICouchbaseCollection>();
            collection
                .Setup(c => c.ReplaceAsync(DocId, It.IsAny<string>(), It.IsAny<ReplaceOptions>()))
                .Callback<string, string, ReplaceOptions>((_, _, opts) => captured.Add(opts))
                .ReturnsAsync(() => CreateMutationResult(ResponseStatus.Success, 456ul));

            using var cts = new CancellationTokenSource();
            var timeout = TimeSpan.FromSeconds(9);
            var expiry = TimeSpan.FromSeconds(45);
            var transcoder = new LegacyTranscoder();
            var retryStrategy = new BestEffortRetryStrategy();
            var span = NoopRequestTracer.Instance.RequestSpan("test");

            var result1 = await collection.Object.TryReplaceAsync(DocId, "doc-1", options => options
                .Timeout(timeout)
                .CancellationToken(cts.Token)
                .Transcoder(transcoder)
                .RetryStrategy(retryStrategy)
                .RequestSpan(span)
                .Cas(99ul)
                .Expiry(expiry)
                .Durability(PersistTo.One, ReplicateTo.One)
                .Durability(DurabilityLevel.Majority)
                .PreserveTtl(true));

            var result2 = await collection.Object.TryReplaceAsync(DocId, "doc-2");
            var result3 = await collection.Object.TryReplaceAsync(DocId, "doc-3", _ => { });

            Assert.True(result1.DocumentExists);
            Assert.Equal(456ul, result1.Cas);
            Assert.True(result2.DocumentExists);
            Assert.True(result3.DocumentExists);

            Assert.Equal(3, captured.Count);

            var configured = captured[0];
            var staticDefault = captured[1];
            var emptyAction = captured[2];

            Assert.NotSame(staticDefault, configured);
            Assert.NotSame(staticDefault, emptyAction);
            Assert.NotSame(configured, emptyAction);

            Assert.True(configured.PreferReturn);
            Assert.Equal(timeout, configured.TimeoutValue);
            Assert.Equal(cts.Token, configured.TokenValue);
            Assert.Same(transcoder, configured.TranscoderValue);
            Assert.Same(retryStrategy, configured.RetryStrategyValue);
            Assert.Same(span, configured.RequestSpanValue);
            Assert.Equal(99ul, configured.CasValue);
            Assert.Equal(expiry, configured.ExpiryValue);
            Assert.Equal(PersistTo.One, configured.PersistTo);
            Assert.Equal(ReplicateTo.One, configured.ReplicateTo);
            Assert.Equal(DurabilityLevel.Majority, configured.DurabilityLevel);
            Assert.True(configured.PreserveTtlValue);

            AssertDefaultReplaceOptions(staticDefault);
            AssertDefaultReplaceOptions(emptyAction);
        }

        [Fact]
        public async Task TryReplaceAsync_WithNullConfigureOptions_CreatesNewOptionsWithPreferReturn()
        {
            var captured = new List<ReplaceOptions>();
            var collection = new Mock<ICouchbaseCollection>();
            collection
                .Setup(c => c.ReplaceAsync(DocId, It.IsAny<string>(), It.IsAny<ReplaceOptions>()))
                .Callback<string, string, ReplaceOptions>((_, _, opts) => captured.Add(opts))
                .ReturnsAsync(() => CreateMutationResult(ResponseStatus.KeyNotFound, 0ul));

            var result = await collection.Object.TryReplaceAsync(DocId, "doc-1", null);
            await collection.Object.TryReplaceAsync(DocId, "doc-2");

            Assert.False(result.DocumentExists);
            Assert.Equal(2, captured.Count);
            Assert.NotSame(captured[1], captured[0]);
            AssertDefaultReplaceOptions(captured[0]);
        }

        private static void AssertDefaultReplaceOptions(ReplaceOptions options)
        {
            Assert.True(options.PreferReturn);
            Assert.Null(options.TimeoutValue);
            Assert.Equal(default, options.TokenValue);
            Assert.Null(options.TranscoderValue);
            Assert.Null(options.RetryStrategyValue);
            Assert.Null(options.RequestSpanValue);
            Assert.Equal(0ul, options.CasValue);
            Assert.Equal(TimeSpan.Zero, options.ExpiryValue);
            Assert.Equal(PersistTo.None, options.PersistTo);
            Assert.Equal(ReplicateTo.None, options.ReplicateTo);
            Assert.Equal(DurabilityLevel.None, options.DurabilityLevel);
            Assert.False(options.PreserveTtlValue);
        }

        #endregion

        #region Helpers

        private static IGetResult CreateGetResult(ResponseStatus status)
        {
            var mock = new Mock<IGetResult>();
            mock.As<IResponseStatus>().SetupGet(r => r.Status).Returns(status);
            return mock.Object;
        }

        private static IMutationResult CreateMutationResult(ResponseStatus status, ulong cas)
        {
            var mock = new Mock<IMutationResult>();
            mock.SetupGet(r => r.Cas).Returns(cas);
            mock.As<IResponseStatus>().SetupGet(r => r.Status).Returns(status);
            return mock.Object;
        }

        #endregion
    }
}
