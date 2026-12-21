using EntityFrameworkCore.QueryBuilder.Interfaces;
using Mapster;
using MapsterMapper;
using Microsoft.EntityFrameworkCore;
using SnowyRiver.Accounts.Domain.Helpers;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.ComponentModel.NotifyPropertyChanged;
using SnowyRiver.EF.DataAccess.Abstractions;
using System.Data.Common;

namespace SnowyRiver.Accounts.Services;
public class AuthenticationService<TTeam, TRole, TUser, TPermission,
    TTeamEntity, TRoleEntity, TUserEntity, TPermissionEntity>(IUnitOfWorkFactory unitOfWorkFactory, IMapper mapper)
    : NotifyPropertyChangedObject, IAuthenticationService<TUser, TTeam, TRole, TPermission>
    where TTeam : Team<TUser, TRole, TTeam, TPermission>
    where TUser : User<TUser, TRole, TTeam, TPermission>
    where TRole : Role<TUser, TRole, TTeam, TPermission>
    where TPermission : Permission<TUser, TRole, TTeam, TPermission>
    where TTeamEntity : Domain.Entities.Team<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TUserEntity : Domain.Entities.User<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TRoleEntity : Domain.Entities.Role<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
    where TPermissionEntity : Domain.Entities.Permission<TUserEntity, TRoleEntity, TTeamEntity, TPermissionEntity>
{
    private readonly object _sessionGate = new();
    private SessionState _session = new(null, null);

    public virtual async Task<(bool, LoginFailedReason)> LoginAsync(string username, string password, 
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var unitOfWork = unitOfWorkFactory.Create();
            var repository = unitOfWork.Repository<TUserEntity>();
            var query = GetQuery(username);
            var matchedNameUsers = await repository.ToQueryable(query).ToListAsync(cancellationToken);
            if (matchedNameUsers.Count == 0)
                return (false, LoginFailedReason.NotFoundUser);

            foreach (var matchedUser in matchedNameUsers)
            {
                var (matches, needsRehash) = await Task.Run(() =>
                {
                    var verified = PasswordHelper.VerifyPassword(
                        password, matchedUser.PasswordSalt, matchedUser.Password, out var upgrade);
                    return (verified, upgrade);
                }, cancellationToken);

                if (!matches)
                    continue;
                if (needsRehash && !await UpgradePasswordAsync(unitOfWork.DbContext, matchedUser, password,
                        cancellationToken))
                    continue;

                cancellationToken.ThrowIfCancellationRequested();
                var user = await mapper.From(matchedUser).AdaptToTypeAsync<TUser>();
                cancellationToken.ThrowIfCancellationRequested();
                User = user;
                return (true, LoginFailedReason.Succeed);
            }

            return (false, LoginFailedReason.PasswordVerificationFailed);
        }
        catch (Exception)
        {
            return (false, LoginFailedReason.UnKnow);
        }
    }

    private static async Task<bool> UpgradePasswordAsync(DbContext context, TUserEntity user, string password,
        CancellationToken cancellationToken)
    {
        if (!context.Database.IsRelational())
            return true;

        var newSalt = PasswordHelper.CreateSalt();
        var newHash = await Task.Run(() => PasswordHelper.CreatePassword(password, newSalt), cancellationToken);
        var users = context.Set<TUserEntity>().Where(x => x.Id == user.Id);
        try
        {
            var updated = await users
                .Where(x => x.Password == user.Password && x.PasswordSalt == user.PasswordSalt)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Password, newHash)
                    .SetProperty(x => x.PasswordSalt, newSalt), cancellationToken);
            if (updated == 1)
                return true;
        }
        catch (DbException) when (!cancellationToken.IsCancellationRequested)
        {
            // 写入失败时仍可登录，但须用数据库中的当前凭据重新验证。
        }

        // 并发登录可能已经完成迁移，管理员也可能已经重置了密码。
        var current = await users.Select(x => new { x.Password, x.PasswordSalt })
            .SingleOrDefaultAsync(cancellationToken);
        return current != null && await Task.Run(
            () => PasswordHelper.VerifyPassword(password, current.PasswordSalt, current.Password), cancellationToken);
    }

    protected virtual IMultipleResultQuery<TUserEntity> GetQuery(string username)
    {
        using var unitOfWork = unitOfWorkFactory.Create();
        return unitOfWork.Repository<TUserEntity>().MultipleResultQuery()
            .Include(x => x.Include(user => user.Teams)
                .Include(user => user.Roles)
                .ThenInclude(role => role.Permissions))
            .AndFilter(user => user.Name == username);
    }

    public async Task LogoutAsync()
    {
        User = null;
        await Task.CompletedTask;
    }

    public bool IsAuthenticated => User != null;

    public async Task ChangeTeamAsync(TTeam team, CancellationToken cancellationToken = default)
    {
        Team = team;
        await Task.CompletedTask;
    }

    public TUser? User
    {
        get => Volatile.Read(ref _session).User;
        protected set => UpdateSession(current =>
            new SessionState(value, value is not null && value.Id == current.User?.Id ? current.Team : null));
    }

    public TTeam? Team
    {
        get => Volatile.Read(ref _session).Team;
        protected set => UpdateSession(current => current with { Team = value });
    }

    public Guid? TeamId => Team?.Id;
    public Guid? UserId => User?.Id;

    public (Guid? UserId, Guid? TeamId) GetCurrentActor()
    {
        var session = Volatile.Read(ref _session);
        return (session.User?.Id, session.Team?.Id);
    }

    private void UpdateSession(Func<SessionState, SessionState> update)
    {
        SessionState previous;
        SessionState current;
        lock (_sessionGate)
        {
            previous = _session;
            current = update(previous);
            if (current == previous) return;

            Volatile.Write(ref _session, current);
        }

        if (!Equals(previous.User, current.User))
        {
            RaisePropertyChanged(nameof(User));
            RaisePropertyChanged(nameof(IsAuthenticated));
        }
        if (previous.User?.Id != current.User?.Id)
            RaisePropertyChanged(nameof(UserId));

        if (!Equals(previous.Team, current.Team))
            RaisePropertyChanged(nameof(Team));
        if (previous.Team?.Id != current.Team?.Id)
            RaisePropertyChanged(nameof(TeamId));
    }

    private sealed record SessionState(TUser? User, TTeam? Team);
}
