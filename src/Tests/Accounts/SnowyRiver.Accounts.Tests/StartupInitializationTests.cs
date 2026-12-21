using System.Resources;
using System.Windows.Controls;
using Prism.Container.DryIoc;
using Prism.Ioc;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Core;
using SnowyRiver.Accounts.Manager.ViewModels;
using SnowyRiver.Accounts.Modules.Manager.ViewModels;
using SnowyRiver.WPF.MaterialDesignInPrism.Service;
using SnowyRiver.WPF.Modules.Splash.ViewModels;
using SplashRegions = SnowyRiver.WPF.Modules.Splash.RegionNames;
using SplashViews = SnowyRiver.WPF.Modules.Splash.ViewNames;

namespace SnowyRiver.Accounts.Tests;

public sealed class StartupInitializationTests
{
    private static readonly ResourceManager Messages = new(
        "SnowyRiver.WPF.Modules.Splash.Properties.StartupMessages", typeof(InitializationViewModel).Assembly);
    private static readonly ResourceManager ShellMessages = new(
        "SnowyRiver.Accounts.Manager.Properties.Resources", typeof(MainWindowViewModel).Assembly);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MainViewFailureLeavesStartupAvailableForRetry(bool failAfterActivation)
        => WpfTestThread.RunAsync(() => VerifyMainViewRetryAsync(failAfterActivation), TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(SplashViews.SplashView)]
    [InlineData(SplashViews.WelcomeView)]
    public Task StartupEntryFailureCanBeRetriedWithoutRepeatingInitialization(string failedPage)
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(() => VerifyStartupEntryRetryAsync(failedPage, token), token);
    }

    [Fact]
    public Task InitializationFailureCanBeRetriedBeforeCompletingStartup()
        => WpfTestThread.RunAsync(VerifyInitializationRetry, TestContext.Current.CancellationToken);

    [Fact]
    public Task LeavingInitializationCancelsTheAttemptAndSkipsStartupCompletion()
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(() => VerifyCancellationAsync(token), token);
    }

    private static async Task VerifyMainViewRetryAsync(bool failAfterActivation)
    {
        using var dryIoc = new DryIoc.Container(DryIocContainerExtension.DefaultRules);
        var container = new DryIocContainerExtension(dryIoc);
        container.Register<IRegionNavigationJournalEntry, RegionNavigationJournalEntry>();

        var regionManager = new RegionManager();
        var authentication = new TestAuthenticationService();
        var shell = new MainWindowViewModel(new DialogHostService(container), regionManager, authentication);
        var signIn = shell.NavigationToLoginCommand;
        Assert.False(signIn.CanExecute());
        var initialization = new TestInitialization(regionManager, _ => Task.CompletedTask);
        var loader = new StartupLoader(regionManager, initialization, failAfterActivation);
        var root = RegisterRegion(AccountsRegionNames.AccountsManagerViewRegion, regionManager, container, loader);
        var content = RegisterRegion(SplashRegions.SplashContentRegion, regionManager, container, loader);

        shell.HandleLoadedCommand.Execute();

        Assert.Equal(Messages.GetString("MainViewFailed"), initialization.ProgressMessage);
        Assert.True(initialization.RetryCommand.CanExecute());
        Assert.False(initialization.IsProgressIndeterminate);
        Assert.Same(loader.StartupPage, Assert.Single(root.ActiveViews));
        Assert.Same(loader.InitializationPage, Assert.Single(content.ActiveViews));
        Assert.Equal(1, initialization.Attempts);
        Assert.False(shell.IsMainViewReady);
        Assert.False(signIn.CanExecute());

        var users = RegisterRegion(Modules.Manager.RegionNames.UsersManagerViewRegion, regionManager, container, loader);
        Assert.Empty(users.ActiveViews);

        initialization.RetryCommand.Execute();

        Assert.Same(loader.MainPage, Assert.Single(root.ActiveViews));
        Assert.Single(users.ActiveViews);
        Assert.Equal(2, loader.MainLoads);
        Assert.Equal(1, initialization.Attempts);
        Assert.False(initialization.RetryCommand.CanExecute());
        Assert.True(shell.IsMainViewReady);
        Assert.True(signIn.CanExecute());
        var main = Assert.IsType<TestMainViewModel>(loader.MainPage.DataContext);
        Assert.Same(authentication, main.Authentication);

        var canSignIn = new List<bool>();
        signIn.CanExecuteChanged += (_, _) => canSignIn.Add(signIn.CanExecute());
        await authentication.LoginAsync("test-user", "test-password");
        Assert.Equal("test-user", main.Authentication?.User?.Name);
        Assert.False(signIn.CanExecute());
        await authentication.LogoutAsync();
        Assert.Null(main.Authentication?.User);
        Assert.True(signIn.CanExecute());
        Assert.Equal(new[] { false, true }, canSignIn);
    }

    private static void VerifyInitializationRetry()
    {
        var regionManager = new RegionManager();
        var fail = true;
        var initialization = new TestInitialization(regionManager, _ => fail
            ? Task.FromException(new InvalidOperationException("Test initialization failure."))
            : Task.CompletedTask);
        var completions = 0;
        var context = new NavigationContext(null!, new Uri(SplashViews.InitializationView, UriKind.Relative));
        context.Parameters.Add(SplashViewModel.RequestClose, new Action(() => completions++));

        initialization.OnNavigatedTo(context);

        Assert.Equal(Messages.GetString("InitializationFailed"), initialization.ProgressMessage);
        Assert.True(initialization.RetryCommand.CanExecute());
        Assert.False(initialization.IsProgressIndeterminate);
        Assert.Equal(0, completions);

        fail = false;
        initialization.RetryCommand.Execute();

        Assert.Equal(2, initialization.Attempts);
        Assert.Equal(1, completions);
        Assert.False(initialization.RetryCommand.CanExecute());
    }

    private static async Task VerifyStartupEntryRetryAsync(string failedPage, CancellationToken token)
    {
        using var dryIoc = new DryIoc.Container(DryIocContainerExtension.DefaultRules);
        var container = new DryIocContainerExtension(dryIoc);
        container.Register<IRegionNavigationJournalEntry, RegionNavigationJournalEntry>();

        var manager = new RegionManager();
        var shell = new MainWindowViewModel(new DialogHostService(container), manager, new TestAuthenticationService());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialization = new TestInitialization(manager, _ => release.Task);
        var loader = new StartupLoader(manager, initialization, failAfterActivation: null) { FailNextPage = failedPage };
        var root = RegisterRegion(AccountsRegionNames.AccountsManagerViewRegion, manager, container, loader);
        RegisterRegion(SplashRegions.SplashContentRegion, manager, container, loader);
        shell.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(shell.IsMainViewReady) && shell.IsMainViewReady) finished.TrySetResult();
        };

        shell.HandleLoadedCommand.Execute();

        Assert.False(shell.IsOpeningStartup);
        Assert.False(shell.IsMainViewReady);
        Assert.True(shell.RetryStartupCommand.CanExecute());
        Assert.Equal(ShellMessages.GetString("StartupPageFailed"), shell.StartupMessage);
        Assert.Equal(0, initialization.Attempts);

        shell.RetryStartupCommand.Execute();
        try
        {
            Assert.Same(loader.StartupPage, Assert.Single(root.ActiveViews));
            Assert.False(shell.IsMainViewReady);
            Assert.False(shell.RetryStartupCommand.CanExecute());
            Assert.Empty(shell.StartupMessage);
            Assert.Equal(1, initialization.Attempts);

            shell.HandleLoadedCommand.Execute();
            Assert.Equal(2, loader.SplashLoads);
            Assert.Equal(failedPage == SplashViews.WelcomeView ? 2 : 1, loader.WelcomeLoads);
            Assert.Equal(1, initialization.Attempts);
        }
        finally
        {
            release.TrySetResult();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.Same(loader.MainPage, Assert.Single(root.ActiveViews));
    }

    private static async Task VerifyCancellationAsync(CancellationToken token)
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attemptToken = CancellationToken.None;
        var initialization = new TestInitialization(new RegionManager(), cancellationToken =>
        {
            attemptToken = cancellationToken;
            return finish.Task;
        });
        initialization.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(initialization.IsProgressIndeterminate) && !initialization.IsProgressIndeterminate)
                stopped.TrySetResult();
        };
        var completions = 0;
        var context = new NavigationContext(null!, new Uri(SplashViews.InitializationView, UriKind.Relative));
        context.Parameters.Add(SplashViewModel.RequestClose, new Action(() => completions++));

        initialization.OnNavigatedTo(context);
        initialization.OnNavigatedFrom(context);
        finish.SetResult();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.True(attemptToken.IsCancellationRequested);
        Assert.Equal(0, completions);
        Assert.False(initialization.RetryCommand.CanExecute());
    }

    private static SingleActiveRegion RegisterRegion(string name, IRegionManager manager, IContainerExtension container,
        IRegionNavigationContentLoader loader)
    {
        var region = new SingleActiveRegion { Name = name };
        manager.Regions.Add(region);
        region.NavigationService = new RegionNavigationService(container, loader, new RegionNavigationJournal()) { Region = region };
        return region;
    }

    private sealed class TestInitialization(IRegionManager manager, Func<CancellationToken, Task> initialize)
        : InitializationViewModel(manager)
    {
        public int Attempts { get; private set; }

        protected override Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            Attempts++;
            return initialize(cancellationToken);
        }
    }

    private sealed class TestWelcome(IRegionManager manager) : WelcomeViewModel(manager)
    {
        protected override string NextView => SplashViews.InitializationView;
    }

    private sealed class TestMainViewModel(IRegionManager manager, bool failFirstVisit) : MainViewModel(manager)
    {
        private bool _shouldFail = failFirstVisit;

        public override void OnNavigatedTo(NavigationContext context)
        {
            base.OnNavigatedTo(context);
            if (_shouldFail)
            {
                _shouldFail = false;
                throw new InvalidOperationException("Test navigation failure after activation.");
            }
        }
    }

    private sealed class StartupLoader(IRegionManager manager, InitializationViewModel initialization, bool? failAfterActivation)
        : IRegionNavigationContentLoader
    {
        public ContentControl StartupPage { get; } = new() { DataContext = new SplashViewModel(manager) };
        public ContentControl InitializationPage { get; } = new() { DataContext = initialization };
        public ContentControl MainPage { get; } = new() { DataContext = new TestMainViewModel(manager, failAfterActivation is true) };
        public string? FailNextPage { get; set; }
        public int SplashLoads { get; private set; }
        public int WelcomeLoads { get; private set; }
        public int MainLoads { get; private set; }

        public object LoadContent(IRegion region, NavigationContext context)
        {
            var view = context.Uri.OriginalString;
            if (view == SplashViews.SplashView) SplashLoads++;
            if (view == SplashViews.WelcomeView) WelcomeLoads++;
            if (view == FailNextPage)
            {
                FailNextPage = null;
                throw new InvalidOperationException("Test startup page load failure.");
            }

            var page = view switch
            {
                SplashViews.SplashView => StartupPage,
                SplashViews.WelcomeView => new ContentControl { DataContext = new TestWelcome(manager) },
                SplashViews.InitializationView => InitializationPage,
                Modules.Manager.ViewNames.MainView => LoadMainPage(),
                Modules.Manager.ViewNames.UsersManagerView => new ContentControl(),
                _ => throw new InvalidOperationException(context.Uri.OriginalString)
            };
            if (!region.Views.Contains(page)) region.Add(page);
            return page;
        }

        private ContentControl LoadMainPage()
        {
            MainLoads++;
            if (MainLoads == 1 && failAfterActivation is false)
                throw new InvalidOperationException("Test navigation failure while loading the main view.");
            return MainPage;
        }
    }
}
