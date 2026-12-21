using EntityFrameworkCore.UnitOfWork.Interfaces;
using MapsterMapper;
using Microsoft.EntityFrameworkCore;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.EF.DataAccess.Abstractions;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

namespace SnowyRiver.Accounts.Modules.Manager.ViewModels;
public class PermissionEditorViewModelBase<
    TUser, TUserEntity,
    TRole, TRoleEntity,
    TTeam, TTeamEntity,
    TPermission, TPermissionEntity>(
    IUnitOfWorkFactory unitOfWorkFactory, 
    IMapper mapper,
    IRegionManager regionManager)
    : EditorViewModel<TPermission, TPermissionEntity, TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>(unitOfWorkFactory, mapper, regionManager)
    where TUserEntity : SnowyRiver.Accounts.Domain.Entities.User<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TUser : User<TUser, TRole, TTeam, TPermission>, new()
    where TRoleEntity : SnowyRiver.Accounts.Domain.Entities.Role<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TRole : Role<TUser, TRole, TTeam, TPermission>, new()
    where TTeamEntity : SnowyRiver.Accounts.Domain.Entities.Team<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TTeam : Team<TUser, TRole, TTeam, TPermission>, new()
    where TPermissionEntity : SnowyRiver.Accounts.Domain.Entities.Permission<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TPermission : Permission<TUser, TRole, TTeam, TPermission>, new()
{
    private string? _originalCode;

    protected override void CaptureOriginalFields(TPermission model)
    {
        _originalCode = model.Code;
        AvailablePermissionCodes = PermissionCodes switch
        {
            { Count: > 0 } codes when model.Code is { } code && !codes.Contains(code) => [.. codes, code],
            { Count: > 0 } codes => codes,
            _ => null,
        };
    }

    public virtual ObservableCollection<string>? PermissionCodes
    {
        get;
        protected set => SetProperty(ref field, value);
    }

    public IReadOnlyList<string>? AvailablePermissionCodes
    {
        get;
        private set => SetProperty(ref field, value);
    }

    protected override async Task UpdateAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken = default)
    {
        var repository = unitOfWork.Repository<TPermissionEntity>();
        var permission = await repository.SingleOrDefaultAsync(
            repository.SingleResultQuery().AndFilter(x => x.Id == Model.Id), cancellationToken)
            ?? throw new DbUpdateConcurrencyException("The permission no longer exists.");
        var name = GetNameForSave(permission.Name);
        var code = HasOriginalFields
            ? ResolveEditedValue(_originalCode, permission.Code, Model.Code, nameof(Model.Code))
            : Model.Code;
        permission.Name = name;
        permission.Code = code;
    }
}
