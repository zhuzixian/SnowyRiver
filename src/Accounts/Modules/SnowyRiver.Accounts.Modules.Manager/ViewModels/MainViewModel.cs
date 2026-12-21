using Prism.Navigation;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.WPF.MaterialDesignInPrism.Mvvm;

namespace SnowyRiver.Accounts.Modules.Manager.ViewModels;

public class MainViewModel(IRegionManager regionManager) : RegionViewModelBase(regionManager)
{
    private IRegionCollection? _activeRegions;
    private Dictionary<string, IRegion>? _requestedManagers;

    public override void OnNavigatedTo(NavigationContext navigationContext)
    {
        StopWatchingRegions();
        base.OnNavigatedTo(navigationContext);
        Authentication = navigationContext.Parameters.TryGetValue<IAuthenticationService>(nameof(Authentication), out var authentication)
            ? authentication : null;
        if (navigationContext.Parameters.TryGetValue<bool>(nameof(TeamsEnable), out var teamsEnable))
        {
            TeamsEnable = teamsEnable;
        }
        if (navigationContext.Parameters.TryGetValue<bool>(nameof(PermissionsEnable), out var permissionsEnable))
        {
            PermissionsEnable = permissionsEnable;
        }

        _requestedManagers = new();
        var regions = RegionManager.Regions;
        _activeRegions = regions;
        regions.CollectionChanged += OnRegionsChanged;
        foreach (var region in regions.ToArray())
        {
            OpenManager(region);
        }
    }

    public override void OnNavigatedFrom(NavigationContext navigationContext)
    {
        StopWatchingRegions();
        base.OnNavigatedFrom(navigationContext);
    }

    private void StopWatchingRegions()
    {
        if (_activeRegions is not null)
        {
            _activeRegions.CollectionChanged -= OnRegionsChanged;
            _activeRegions = null;
        }
        _requestedManagers = null;
    }

    private void OnRegionsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        // A tab's content region can register only when its content becomes visible.
        if (args.NewItems is null) return;
        foreach (IRegion region in args.NewItems)
        {
            OpenManager(region);
        }
    }

    private void OpenManager(IRegion region)
    {
        var destination = region.Name switch
        {
            RegionNames.UsersManagerViewRegion => ViewNames.UsersManagerView,
            RegionNames.RolesManagerViewRegion => ViewNames.RolesManagerView,
            RegionNames.TeamsManagerViewRegion when TeamsEnable => ViewNames.TeamsManagerView,
            RegionNames.PermissionsManagerViewRegion when PermissionsEnable => ViewNames.PermissionsManagerView,
            _ => null
        };
        var requested = _requestedManagers;
        if (destination is null || requested is null || ReferenceEquals(requested.GetValueOrDefault(region.Name), region))
            return;

        var parameters = new NavigationParameters();
        if (destination == ViewNames.UsersManagerView) parameters.Add(nameof(TeamsEnable), TeamsEnable);

        requested[region.Name] = region;
        region.NavigationService.RequestNavigate(new Uri(destination, UriKind.Relative), result =>
        {
            if (result.Success) return;
            if (ReferenceEquals(requested.GetValueOrDefault(region.Name), region)) requested.Remove(region.Name);
            Trace.TraceWarning("Could not open {0} ({1}).", destination, result.Exception?.GetType().Name ?? "No exception");
        }, parameters);
    }

    public bool TeamsEnable
    {
        get;
        set => SetProperty(ref field, value);
    } = true;

    public bool PermissionsEnable
    {
        get;
        set => SetProperty(ref field, value);
    } = true;

    public IAuthenticationService? Authentication
    {
        get;
        private set => SetProperty(ref field, value);
    }
}
