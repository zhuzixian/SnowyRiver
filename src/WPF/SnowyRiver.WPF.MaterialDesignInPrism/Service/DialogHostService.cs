using MaterialDesignThemes.Wpf;
using SnowyRiver.Notices;
using SnowyRiver.WPF.MaterialDesignInPrism.Common;
using SnowyRiver.WPF.MaterialDesignInPrism.Core.Dialogs;
using SnowyRiver.WPF.MaterialDesignInPrism.ViewModels;
using SnowyRiver.WPF.MaterialDesignInPrism.Views;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows;

namespace SnowyRiver.WPF.MaterialDesignInPrism.Service;
/// <summary>
/// 对话主机服务
/// </summary>
public class DialogHostService(IContainerExtension containerExtension)
    : DialogService(containerExtension), IDialogHostService
{
    private readonly IContainerExtension _containerExtension = containerExtension;
    private readonly ConcurrentDictionary<object, Notify> _notifications = new();

    public Task<IDialogResult?> ShowDialogAsync(
        string name, object dialogIdentifier, IDialogParameters? parameters = null)
        => ShowDialogAsync(name, dialogIdentifier, parameters, notification: null);

    private async Task<IDialogResult?> ShowDialogAsync(
        string name, object dialogIdentifier, IDialogParameters? parameters, Notify? notification)
    {
        parameters ??= new DialogParameters();

        var content = _containerExtension.Resolve<object>(name);
        if (content is not FrameworkElement dialogContent)
            throw new NullReferenceException("A dialog's content must be a FrameworkElement");

        if (dialogContent is { DataContext: null } && ViewModelLocator.GetAutoWireViewModel(dialogContent) is null)
            ViewModelLocator.SetAutoWireViewModel(dialogContent, true);

        if (dialogContent.DataContext is not IDialogHostAware viewModel)
            throw new NullReferenceException("A dialog's ViewModel must implement the IDialogAware interface");

        viewModel.IdentifierName = dialogIdentifier;

        ExceptionDispatchInfo? initializationError = null;
        var result = await DialogHost.Show(dialogContent, viewModel.IdentifierName, DialogOpenedEventHandler);
        initializationError?.Throw();
        if (result is IDialogResult dialogResult)
        {
            return dialogResult;
        }

        if (result != null)
        {
            return new DialogResult
            {
                Parameters = new DialogParameters
                {
                    { nameof(DialogResult), result }
                }
            };
        }

        return new DialogResult();

        void DialogOpenedEventHandler(object sender, DialogOpenedEventArgs eventArgs)
        {
            var session = eventArgs.Session;
            if (session.IsEnded)
            {
                OnSessionClosed();
                return;
            }

            var host = (DialogHost)sender;
            // An earlier Show can clear the host's Show callbacks after this session opens.
            host.AddHandler(DialogHost.DialogClosedEvent, new DialogClosedEventHandler(SessionClosedEventHandler),
                handledEventsToo: true);

            if (notification is not null)
                _notifications[dialogIdentifier] = notification;

            var sessionContent = session.Content;
            try
            {
                session.UpdateContent(new ProgressDialog());
                viewModel.OnDialogOpened(parameters);
            }
            catch (Exception ex)
            {
                if (!session.IsEnded) session.Close();
                if (!session.IsEnded) throw; // A closing handler kept the session open.

                // Let the host finish its close lifecycle before reporting the original error.
                initializationError = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                if (!session.IsEnded) session.UpdateContent(sessionContent);
            }

            void SessionClosedEventHandler(object source, DialogClosedEventArgs args)
            {
                if (!ReferenceEquals(args.Session, session)) return;

                host.DialogClosed -= SessionClosedEventHandler;
                OnSessionClosed();
            }
        }

        void OnSessionClosed()
        {
            if (notification is not null)
                _notifications.TryRemove(new KeyValuePair<object, Notify>(dialogIdentifier, notification));

            if (viewModel is not IDialogAware aware) return;

            try
            {
                aware.OnDialogClosed();
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Dialog closed callback failed ({0}).", ex.GetType().Name);
            }
        }
    }

    public virtual void Close(object? dialogIdentifier = null, object? parameter = null)
    {
        if (DialogHost.IsDialogOpen(dialogIdentifier))
        {
            DialogHost.Close(dialogIdentifier, parameter);
        }
    }

    public bool IsOpen(object dialogIdentifier)
    {
        return DialogHost.IsDialogOpen(dialogIdentifier);
    }


    public virtual async Task<string?> ShowAsync(string view, string title,
        string message, string[] buttons,
        object dialogIdentifier)
    {
        ArgumentNullException.ThrowIfNull(dialogIdentifier);
        var dialogResult = await ShowDialogAsync(view,
            dialogIdentifier,
            new DialogParameters
            {
                { nameof(DialogViewModel.Title), title },
                { nameof(DialogViewModel.Message), message },
                { nameof(DialogViewModel.Buttons), buttons }
            },
            new Notify(title, message, buttons));
        if (dialogResult != null && dialogResult.Parameters.TryGetValue<string>(nameof(DialogResult), out var result))
        {
            return result;
        }

        return null;
    }

    public Task<string?> ShowAsync(string title, string message, string[] buttons)
    {
        return ShowAsync(title, message, buttons, INotifier.DefaultIdentifier);
    }

    public Task<string?> ShowAsync(string title, string message, string[] buttons,
        object dialogIdentifier)
    {
        return ShowAsync(nameof(DialogView), title, message, buttons, dialogIdentifier);
    }

    public Task<(string Title, string Message, string[] Options)?> GetAsync()
    {
        return GetAsync(INotifier.DefaultIdentifier);
    }

    public async Task<(string Title, string Message, string[] Options)?> GetAsync(object identifier)
    {
        if (_notifications.TryGetValue(identifier, out var notify))
        {
            return await Task.FromResult((notify.Title, notify.Message, notify.Options));
        }

        return null;
    }


    public class Notify(string title, string message, string[] options)
    {
        public string Title => title;
        public string Message => message;
        public string[] Options => options;
    }
}
