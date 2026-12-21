using System.Windows.Controls;
using Prism.Container.DryIoc;
using Prism.Ioc;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Modules.Manager;
using SnowyRiver.Accounts.Modules.Manager.ViewModels;

namespace SnowyRiver.Accounts.Tests;

public sealed class MainNavigationTests
{
    [Fact]
    public Task ManagersOpenWhenTheirRegionsBecomeAvailable()
        => WpfTestThread.RunAsync(VerifyLateRegions, TestContext.Current.CancellationToken);

    [Fact]
    public Task OptionalManagersFollowTheEffectiveNavigationSettings()
        => WpfTestThread.RunAsync(VerifyFeatureOptions, TestContext.Current.CancellationToken);

    private static void VerifyLateRegions()
    {
        using var dryIoc = new DryIoc.Container(DryIocContainerExtension.DefaultRules);
        var container = new DryIocContainerExtension(dryIoc);
        container.Register<IRegionNavigationJournalEntry, RegionNavigationJournalEntry>();
        var manager = new RegionManager();
        var loader = new ManagerContentLoader();
        var users = CreateRegion(RegionNames.UsersManagerViewRegion, container, loader);
        manager.Regions.Add(users);

        var viewModel = new MainViewModel(manager);
        var context = new NavigationContext(users.NavigationService, new Uri(ViewNames.MainView, UriKind.Relative));
        viewModel.OnNavigatedTo(context);

        var teams = CreateRegion(RegionNames.TeamsManagerViewRegion, container, loader);
        var roles = CreateRegion(RegionNames.RolesManagerViewRegion, container, loader);
        var permissions = CreateRegion(RegionNames.PermissionsManagerViewRegion, container, loader);
        manager.Regions.Add(teams);
        manager.Regions.Add(roles);
        manager.Regions.Add(permissions);

        AssertManagerView(users, ViewNames.UsersManagerView);
        AssertManagerView(teams, ViewNames.TeamsManagerView);
        AssertManagerView(roles, ViewNames.RolesManagerView);
        AssertManagerView(permissions, ViewNames.PermissionsManagerView);
        Assert.True(loader.Requests[ViewNames.UsersManagerView].Parameters.GetValue<bool>(nameof(MainViewModel.TeamsEnable)));

        manager.Regions.Remove(RegionNames.TeamsManagerViewRegion);
        manager.Regions.Add(teams);
        Assert.Equal(1, loader.LoadCounts[ViewNames.TeamsManagerView]);

        viewModel.OnNavigatedFrom(context);
        manager.Regions.Remove(RegionNames.RolesManagerViewRegion);
        var replacement = CreateRegion(RegionNames.RolesManagerViewRegion, container, loader);
        manager.Regions.Add(replacement);
        Assert.Empty(replacement.ActiveViews);
        Assert.Equal(1, loader.LoadCounts[ViewNames.RolesManagerView]);
    }

    private static void VerifyFeatureOptions()
    {
        using var dryIoc = new DryIoc.Container(DryIocContainerExtension.DefaultRules);
        var container = new DryIocContainerExtension(dryIoc);
        container.Register<IRegionNavigationJournalEntry, RegionNavigationJournalEntry>();
        var manager = new RegionManager();
        var loader = new ManagerContentLoader();
        var users = CreateRegion(RegionNames.UsersManagerViewRegion, container, loader);
        var teams = CreateRegion(RegionNames.TeamsManagerViewRegion, container, loader);
        var permissions = CreateRegion(RegionNames.PermissionsManagerViewRegion, container, loader);
        manager.Regions.Add(users);
        manager.Regions.Add(teams);
        manager.Regions.Add(permissions);

        var viewModel = new MainViewModel(manager);
        var context = new NavigationContext(users.NavigationService, new Uri(ViewNames.MainView, UriKind.Relative));
        viewModel.OnNavigatedTo(context);
        Assert.True(viewModel.PermissionsEnable);
        AssertManagerView(permissions, ViewNames.PermissionsManagerView);

        viewModel.OnNavigatedFrom(context);
        var disabled = new NavigationContext(users.NavigationService, context.Uri);
        disabled.Parameters.Add(nameof(MainViewModel.TeamsEnable), false);
        disabled.Parameters.Add(nameof(MainViewModel.PermissionsEnable), false);
        viewModel.OnNavigatedTo(disabled);
        Assert.False(viewModel.TeamsEnable);
        Assert.False(viewModel.PermissionsEnable);
        Assert.False(loader.Requests[ViewNames.UsersManagerView].Parameters.GetValue<bool>(nameof(MainViewModel.TeamsEnable)));
        Assert.Equal(1, loader.LoadCounts[ViewNames.TeamsManagerView]);
        Assert.Equal(1, loader.LoadCounts[ViewNames.PermissionsManagerView]);
    }

    private static SingleActiveRegion CreateRegion(string name, IContainerExtension container, IRegionNavigationContentLoader loader)
    {
        var region = new SingleActiveRegion { Name = name };
        region.NavigationService = new RegionNavigationService(container, loader, new RegionNavigationJournal()) { Region = region };
        return region;
    }

    private static void AssertManagerView(IRegion region, string destination)
    {
        var view = Assert.IsType<ContentControl>(Assert.Single(region.ActiveViews));
        Assert.Equal(destination, view.Content);
    }

    private sealed class ManagerContentLoader : IRegionNavigationContentLoader
    {
        public Dictionary<string, NavigationContext> Requests { get; } = new();
        public Dictionary<string, int> LoadCounts { get; } = new();

        public object LoadContent(IRegion region, NavigationContext context)
        {
            var view = context.Uri.OriginalString;
            Requests[view] = context;
            LoadCounts[view] = LoadCounts.GetValueOrDefault(view) + 1;
            var existing = region.Views.SingleOrDefault();
            if (existing is not null) return existing;
            var content = new ContentControl { Content = view };
            region.Add(content);
            return content;
        }
    }
}
