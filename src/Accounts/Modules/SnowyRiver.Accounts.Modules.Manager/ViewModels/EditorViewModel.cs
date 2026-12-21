using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using EntityFrameworkCore.UnitOfWork.Interfaces;
using Prism.Commands;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.WPF.MaterialDesignInPrism.Mvvm;
using System.Threading.Tasks;
using Mapster;
using MapsterMapper;
using Microsoft.EntityFrameworkCore;
using SnowyRiver.Accounts.Domain.Entities;
using SnowyRiver.Accounts.Modules.Manager.Properties;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.Domain.Entities;
using SnowyRiver.EF.DataAccess.Abstractions;

namespace SnowyRiver.Accounts.Modules.Manager.ViewModels;
public class EditorViewModel<TModel, TEntity,
    TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>(
    IUnitOfWorkFactory unitOfWorkFactory, 
    IMapper mapper,
    IRegionManager regionManager) 
    : RegionViewModelBase(regionManager), IJournalAware, IRegionMemberLifetime
    where TTeamEntity : Domain.Entities.Team<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TUserEntity : Domain.Entities.User<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TRoleEntity : Domain.Entities.Role<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TPermissionEntity : Domain.Entities.Permission<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TModel : EntityModel, new()
    where TEntity : Entity<Guid>
{
    protected readonly IUnitOfWorkFactory UnitOfWorkFactory = unitOfWorkFactory;
    protected IMapper Mapper => mapper;

    private IRegionNavigationJournal? _journal;
    private CancellationTokenSource? _optionsLoad;
    private bool _optionsReady = true;
    private TModel? _originalModel;
    private TModel? _committedModel;
    private string _originalName = string.Empty;

    bool IJournalAware.PersistInHistory() => false;

    bool IRegionMemberLifetime.KeepAlive => false;

    public override void OnNavigatedTo(NavigationContext navigationContext)
    {
        SetProperty(ref _optionsReady, false, nameof(CanEdit));
        CancelOptionsLoad();

        try
        {
            _journal = navigationContext.NavigationService.Journal;
            base.OnNavigatedTo(navigationContext);
            var editModel = navigationContext.Parameters.TryGetValue<TModel>(nameof(Model), out var model)
                ? model : new TModel();
            _originalModel = editModel;
            _originalName = editModel.Name;
            CaptureOriginalFields(editModel);
            Model = editModel;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Editor could not be opened ({0}).", ex.GetType().Name);
            SaveMessage = Resources.ResourceManager.GetString("EditorOpenFailed") ?? string.Empty;
            return;
        }

        _ = LoadEditorOptionsAsync();
    }

    public override void OnNavigatedFrom(NavigationContext navigationContext)
    {
        CancelOptionsLoad();
        base.OnNavigatedFrom(navigationContext);
    }

    private void CancelOptionsLoad()
    {
        CanRetryOptions = false;
        var load = _optionsLoad;
        _optionsLoad = null;
        load?.Cancel();
        IsLoadingOptions = false;
    }

    private async Task LoadEditorOptionsAsync()
    {
        using var load = new CancellationTokenSource();
        _optionsLoad = load;
        CanRetryOptions = false;
        IsLoadingOptions = true;
        SaveMessage = HasCommittedCurrentModel ? SavedStatus : string.Empty;

        var loaded = false;
        try
        {
            await LoadOptionsAsync(load.Token);
            loaded = true;
        }
        catch (Exception ex)
        {
            if (!load.IsCancellationRequested)
                Trace.TraceWarning("Editor options could not be loaded ({0}).", ex.GetType().Name);
        }

        if (!ReferenceEquals(_optionsLoad, load)) return;
        _optionsLoad = null;
        IsLoadingOptions = false;
        if (loaded)
        {
            SetProperty(ref _optionsReady, true, nameof(CanEdit));
        }
        else
        {
            SaveMessage = Resources.ResourceManager.GetString("EditorLoadFailed") ?? string.Empty;
            CanRetryOptions = true;
        }
    }

    protected virtual Task LoadOptionsAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected virtual void CaptureOriginalFields(TModel model)
    {
    }

    protected bool HasOriginalFields => ReferenceEquals(_originalModel, Model);

    protected string? GetNameForSave(string? storedName) => HasOriginalFields
        ? ResolveEditedValue(_originalName, storedName, Model.Name, nameof(Model.Name))
        : Model.Name;

    protected static TValue ResolveEditedValue<TValue>(TValue original, TValue stored, TValue edited, string fieldName)
    {
        var comparer = EqualityComparer<TValue>.Default;
        if (comparer.Equals(edited, original)) return stored;
        if (!comparer.Equals(stored, original) && !comparer.Equals(stored, edited))
        {
            throw new DbUpdateConcurrencyException($"The {fieldName} field changed after the editor was opened.");
        }

        return edited;
    }

    public override void ConfirmNavigationRequest(NavigationContext navigationContext, Action<bool> continuationCallback)
        => continuationCallback(!IsSaving);

    public DelegateCommand SaveCommand => field ??= new DelegateCommand(async () => await SaveAsync(), () => CanEdit)
        .ObservesProperty(() => CanEdit);

    public bool CanEdit => _optionsReady && !IsSaving && !IsReturning && !HasCommittedCurrentModel;

    public DelegateCommand RetryOptionsCommand => field ??= new DelegateCommand(() =>
    {
        if (CanRetryOptions && !IsReturning) _ = LoadEditorOptionsAsync();
    }, () => CanRetryOptions && !IsReturning)
        .ObservesProperty(() => CanRetryOptions)
        .ObservesProperty(() => IsReturning);

    public bool CanRetryOptions
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsLoadingOptions
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public string OptionsLoadingMessage => Resources.ResourceManager.GetString("EditorLoadingOptions") ?? string.Empty;
    public string SavingMessage => Resources.ResourceManager.GetString("EditorSaving") ?? string.Empty;
    public string ReturningMessage => Resources.ResourceManager.GetString("EditorReturning") ?? string.Empty;
    public string RetryOptionsLabel => Resources.ResourceManager.GetString("EditorRetryOptions") ?? string.Empty;

    private bool HasCommittedCurrentModel => ReferenceEquals(_committedModel, Model);

    private static string SavedStatus => Resources.ResourceManager.GetString("EditorSaved") ?? string.Empty;

    public bool IsSaving
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) RaisePropertyChanged(nameof(CanEdit));
        }
    }

    public bool IsReturning
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) RaisePropertyChanged(nameof(CanEdit));
        }
    }

    public string SaveMessage
    {
        get;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    protected async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        if (!CanEdit || cancellationToken.IsCancellationRequested) return;

        var model = Model;
        IsSaving = true;
        SaveMessage = string.Empty;
        var saved = false;
        try
        {
            using var unitOfWork = UnitOfWorkFactory.Create();
            if (Model.Id != Guid.Empty)
            {
                await UpdateAsync(unitOfWork, cancellationToken);
            }
            else
            {
                await AddAsync(unitOfWork, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await unitOfWork.SaveChangesAsync(cancellationToken: cancellationToken);
            _committedModel = model;
            saved = true;
        }
        catch (OperationCanceledException) when (!saved && cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning(saved ? "Editor cleanup after saving failed ({0})." : "Editor save failed ({0}).",
                ex.GetType().Name);
            if (!saved)
            {
                SaveMessage = Resources.ResourceManager.GetString(ex is DbUpdateConcurrencyException
                    ? "EditorSaveConflict"
                    : "EditorSaveFailed") ?? string.Empty;
                return;
            }
        }
        finally
        {
            IsSaving = false;
        }

        if (HasCommittedCurrentModel) await GoBackAsync();
    }

    protected virtual Task UpdateAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken = default)
        => Task.FromException(new NotSupportedException("This editor does not support updating records."));

    protected virtual async Task AddAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken = default)
    {
        var entity = await mapper.From(Model)
            .AdaptToTypeAsync<TEntity>();
        cancellationToken.ThrowIfCancellationRequested();
        await unitOfWork.Repository<TEntity>()
            .AddAsync(entity, cancellationToken);
    }

    protected async Task<ObservableCollection<TOption>> ReadOptionsAsync<TOptionEntity, TOption>(IUnitOfWork unitOfWork,
        IEnumerable<TOption> selected, CancellationToken cancellationToken)
        where TOptionEntity : AccountNamedAuditedEntity<TUserEntity, TTeamEntity>
        where TOption : EntityModel
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selectedIds = selected.Select(option => option.Id).ToHashSet();
        var repository = unitOfWork.Repository<TOptionEntity>();
        // The repository's SearchAsync can stay pending after cancellation. Materialize its query directly.
        var entities = await repository.ToQueryable(repository.MultipleResultQuery()).ToListAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var options = await Mapper.From(entities).AdaptToTypeAsync<ObservableCollection<TOption>>();
        foreach (var option in options)
        {
            option.IsSelected = selectedIds.Contains(option.Id);
        }
        return options;
    }

    protected static Task<IList<T1>> GetEntitiesAsync<T1, T2>(IUnitOfWork unitOfWork,
        ObservableCollection<T2> models,
        CancellationToken cancellationToken = default)
        where T1 : AccountNamedAuditedEntity<TUserEntity, TTeamEntity>
        where T2 : EntityModel
        => GetEntitiesAsync<T1>(unitOfWork, GetSelectedIds(models).ToArray(), cancellationToken);

    protected static HashSet<Guid> GetSelectedIds(IEnumerable<EntityModel> options)
        => options.Where(option => option.IsSelected).Select(option => option.Id).ToHashSet();

    private static async Task<IList<TRelated>> GetEntitiesAsync<TRelated>(IUnitOfWork unitOfWork, Guid[] ids,
        CancellationToken cancellationToken)
        where TRelated : AccountNamedAuditedEntity<TUserEntity, TTeamEntity>
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ids.Length == 0) return [];

        var repository = unitOfWork.Repository<TRelated>();
        var query = repository.MultipleResultQuery().AndFilter(entity => ids.Contains(entity.Id));
        // Materialize directly so cancellation completes even when the repository wrapper stays pending.
        return await repository.ToQueryable(query).ToListAsync(cancellationToken);
    }

    protected Task UpdateAsync<T1, T2>(IUnitOfWork unitOfWork, List<T1> list,
        ObservableCollection<T2> collection,
        CancellationToken cancellationToken = default)
        where T1 : AccountNamedAuditedEntity<TUserEntity, TTeamEntity>
        where T2 : EntityModel
        => UpdateAsync(unitOfWork, list, collection, originalIds: null, cancellationToken);

    protected async Task UpdateAsync<T1, T2>(IUnitOfWork unitOfWork, List<T1> list,
        ObservableCollection<T2> collection, IReadOnlySet<Guid>? originalIds, CancellationToken cancellationToken)
        where T1 : AccountNamedAuditedEntity<TUserEntity, TTeamEntity>
        where T2 : EntityModel
    {
        var selectedIds = GetSelectedIds(collection);
        var currentIds = list.Select(entity => entity.Id).ToHashSet();
        var baseline = originalIds ?? currentIds;
        var idsToAdd = selectedIds.Where(id => !baseline.Contains(id) && !currentIds.Contains(id)).ToArray();
        var idsToRemove = baseline.Except(selectedIds).ToHashSet();
        var additions = await GetEntitiesAsync<T1>(unitOfWork, idsToAdd, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        list.RemoveAll(entity => idsToRemove.Contains(entity.Id));
        list.AddRange(additions);
    }

    public DelegateCommand BackCommand
        => field ??= new DelegateCommand(() => _ = GoBackAsync(), () => !IsSaving && !IsReturning)
            .ObservesProperty(() => IsSaving)
            .ObservesProperty(() => IsReturning);

    private async Task GoBackAsync()
    {
        if (IsSaving || IsReturning) return;

        if (_journal is not { CanGoBack: true } journal)
        {
            if (HasCommittedCurrentModel) SaveMessage = SavedStatus;
            return;
        }

        var returningModel = Model;
        IsReturning = true;
        try
        {
            var target = journal.NavigationTarget ?? throw new InvalidOperationException("The navigation journal has no target.");
            var result = await new JournalBackNavigation(journal, target).GoBackAsync();
            if (!ReferenceEquals(returningModel, Model)) return;

            if (result.Success) SaveMessage = string.Empty;
            else ShowBackFailure(result.Exception);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(returningModel, Model)) ShowBackFailure(ex);
        }
        finally
        {
            IsReturning = false;
        }
    }

    private void ShowBackFailure(Exception? error)
    {
        Trace.TraceWarning("Returning from the editor failed ({0}).", error?.GetType().Name ?? "No exception");
        var backFailure = Resources.ResourceManager.GetString("EditorBackFailed") ?? string.Empty;
        SaveMessage = HasCommittedCurrentModel ? $"{SavedStatus}{Environment.NewLine}{backFailure}" : backFailure;
    }

    private sealed class JournalBackNavigation(IRegionNavigationJournal journal, INavigateAsync target) : INavigateAsync
    {
        private readonly TaskCompletionSource<NavigationResult> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<NavigationResult> GoBackAsync()
        {
            var current = journal.CurrentEntry;
            journal.NavigationTarget = this;
            try
            {
                journal.GoBack();
                if (ReferenceEquals(journal.NavigationTarget, this))
                    _completed.TrySetResult(new NavigationResult(!ReferenceEquals(current, journal.CurrentEntry)));
            }
            finally
            {
                if (ReferenceEquals(journal.NavigationTarget, this)) journal.NavigationTarget = target;
            }

            return _completed.Task;
        }

        public void RequestNavigate(Uri uri, Action<NavigationResult> callback, INavigationParameters parameters)
        {
            // Observe this one request while leaving Prism in charge of the journal stacks.
            journal.NavigationTarget = target;
            var received = false;
            try
            {
                target.RequestNavigate(uri, Complete, parameters);
            }
            catch (Exception ex)
            {
                Complete(new NavigationResult(ex));
            }

            void Complete(NavigationResult result)
            {
                if (received) return;
                received = true;
                try
                {
                    callback(result);
                    _completed.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    _completed.TrySetResult(new NavigationResult(ex));
                }
            }
        }
    }

    public TModel Model
    {
        get;
        set => SetProperty(ref field, value);
    } = new();
}
