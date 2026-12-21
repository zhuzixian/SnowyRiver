using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Prism.Commands;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Core;
using SnowyRiver.Accounts.Manager.Properties;
using SnowyRiver.Accounts.Modules.Manager.ViewModels;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.WPF.MaterialDesignInPrism.Core.Dialogs;
using SnowyRiver.WPF.MaterialDesignInPrism.Mvvm;
using SnowyRiver.WPF.Modules.Splash.ViewModels;

namespace SnowyRiver.Accounts.Manager.ViewModels;
public class MainWindowViewModel(
    IDialogHostService dialog,
    IRegionManager regionManager,
    IAuthenticationService authentication) : RegionViewModelBase(regionManager)
{
    public IAuthenticationService Authentication { get; } = authentication;

    public bool IsMainViewReady
    {
        get;
        private set => SetProperty(ref field, value);
    }

    private bool _welcomeOpened;

    public string StartupMessage
    {
        get;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    public bool IsOpeningStartup
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool CanRetryStartup
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public DelegateCommand HandleLoadedCommand
        => field ??= new DelegateCommand(() => _ = OpenStartupAsync());

    public DelegateCommand RetryStartupCommand
        => field ??= new DelegateCommand(() =>
        {
            if (CanRetryStartup) _ = OpenStartupAsync();
        }, () => CanRetryStartup && !IsOpeningStartup)
            .ObservesProperty(() => CanRetryStartup)
            .ObservesProperty(() => IsOpeningStartup);

    private async Task OpenStartupAsync()
    {
        if (_welcomeOpened || IsMainViewReady || IsOpeningStartup) return;

        IsOpeningStartup = true;
        CanRetryStartup = false;
        StartupMessage = Resources.ResourceManager.GetString("OpeningStartupPage") ?? string.Empty;
        try
        {
            var welcome = new TaskCompletionSource<NavigationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var parameters = new NavigationParameters
            {
                { SplashViewModel.OnInitializedAsync, new Func<Task<NavigationResult>>(NavigateToMainViewAsync) },
                { SplashViewModel.OnWelcomeNavigationCompleted, new Action<NavigationResult>(result => welcome.TrySetResult(result)) }
            };
            var splash = new TaskCompletionSource<NavigationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            RegionManager.RequestNavigate(AccountsRegionNames.AccountsManagerViewRegion,
                WPF.Modules.Splash.ViewNames.SplashView, result => splash.TrySetResult(result), parameters);

            var splashResult = await splash.Task;
            var opening = splashResult.Success ? await welcome.Task : splashResult;
            if (opening.Success)
            {
                _welcomeOpened = true;
                StartupMessage = string.Empty;
            }
            else
            {
                ReportStartupPageFailure(opening.Exception);
            }
        }
        catch (Exception ex)
        {
            ReportStartupPageFailure(ex);
        }
        finally
        {
            IsOpeningStartup = false;
        }
    }

    private void ReportStartupPageFailure(Exception error)
    {
        Trace.TraceWarning("Could not open the startup page ({0}).", error?.GetType().Name ?? "No exception");
        StartupMessage = Resources.ResourceManager.GetString("StartupPageFailed") ?? string.Empty;
        CanRetryStartup = true;
    }

    private async Task<NavigationResult> NavigateToMainViewAsync()
    {
        var region = RegionManager.Regions[AccountsRegionNames.AccountsManagerViewRegion];
        var startupView = region.ActiveViews.OfType<FrameworkElement>()
            .FirstOrDefault(view => view.DataContext is SplashViewModel)
            ?? throw new InvalidOperationException("The startup view is no longer active.");
        var parameters = new NavigationParameters
        {
            { nameof(MainViewModel.TeamsEnable), true },
            { nameof(MainViewModel.PermissionsEnable), true },
            { nameof(MainViewModel.Authentication), Authentication }
        };
        var completion = new TaskCompletionSource<NavigationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        region.NavigationService.RequestNavigate(new Uri(Modules.Manager.ViewNames.MainView, UriKind.Relative),
            result => completion.TrySetResult(result), parameters);
        var navigation = await completion.Task;
        if (navigation.Success)
        {
            ShowMainWindowChrome();
            IsMainViewReady = true;
            return navigation;
        }

        var failedMain = region.ActiveViews.OfType<FrameworkElement>()
            .Select(view => view.DataContext).OfType<MainViewModel>().FirstOrDefault();
        if (failedMain is not null && region.Views.Contains(startupView))
        {
            try
            {
                // Reactivating a view directly does not notify the previous view of departure.
                var rollback = new NavigationContext(region.NavigationService,
                    new Uri(WPF.Modules.Splash.ViewNames.SplashView, UriKind.Relative));
                failedMain.OnNavigatedFrom(rollback);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Could not clean up the failed main view ({0}).", ex.GetType().Name);
            }
            finally
            {
                region.Activate(startupView);
            }
        }
        return navigation;
    }

    private static void ShowMainWindowChrome()
    {
        if (Application.Current?.MainWindow is { } mainWindow)
        {
            if (mainWindow is MahApps.Metro.Controls.MetroWindow metroWindow)
            {
                metroWindow.ShowTitleBar = true;
                metroWindow.ShowMinButton = true;
                metroWindow.ShowMaxRestoreButton = true;
                metroWindow.ShowCloseButton = true;
            }

            mainWindow.WindowStyle = WindowStyle.SingleBorderWindow;
            mainWindow.ResizeMode = ResizeMode.CanResize;
            mainWindow.WindowState = WindowState.Maximized;
        }
    }

    public DelegateCommand NavigationToLoginCommand
        => field ??= new DelegateCommand(() => _ = LoginAsync(), CanOpenLoginDialog)
            .ObservesProperty(() => IsMainViewReady)
            .ObservesProperty(() => Authentication.IsAuthenticated)
            .ObservesProperty(() => IsLoginDialogOpen);

    public bool IsLoginDialogOpen
    {
        get;
        private set => SetProperty(ref field, value);
    }

    private bool CanOpenLoginDialog() => IsMainViewReady && !Authentication.IsAuthenticated && !IsLoginDialogOpen;

    private async Task LoginAsync()
    {
        if (!CanOpenLoginDialog()) return;

        IsLoginDialogOpen = true;
        try
        {
            await dialog.ShowDialogAsync(Modules.Manager.ViewNames.LoginView, "Root");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not open the sign-in dialog ({0}).", ex.GetType().Name);
            MessageBox.Show(Resources.ResourceManager.GetString("LoginOpenFailed") ?? string.Empty,
                Resources.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoginDialogOpen = false;
        }
    }
}
