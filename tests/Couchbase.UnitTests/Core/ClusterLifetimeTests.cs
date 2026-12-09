#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Xunit;

namespace Couchbase.UnitTests.Core;

public class ClusterLifetimeTests
{
    [Fact]
    public void CancellationToken_IsTheTokenOfTheSource()
    {
        using var source = new CancellationTokenSource();
        var lifetime = new ClusterLifetime(source);

        Assert.Equal(source.Token, lifetime.CancellationToken);
        Assert.False(lifetime.CancellationToken.IsCancellationRequested);

        source.Cancel();

        Assert.True(lifetime.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public void CancellationToken_ThrowsAfterTheSourceIsDisposed()
    {
        var source = new CancellationTokenSource();
        var lifetime = new ClusterLifetime(source);

        source.Dispose();

        Assert.Throws<ObjectDisposedException>(() => lifetime.CancellationToken);
    }

    [Fact]
    public void IsDisposed_IsTrueAfterTryMarkDisposed()
    {
        using var source = new CancellationTokenSource();
        var lifetime = new ClusterLifetime(source);

        Assert.False(lifetime.IsDisposed);

        lifetime.TryMarkDisposed();

        Assert.True(lifetime.IsDisposed);
    }

    [Fact]
    public void TryMarkDisposed_ReturnsTrueOnlyOnce()
    {
        using var source = new CancellationTokenSource();
        var lifetime = new ClusterLifetime(source);

        Assert.True(lifetime.TryMarkDisposed());
        Assert.False(lifetime.TryMarkDisposed());
    }

    [Fact]
    public void TryMarkDisposed_ParallelCalls_ReturnTrueOnce()
    {
        using var source = new CancellationTokenSource();
        var lifetime = new ClusterLifetime(source);
        var winners = 0;

        Parallel.For(0, 1000, _ =>
        {
            if (lifetime.TryMarkDisposed())
            {
                Interlocked.Increment(ref winners);
            }
        });

        Assert.Equal(1, winners);
    }
}
