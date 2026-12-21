using MapsterMapper;
using EntityFrameworkCore.Repository.Interfaces;
using Microsoft.EntityFrameworkCore;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.EF.DataAccess.Abstractions;
using SnowyRiver.WPF.MaterialDesignInPrism.Core.Dialogs;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using UserEntity = SnowyRiver.Accounts.Domain.Entities.User;
using RoleEntity = SnowyRiver.Accounts.Domain.Entities.Role;
using TeamEntity = SnowyRiver.Accounts.Domain.Entities.Team;
using PermissionEntity = SnowyRiver.Accounts.Domain.Entities.Permission;

namespace SnowyRiver.Accounts.Modules.Manager.ViewModels;
public class UsersManagerViewModel(IUnitOfWorkFactory unitOfWorkFactory, IMapper mapper,
    IDialogHostService dialog,
    IRegionManager regionManager) : UsersManagerViewModelBase<User, UserEntity, Role, RoleEntity, Team, TeamEntity, Permission, PermissionEntity>(
        unitOfWorkFactory, mapper, dialog, regionManager)
{
    protected override async Task<ObservableCollection<User>> ReadModelsAsync(IRepository<UserEntity> repository)
    {
        var cancellationToken = RefreshCancellationToken;
        var query = await GetQueryAsync(repository);
        cancellationToken.ThrowIfCancellationRequested();
        var users = repository.ToQueryable(query).Select(user => new
        {
            Entity = user,
            Model = new User
            {
                Id = user.Id,
                Name = user.Name ?? string.Empty,
                CreationTime = user.CreationTime,
                Roles = new ObservableCollection<Role>(user.Roles.Select(role => new Role
                {
                    Id = role.Id,
                    Name = role.Name ?? string.Empty,
                }).ToList()),
            },
        });

        if (!TeamsEnable)
        {
            return new ObservableCollection<User>(await users.Select(row => row.Model).ToListAsync(cancellationToken));
        }

        var usersWithTeams = await users.Select(row => new
        {
            row.Model,
            Teams = row.Entity.Teams.Select(team => new Team
            {
                Id = team.Id,
                Name = team.Name ?? string.Empty,
            }).ToList(),
        }).ToListAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var row in usersWithTeams)
        {
            row.Model.Teams = new ObservableCollection<Team>(row.Teams);
        }

        return new ObservableCollection<User>(usersWithTeams.Select(row => row.Model));
    }
}
