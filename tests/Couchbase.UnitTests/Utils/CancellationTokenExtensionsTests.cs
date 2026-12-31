#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Utils;
using Xunit;

namespace Couchbase.UnitTests.Utils;

public class CancellationTokenExtensionsTests
{
    // A task cancelled through TaskCompletionSource.SetCanceled() carries the default token.
    [Fact]
    public async Task WithCallerCancellation_CancelWithoutAToken_CarriesTheCallerToken()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var tcs = new TaskCompletionSource<int>();
        tcs.SetCanceled();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tcs.Task.WithCallerCancellation(caller.Token));

        Assert.Equal(caller.Token, ex.CancellationToken);
    }

    [Fact]
    public async Task WithCallerCancellation_CancelWithALinkedToken_CarriesTheCallerToken()
    {
        using var caller = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        caller.Cancel();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Task.FromCanceled<int>(linked.Token).WithCallerCancellation(caller.Token));

        Assert.Equal(caller.Token, ex.CancellationToken);
    }

    // A deadline that ends the call is not the caller's cancel, so the exception keeps its own token.
    [Fact]
    public async Task WithCallerCancellation_CallerNotCancelled_KeepsTheException()
    {
        using var deadline = new CancellationTokenSource();
        deadline.Cancel();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Task.FromCanceled<int>(deadline.Token).WithCallerCancellation(CancellationToken.None));

        Assert.Equal(deadline.Token, ex.CancellationToken);
    }

    // HttpClient cancels with a TaskCanceledException. A caller that catches that type must still catch it
    // when the exception is replaced to carry the caller's token.
    [Fact]
    public async Task WithCallerCancellation_TaskCanceledException_KeepsItsType()
    {
        using var caller = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        caller.Cancel();

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() =>
            Task.FromCanceled<int>(linked.Token).WithCallerCancellation(caller.Token));

        Assert.Equal(caller.Token, ex.CancellationToken);
    }

    [Fact]
    public void WithCallerToken_OperationCanceledException_StaysThatType()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        var ex = new OperationCanceledException(CancellationToken.None).WithCallerToken(caller.Token, default);

        Assert.IsType<OperationCanceledException>(ex);
        Assert.Equal(caller.Token, ex.CancellationToken);
    }

    [Fact]
    public void NeedsCallerToken_ExceptionCarriesTheCancelledCallerToken_IsFalse()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        Assert.False(new OperationCanceledException(caller.Token).NeedsCallerToken(caller.Token, default));
    }

    [Fact]
    public void NeedsCallerToken_DefaultTokenAndACancelledSecondToken_IsTrue()
    {
        using var second = new CancellationTokenSource();
        second.Cancel();

        var e = new OperationCanceledException(CancellationToken.None);

        Assert.True(e.NeedsCallerToken(CancellationToken.None, second.Token));
        Assert.Equal(second.Token, e.WithCallerToken(CancellationToken.None, second.Token).CancellationToken);
    }
}
