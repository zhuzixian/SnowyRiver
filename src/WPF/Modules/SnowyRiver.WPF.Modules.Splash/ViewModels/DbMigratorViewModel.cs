using System;
using System.Diagnostics;
using System.Linq;
using System.Resources;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Prism.Commands;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Modules.Manager.ViewModels;

namespace SnowyRiver.WPF.Modules.Splash.ViewModels;
public class DbMigratorViewModel(IRegionManager regionManager) : SplashContentViewModel(regionManager)
{
    private static readonly ResourceManager Messages = new(
        "SnowyRiver.WPF.Modules.Splash.Properties.StartupMessages", typeof(DbMigratorViewModel).Assembly);

    private NavigationContext? _navigationContext;
    private NavigationContext? _preparedContext;
    private CancellationTokenSource? _startupAttempt;

    public bool CanRetry
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public string RetryLabel => Messages.GetString("Retry") ?? string.Empty;

    public DelegateCommand RetryCommand => field ??= new DelegateCommand(async () =>
    {
        if (CanRetry) await RunStartupAsync();
    }, () => CanRetry).ObservesProperty(() => CanRetry);

    public override async void OnNavigatedTo(NavigationContext navigationContext)
    {
        base.OnNavigatedTo(navigationContext);
        _navigationContext = navigationContext;
        RegionManager.RequestNavigate(RegionNames.DbMigratorViewProductInfosRegion, ViewNames.ProductInfoView);
        await RunStartupAsync();
    }

    public override void OnNavigatedFrom(NavigationContext navigationContext)
    {
        _navigationContext = null;
        CanRetry = false;
        _startupAttempt?.Cancel();
        base.OnNavigatedFrom(navigationContext);
    }

    private async Task RunStartupAsync()
    {
        if (_startupAttempt is not null) return;

        while (_navigationContext is { } context)
        {
            using var attempt = new CancellationTokenSource();
            _startupAttempt = attempt;
            CanRetry = false;
            IsProgressIndeterminate = true;
            try
            {
                var prepared = ReferenceEquals(_preparedContext, context) || await TryMigrateAsync(context, attempt.Token);
                if (prepared && ReferenceEquals(context, _navigationContext))
                {
                    _preparedContext = context;
                    await NavigateAfterMigrationAsync(context);
                }
            }
            finally
            {
                IsProgressIndeterminate = false;
                _startupAttempt = null;
            }

            if (ReferenceEquals(context, _navigationContext)) return;
            if (ReferenceEquals(context, _preparedContext)) _preparedContext = null;
        }
    }

    private async Task<bool> TryMigrateAsync(NavigationContext context, CancellationToken cancellationToken)
    {
        ProgressMessage = Messages.GetString("Migrating") ?? string.Empty;
        try
        {
            await MigrateAsync(cancellationToken);
            return !cancellationToken.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(context, _navigationContext))
            {
                Trace.TraceError("Database initialization failed ({0}).", ex.GetType().Name);
                ProgressMessage = Messages.GetString("MigrationFailed") ?? string.Empty;
                CanRetry = true;
            }
        }

        return false;
    }

    private async Task NavigateAfterMigrationAsync(NavigationContext context)
    {
        ProgressMessage = Messages.GetString("OpeningNextPage") ?? string.Empty;
        try
        {
            var view = NextView;
            var parameters = context.Parameters;
            if (IsRequestNavigateToLoginView)
            {
                var next = new Func<Task<NavigationResult>>(() => RequestNavigationAsync(NextView, context.Parameters));
                view = SnowyRiver.Accounts.Modules.Manager.ViewNames.LoginView;
                parameters = new NavigationParameters { { nameof(LoginViewModel.NextNavigationAsync), next } };
            }

            var result = await RequestNavigationAsync(view, parameters);
            if (!result.Success) ReportNavigationFailure(context, result.Exception);
        }
        catch (Exception ex)
        {
            ReportNavigationFailure(context, ex);
        }
    }

    private Task<NavigationResult> RequestNavigationAsync(string? view, INavigationParameters parameters)
    {
        var completed = new TaskCompletionSource<NavigationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        RegionManager.RequestNavigate(RegionNames.SplashContentRegion, view, result => completed.TrySetResult(result), parameters);
        return completed.Task;
    }

    private void ReportNavigationFailure(NavigationContext context, Exception? error)
    {
        // Prism can notify the current page of departure before loading a target that fails.
        if (_navigationContext is null && context.NavigationService?.Region is { } region && region.ActiveViews.Any(view =>
                ReferenceEquals(view, this) || view is FrameworkElement element && ReferenceEquals(element.DataContext, this)))
        {
            _navigationContext = context;
        }

        if (!ReferenceEquals(context, _navigationContext)) return;

        Trace.TraceWarning("Startup navigation failed ({0}).", error?.GetType().Name ?? "No exception");
        ProgressMessage = Messages.GetString("NavigationFailed") ?? string.Empty;
        CanRetry = true;
    }

    protected virtual string? NextView => ViewNames.InitializationView;

    protected override string ViewName => ViewNames.DbMigratorView;

    protected virtual async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
    }

    protected virtual bool IsRequestNavigateToLoginView => true;
}
