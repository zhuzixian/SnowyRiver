using System.Windows.Threading;

namespace SnowyRiver.Accounts.Tests;

internal static class WpfTestThread
{
    public static Task RunAsync(Action test, CancellationToken cancellationToken)
        => RunAsync(() =>
        {
            test();
            return Task.CompletedTask;
        }, cancellationToken);

    public static async Task RunAsync(Func<Task> test, CancellationToken cancellationToken)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await test();
                    finished.TrySetResult();
                }
                catch (Exception exception)
                {
                    finished.TrySetException(exception);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
    }
}
