using Prism.Navigation.Regions;
using System;
using System.Diagnostics;
using System.Linq;
using System.Resources;
using System.Threading.Tasks;
using System.Windows;
using Prism.Commands;
using Prism.Navigation;

namespace SnowyRiver.WPF.Modules.Splash.ViewModels;
public class WelcomeViewModel(IRegionManager regionManager) : SplashContentViewModel(regionManager)
{
    private static readonly ResourceManager Messages = new(
        "SnowyRiver.WPF.Modules.Splash.Properties.StartupMessages", typeof(WelcomeViewModel).Assembly);

    private NavigationContext? _navigationContext;

    public bool CanRetry
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public string RetryLabel => Messages.GetString("Retry") ?? string.Empty;

    public DelegateCommand RetryCommand => field ??= new DelegateCommand(() =>
    {
        if (CanRetry && _navigationContext is { } context) _ = ContinueStartupAsync(context);
    }, () => CanRetry).ObservesProperty(() => CanRetry);

    public override void OnNavigatedTo(NavigationContext navigationContext)
    {
        base.OnNavigatedTo(navigationContext);
        _navigationContext = navigationContext;
        RegionManager.RequestNavigate(RegionNames.WelcomeContentRegion, ViewNames.ProductInfoView);
        _ = ContinueStartupAsync(navigationContext);
    }

    public override void OnNavigatedFrom(NavigationContext navigationContext)
    {
        _navigationContext = null;
        CanRetry = false;
        IsProgressIndeterminate = false;
        base.OnNavigatedFrom(navigationContext);
    }

    private async Task ContinueStartupAsync(NavigationContext context)
    {
        CanRetry = false;
        ProgressMessage = Messages.GetString("Starting") ?? string.Empty;
        IsProgressIndeterminate = true;
        bool succeeded;
        Exception? error = null;
        try
        {
            var view = NextView;
            if (string.IsNullOrWhiteSpace(view))
            {
                succeeded = await SplashViewModel.CompleteStartupAsync(context);
            }
            else
            {
                var navigation = RegionManager.Regions[RegionNames.SplashContentRegion].NavigationService;
                var completion = new TaskCompletionSource<NavigationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                navigation.RequestNavigate(new Uri(view, UriKind.Relative), result => completion.TrySetResult(result), context.Parameters);
                var result = await completion.Task;
                succeeded = result.Success;
                error = result.Exception;
            }
        }
        catch (Exception ex)
        {
            succeeded = false;
            error = ex;
        }

        if (!succeeded)
        {
            ReportFailure(context, error);
        }
        else if (ReferenceEquals(context, _navigationContext))
        {
            IsProgressIndeterminate = false;
        }
    }

    private void ReportFailure(NavigationContext context, Exception? error)
    {
        // Prism can notify the welcome page of departure before a failed target load.
        if (_navigationContext is null && context.NavigationService?.Region is { } region && region.ActiveViews.Any(view =>
                ReferenceEquals(view, this) || view is FrameworkElement element && ReferenceEquals(element.DataContext, this)))
        {
            _navigationContext = context;
        }

        if (!ReferenceEquals(context, _navigationContext)) return;
        Trace.TraceWarning("Could not continue startup from the welcome page ({0}).", error?.GetType().Name ?? "No exception");
        ProgressMessage = Messages.GetString("WelcomeNavigationFailed") ?? string.Empty;
        IsProgressIndeterminate = false;
        CanRetry = true;
    }

    protected virtual string? NextView => ViewNames.DbMigratorView;

    protected override string ViewName => ViewNames.WelcomeView;
}
