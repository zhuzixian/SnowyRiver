using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using MapsterMapper;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SnowyRiver.Accounts.Domain.Entities;
using SnowyRiver.Accounts.Domain.Helpers;
using SnowyRiver.Accounts.EntityFramework;
using SnowyRiver.Accounts.Services;
using SnowyRiver.EF.DataAccess.Abstractions;
using SnowyRiver.EF.DataAccess.Extensions;

namespace SnowyRiver.Accounts.Tests;

public sealed class PasswordMigrationTests : IDisposable
{
    private const string UserName = "test-account";
    private const string LegacyPassword = "test-旧密码";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("SnowyRiver.Accounts.Tests-");

    [Fact]
    public async Task LegacyPasswordIsUpgradedOnlyAfterSuccessfulLogin()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var services = CreateServices();
        var original = await SeedLegacyAccountAsync(services, cancellationToken);
        var authentication = CreateAuthentication(services);

        Assert.False((await authentication.LoginAsync(UserName, "wrong-password", cancellationToken)).Item1);
        Assert.Equal(original, await ReadCredentialsAsync(services, cancellationToken));

        Assert.True((await authentication.LoginAsync(UserName, LegacyPassword, cancellationToken)).Item1);
        var upgraded = await ReadCredentialsAsync(services, cancellationToken);
        Assert.StartsWith("pbkdf2-v1$", upgraded.Hash);
        Assert.InRange(upgraded.Hash.Length, 1, 64);
        Assert.NotEqual(original.Salt, upgraded.Salt);

        Assert.True((await authentication.LoginAsync(UserName, LegacyPassword, cancellationToken)).Item1);
        Assert.Equal(upgraded, await ReadCredentialsAsync(services, cancellationToken));
    }

    [Fact]
    public async Task UpgradeDoesNotOverwriteAConcurrentPasswordReset()
    {
        const string resetPassword = "test-reset-password";
        var resetSalt = PasswordHelper.CreateSalt();
        var resetHash = PasswordHelper.CreatePassword(resetPassword, resetSalt);
        var reset = new ConcurrentReset(resetHash, resetSalt);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var services = CreateServices(interceptor: reset);
        await SeedLegacyAccountAsync(services, cancellationToken);
        var authentication = CreateAuthentication(services);

        reset.Armed = true;
        Assert.False((await authentication.LoginAsync(UserName, LegacyPassword, cancellationToken)).Item1);
        Assert.False(reset.Armed);
        Assert.Equal((resetHash, resetSalt), await ReadCredentialsAsync(services, cancellationToken));
        Assert.True((await authentication.LoginAsync(UserName, resetPassword, cancellationToken)).Item1);
    }

    [Fact]
    public async Task ReadOnlyDatabaseStillAllowsAValidLegacyLogin()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var services = CreateServices();
        var original = await SeedLegacyAccountAsync(services, cancellationToken);
        using var readOnly = CreateServices(SqliteOpenMode.ReadOnly);

        Assert.True((await CreateAuthentication(readOnly).LoginAsync(UserName, LegacyPassword, cancellationToken)).Item1);
        Assert.Equal(original, await ReadCredentialsAsync(services, cancellationToken));
    }

    private ServiceProvider CreateServices(SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate,
        DbCommandInterceptor? interceptor = null)
    {
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory.FullName, "accounts.db"),
            Mode = mode,
            Pooling = false
        };
        var services = new ServiceCollection();
        services.AddDbContext<AccountsDbContext>(options =>
        {
            options.UseSqlite(connection.ToString());
            if (interceptor != null)
                options.AddInterceptors(interceptor);
        });
        services.AddScoped<DbContext, AccountsDbContext>();
        services.AddUnitOfWorkFactory();
        return services.BuildServiceProvider();
    }

    private static AuthenticationService CreateAuthentication(IServiceProvider services)
        => new(services.GetRequiredService<IUnitOfWorkFactory>(), new Mapper());

    private static async Task<(string Hash, string Salt)> SeedLegacyAccountAsync(IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var salt = PasswordHelper.CreateSalt();
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(LegacyPassword + salt)));
        using var scope = services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        await database.Database.EnsureCreatedAsync(cancellationToken);
        database.Users.Add(new User { Id = Guid.NewGuid(), Name = UserName, Password = hash, PasswordSalt = salt });
        await database.SaveChangesAsync(cancellationToken);
        return (hash, salt);
    }

    private static async Task<(string Hash, string Salt)> ReadCredentialsAsync(IServiceProvider services,
        CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        var account = await database.Users.AsNoTracking().SingleAsync(x => x.Name == UserName, cancellationToken);
        return (account.Password, account.PasswordSalt);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class ConcurrentReset(string hash, string salt) : DbCommandInterceptor
    {
        public bool Armed { get; set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Armed || !command.CommandText.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
                return result;

            Armed = false;
            await using var reset = command.Connection!.CreateCommand();
            reset.Transaction = command.Transaction;
            reset.CommandText = "UPDATE Accounts_Users SET Password = @hash, PasswordSalt = @salt WHERE Name = @name";
            foreach (var (name, value) in new[] { ("@hash", hash), ("@salt", salt), ("@name", UserName) })
            {
                var parameter = reset.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                reset.Parameters.Add(parameter);
            }
            await reset.ExecuteNonQueryAsync(cancellationToken);
            return result;
        }
    }
}
