using Prism.Mvvm;
using SnowyRiver.Accounts.Services.Interfaces;

namespace SnowyRiver.Accounts.Tests;

internal sealed class TestAuthenticationService : BindableBase, IAuthenticationService
{
    public int LoginAttempts { get; private set; }
    public Func<CancellationToken, Task<LoginFailedReason>>? VerifyLoginAsync { get; set; }
    public Team? Team { get; private set; }
    public Guid? UserId => User?.Id;
    public Guid? TeamId => Team?.Id;
    public bool IsAuthenticated => User is not null;

    public User? User
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) RaisePropertyChanged(nameof(IsAuthenticated));
        }
    }

    public async Task<(bool, LoginFailedReason)> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        LoginAttempts++;
        var reason = VerifyLoginAsync is { } verify ? await verify(cancellationToken) : LoginFailedReason.Succeed;
        if (reason != LoginFailedReason.Succeed) return (false, reason);

        User = new User { Name = username };
        return (true, reason);
    }

    public Task LogoutAsync()
    {
        User = null;
        return Task.CompletedTask;
    }

    public Task ChangeTeamAsync(Team team, CancellationToken cancellationToken = default)
    {
        Team = team;
        return Task.CompletedTask;
    }
}
