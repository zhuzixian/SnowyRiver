using System.Windows.Controls;
using Prism.Container.DryIoc;
using Prism.Ioc;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.WPF.Modules.Splash;
using SnowyRiver.WPF.Modules.Splash.ViewModels;

namespace SnowyRiver.Accounts.Tests;

public sealed class SplashDialogTests
{
    [Fact]
    public Task OpeningFailureReachesTheWaitingCaller()
        => RunWithRegionAsync(async (launcher, loader, token) =>
        {
            var error = new InvalidOperationException("Could not load the startup dialog.");
            loader.OpeningError = error;

            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
                () => launcher.OpenDialogAsync().WaitAsync(TimeSpan.FromSeconds(2), token));

            Assert.Same(error, thrown);
        });

    [Fact]
    public Task RejectedNavigationEndsTheWait()
        => RunWithRegionAsync(async (launcher, loader, token) =>
        {
            launcher.AllowNavigation = false;

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => launcher.OpenDialogAsync().WaitAsync(TimeSpan.FromSeconds(2), token));

            Assert.Null(loader.Dialog.Result);
        });

    [Fact]
    public Task MissingStartupRegionEndsTheWait()
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(async () =>
        {
            var launcher = new LauncherViewModel(new RegionManager());
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => launcher.OpenDialogAsync().WaitAsync(TimeSpan.FromSeconds(2), token));
        }, token);
    }

    [Fact]
    public Task TheFirstChoiceCompletesTheWaitingCaller()
        => RunWithRegionAsync(async (launcher, loader, token) =>
        {
            var choice = launcher.OpenDialogAsync();
            Assert.False(choice.IsCompleted);
            Assert.NotNull(loader.Dialog.Result);

            loader.Dialog.Command.Execute("Continue");
            loader.Dialog.Command.Execute("Cancel");

            Assert.Equal("Continue", await choice.WaitAsync(TimeSpan.FromSeconds(2), token));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SelectionWaitTracksWhetherTheDialogLeaves(bool allowDeparture)
        => RunWithRegionAsync(async (launcher, loader, token) =>
        {
            var selection = launcher.OpenDialogAsync();
            loader.Dialog.AllowDeparture = allowDeparture;
            var navigation = new TaskCompletionSource<NavigationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            launcher.RegionManager.RequestNavigate(RegionNames.SplashContentRegion, "Next",
                result => navigation.TrySetResult(result));
            Assert.Equal(allowDeparture, (await navigation.Task.WaitAsync(TimeSpan.FromSeconds(2), token)).Success);

            if (allowDeparture)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => selection.WaitAsync(TimeSpan.FromSeconds(2), token));
            }
            else
            {
                Assert.False(selection.IsCompleted);
                loader.Dialog.Command.Execute("Continue");
                Assert.Equal("Continue", await selection.WaitAsync(TimeSpan.FromSeconds(2), token));
            }
        });

    private static Task RunWithRegionAsync(Func<LauncherViewModel, DialogLoader, CancellationToken, Task> test)
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(async () =>
        {
            using var dryIoc = new DryIoc.Container(DryIocContainerExtension.DefaultRules);
            var container = new DryIocContainerExtension(dryIoc);
            container.Register<IRegionNavigationJournalEntry, RegionNavigationJournalEntry>();
            var manager = new RegionManager();
            var region = new SingleActiveRegion { Name = RegionNames.SplashContentRegion };
            manager.Regions.Add(region);
            var loader = new DialogLoader(manager);
            region.NavigationService = new RegionNavigationService(container, loader, new RegionNavigationJournal()) { Region = region };
            var launcher = new LauncherViewModel(manager);
            var page = new ContentControl { DataContext = launcher };
            region.Add(page);
            region.Activate(page);

            await test(launcher, loader, token);
        }, token);
    }

    private sealed class LauncherViewModel(IRegionManager manager) : SplashContentViewModel(manager)
    {
        public bool AllowNavigation { get; set; } = true;

        protected override string ViewName => "Startup";

        public Task<string> OpenDialogAsync() => ShowDialogAsync(ViewNames.DialogView);

        public override void ConfirmNavigationRequest(NavigationContext context, Action<bool> continuationCallback)
            => continuationCallback(AllowNavigation);
    }

    private sealed class DialogLoader(IRegionManager manager) : IRegionNavigationContentLoader
    {
        public TestDialogViewModel Dialog { get; } = new(manager);
        public Exception? OpeningError { get; set; }

        public object LoadContent(IRegion region, NavigationContext context)
        {
            if (OpeningError is not null) throw OpeningError;

            var view = new ContentControl();
            if (context.Uri.OriginalString == ViewNames.DialogView) view.DataContext = Dialog;
            region.Add(view);
            return view;
        }
    }

    private sealed class TestDialogViewModel(IRegionManager manager) : DialogViewModel(manager)
    {
        public bool AllowDeparture { get; set; } = true;

        public override void ConfirmNavigationRequest(NavigationContext context, Action<bool> continuationCallback)
            => continuationCallback(AllowDeparture);
    }
}
