using MaterialDesignThemes.Wpf;
using Prism.Container.DryIoc;
using Prism.Dialogs;
using Prism.Ioc;
using SnowyRiver.WPF.MaterialDesignInPrism.Mvvm;
using SnowyRiver.WPF.MaterialDesignInPrism.Service;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SnowyRiver.Accounts.Tests;

[Collection("MaterialDesign DialogHost")]
public sealed class DialogHostLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AClosedDialogsPendingActionCannotCloseTheNextDialog(bool reuseViewModel)
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(() => VerifyDialogReuseAsync(reuseViewModel, token), token);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task HostCanBeReusedAfterAnInterruptedDialogInitialization(bool initializationFails, bool cancelClose)
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(async () =>
        {
            using var dryIoc = new DryIoc.Container(DryIocContainerExtension.DefaultRules);
            var container = new DryIocContainerExtension(dryIoc);
            var host = new DialogHost { Identifier = Guid.NewGuid(), IsRestoreFocusDisabled = true };
            var service = new DialogHostService(container);
            var result = new DialogResult(ButtonResult.Cancel);
            var error = new InvalidOperationException("Dialog initialization failed.");
            var viewModel = new TestDialog
            {
                Open = () =>
                {
                    if (initializationFails) throw error;
                    service.Close(host.Identifier, result);
                }
            };
            var content = new UserControl { DataContext = viewModel };
            container.RegisterInstance<object>(content, "Dialog");
            var cancelNextClose = cancelClose;
            host.DialogClosing += (_, args) =>
            {
                if (!cancelNextClose) return;
                cancelNextClose = false;
                args.Cancel();
            };
            host.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

            try
            {
                var opening = service.ShowDialogAsync("Dialog", host.Identifier).WaitAsync(TimeSpan.FromSeconds(3), token);
                if (initializationFails)
                    Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => opening));
                else
                    Assert.Same(result, await opening);

                if (cancelClose)
                {
                    Assert.True(host.IsOpen);
                    Assert.Same(content, host.DialogContent);
                    service.Close(host.Identifier, result);
                }
                Assert.False(host.IsOpen);

                viewModel.Open = null;
                var reopened = service.ShowDialogAsync("Dialog", host.Identifier);
                Assert.True(host.IsOpen);
                service.Close(host.Identifier, result);
                Assert.Same(result, await reopened.WaitAsync(TimeSpan.FromSeconds(3), token));
            }
            finally
            {
                if (host.IsOpen) service.Close(host.Identifier);
                host.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            }
        }, token);
    }

    private static async Task VerifyDialogReuseAsync(bool reuseViewModel, CancellationToken token)
    {
        using var dryIoc = new DryIoc.Container(DryIocContainerExtension.DefaultRules);
        var container = new DryIocContainerExtension(dryIoc);
        var host = new DialogHost { Identifier = Guid.NewGuid(), IsRestoreFocusDisabled = true };
        var service = new DialogHostService(container);
        var formerConfirm = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var currentCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TestDialog { ConfirmWork = formerConfirm.Task, CancelWork = currentCancel.Task };
        var second = reuseViewModel ? first : new TestDialog { CancelWork = currentCancel.Task };
        container.RegisterInstance<object>(new UserControl { DataContext = first }, "FirstDialog");
        container.RegisterInstance<object>(new UserControl { DataContext = second }, "SecondDialog");
        host.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

        try
        {
            var firstDialog = service.ShowDialogAsync("FirstDialog", host.Identifier);
            Assert.True(host.IsOpen);
            first.ConfirmCommand.Execute();
            Assert.False(first.CancelCommand.CanExecute());
            service.Close(host.Identifier, new DialogResult(ButtonResult.Cancel));
            Assert.Equal(ButtonResult.Cancel, (await firstDialog.WaitAsync(TimeSpan.FromSeconds(3), token))?.Result);

            var secondDialog = service.ShowDialogAsync("SecondDialog", host.Identifier);
            Assert.True(host.IsOpen);
            Assert.True(second.CancelCommand.CanExecute());
            second.CancelCommand.Execute();
            Assert.False(second.ConfirmCommand.CanExecute());

            formerConfirm.SetResult("old result");
            await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);

            Assert.True(host.IsOpen);
            Assert.False(secondDialog.IsCompleted);
            Assert.False(second.ConfirmCommand.CanExecute());

            currentCancel.SetResult();
            Assert.Equal(ButtonResult.Cancel, (await secondDialog.WaitAsync(TimeSpan.FromSeconds(3), token))?.Result);
        }
        finally
        {
            if (host.IsOpen) service.Close(host.Identifier);
            formerConfirm.TrySetResult("old result");
            currentCancel.TrySetResult();
            await host.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
            host.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        }
    }

    private sealed class TestDialog : DialogViewModelBase<string>
    {
        public Action? Open { get; set; }
        public Task<string?>? ConfirmWork { get; init; }
        public Task? CancelWork { get; init; }

        public override void OnDialogOpened(IDialogParameters parameters) => Open?.Invoke();

        protected override Task<string?> ConfirmAsync(CancellationToken cancellationToken = default)
            => ConfirmWork ?? Task.FromResult<string?>(null);

        protected override Task CancelAsync(CancellationToken cancellationToken = default)
            => CancelWork ?? Task.CompletedTask;
    }
}
