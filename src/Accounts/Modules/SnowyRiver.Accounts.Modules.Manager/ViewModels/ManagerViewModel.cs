using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EntityFrameworkCore.QueryBuilder.Interfaces;
using EntityFrameworkCore.Repository.Interfaces;
using Mapster;
using MapsterMapper;
using Microsoft.EntityFrameworkCore;
using Prism.Commands;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Modules.Manager.Properties;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.Domain.Entities;
using SnowyRiver.Domain.Shared.Extensions;
using SnowyRiver.EF.DataAccess.Abstractions;
using SnowyRiver.WPF.MaterialDesignInPrism.Core.Dialogs;
using SnowyRiver.WPF.MaterialDesignInPrism.Mvvm;

namespace SnowyRiver.Accounts.Modules.Manager.ViewModels;
public abstract class ManagerViewModel<TModel, TEntity,
    TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity> : RegionViewModelBase
    where TTeamEntity : Domain.Entities.Team<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TUserEntity : Domain.Entities.User<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TRoleEntity : Domain.Entities.Role<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TPermissionEntity : Domain.Entities.Permission<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TEntity: NamedAuditedEntity<Guid, TUserEntity, TTeamEntity>
    where TModel : EntityModel, new()
{
    private readonly IUnitOfWorkFactory _unitOfWorkFactory;
    private readonly IMapper _mapper;
    private CancellationTokenSource? _refreshCancellation;
    private bool _refreshRequested;

    // Existing derived view models pass the dialog service through this constructor.
    protected ManagerViewModel(IUnitOfWorkFactory unitOfWorkFactory, IMapper mapper, IDialogHostService dialog,
        IRegionManager regionManager) : base(regionManager)
    {
        _unitOfWorkFactory = unitOfWorkFactory;
        _mapper = mapper;
    }

    public override async void OnNavigatedTo(NavigationContext navigationContext)
    {
        base.OnNavigatedTo(navigationContext);
        if (IsBusy)
        {
            _refreshRequested = true;
            CancelRefresh();
            return;
        }

        await RefreshAsync();
    }

    public override void OnNavigatedFrom(NavigationContext navigationContext)
    {
        _refreshRequested = false;
        CancelRefresh();
        base.OnNavigatedFrom(navigationContext);
    }

    private void CancelRefresh()
    {
        try
        {
            _refreshCancellation?.Cancel();
        }
        catch (AggregateException ex)
        {
            Trace.TraceWarning("Account list cancellation callback failed ({0}).", ex.GetType().Name);
        }
    }

    public DelegateCommand UpdateCommand =>
        field ??= new DelegateCommand(async () => await UpdateAsync(),
            () => !IsBusy && SelectedModel is not null)
            .ObservesProperty(() => IsBusy)
            .ObservesProperty(() => SelectedModel);

    private Task UpdateAsync() => SelectedModel is { } selected
        ? OpenEditorAsync(() => _mapper.From(selected)
            .ForkConfig(ConfigureEditCopy, key1: $"{nameof(ConfigureEditCopy)}:{GetType().AssemblyQualifiedName}")
            .AdaptToType<TModel>())
        : Task.CompletedTask;

    protected virtual void ConfigureEditCopy(TypeAdapterConfig config)
    {
        config.Default.ShallowCopyForSameType(false).PreserveReference(true);
    }

    public DelegateCommand CreateCommand
        => field ??= new DelegateCommand(async () => await CreateAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);

    private Task CreateAsync() => OpenEditorAsync(() => new TModel());

    private Task OpenEditorAsync(Func<TModel> createModel) => RunListOperationAsync(async () =>
    {
        try
        {
            await NavigateToPermissionEditorViewAsync(createModel());
        }
        catch (Exception ex)
        {
            ShowListError("ManagerEditFailed", ex);
        }
    });

    protected virtual Task NavigateToPermissionEditorViewAsync(TModel model)
        => RequestEditorNavigationAsync(new NavigationParameters { { "Model", model } });

    protected async Task RequestEditorNavigationAsync(INavigationParameters parameters)
    {
        var completed = new TaskCompletionSource<NavigationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        RegionManager.RequestNavigate(ManagerViewRegion, EditorView, result => completed.TrySetResult(result), parameters);

        var result = await completed.Task;
        if (!result.Success) ShowListError("ManagerEditFailed", result.Exception);
    }

    public DelegateCommand RefreshCommand =>
        field ??= new DelegateCommand(async () => await RefreshAsync(), () => !IsBusy)
            .ObservesProperty(() => IsBusy);

    private Task RefreshAsync() => RunListOperationAsync(RefreshModelsAsync);

    private async Task RefreshModelsAsync()
    {
        _refreshRequested = false;
        using var refresh = new CancellationTokenSource();
        var cancellationToken = refresh.Token;
        _refreshCancellation = refresh;
        try
        {
            IsRefreshing = true;
            cancellationToken.ThrowIfCancellationRequested();

            ObservableCollection<TModel> models;
            using (var unitOfWork = _unitOfWorkFactory.Create())
            {
                models = await ReadModelsAsync(unitOfWork.Repository<TEntity>());
            }

            if (!IsCurrentRefresh(cancellationToken)) return;

            models.FillSortId();
            var selectedId = SelectedModel?.Id;
            Models = models;
            SelectedModel = models.FirstOrDefault(model => model.Id == selectedId);
            ListMessage = string.Empty;
            HasLoadedList = true;
        }
        catch (Exception ex)
        {
            if (IsCurrentRefresh(cancellationToken)) ShowListError("ManagerRefreshFailed", ex);
        }
        finally
        {
            _refreshCancellation = null;
        }
    }

    private bool IsCurrentRefresh(CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested && !_refreshRequested;

    protected CancellationToken RefreshCancellationToken
        => _refreshCancellation?.Token ?? CancellationToken.None;

    protected virtual async Task<ObservableCollection<TModel>> ReadModelsAsync(IRepository<TEntity> repository)
    {
        var cancellationToken = RefreshCancellationToken;
        var query = await GetQueryAsync(repository);
        cancellationToken.ThrowIfCancellationRequested();
        // The repository wrapper can stay pending after cancellation.
        IList<TEntity> result = await repository.ToQueryable(query).ToListAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return await _mapper.From(result).AdaptToTypeAsync<ObservableCollection<TModel>>();
    }

    protected virtual Task<IMultipleResultQuery<TEntity>> GetQueryAsync(IRepository<TEntity> repository)
    {
        var query = repository.MultipleResultQuery()
            .OrderByDescending(x => x.CreationTime);
        return Task.FromResult(query);
    }

    public DelegateCommand DeleteCommand =>
        field ??= new DelegateCommand(async () => await DeleteAsync(),
            () => !IsBusy && SelectedModel is not null)
            .ObservesProperty(() => IsBusy)
            .ObservesProperty(() => SelectedModel);

    private Task DeleteAsync()
    {
        var selectedId = SelectedModel?.Id;
        return selectedId is Guid id ? RunListOperationAsync(() => DeleteAndRefreshAsync(id)) : Task.CompletedTask;
    }

    private async Task DeleteAndRefreshAsync(Guid id)
    {
        var deleted = false;
        try
        {
            using var unitOfWork = _unitOfWorkFactory.Create();
            var repository = unitOfWork.Repository<TEntity>();
            await repository.RemoveAsync(x => x.Id == id);
            deleted = true;
        }
        catch (Exception ex)
        {
            if (!deleted)
            {
                ShowListError("ManagerDeleteFailed", ex);
                return;
            }

            Trace.TraceWarning("Account list cleanup after deleting failed ({0}).", ex.GetType().Name);
        }

        if (SelectedModel?.Id == id) SelectedModel = null;
        if (Models.FirstOrDefault(model => model.Id == id) is { } removed)
        {
            Models.Remove(removed);
            Models.FillSortId();
        }

        await RefreshModelsAsync();
    }

    private async Task RunListOperationAsync(Func<Task> operation)
    {
        if (IsBusy) return;

        IsBusy = true;
        ListMessage = string.Empty;
        try
        {
            await operation();
            while (_refreshRequested)
            {
                await RefreshModelsAsync();
            }
        }
        finally
        {
            IsRefreshing = false;
            IsBusy = false;
        }
    }

    private void ShowListError(string resource, Exception? error)
    {
        Trace.TraceWarning("Account list operation {0} failed ({1}).", resource, error?.GetType().Name ?? "No exception");
        ListMessage = Resources.ResourceManager.GetString(resource) ?? string.Empty;
    }

    protected abstract string EditorView { get; }
    protected abstract string ManagerViewRegion { get; }

    public bool IsBusy
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsRefreshing
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool HasLoadedList
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public string ListLoadingMessage => Resources.ResourceManager.GetString("ManagerListLoading") ?? string.Empty;
    public string ListEmptyMessage => Resources.ResourceManager.GetString("ManagerListEmpty") ?? string.Empty;

    public string ListMessage
    {
        get;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    public ObservableCollection<TModel> Models
    {
        get;
        set => SetProperty(ref field, value);
    } = [];

    public TModel? SelectedModel
    {
        get;
        set => SetProperty(ref field, value);
    }
}
