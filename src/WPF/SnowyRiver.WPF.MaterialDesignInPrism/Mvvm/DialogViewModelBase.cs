using MaterialDesignThemes.Wpf;
using SnowyRiver.WPF.MaterialDesignInPrism.Service;
using System.Diagnostics;

namespace SnowyRiver.WPF.MaterialDesignInPrism.Mvvm;

public class DialogViewModelBase : DialogViewModelBase<object>
{
    protected override Task<object?> ConfirmAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<object?>(null);
    }
}

public abstract class DialogViewModelBase<T> : ViewModelBase, IDialogHostAware, IDialogAware
{
    private DialogCompletion? _activeCompletion;

    public virtual object? IdentifierName { get; set; } = null;

    public virtual bool CanConfirm => true;
    public virtual bool CanCancel => true;

    public virtual DelegateCommand ConfirmCommand
        => field ??= new DelegateCommand(() => _ = CompleteDialogAsync(ButtonResult.OK),
                () => CanCompleteDialog(ButtonResult.OK))
            .ObservesProperty(() => CanConfirm)
            .ObservesProperty(() => IsCompletingDialog);

    public virtual DelegateCommand CancelCommand
        => field ??= new DelegateCommand(() => _ = CompleteDialogAsync(ButtonResult.Cancel),
                () => CanCompleteDialog(ButtonResult.Cancel))
            .ObservesProperty(() => CanCancel)
            .ObservesProperty(() => IsCompletingDialog);

    private bool IsCompletingDialog => _activeCompletion is not null;

    private bool CanCompleteDialog(ButtonResult result)
        => !IsCompletingDialog && (result == ButtonResult.OK ? CanConfirm : CanCancel);

    private async Task CompleteDialogAsync(ButtonResult result)
    {
        if (!CanCompleteDialog(result)) return;

        var completion = new DialogCompletion();
        try
        {
            SetProperty(ref _activeCompletion, completion, nameof(IsCompletingDialog));
            var token = completion.Token;
            token.ThrowIfCancellationRequested();

            T? value = default;
            if (result == ButtonResult.OK)
                value = await ConfirmAsync(token);
            else
                await CancelAsync(token);

            if (!token.IsCancellationRequested && ReferenceEquals(_activeCompletion, completion))
                Close(new Models.DialogResult<T>(result, value));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not complete dialog action {0} ({1}).", result, ex.GetType().Name);
        }
        finally
        {
            await completion.DisposeAsync();
            if (ReferenceEquals(_activeCompletion, completion))
                SetProperty(ref _activeCompletion, null, nameof(IsCompletingDialog));
        }
    }

    protected virtual async Task CancelAsync(CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
    }

    protected abstract Task<T?> ConfirmAsync(CancellationToken cancellationToken = default);

    protected virtual void Close(IDialogResult result)
    {
        try
        {
            DialogHost.Close(IdentifierName, result);
        }
        catch (InvalidOperationException)
        {
            // DialogHost already closed, ignore
        }
    }

    public virtual bool CanCloseDialog() => true;

    public virtual void OnDialogClosed()
    {
        if (_activeCompletion is not { } completion) return;

        completion.Cancel();
        if (ReferenceEquals(_activeCompletion, completion))
            SetProperty(ref _activeCompletion, null, nameof(IsCompletingDialog));
    }

    public virtual void OnDialogOpened(IDialogParameters parameters)
    {
    }

    protected void RaiseRequestClose(IDialogResult dialogResult)
    {
        RequestClose.Invoke(dialogResult);
    }

    public virtual string Title
    {
        get;
        protected set => SetProperty(ref field, value);
    } = string.Empty;

    public DialogCloseListener RequestClose { get; protected set; }

    private sealed class DialogCompletion : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _source = new();
        private Task? _cancellation;
        private bool _disposing;

        public CancellationToken Token => _source.Token;

        public void Cancel()
        {
            lock (_gate)
            {
                if (!_disposing) _cancellation ??= _source.CancelAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            Task? cancellation;
            lock (_gate)
            {
                _disposing = true;
                cancellation = _cancellation;
            }

            try
            {
                if (cancellation is not null) await cancellation.ConfigureAwait(false);
            }
            catch (AggregateException ex)
            {
                Trace.TraceWarning("Dialog cancellation callback failed ({0}).", ex.GetType().Name);
            }
            finally
            {
                _source.Dispose();
            }
        }
    }
}
