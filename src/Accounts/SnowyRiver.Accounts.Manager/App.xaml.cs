using Akavache;
using Akavache.Sqlite3;
using Akavache.SystemTextJson;
using EntityFrameworkCore.UnitOfWork.Extensions;
using Mapster;
using MapsterMapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NLog.Extensions.Logging;
using Prism.Ioc;
using Prism.Modularity;
using SnowyRiver.Accounts.Manager.EntityFramework;
using SnowyRiver.Accounts.Manager.ViewModels;
using SnowyRiver.Accounts.Manager.Views;
using SnowyRiver.Accounts.Modules.Manager;
using SnowyRiver.Accounts.Modules.Manager.Views;
using SnowyRiver.Accounts.Services;
using SnowyRiver.Accounts.Services.Interfaces;
using SnowyRiver.EF.DataAccess.Extensions;
using SnowyRiver.Reflection;
using SnowyRiver.WPF.MaterialDesignInPrism;
using SnowyRiver.WPF.Modules.Splash;
using SnowyRiver.WPF.Modules.Splash.Views;
using Splat.Builder;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Reactive.Linq;
using System.Windows;
using StartupResources = SnowyRiver.Accounts.Manager.Properties.Resources;

namespace SnowyRiver.Accounts.Manager
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App
    {
        private bool _cacheInitialized;

        protected override Window CreateShell()
        {
            return Container.Resolve<MainWindow>();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                if (_cacheInitialized) CacheDatabase.Shutdown().Wait();
            }
            catch (Exception ex)
            {
                Trace.TraceError("Account cache shutdown failed ({0}).", ex.GetType().Name);
            }
            finally
            {
                base.OnExit(e);
            }
        }

        protected override void OnInitialized()
        {
            try
            {
                AppBuilder.CreateSplatBuilder()
                    .WithAkavacheCacheDatabase<SystemJsonSerializer>(builder =>
                        builder.WithSqliteDefaults(), AppDomain.CurrentDomain.FriendlyName);
                _cacheInitialized = true;
                WPFLocalizeExtension.Engine.LocalizeDictionary.Instance.Culture = CultureInfo.CurrentCulture;
                base.OnInitialized();
            }
            catch (Exception ex)
            {
                Trace.TraceError("Account application initialization failed ({0}).", ex.GetType().Name);
                MessageBox.Show(StartupResources.ResourceManager.GetString("StartupFailed") ?? "Could not start Account Manager.",
                    StartupResources.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        protected override void ConfigureServices(IServiceCollection services)
        {
            services.AddLogging(config =>
            {
                config.ClearProviders();
                config.SetMinimumLevel(LogLevel.Trace);
                config.AddNLog();
            });

            var typeAdapterConfig = TypeAdapterConfig.GlobalSettings
                .AddAccountsManager();
            typeAdapterConfig.Default.PreserveReference(true);
            services.AddSingleton(typeAdapterConfig);
            services.AddSingleton<IMapper, ServiceMapper>();

            services.AddDbContext<AccountsManagerDbContext>(options => options.AddAccountsManagerOptions());
            services.AddScoped<DbContext, AccountsManagerDbContext>();
            services.AddUnitOfWorkFactory();
        }

        protected override void RegisterTypes(IContainerRegistry containerRegistry)
        {
            var productInfo = ReflectionHelper.GetProductInfo();
            containerRegistry.RegisterInstance(productInfo);

            containerRegistry.RegisterSingleton<IAuthenticationService, AuthenticationService>();

            containerRegistry.RegisterSnowyRiverSplashView();
            containerRegistry.RegisterForNavigation<DbMigratorView, DbMigratorViewModel>(WPF.Modules.Splash.ViewNames.DbMigratorView);
        }

        protected override void ConfigureModuleCatalog(IModuleCatalog moduleCatalog)
        {
            moduleCatalog.AddModule<SnowyRiverMaterialDesignModule>();
            base.ConfigureModuleCatalog(moduleCatalog);
            moduleCatalog.AddModule<AccountManagerModule>();
            moduleCatalog.AddModule<SnowyRiverSplashModule>();
            moduleCatalog.AddModule<AccountsManagerAppModule>();
        }
    }
}
