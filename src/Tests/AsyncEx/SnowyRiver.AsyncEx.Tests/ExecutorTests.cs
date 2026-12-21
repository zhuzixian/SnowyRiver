using Nito.AsyncEx;

namespace SnowyRiver.AsyncEx.Tests;

public class ExecutorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForConditionAsync_DoesNotCheckConditionWhenCallerHasCanceled(bool useAsyncPredicate)
    {
        var cancellationToken = new CancellationToken(canceled: true);
        var calls = 0;
        var wait = useAsyncPredicate
            ? Executor.WaitForConditionAsync(() => Task.FromResult(++calls > 0), cancellationToken: cancellationToken)
            : Executor.WaitForConditionAsync(() => ++calls > 0, cancellationToken: cancellationToken);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);

        Assert.Equal(cancellationToken, error.CancellationToken);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForConditionAsync_TimesOutDuringAnAsyncCheck(bool pollAgain)
    {
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var wait = Executor.WaitForConditionAsync(
            () => ++calls == 1 && pollAgain ? Task.FromResult(false) : pending.Task,
            TimeSpan.FromMilliseconds(500),
            TestContext.Current.CancellationToken);

        try
        {
            var guard = Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Same(wait, await Task.WhenAny(wait, guard));
            await Assert.ThrowsAsync<TimeoutException>(() => wait);
            Assert.Equal(pollAgain ? 2 : 1, calls);
        }
        finally
        {
            pending.TrySetResult(true);
        }
    }

    [Fact]
    public async Task WaitForConditionAsync_CanBeCanceledDuringAnAsyncCheck()
    {
        using var cancellation = new CancellationTokenSource();
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = Executor.WaitForConditionAsync(() => pending.Task, TimeSpan.FromSeconds(30), cancellation.Token);
        cancellation.Cancel();

        try
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => wait.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        finally
        {
            pending.TrySetResult(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForConditionAsync_PreservesCancellationFromTheCondition(bool useInfiniteTimeout)
    {
        var conditionToken = new CancellationToken(canceled: true);
        var timeout = useInfiniteTimeout ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(5);
        var calls = 0;

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executor.WaitForConditionAsync(
            () => ++calls == 1 ? Task.FromResult(false) : Task.FromCanceled<bool>(conditionToken),
            timeout,
            TestContext.Current.CancellationToken));

        Assert.Equal(conditionToken, error.CancellationToken);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task WaitForConditionAsync_ReturnsWhenALaterCheckMatches()
    {
        var calls = 0;

        await Executor.WaitForConditionAsync(
            () => Task.FromResult(++calls == 2),
            TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task WaitForConditionAsync_RejectsInvalidTimeoutBeforeCheckingCondition()
    {
        var calls = 0;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("timeout", () => Executor.WaitForConditionAsync(
            () => ++calls > 0, TimeSpan.FromTicks(-1), TestContext.Current.CancellationToken));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task WaitForConditionAsync_ZeroTimeoutRequiresAnImmediateMatch()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await Executor.WaitForConditionAsync(() => true, TimeSpan.Zero, cancellationToken);
        await Executor.WaitForConditionAsync(() => Task.FromResult(true), TimeSpan.Zero, cancellationToken);
        await Assert.ThrowsAsync<TimeoutException>(
            () => Executor.WaitForConditionAsync(() => false, TimeSpan.Zero, cancellationToken));

        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = Executor.WaitForConditionAsync(() => pending.Task, TimeSpan.Zero, cancellationToken);

        try
        {
            var guard = Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            Assert.Same(wait, await Task.WhenAny(wait, guard));
            await Assert.ThrowsAsync<TimeoutException>(() => wait);
        }
        finally
        {
            pending.TrySetResult(true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotEnterAnAvailableLockWhenCallerHasCanceled()
    {
        var locker = new AsyncLock();
        var cancellationToken = new CancellationToken(canceled: true);
        var calls = 0;
        Func<Task> action = () =>
        {
            calls++;
            return Task.CompletedTask;
        };

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Executor.ExecuteAsync(locker, action, cancellationToken));

        Assert.Equal(cancellationToken, error.CancellationToken);
        Assert.Equal(0, calls);
        await Executor.ExecuteAsync(locker, action, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
    }
}
