using System;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Extensions.DependencyInjection.Internal;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using Xunit;

namespace Couchbase.Extensions.DependencyInjection.UnitTests.Internal
{
    /// <summary>
    /// NCBC-4332: a failed connect is not cached, and disposal after a failed connect does not throw.
    /// </summary>
    public class ClusterProviderFailedConnectTests
    {
        private static Mock<IOptionsMonitor<ClusterOptions>> MonitorReturning(ClusterOptions clusterOptions)
        {
            var options = new Mock<IOptionsMonitor<ClusterOptions>>();
            options.Setup(m => m.Get(It.IsAny<string>())).Returns(clusterOptions);
            return options;
        }

        private static Mock<ClusterProvider> Provider(IOptionsMonitor<ClusterOptions> options) =>
            new(options, null) { CallBase = true };

        [Fact]
        public async Task GetClusterAsync_FirstAttemptFaulted_NextCallRetries()
        {
            var clusterOptions = new ClusterOptions();
            var cluster = new Mock<ICluster>();
            var provider = Provider(MonitorReturning(clusterOptions).Object);
            provider.Protected()
                .SetupSequence<Task<ICluster>>("CreateClusterAsync", clusterOptions)
                .Returns(Task.FromException<ICluster>(new AuthenticationFailureException()))
                .Returns(Task.FromResult(cluster.Object));

            await Assert.ThrowsAsync<AuthenticationFailureException>(() => provider.Object.GetClusterAsync().AsTask());
            var result = await provider.Object.GetClusterAsync();

            Assert.Same(cluster.Object, result);
            provider.Protected().Verify<Task<ICluster>>("CreateClusterAsync", Times.Exactly(2), clusterOptions);
        }

        [Fact]
        public async Task GetClusterAsync_FirstAttemptCanceled_NextCallRetries()
        {
            var clusterOptions = new ClusterOptions();
            var cluster = new Mock<ICluster>();
            var provider = Provider(MonitorReturning(clusterOptions).Object);
            provider.Protected()
                .SetupSequence<Task<ICluster>>("CreateClusterAsync", clusterOptions)
                .Returns(Task.FromCanceled<ICluster>(new System.Threading.CancellationToken(canceled: true)))
                .Returns(Task.FromResult(cluster.Object));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.Object.GetClusterAsync().AsTask());
            var result = await provider.Object.GetClusterAsync();

            Assert.Same(cluster.Object, result);
        }

        [Fact]
        public async Task GetClusterAsync_Retry_ReadsTheOptionsAgain()
        {
            // An options reload (e.g. corrected credentials) gives IOptionsMonitor a new instance.
            var firstOptions = new ClusterOptions();
            var reloadedOptions = new ClusterOptions();
            var options = new Mock<IOptionsMonitor<ClusterOptions>>();
            options.SetupSequence(m => m.Get(It.IsAny<string>()))
                .Returns(firstOptions)
                .Returns(reloadedOptions);
            var cluster = new Mock<ICluster>();
            var provider = Provider(options.Object);
            provider.Protected()
                .Setup<Task<ICluster>>("CreateClusterAsync", firstOptions)
                .Returns(Task.FromException<ICluster>(new AuthenticationFailureException()));
            provider.Protected()
                .Setup<Task<ICluster>>("CreateClusterAsync", reloadedOptions)
                .Returns(Task.FromResult(cluster.Object));

            await Assert.ThrowsAsync<AuthenticationFailureException>(() => provider.Object.GetClusterAsync().AsTask());
            var result = await provider.Object.GetClusterAsync();

            Assert.Same(cluster.Object, result);
        }

        [Fact]
        public async Task GetClusterAsync_AttemptInProgress_IsShared()
        {
            var clusterOptions = new ClusterOptions();
            var pending = new TaskCompletionSource<ICluster>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cluster = new Mock<ICluster>();
            var provider = Provider(MonitorReturning(clusterOptions).Object);
            provider.Protected()
                .Setup<Task<ICluster>>("CreateClusterAsync", clusterOptions)
                .Returns(pending.Task);

            var first = provider.Object.GetClusterAsync().AsTask();
            var second = provider.Object.GetClusterAsync().AsTask();
            pending.SetResult(cluster.Object);

            Assert.Same(cluster.Object, await first);
            Assert.Same(cluster.Object, await second);
            provider.Protected().Verify<Task<ICluster>>("CreateClusterAsync", Times.Once(), clusterOptions);
        }

