using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Version;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.Version
{
    public class ClusterVersionProviderTests
    {
        // Never completes on its own; only responds to the CancellationToken it's given, so the test
        // can trigger the cancellation while a "download" is in flight rather than before it starts.
        private class HangingClusterVersionProvider : ClusterVersionProvider
        {
            public HangingClusterVersionProvider(ClusterContext clusterContext, ILogger<ClusterVersionProvider> logger)
                : base(clusterContext, logger)
            {
            }

            protected override async Task<Pools> DownloadConfigAsync(HttpClient httpClient, Uri server,
                CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                return null!; // unreachable; Task.Delay(Timeout.Infinite, ...) only ever throws
            }
        }

        [Fact]
        public async Task GetVersionAsync_CallerTokenCancelledMidRequest_ThrowsOperationCanceled()
        {
            using var clusterContextCts = new CancellationTokenSource();
            using var clusterContext = new ClusterContext(clusterContextCts,
                new ClusterOptions().WithPasswordAuthentication("username", "password"));

            var mockNode = new Mock<IClusterNode>();
            mockNode.Setup(n => n.ManagementUri).Returns(new Uri("http://localhost:8091"));
            clusterContext.Nodes.Add(mockNode.Object);

            var provider = new HangingClusterVersionProvider(clusterContext, new Mock<ILogger<ClusterVersionProvider>>().Object);

            using var callerCts = new CancellationTokenSource();
            var versionTask = provider.GetVersionAsync(callerCts.Token).AsTask();

            // Cancel once the request is in flight (hung inside DownloadConfigAsync), not before it starts,
            // so this exercises the per-server catch block rather than the loop's upfront cancellation check.
            callerCts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => versionTask);
        }

        // The first node asked never answers. The other answers with its version.
        private class FirstNodeHangsClusterVersionProvider : ClusterVersionProvider
        {
            private int _calls;

            public TaskCompletionSource<bool> FirstNodeAsked { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public FirstNodeHangsClusterVersionProvider(ClusterContext clusterContext, ILogger<ClusterVersionProvider> logger)
                : base(clusterContext, logger)
            {
            }

            protected override async Task<Pools> DownloadConfigAsync(HttpClient httpClient, Uri server,
                CancellationToken cancellationToken)
            {
                if (Interlocked.Increment(ref _calls) == 1)
                {
                    FirstNodeAsked.SetResult(true);
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }

                return new Pools { Nodes = [new Couchbase.Core.Configuration.Server.Node { Version = "7.6.2" }] };
            }
        }

        // The HTTP client has no timeout of its own, so a node that stalls must end at the management timeout and the
        // next node must be tried, even when the caller gives no token.
        [Fact]
        public async Task GetVersionAsync_NodeStalls_TriesTheNextNodeAtTheManagementTimeout()
        {
            using var clusterContextCts = new CancellationTokenSource();
            using var clusterContext = new ClusterContext(clusterContextCts,
                new ClusterOptions { ManagementTimeout = TimeSpan.FromSeconds(1) }
                    .WithPasswordAuthentication("username", "password"));

            foreach (var uri in new[] { "http://a:8091", "http://b:8091" })
            {
                var mockNode = new Mock<IClusterNode>();
                mockNode.Setup(n => n.ManagementUri).Returns(new Uri(uri));
                clusterContext.Nodes.Add(mockNode.Object);
            }

            var time = new FakeTimeProvider();
            var provider = new FirstNodeHangsClusterVersionProvider(clusterContext,
                new Mock<ILogger<ClusterVersionProvider>>().Object) { TimeProvider = time };

            var task = provider.GetVersionAsync().AsTask();
            await provider.FirstNodeAsked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
            Assert.False(task.IsCompleted);

            time.Advance(TimeSpan.FromTicks(1));
            var version = await task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(new ClusterVersion(new System.Version(7, 6, 2)), version);
        }

        // Extension-method dispatch: covers ClusterVersionProviderExtensions.GetVersionAsync directly,
        // independent of the concrete ClusterVersionProvider, since IClusterVersionProvider is a public
        // interface any external implementer could satisfy without supporting cancellation at all.

        [Fact]
        public async Task Extension_GetVersionAsync_DispatchesToCancellableOverload_WhenProviderSupportsIt()
        {
            var version = new ClusterVersion(new System.Version(7, 6, 2));
            var mockProvider = new Mock<IClusterVersionProviderCancellable>();
            mockProvider.Setup(p => p.GetVersionAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(version);

            using var cts = new CancellationTokenSource();
            var result = await ((IClusterVersionProvider)mockProvider.Object).GetVersionAsync(cts.Token);

            Assert.Equal(version, result);
            mockProvider.Verify(p => p.GetVersionAsync(cts.Token), Times.Once);
            mockProvider.Verify(p => p.GetVersionAsync(), Times.Never);
        }

        [Fact]
        public async Task Extension_GetVersionAsync_IgnoresToken_WhenProviderDoesNotSupportCancellation()
        {
            // A plain IClusterVersionProvider implementation (no cancellation support at all) - this is
            // what an external implementer written against the pre-existing interface looks like.
            var version = new ClusterVersion(new System.Version(7, 6, 2));
            var mockProvider = new Mock<IClusterVersionProvider>();
            mockProvider.Setup(p => p.GetVersionAsync()).ReturnsAsync(version);

            // Token is already cancelled - proves we don't fake cancellation by throwing anyway; the
            // token is silently ignored because there's no way to actually honor it here.
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var result = await mockProvider.Object.GetVersionAsync(cts.Token);

            Assert.Equal(version, result);
            mockProvider.Verify(p => p.GetVersionAsync(), Times.Once);
        }
    }
}
