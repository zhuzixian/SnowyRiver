using System;
using System.Diagnostics;
using System.Resources;
using System.Threading;
using System.Threading.Tasks;
using Prism.Commands;
using Prism.Navigation.Regions;

namespace SnowyRiver.WPF.Modules.Splash.ViewModels;

public class InitializationViewModel(IRegionManager regionManager) : SplashContentViewModel(regionManager)
{
    private static readonly ResourceManager Messages = new(
        "SnowyRiver.WPF.Modules.Splash.Properties.StartupMessages", typeof(InitializationViewModel).Assembly);

    private NavigationContext? _navigationContext;
    private CancellationTokenSource? _attempt;
    private bool _initialized;

    public bool CanRetry
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public string RetryLabel => Messages.GetString("Retry") ?? string.Empty;

    public DelegateCommand RetryCommand => field ??= new DelegateCommand(() =>
    {
        if (CanRetry) _ = RunInitializationAsync();
    }, () => CanRetry).ObservesProperty(() => CanRetry);

    public override void OnNavigatedTo(NavigationContext navigationContext)
    {
        base.OnNavigatedTo(navigationContext);
        _navigationContext = navigationContext;
        _initialized = false;
        RegionManager.RequestNavigate(RegionNames.InitializationViewProductInfosRegion, ViewNames.ProductInfoView);
        _ = RunInitializationAsync();
    }

    public override void OnNavigatedFrom(NavigationContext navigationContext)
    {
        _navigationContext = null;
        CanRetry = false;
        _attempt?.Cancel();
        base.OnNavigatedFrom(navigationContext);
    }

    private async Task RunInitializationAsync()
    {
        if (_attempt is not null) return;

        while (_navigationContext is { } context)
        {
            using var attempt = new CancellationTokenSource();
            _attempt = attempt;
            CanRetry = false;
            IsProgressIndeterminate = true;
            var failed = false;
            try
            {
                if (!_initialized)
                {
                    ProgressMessage = Messages.GetString("Initializing") ?? string.Empty;
                    await InitializeAsync(attempt.Token);
                    if (!ReferenceEquals(context, _navigationContext)) continue;
                    _initialized = true;
                }

                ProgressMessage = Messages.GetString("OpeningMainView") ?? string.Empty;
                failed = !await SplashViewModel.CompleteStartupAsync(context);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Application startup failed ({0}).", ex.GetType().Name);
                failed = true;
            }
            finally
            {
                IsProgressIndeterminate = false;
                _attempt = null;
            }

            if (!ReferenceEquals(context, _navigationContext)) continue;
            if (failed)
            {
                ProgressMessage = Messages.GetString(_initialized ? "MainViewFailed" : "InitializationFailed") ?? string.Empty;
                CanRetry = true;
            }

            return;
        }
    }

    protected override string ViewName => ViewNames.InitializationView;

    protected virtual Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
