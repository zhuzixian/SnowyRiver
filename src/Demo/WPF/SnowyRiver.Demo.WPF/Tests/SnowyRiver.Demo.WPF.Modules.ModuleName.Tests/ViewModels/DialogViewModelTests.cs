#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Prism.Dialogs;
using SnowyRiver.WPF.MaterialDesignInPrism.Models;
using SnowyRiver.WPF.MaterialDesignInPrism.Mvvm;
using Xunit;

namespace SnowyRiver.Demo.WPF.ViewModels;

public sealed class DialogViewModelTests
{
    [Fact]
    public void DirectExecutionHonorsTheDialogCommandConditions()
    {
        var dialog = new TestDialog { ConfirmationAllowed = false, CancellationAllowed = false };
        Assert.False(dialog.ConfirmCommand.CanExecute());
        Assert.False(dialog.CancelCommand.CanExecute());

        dialog.ConfirmCommand.Execute();
        dialog.CancelCommand.Execute();

        Assert.Equal(0, dialog.Confirmations);
        Assert.Equal(0, dialog.Cancellations);
        Assert.Empty(dialog.Results);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmationAndCancellationDoNotRunAtTheSameTime(bool confirmFirst)
    {
        var token = TestContext.Current.CancellationToken;
        var complete = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new TestDialog { ConfirmWork = () => complete.Task, CancelWork = () => complete.Task };
        var confirm = dialog.ConfirmCommand;
        var cancel = dialog.CancelCommand;
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        confirm.CanExecuteChanged += (_, _) =>
        {
            if (confirm.CanExecute() && cancel.CanExecute()) idle.TrySetResult();
        };

        try
        {
            (confirmFirst ? confirm : cancel).Execute();

            Assert.False(confirm.CanExecute());
            Assert.False(cancel.CanExecute());
            cancel.Execute();
            confirm.Execute();

            Assert.Equal(confirmFirst ? 1 : 0, dialog.Confirmations);
            Assert.Equal(confirmFirst ? 0 : 1, dialog.Cancellations);
            Assert.Empty(dialog.Results);
        }
        finally
        {
            complete.TrySetResult("confirmed");
        }

        await idle.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var result = Assert.IsType<DialogResult<string>>(Assert.Single(dialog.Results));
        Assert.Equal(confirmFirst ? ButtonResult.OK : ButtonResult.Cancel, result.Result);
        Assert.Equal(confirmFirst ? "confirmed" : null, result.Value);
    }

    [Fact]
    public void FailedConfirmationLeavesTheDialogAvailableForRetry()
    {
        var attempts = 0;
        var dialog = new TestDialog
        {
            ConfirmWork = () => ++attempts == 1
                ? Task.FromException<string?>(new InvalidOperationException("Test dialog failure."))
                : Task.FromResult<string?>("confirmed")
        };

        dialog.ConfirmCommand.Execute();

        Assert.Empty(dialog.Results);
        Assert.True(dialog.ConfirmCommand.CanExecute());
        Assert.True(dialog.CancelCommand.CanExecute());

        dialog.ConfirmCommand.Execute();

        Assert.Equal(2, dialog.Confirmations);
        var result = Assert.IsType<DialogResult<string>>(Assert.Single(dialog.Results));
        Assert.Equal(ButtonResult.OK, result.Result);
        Assert.Equal("confirmed", result.Value);
    }

    private sealed class TestDialog : DialogViewModelBase<string>
    {
        public bool ConfirmationAllowed { get; init; } = true;
        public bool CancellationAllowed { get; init; } = true;
        public Func<Task<string?>>? ConfirmWork { get; init; }
        public Func<Task>? CancelWork { get; init; }
        public int Confirmations { get; private set; }
        public int Cancellations { get; private set; }
        public List<IDialogResult> Results { get; } = [];

        public override bool CanConfirm => ConfirmationAllowed;
        public override bool CanCancel => CancellationAllowed;

        protected override Task<string?> ConfirmAsync(CancellationToken cancellationToken = default)
        {
            Confirmations++;
            return ConfirmWork?.Invoke() ?? Task.FromResult<string?>("confirmed");
        }

        protected override Task CancelAsync(CancellationToken cancellationToken = default)
        {
            Cancellations++;
            return CancelWork?.Invoke() ?? Task.CompletedTask;
        }

        protected override void Close(IDialogResult result) => Results.Add(result);
    }
}
