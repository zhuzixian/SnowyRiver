using EntityFrameworkCore.UnitOfWork.Interfaces;
using Mapster;
using MapsterMapper;
using Microsoft.EntityFrameworkCore;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Domain.Helpers;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.EF.DataAccess.Abstractions;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

namespace SnowyRiver.Accounts.Modules.Manager.ViewModels;
public class UserEditorViewModelBase<
    TUser, TUserEntity, 
    TRole, TRoleEntity,
    TTeam, TTeamEntity,
    TPermission, TPermissionEntity>(
    IUnitOfWorkFactory unitOfWorkFactory, 
    IMapper mapper,
    IRegionManager regionManager)
    : EditorViewModel<TUser, TUserEntity, TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>(unitOfWorkFactory, mapper, regionManager)
    where TUserEntity : SnowyRiver.Accounts.Domain.Entities.User<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TUser : User<TUser, TRole, TTeam, TPermission>, new()
    where TRoleEntity: SnowyRiver.Accounts.Domain.Entities.Role<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TRole : Role<TUser, TRole, TTeam, TPermission>, new()
    where TTeamEntity : SnowyRiver.Accounts.Domain.Entities.Team<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TTeam : Team<TUser, TRole, TTeam, TPermission>, new()
    where TPermissionEntity : SnowyRiver.Accounts.Domain.Entities.Permission<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TPermission : Permission<TUser, TRole, TTeam, TPermission>, new()
{
    private HashSet<Guid>? _originalRoleIds;
    private HashSet<Guid>? _originalTeamIds;

    public override void OnNavigatedTo(NavigationContext navigationContext)
    {
        if (navigationContext.Parameters.TryGetValue<bool>(nameof(TeamsEnable), out var teamsEnable))
        {
            TeamsEnable = teamsEnable;
        }

        base.OnNavigatedTo(navigationContext);
    }

    protected override async Task LoadOptionsAsync(CancellationToken cancellationToken)
    {
        _originalRoleIds = null;
        _originalTeamIds = null;
        Roles = [];
        Teams = [];
        var model = Model;
        var loadTeams = TeamsEnable;
        using var unitOfWork = UnitOfWorkFactory.Create();
        var roles = await ReadOptionsAsync<TRoleEntity, TRole>(unitOfWork, model.Roles, cancellationToken);
        var teams = loadTeams
            ? await ReadOptionsAsync<TTeamEntity, TTeam>(unitOfWork, model.Teams, cancellationToken)
            : null;

        cancellationToken.ThrowIfCancellationRequested();
        _originalRoleIds = GetSelectedIds(roles);
        Roles = roles;
        cancellationToken.ThrowIfCancellationRequested();
        if (teams is not null)
        {
            _originalTeamIds = GetSelectedIds(teams);
            Teams = teams;
        }
    }

    protected override async Task AddAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken = default)
    {
        var updateTeams = CanUpdateTeams;
        var entity = await Mapper.From(Model)
            .AdaptToTypeAsync<TUserEntity>();
        entity.Roles.Clear();
        entity.Teams.Clear();
        await UpdateAsync(unitOfWork, entity, updateTeams, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await unitOfWork.Repository<TUserEntity>().AddAsync(entity, cancellationToken);
    }

    protected override async Task UpdateAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken = default)
    {
        var updateTeams = CanUpdateTeams;
        var userRepository = unitOfWork.Repository<TUserEntity>();
        var query = userRepository.SingleResultQuery()
            .Include(x => x.Include(e => e.Roles))
            .AndFilter(x => x.Id == Model.Id);
        if (updateTeams)
        {
            query = query.Include(x => x.Include(e => e.Teams));
        }
        var entity = await userRepository.SingleOrDefaultAsync(query, cancellationToken)
            ?? throw new DbUpdateConcurrencyException("The user no longer exists.");
        entity.Name = GetNameForSave(entity.Name);
        await UpdateAsync(unitOfWork, entity, updateTeams, cancellationToken);
    }

    protected Task UpdateAsync(IUnitOfWork unitOfWork, TUserEntity entity, CancellationToken cancellationToken = default)
        => UpdateAsync(unitOfWork, entity, CanUpdateTeams, cancellationToken);

    private async Task UpdateAsync(IUnitOfWork unitOfWork, TUserEntity entity, bool updateTeams,
        CancellationToken cancellationToken)
    {
        var isExistingUser = Model.Id != Guid.Empty;
        var originalRoleIds = isExistingUser ? _originalRoleIds : null;
        var originalTeamIds = isExistingUser ? _originalTeamIds : null;
        var newPassword = Model.NewPassword;
        if (!string.IsNullOrWhiteSpace(newPassword))
        {
            var salt = PasswordHelper.CreateSalt();
            var hash = await Task.Run(() => PasswordHelper.CreatePassword(newPassword, salt), cancellationToken);
            entity.Password = hash;
            entity.PasswordSalt = salt;
        }

        await UpdateAsync(unitOfWork, entity.Roles, Roles, originalRoleIds, cancellationToken);
        if (updateTeams)
        {
            await UpdateAsync(unitOfWork, entity.Teams, Teams, originalTeamIds, cancellationToken);
        }
    }

    private bool CanUpdateTeams => TeamsEnable && _originalTeamIds is not null;

    public bool TeamsEnable
    {
        get;
        set => SetProperty(ref field, value);
    } = true;


    public ObservableCollection<TRole> Roles
    {
        get;
        set => SetProperty(ref field, value);
    } = [];


    public ObservableCollection<TTeam> Teams
    {
        get;
        set => SetProperty(ref field, value);
    } = [];
}
