using System.Resources;
using System.Windows.Controls;
using Prism.Container.DryIoc;
using Prism.Ioc;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.WPF.Modules.Splash.ViewModels;
using SplashRegions = SnowyRiver.WPF.Modules.Splash.RegionNames;
using SplashViews = SnowyRiver.WPF.Modules.Splash.ViewNames;

namespace SnowyRiver.Accounts.Tests;

public sealed class WelcomeNavigationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WelcomePageCanRetryTheTransitionToDatabaseMigration(bool cancelFirstNavigation)
        => WpfTestThread.RunAsync(() => VerifyRetry(cancelFirstNavigation), TestContext.Current.CancellationToken);

    private static void VerifyRetry(bool cancelFirstNavigation)
    {
        using var dryIoc = new DryIoc.Container(DryIocContainerExtension.DefaultRules);
        var container = new DryIocContainerExtension(dryIoc);
        container.Register<IRegionNavigationJournalEntry, RegionNavigationJournalEntry>();

        var manager = new RegionManager();
        var region = new SingleActiveRegion { Name = SplashRegions.SplashContentRegion };
        manager.Regions.Add(region);
        var viewModel = new TestWelcome(manager, cancelFirstNavigation);
        var welcome = new ContentControl { DataContext = viewModel };
        var loader = new StartupContentLoader(welcome, failFirstLoad: !cancelFirstNavigation);
        var navigation = new RegionNavigationService(container, loader, new RegionNavigationJournal()) { Region = region };
        region.NavigationService = navigation;

        Action onCompleted = () => throw new InvalidOperationException("Startup has not completed at the welcome page.");
        var parameters = new NavigationParameters { { SplashViewModel.RequestClose, onCompleted } };
        NavigationResult? entered = null;
        navigation.RequestNavigate(new Uri(SplashViews.WelcomeView, UriKind.Relative), result => entered = result, parameters);

        Assert.True(entered?.Success, entered?.Exception?.ToString());
        Assert.Same(welcome, Assert.Single(region.ActiveViews));
        Assert.Equal(1, viewModel.MigrationRequests);
        var messages = new ResourceManager("SnowyRiver.WPF.Modules.Splash.Properties.StartupMessages", typeof(WelcomeViewModel).Assembly);
        Assert.Equal(messages.GetString("WelcomeNavigationFailed"), viewModel.ProgressMessage);
        Assert.False(viewModel.IsProgressIndeterminate);
        Assert.True(viewModel.RetryCommand.CanExecute());

        viewModel.RetryCommand.Execute();

        Assert.Equal(2, viewModel.MigrationRequests);
        Assert.Same(loader.MigrationPage, Assert.Single(region.ActiveViews));
        Assert.False(viewModel.RetryCommand.CanExecute());
        var destination = Assert.IsType<NavigationContext>(loader.MigrationContext);
        Assert.Same(onCompleted, destination.Parameters.GetValue<Action>(SplashViewModel.RequestClose));
    }

    private sealed class TestWelcome(IRegionManager manager, bool cancelFirstNavigation) : WelcomeViewModel(manager)
    {
        public int MigrationRequests { get; private set; }

        public override void ConfirmNavigationRequest(NavigationContext context, Action<bool> continuationCallback)
        {
            if (context.Uri.OriginalString == SplashViews.DbMigratorView)
            {
                MigrationRequests++;
                if (cancelFirstNavigation && MigrationRequests == 1)
                {
                    continuationCallback(false);
                    return;
                }
            }

            base.ConfirmNavigationRequest(context, continuationCallback);
        }
    }

    private sealed class StartupContentLoader(ContentControl welcome, bool failFirstLoad) : IRegionNavigationContentLoader
    {
        public object MigrationPage { get; } = new();
        public NavigationContext? MigrationContext { get; private set; }

        public object LoadContent(IRegion region, NavigationContext context)
        {
            if (context.Uri.OriginalString == SplashViews.WelcomeView)
            {
                region.Add(welcome);
                return welcome;
            }

            Assert.Equal(SplashViews.DbMigratorView, context.Uri.OriginalString);
            var firstLoad = MigrationContext is null;
            MigrationContext = context;
            if (firstLoad && failFirstLoad) throw new InvalidOperationException("Test database migration page load failure.");

            region.Add(MigrationPage);
            return MigrationPage;
        }
    }
}
