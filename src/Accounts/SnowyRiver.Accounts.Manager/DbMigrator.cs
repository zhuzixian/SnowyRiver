using Microsoft.EntityFrameworkCore;
using SnowyRiver.Accounts.Domain.Entities;
using SnowyRiver.Accounts.Domain.Helpers;
using SnowyRiver.Accounts.Manager.EntityFramework;
using System;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace SnowyRiver.Accounts.Manager;

public class DbMigrator
{
    private const string InitialUserName = "admin";
    private const int MinimumPasswordLength = 12;
    private const string LegacyInitialPassword = "admin";

    public static Task MigrateAsync(AccountsManagerDbContext dbContext)
        => MigrateAsync(dbContext, CancellationToken.None);

    public static Task MigrateAsync(AccountsManagerDbContext dbContext, CancellationToken cancellationToken)
        => dbContext.Database.MigrateAsync(cancellationToken);

    public static async Task<InitialCredentialSetup> GetInitialCredentialSetupAsync(AccountsManagerDbContext dbContext,
        CancellationToken cancellationToken = default)
    {
        var user = await dbContext.Users.AsNoTracking().SingleOrDefaultAsync(
            item => item.Name == InitialUserName, cancellationToken);
        if (user is not null)
            return HasLegacyPassword(user) ? InitialCredentialSetup.ReplaceLegacyPassword : InitialCredentialSetup.None;

        return await dbContext.Users.AnyAsync(cancellationToken)
            ? InitialCredentialSetup.None : InitialCredentialSetup.CreateFirstAccount;
    }

    public static async Task<bool> SetInitialCredentialsAsync(AccountsManagerDbContext dbContext, InitialCredentialSetup setup,
        string? currentPassword, string newPassword, CancellationToken cancellationToken = default)
    {
        if (!IsAcceptableInitialPassword(newPassword))
            throw new ArgumentException("The initial password does not meet the password requirements.", nameof(newPassword));

        if (setup is not (InitialCredentialSetup.CreateFirstAccount or InitialCredentialSetup.ReplaceLegacyPassword))
            throw new ArgumentOutOfRangeException(nameof(setup));

        cancellationToken.ThrowIfCancellationRequested();
        if (!dbContext.ChangeTracker.AutoDetectChangesEnabled)
            dbContext.ChangeTracker.DetectChanges();
        if (dbContext.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Setting initial credentials requires a database context with no pending changes.");

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var creating = setup == InitialCredentialSetup.CreateFirstAccount;
        User user;
        if (creating)
        {
            if (await dbContext.Users.AnyAsync(cancellationToken)) return false;
            user = new User { Name = InitialUserName };
            dbContext.Users.Add(user);
        }
        else
        {
            var previous = await dbContext.Users.AsNoTracking().SingleOrDefaultAsync(
                item => item.Name == InitialUserName, cancellationToken);
            if (previous is null || currentPassword is null || !HasLegacyPassword(previous) ||
                !PasswordHelper.VerifyPassword(currentPassword, previous.PasswordSalt, previous.Password))
                return false;
            user = await dbContext.Users.FindAsync([previous.Id], cancellationToken) ?? previous;
            if (ReferenceEquals(user, previous))
                dbContext.Attach(user);
            if (dbContext.Entry(user).State != EntityState.Unchanged)
                throw new InvalidOperationException("Save or discard pending changes to the account before setting its initial credentials.");
        }

        var entry = dbContext.Entry(user);
        var priorValues = creating ? null : entry.CurrentValues.Clone();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            user.PasswordSalt = PasswordHelper.CreateSalt();
            user.Password = PasswordHelper.CreatePassword(newPassword, user.PasswordSalt);
            if (!dbContext.ChangeTracker.AutoDetectChangesEnabled)
                dbContext.ChangeTracker.DetectChanges();
            await dbContext.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (priorValues is null)
                entry.State = EntityState.Detached;
            else
            {
                entry.CurrentValues.SetValues(priorValues);
                entry.State = EntityState.Unchanged;
            }
            throw;
        }

        dbContext.ChangeTracker.AcceptAllChanges();
        return true;
    }

    internal static bool IsAcceptableInitialPassword(string? password) =>
        password is { Length: >= MinimumPasswordLength } && !string.IsNullOrWhiteSpace(password);

    private static bool HasLegacyPassword(User user) =>
        PasswordHelper.VerifyPassword(LegacyInitialPassword, user.PasswordSalt, user.Password);
}

public enum InitialCredentialSetup
{
    None,
    CreateFirstAccount,
    ReplaceLegacyPassword,
}
