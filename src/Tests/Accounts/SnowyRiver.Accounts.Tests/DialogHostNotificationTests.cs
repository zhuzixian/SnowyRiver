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
public sealed class DialogHostNotificationTests
{
    [Theory]
    [InlineData("InvalidView", typeof(NullReferenceException))]
    [InlineData("FailedInitialization", typeof(InvalidOperationException))]
    public Task FailedNotificationLeavesNoActiveRecord(string view, Type exceptionType)
        => RunWithHostAsync(async (service, host, token) =>
        {
            var identifier = host.Identifier!;
            await Assert.ThrowsAsync(exceptionType,
                () => service.ShowAsync(view, "Failed", "Message", ["OK"], identifier)
                    .WaitAsync(TimeSpan.FromSeconds(3), token));

            Assert.False(host.IsOpen);
            Assert.Null(await service.GetAsync(identifier));
        });

    [Fact]
    public Task RejectedNotificationPreservesTheVisibleNotification()
        => RunWithHostAsync(async (service, host, token) =>
        {
            var identifier = host.Identifier!;
            var first = service.ShowAsync("FirstView", "First", "Visible message", ["Yes", "No"], identifier);
            Assert.True(host.IsOpen);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.ShowAsync("SecondView", "Second", "Other message", ["OK"], identifier)
                    .WaitAsync(TimeSpan.FromSeconds(3), token));

            var visible = await service.GetAsync(identifier);
            Assert.NotNull(visible);
            Assert.Equal("First", visible.Value.Title);
            Assert.Equal("Visible message", visible.Value.Message);
            Assert.Equal(["Yes", "No"], visible.Value.Options);
            service.Close(identifier, "Yes");
            Assert.Equal("Yes", await first.WaitAsync(TimeSpan.FromSeconds(3), token));
            Assert.Null(await service.GetAsync(identifier));
        });

    [Fact]
    public Task EarlierCompletionDoesNotRemoveTheReopenedNotification()
        => RunWithHostAsync(async (service, host, token) =>
        {
            var identifier = host.Identifier!;
            var originalContext = SynchronizationContext.Current;
            Task<string?> first;
            try
            {
                // Let the first dialog's continuations run after the host has reopened.
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(host.Dispatcher));
                first = service.ShowAsync("FirstView", "First", "Message", ["OK"], identifier);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(originalContext);
            }

            service.Close(identifier, "OK");
            Assert.False(first.IsCompleted);
            var afterFirstClose = service.GetAsync(identifier);

            var second = service.ShowAsync("SecondView", "Second", "New message", ["Cancel"], identifier);
            Assert.True(host.IsOpen);
            Assert.Equal("OK", await first.WaitAsync(TimeSpan.FromSeconds(3), token));

            Assert.Equal("Second", (await service.GetAsync(identifier))?.Title);
            Assert.Null(await afterFirstClose);
            service.Close(identifier, "Cancel");
            Assert.Equal("Cancel", await second.WaitAsync(TimeSpan.FromSeconds(3), token));
            Assert.Null(await service.GetAsync(identifier));
        });

    private static Task RunWithHostAsync(Func<DialogHostService, DialogHost, CancellationToken, Task> test)
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(async () =>
        {
            using var dryIoc = new DryIoc.Container(DryIocContainerExtension.DefaultRules);
            var container = new DryIocContainerExtension(dryIoc);
            container.RegisterInstance<object>(new UserControl { DataContext = new DialogViewModelBase() }, "FirstView");
            container.RegisterInstance<object>(new UserControl { DataContext = new DialogViewModelBase() }, "SecondView");
            container.RegisterInstance<object>(new object(), "InvalidView");
            container.RegisterInstance<object>(new UserControl { DataContext = new FailingDialog() }, "FailedInitialization");
            var host = new DialogHost { Identifier = Guid.NewGuid(), IsRestoreFocusDisabled = true };
            var service = new DialogHostService(container);
            host.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

            try
            {
                await test(service, host, token);
            }
            finally
            {
                if (host.IsOpen) service.Close(host.Identifier);
                host.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            }
        }, token);
    }

    private sealed class FailingDialog : DialogViewModelBase
    {
        public override void OnDialogOpened(IDialogParameters parameters)
            => throw new InvalidOperationException("Dialog initialization failed.");
    }
}
