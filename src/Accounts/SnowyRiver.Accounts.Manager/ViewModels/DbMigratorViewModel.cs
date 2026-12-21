using System.Threading;
using System.Threading.Tasks;
using System;
using Microsoft.Extensions.DependencyInjection;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Manager.EntityFramework;
using SnowyRiver.Accounts.Manager.Views;
using System.Windows;
using Resources = SnowyRiver.Accounts.Manager.Properties.Resources;

#nullable enable

namespace SnowyRiver.Accounts.Manager.ViewModels;
public class DbMigratorViewModel(
    IServiceScopeFactory scopeFactory,
    IRegionManager regionManager) : WPF.Modules.Splash.ViewModels.DbMigratorViewModel(regionManager)
{
    protected override async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        var setup = await WithDatabaseAsync(async dbContext =>
        {
            await DbMigrator.MigrateAsync(dbContext, cancellationToken);
            return await DbMigrator.GetInitialCredentialSetupAsync(dbContext, cancellationToken);
        }, cancellationToken);

        while (setup != InitialCredentialSetup.None)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = RequestInitialCredentials(setup, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var credentials = response ?? throw new OperationCanceledException("The initial account setup was canceled.");
            var saved = await WithDatabaseAsync(dbContext => DbMigrator.SetInitialCredentialsAsync(dbContext, setup,
                credentials.Current, credentials.New, cancellationToken), cancellationToken);
            if (saved) return;

            setup = await WithDatabaseAsync(dbContext => DbMigrator.GetInitialCredentialSetupAsync(dbContext,
                cancellationToken), cancellationToken);
            if (setup != InitialCredentialSetup.None)
                MessageBox.Show(Application.Current.MainWindow,
                    Resources.ResourceManager.GetString("InitialCredentialsRejected") ?? string.Empty,
                    Resources.ResourceManager.GetString("InitialCredentialsTitle") ?? string.Empty,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    protected virtual (string? Current, string New)? RequestInitialCredentials(InitialCredentialSetup setup,
        CancellationToken cancellationToken)
    {
        var dialog = new InitialCredentialsWindow(setup) { Owner = Application.Current.MainWindow };
        using var closeOnCancel = cancellationToken.Register(() =>
        {
            _ = dialog.Dispatcher.InvokeAsync(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            });
        });
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return dialog.ShowDialog() == true ? (dialog.CurrentPassword, dialog.NewPassword) : null;
        }
        finally
        {
            dialog.ClearPasswords();
        }
    }

    private Task<T> WithDatabaseAsync<T>(System.Func<AccountsManagerDbContext, Task<T>> operation,
        CancellationToken cancellationToken) => Task.Run(async () =>
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await operation(scope.ServiceProvider.GetRequiredService<AccountsManagerDbContext>());
    }, cancellationToken);
}