        [Fact]
        public async Task GetClusterAsync_AfterFailure_ConcurrentCallersShareOneRetry()
        {
            var clusterOptions = new ClusterOptions();
            var retry = new TaskCompletionSource<ICluster>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cluster = new Mock<ICluster>();
            var provider = Provider(MonitorReturning(clusterOptions).Object);
            provider.Protected()
                .SetupSequence<Task<ICluster>>("CreateClusterAsync", clusterOptions)
                .Returns(Task.FromException<ICluster>(new AuthenticationFailureException()))
                .Returns(retry.Task);

            await Assert.ThrowsAsync<AuthenticationFailureException>(() => provider.Object.GetClusterAsync().AsTask());
            var first = provider.Object.GetClusterAsync().AsTask();
            var second = provider.Object.GetClusterAsync().AsTask();
            retry.SetResult(cluster.Object);

            Assert.Same(cluster.Object, await first);
            Assert.Same(cluster.Object, await second);
            provider.Protected().Verify<Task<ICluster>>("CreateClusterAsync", Times.Exactly(2), clusterOptions);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GetBucketAsync_AfterFailedConnect_RetriesTheConnect(bool canceled)
        {
            var clusterOptions = new ClusterOptions();
            var bucket = new Mock<IBucket>();
            var cluster = new Mock<ICluster>();
            cluster.Setup(c => c.BucketAsync("b")).Returns(new ValueTask<IBucket>(bucket.Object));
            // The first attempt stays pending until the first GetBucketAsync call has returned. A connect that
            // failed before GetBucketAsync checks its cached task would be retried within that first call.
            var firstAttempt = new TaskCompletionSource<ICluster>(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = Provider(MonitorReturning(clusterOptions).Object);
            provider.Protected()
                .SetupSequence<Task<ICluster>>("CreateClusterAsync", clusterOptions)
                .Returns(firstAttempt.Task)
                .Returns(Task.FromResult(cluster.Object));

            var first = provider.Object.GetBucketAsync("b").AsTask();
            if (canceled)
            {
                firstAttempt.SetCanceled();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            }
            else
            {
                firstAttempt.SetException(new AuthenticationFailureException());
                await Assert.ThrowsAsync<AuthenticationFailureException>(() => first);
            }

            var result = await provider.Object.GetBucketAsync("b");

            Assert.Same(bucket.Object, result);
        }

        [Fact]
        public async Task DisposeAsync_DuringARetry_DisposesTheClusterWhenItConnects()
        {
            var clusterOptions = new ClusterOptions();
            var retry = new TaskCompletionSource<ICluster>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cluster = new Mock<ICluster>();
            var provider = Provider(MonitorReturning(clusterOptions).Object);
            provider.Protected()
                .SetupSequence<Task<ICluster>>("CreateClusterAsync", clusterOptions)
                .Returns(Task.FromException<ICluster>(new AuthenticationFailureException()))
                .Returns(retry.Task);

            await Assert.ThrowsAsync<AuthenticationFailureException>(() => provider.Object.GetClusterAsync().AsTask());
            var retried = provider.Object.GetClusterAsync().AsTask();

            var disposing = provider.Object.DisposeAsync().AsTask();
            retry.SetResult(cluster.Object);
            await disposing;

            Assert.Same(cluster.Object, await retried);
            cluster.Verify(c => c.DisposeAsync(), Times.Once);
        }

        [Fact]
        public async Task DisposeAsync_ConnectFaulted_DoesNotThrow()
        {
            var clusterOptions = new ClusterOptions();
            var provider = Provider(MonitorReturning(clusterOptions).Object);
            provider.Protected()
                .Setup<Task<ICluster>>("CreateClusterAsync", clusterOptions)
                .Returns(Task.FromException<ICluster>(new AuthenticationFailureException()));

            await Assert.ThrowsAsync<AuthenticationFailureException>(() => provider.Object.GetClusterAsync().AsTask());
            var ex = await Record.ExceptionAsync(() => provider.Object.DisposeAsync().AsTask());

            Assert.Null(ex);
        }

        [Fact]
        public async Task GetClusterAsync_RetryWithTheSameOptions_ConnectsWithTheSdk()
        {
            // No options reload, so the retry gets the same ClusterOptions instance. The real Cluster.ConnectAsync
            // runs on both attempts; a canceled token makes each fail after the cluster was built and disposed,
            // without opening a socket. Before NCBC-4332 the second attempt failed with ObjectDisposedException,
            // because the options handed the new cluster the first cluster's disposed services.
            var clusterOptions = new ClusterOptions()
                .WithConnectionString("couchbase://localhost")
                .WithPasswordAuthentication("user", "password");
            var provider = new CanceledConnectProvider(MonitorReturning(clusterOptions).Object);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetClusterAsync().AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetClusterAsync().AsTask());

            Assert.Equal(2, provider.Attempts);
        }

        private sealed class CanceledConnectProvider(IOptionsMonitor<ClusterOptions> options)
            : ClusterProvider(options, null)
        {
            public int Attempts { get; private set; }

            protected override Task<ICluster> CreateClusterAsync(ClusterOptions clusterOptions)
            {
                Attempts++;
                return Cluster.ConnectAsync(clusterOptions, new CancellationToken(canceled: true));
            }
        }

        [Fact]
        public async Task GetClusterAsync_AfterDispose_DoesNotRetry()
        {
            var clusterOptions = new ClusterOptions();
            var provider = Provider(MonitorReturning(clusterOptions).Object);
            provider.Protected()
                .Setup<Task<ICluster>>("CreateClusterAsync", clusterOptions)
                .Returns(Task.FromException<ICluster>(new AuthenticationFailureException()));

            await Assert.ThrowsAsync<AuthenticationFailureException>(() => provider.Object.GetClusterAsync().AsTask());
            await provider.Object.DisposeAsync();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.Object.GetClusterAsync().AsTask());
            provider.Protected().Verify<Task<ICluster>>("CreateClusterAsync", Times.Once(), clusterOptions);
        }
    }
}
