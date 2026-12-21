using Prism.Commands;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.WPF.MaterialDesignInPrism.Mvvm;
using System.Threading.Tasks;
using System;
using System.ComponentModel;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Akavache;
using Prism.Dialogs;
using SnowyRiver.Accounts.Modules.Manager.Models;
using SnowyRiver.Accounts.Modules.Manager.Properties;
using SnowyRiver.Accounts.Modules.Manager.Services;
using SnowyRiver.Accounts.Services.Interfaces;

namespace SnowyRiver.Accounts.Modules.Manager.ViewModels;

public class LoginViewModel<TUser, TTeam, TRole, TPermission>(
    IAuthenticationService<TUser, TTeam, TRole, TPermission> authenticationService,
        IRegionManager regionManager) : RegionDialogViewModelBase<bool>(regionManager)
    where TTeam : Team<TUser, TRole, TTeam, TPermission>
    where TUser : User<TUser, TRole, TTeam, TPermission>
    where TRole : Role<TUser, TRole, TTeam, TPermission>
    where TPermission : Permission<TUser, TRole, TTeam, TPermission>
{
    private NavigationContext? _loginContext;
    private TUser? _continuationUser;
    private volatile Dispatcher? _continuationDispatcher;
    private CancellationTokenSource? _activeSignIn;
    private long _rememberedAccountReadVersion;
    private (Action? Next, Action? Cancel) _defaultActions = (null, static () => Environment.Exit(-1));
    private (Action? Next, Action? Cancel)? _entryActions;

    public override void OnNavigatedTo(NavigationContext navigationContext)
    {
        CancelActiveSignIn();
        _loginContext = navigationContext;
        SetContinuationUser(null);
        Message = string.Empty;
        _entryActions = (
            navigationContext.Parameters.TryGetValue<Action>(nameof(NextAction), out var nextAction)
                ? nextAction : _defaultActions.Next,
            navigationContext.Parameters.TryGetValue<Action>(nameof(CancelAction), out var cancelAction)
                ? cancelAction : _defaultActions.Cancel);
        NextNavigationAsync = navigationContext.Parameters.TryGetValue<Func<Task<NavigationResult>>>(nameof(NextNavigationAsync), out var nextNavigation)
            ? nextNavigation : null;

        base.OnNavigatedTo(navigationContext);
        _ = LoadRememberUserAsync();
    }

    public override void OnNavigatedFrom(NavigationContext navigationContext)
    {
        _rememberedAccountReadVersion++;
        _loginContext = null;

        // Prism also calls this when a verified sign-in is opening the next page.
        if (!HasPendingNavigation) CancelActiveSignIn();

        SetContinuationUser(null);
        base.OnNavigatedFrom(navigationContext);
    }

    public override void OnDialogOpened(IDialogParameters parameters)
    {
        CancelActiveSignIn();
        _loginContext = null;
        SetContinuationUser(null);
        NextNavigationAsync = null;
        Message = string.Empty;
        base.OnDialogOpened(parameters);
        _entryActions = (() => Close(new DialogResult(ButtonResult.OK)), null);
        _ = LoadRememberUserAsync();
    }

    public override void OnDialogClosed()
    {
        _rememberedAccountReadVersion++;
        CancelActiveSignIn();
        base.OnDialogClosed();
    }

    protected async Task LoadRememberUserAsync(CancellationToken cancellationToken = default)
    {
        var readVersion = ++_rememberedAccountReadVersion;
        var login = Login;
        var userNameEdited = false;
        var rememberMeEdited = false;
        login.PropertyChanged += TrackEdits;
        PropertyChanged += TrackEdits;
        try
        {
            var savedUserName = await RememberedAccountStore.LoadAsync(
                RememberedAccountCache, RememberMeCacheKey, EnableRememberMe, cancellationToken);

            // Cache migration can finish after the login view has changed.
            if (readVersion != _rememberedAccountReadVersion || cancellationToken.IsCancellationRequested) return;

            if (!userNameEdited && CanEditCredentials && string.IsNullOrWhiteSpace(login.UserName)
                && !string.IsNullOrWhiteSpace(savedUserName))
            {
                login.UserName = savedUserName;
                if (!rememberMeEdited && readVersion == _rememberedAccountReadVersion)
                    RememberMe = true;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not load the remembered user name ({0}).", ex.GetType().Name);
        }
        finally
        {
            login.PropertyChanged -= TrackEdits;
            PropertyChanged -= TrackEdits;
        }

        void TrackEdits(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(Login.UserName)) userNameEdited = true;
            if (args.PropertyName == nameof(RememberMe)) rememberMeEdited = true;
        }
    }

    public Action? NextAction
    {
        get => _entryActions is { } actions ? actions.Next : _defaultActions.Next;
        protected set
        {
            _defaultActions.Next = value;
            if (_entryActions is { } actions) _entryActions = (value, actions.Cancel);
        }
    }

    public Func<Task<NavigationResult>>? NextNavigationAsync { get; private set; }

    public Action? CancelAction
    {
        get => _entryActions is { } actions ? actions.Cancel : _defaultActions.Cancel;
        protected set
        {
            _defaultActions.Cancel = value;
            if (_entryActions is { } actions) _entryActions = (actions.Next, value);
        }
    }

    public override DelegateCommand ConfirmCommand => field ??= new DelegateCommand(() => _ = ConfirmAsync(),
            () => !IsLoggingIn && (HasPendingNavigation ||
                !string.IsNullOrWhiteSpace(Login.UserName) && !string.IsNullOrWhiteSpace(Login.Password)))
        .ObservesProperty(() => IsLoggingIn)
        .ObservesProperty(() => HasPendingNavigation)
        .ObservesProperty(() => Login.UserName)
        .ObservesProperty(() => Login.Password);

    public virtual bool EnableRememberMe { get; } = true;

    public bool HasPendingNavigation => _continuationUser is not null;

    public bool CanEditCredentials => !IsLoggingIn && !HasPendingNavigation;
    public override bool CanCancel => !IsLoggingIn;

    public bool IsLoggingIn
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                RaisePropertyChanged(nameof(CanEditCredentials));
                RaisePropertyChanged(nameof(CanCancel));
            }
        }
    }

    protected override async Task<bool> ConfirmAsync(CancellationToken cancellationToken = default)
    {
        if (IsLoggingIn)
            return false;

        using var signIn = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : new CancellationTokenSource();
        _activeSignIn = signIn;

        try
        {
            IsLoggingIn = true;
            if (!IsCurrentSignIn(signIn)) return false;

            Message = string.Empty;
            var context = _loginContext;
            var nextNavigation = NextNavigationAsync;
            if (HasPendingNavigation && context is not null && nextNavigation is not null)
            {
                return await ContinueAfterLoginAsync(context, nextNavigation, signIn);
            }

            ProgressMessage = Resources.ResourceManager.GetString("LoginVerifying") ?? string.Empty;
            var userName = Login.UserName;
            var (isLoginSucceed, loginFailedReason) = await LoginAsync(userName, Login.Password, signIn.Token);
            if (!IsCurrentSignIn(signIn) || !ReferenceEquals(context, _loginContext)) return false;

            if (!isLoginSucceed)
            {
                var messageKey = loginFailedReason switch
                {
                    LoginFailedReason.NotFoundUser => "LoginNotFoundUser",
                    LoginFailedReason.PasswordVerificationFailed => "LoginPasswordVerificationFailed",
                    LoginFailedReason.NoPermissions => "LoginNoPermissions",
                    _ => "LoginUnavailable"
                };
                Message = Resources.ResourceManager.GetString(messageKey) ?? string.Empty;
                return false;
            }
            var authenticatedUser = authenticationService.User;
            Login.Password = string.Empty;
            try
            {
                await RememberedAccountStore.SaveAsync(RememberedAccountCache, RememberMeCacheKey,
                    EnableRememberMe && RememberMe ? userName : null, signIn.Token);
            }
            catch (OperationCanceledException) when (signIn.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Could not save the remembered user name ({0}).", ex.GetType().Name);
            }

            if (!IsCurrentSignIn(signIn) || !ReferenceEquals(context, _loginContext)) return false;
            if (context is not null && nextNavigation is not null)
            {
                SetContinuationUser(authenticatedUser);
                return await ContinueAfterLoginAsync(context, nextNavigation, signIn);
            }

            NextAction?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            if (!IsCurrentSignIn(signIn)) return false;

            Trace.TraceWarning("Sign-in did not complete ({0}).", ex.GetType().Name);
            Message = Resources.ResourceManager.GetString("LoginUnavailable") ?? string.Empty;
            return false;
        }
        finally
        {
            if (ReferenceEquals(_activeSignIn, signIn))
            {
                _activeSignIn = null;
                ProgressMessage = string.Empty;
                IsLoggingIn = false;
            }
        }
    }

    private bool IsCurrentSignIn(CancellationTokenSource signIn)
        => ReferenceEquals(_activeSignIn, signIn) && !signIn.IsCancellationRequested;

    private void CancelActiveSignIn()
    {
        var signIn = _activeSignIn;
        if (signIn is null) return;

        _activeSignIn = null;
        try
        {
            signIn.Cancel();
        }
        catch (AggregateException ex)
        {
            Trace.TraceWarning("Sign-in cancellation callback failed ({0}).", ex.GetType().Name);
        }

        ProgressMessage = string.Empty;
        IsLoggingIn = false;
    }

    private async Task<bool> ContinueAfterLoginAsync(NavigationContext context, Func<Task<NavigationResult>> navigate,
        CancellationTokenSource signIn)
    {
        if (!IsCurrentSignIn(signIn)) return false;

        var user = _continuationUser;
        if (!IsSameAuthenticatedUser(user))
        {
            ReportChangedSession();
            return false;
        }

        try
        {
            ProgressMessage = Resources.ResourceManager.GetString("LoginOpeningNextPage") ?? string.Empty;
            var result = await navigate();
            if (!IsCurrentSignIn(signIn)) return false;

            if (result.Success)
            {
                if (!IsSameAuthenticatedUser(user))
                {
                    if (ReferenceEquals(context, _loginContext)) ReportChangedSession();
                    return false;
                }

                if (ReferenceEquals(context, _loginContext)) SetContinuationUser(null);
                return true;
            }

            Trace.TraceWarning("Login continuation failed ({0}).", result.Exception?.GetType().Name ?? "No exception");
        }
        catch (Exception ex)
        {
            if (!IsCurrentSignIn(signIn)) return false;

            Trace.TraceWarning("Login continuation failed ({0}).", ex.GetType().Name);
        }

        // Loading a failed destination can notify the login page that it is leaving first.
        if (_loginContext is null && context.NavigationService?.Region is { } region && region.ActiveViews.Any(view =>
                ReferenceEquals(view, this) || view is FrameworkElement element && ReferenceEquals(element.DataContext, this)))
        {
            _loginContext = context;
        }

        if (!ReferenceEquals(context, _loginContext)) return false;

        SetContinuationUser(IsSameAuthenticatedUser(user) ? user : null);
        if (IsSameAuthenticatedUser(_continuationUser))
            Message = Resources.ResourceManager.GetString("LoginNavigationFailed") ?? string.Empty;
        else
            ReportChangedSession();
        return false;
    }

    private bool IsSameAuthenticatedUser(TUser? user) => user is not null && authenticationService.IsAuthenticated &&
        ReferenceEquals(user, authenticationService.User);

    private void SetContinuationUser(TUser? user)
    {
        if (ReferenceEquals(_continuationUser, user)) return;

        _continuationUser = user;
        if (user is null)
        {
            _continuationDispatcher = null;
            PropertyChangedEventManager.RemoveHandler(authenticationService, OnAuthenticationChanged, string.Empty);
        }
        else if (_continuationDispatcher is null)
        {
            _continuationDispatcher = Dispatcher.CurrentDispatcher;
            PropertyChangedEventManager.AddHandler(authenticationService, OnAuthenticationChanged, string.Empty);
        }

        RaisePropertyChanged(nameof(HasPendingNavigation));
        RaisePropertyChanged(nameof(CanEditCredentials));
    }

    private void OnAuthenticationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (null or "" or nameof(authenticationService.User) or nameof(authenticationService.IsAuthenticated)))
            return;

        var dispatcher = _continuationDispatcher;
        if (dispatcher is null) return;

        if (dispatcher.CheckAccess())
            InvalidateContinuation();
        else
            _ = dispatcher.InvokeAsync(InvalidateContinuation);
    }

    private void InvalidateContinuation()
    {
        if (HasPendingNavigation && !IsSameAuthenticatedUser(_continuationUser)) ReportChangedSession();
    }

    private void ReportChangedSession()
    {
        SetContinuationUser(null);
        Message = Resources.ResourceManager.GetString("LoginSessionChanged") ?? string.Empty;
    }

    protected virtual async Task<(bool, LoginFailedReason)> LoginAsync(string username, string password,
        CancellationToken cancellationToken = default)
    {
        return await authenticationService.LoginAsync(username, password, cancellationToken);
    }


    protected override async Task CancelAsync(CancellationToken cancellationToken = default)
    {
        CancelAction?.Invoke();
        await Task.CompletedTask;
    }

    public Login Login => field ??= new Login();

    public bool RememberMe
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string Message
    {
        get;
        set => SetProperty(ref field, value);
    } = string.Empty;

    public string ProgressMessage
    {
        get;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    protected virtual IBlobCache RememberedAccountCache => CacheDatabase.LocalMachine;
    protected virtual string RememberMeCacheKey => "Accounts.RememberMe";
}
