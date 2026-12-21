using System;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace SnowyRiver.AsyncEx;

public static partial class Executor
{
    public static async Task WaitForConditionAsync(
        Func<bool> predicate,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        await WaitForConditionCoreAsync(() => Task.FromResult(predicate()), timeout, cancellationToken).ConfigureAwait(false);
    }

    public static async Task WaitForConditionAsync(
        Func<Task<bool>> predicate,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        await WaitForConditionCoreAsync(predicate, timeout, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WaitForConditionCoreAsync(
        Func<Task<bool>> predicate,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var duration = timeout ?? Timeout.InfiniteTimeSpan;
        if (duration < TimeSpan.Zero && duration != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        using var timeoutSource = duration > TimeSpan.Zero
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        timeoutSource?.CancelAfter(duration);
        var effectiveToken = timeoutSource?.Token ?? cancellationToken;

        PeriodicTimer? timer = null;
        Task<bool>? pending = null;
        try
        {
            do
            {
                effectiveToken.ThrowIfCancellationRequested();
                pending = predicate();
                if (duration == TimeSpan.Zero && !pending.IsCompleted)
                {
                    effectiveToken.ThrowIfCancellationRequested();
                    throw CreateTimeoutException(duration);
                }

                var isMet = await pending.WaitAsync(effectiveToken).ConfigureAwait(false);
                pending = null;
                effectiveToken.ThrowIfCancellationRequested();
                if (isMet)
                {
                    return;
                }

                if (duration == TimeSpan.Zero)
                {
                    throw CreateTimeoutException(duration);
                }

                timer ??= new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            }
            while (await timer.WaitForNextTickAsync(effectiveToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException error) when (
            timeoutSource is not null && effectiveToken.IsCancellationRequested && error.CancellationToken == effectiveToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw CreateTimeoutException(duration);
        }
        finally
        {
            timer?.Dispose();
            if (pending is not null)
            {
                // A callback can fault after the wait has ended.
                _ = pending.ContinueWith(
                    static task => { _ = task.Exception; },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    private static TimeoutException CreateTimeoutException(TimeSpan timeout)
    {
        return new TimeoutException($"The condition was not met within the specified timeout of {timeout}.");
    }
}
