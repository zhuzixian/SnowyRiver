using System.Resources;
using System.Windows.Controls;
using System.Windows.Threading;
using Akavache;
using Akavache.SystemTextJson;
using Prism.Container.DryIoc;
using Prism.Dialogs;
using Prism.Ioc;
using Prism.Navigation;
using Prism.Navigation.Regions;
using SnowyRiver.Accounts.Modules.Manager.ViewModels;
using SnowyRiver.Accounts.Services.Interfaces;

namespace SnowyRiver.Accounts.Tests;

public sealed class LoginNavigationTests
{
    private static readonly ResourceManager Messages = new(
        "SnowyRiver.Accounts.Modules.Manager.Properties.Resources", typeof(LoginViewModel).Assembly);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LoginDialogStaysOpenUntilVerificationFinishes(bool verified)
        => WpfTestThread.RunAsync(() => VerifyDialogAsync(verified), TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public Task ReturningToLoginIgnoresThePreviousVerification(bool dialog, bool oldVerificationSucceeds)
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(async () =>
        {
            using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
            var oldVerification = new TaskCompletionSource<LoginFailedReason>(TaskCreationOptions.RunContinuationsAsynchronously);
            var newVerification = new TaskCompletionSource<LoginFailedReason>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken oldToken = default;
            var authentication = new TestAuthenticationService
            {
                VerifyLoginAsync = cancellationToken =>
                {
                    oldToken = cancellationToken;
                    return oldVerification.Task;
                }
            };
            var viewModel = new TestLoginViewModel(authentication, new RegionManager(), cache);
            var oldNavigations = 0;
            var newNavigations = 0;
            OpenLogin(() => oldNavigations++);
            viewModel.Login.UserName = "old-user";
            viewModel.Login.Password = "old-password";
            var oldSubmit = viewModel.SubmitAsync();
            Task<bool>? newSubmit = null;

            try
            {
                if (dialog)
                    viewModel.OnDialogClosed();
                else
                    viewModel.OnNavigatedFrom(new NavigationContext(null!, new Uri("OtherPage", UriKind.Relative)));
                Assert.False(viewModel.IsLoggingIn);
                Assert.True(oldToken.IsCancellationRequested);

                authentication.VerifyLoginAsync = _ => newVerification.Task;
                OpenLogin(() => newNavigations++);
                viewModel.Login.UserName = "new-user";
                viewModel.Login.Password = "new-password";
                newSubmit = viewModel.SubmitAsync();
                Assert.Equal(2, authentication.LoginAttempts);

                if (oldVerificationSucceeds)
                    oldVerification.SetResult(LoginFailedReason.Succeed);
                else
                    oldVerification.SetException(new InvalidOperationException("Previous verification failed."));

                Assert.False(await oldSubmit.WaitAsync(TimeSpan.FromSeconds(3), token));
                Assert.True(viewModel.IsLoggingIn);
                Assert.Equal(Messages.GetString("LoginVerifying"), viewModel.ProgressMessage);
                Assert.Equal("new-password", viewModel.Login.Password);
                Assert.Empty(viewModel.Message);
                Assert.Null(viewModel.ClosedWith);
                Assert.Equal(0, oldNavigations);
                Assert.Equal(0, newNavigations);

                newVerification.SetResult(LoginFailedReason.Succeed);
                Assert.True(await newSubmit.WaitAsync(TimeSpan.FromSeconds(3), token));
                if (dialog)
                    Assert.Equal(ButtonResult.OK, viewModel.ClosedWith);
                else
                    Assert.Equal(1, newNavigations);
            }
            finally
            {
                oldVerification.TrySetResult(LoginFailedReason.PasswordVerificationFailed);
                newVerification.TrySetResult(LoginFailedReason.PasswordVerificationFailed);
                await oldSubmit;
                if (newSubmit is not null) await newSubmit;
            }

            void OpenLogin(Action onSuccess)
            {
                if (dialog)
                {
                    viewModel.OnDialogOpened(new DialogParameters());
                    return;
                }

                var context = new NavigationContext(null!, new Uri("Login", UriKind.Relative));
                context.Parameters.Add(nameof(LoginViewModel.NextAction), onSuccess);
                viewModel.OnNavigatedTo(context);
                Assert.Same(onSuccess, viewModel.NextAction);
            }
        }, token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LoginEntryWithoutCallbacksUsesTheConfiguredDefaults(bool previousDialog)
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(async () =>
        {
            using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
            var viewModel = new TestLoginViewModel(new TestAuthenticationService(), new RegionManager(), cache);
            var defaultSuccesses = 0;
            var defaultCancellations = 0;
            Action defaultNext = () => defaultSuccesses++;
            Action defaultCancel = () => defaultCancellations++;
            viewModel.ConfigureActions(defaultNext, defaultCancel);

            var oldCallbacks = 0;
            if (previousDialog)
            {
                viewModel.OnDialogOpened(new DialogParameters());
                Assert.Null(viewModel.CancelAction);
                viewModel.OnDialogClosed();
            }
            else
            {
                Action previousAction = () => oldCallbacks++;
                var previous = new NavigationContext(null!, new Uri("Login", UriKind.Relative));
                previous.Parameters.Add(nameof(LoginViewModel.NextAction), previousAction);
                previous.Parameters.Add(nameof(LoginViewModel.CancelAction), previousAction);
                viewModel.OnNavigatedTo(previous);
                Assert.Same(previousAction, viewModel.NextAction);
                Assert.Same(previousAction, viewModel.CancelAction);
                viewModel.OnNavigatedFrom(new NavigationContext(null!, new Uri("OtherPage", UriKind.Relative)));
            }

            viewModel.OnNavigatedTo(new NavigationContext(null!, new Uri("Login", UriKind.Relative)));
            Assert.Same(defaultNext, viewModel.NextAction);
            Assert.Same(defaultCancel, viewModel.CancelAction);
            viewModel.Login.UserName = "test-user";
            viewModel.Login.Password = "test-password";

            Assert.True(await viewModel.SubmitAsync().WaitAsync(TimeSpan.FromSeconds(3), token));
            viewModel.CancelCommand.Execute();
            Assert.Equal(1, defaultSuccesses);
            Assert.Equal(1, defaultCancellations);
            Assert.Equal(0, oldCallbacks);
            Assert.Equal(ButtonResult.Cancel, viewModel.ClosedWith);
        }, token);
    }

    [Theory]
    [InlineData(LoginFailedReason.NotFoundUser, "LoginNotFoundUser")]
    [InlineData(LoginFailedReason.PasswordVerificationFailed, "LoginPasswordVerificationFailed")]
    [InlineData(LoginFailedReason.NoPermissions, "LoginNoPermissions")]
    [InlineData(LoginFailedReason.UnKnow, "LoginUnavailable")]
    [InlineData(null, "LoginUnavailable")]
    public Task FailedSignInReportsTheReasonAndKeepsTheCurrentTeam(LoginFailedReason? reason, string messageKey)
        => WpfTestThread.RunAsync(() => VerifyFailedSignInAsync(reason, messageKey), TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public Task NavigationRetryTracksTheVerifiedSession(bool? switchAccount)
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(() => VerifyRetryAsync(switchAccount, token), token);
    }

    [Fact]
    public Task NavigationCompletionCannotConfirmAClosedSession()
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(async () =>
        {
            using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
            var authentication = new TestAuthenticationService();
            var viewModel = new TestLoginViewModel(authentication, new RegionManager(), cache);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = new TaskCompletionSource<NavigationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var context = new NavigationContext(null!, new Uri("Login", UriKind.Relative));
            context.Parameters.Add(nameof(LoginViewModel.NextNavigationAsync), (Func<Task<NavigationResult>>)(() =>
            {
                started.TrySetResult();
                return result.Task;
            }));
            viewModel.OnNavigatedTo(context);
            viewModel.Login.UserName = "test-user";
            viewModel.Login.Password = "test-password";

            var submit = viewModel.SubmitAsync();
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                await authentication.LogoutAsync();
                result.SetResult(new NavigationResult(true));

                Assert.False(await submit.WaitAsync(TimeSpan.FromSeconds(3), token));
                Assert.Equal(Messages.GetString("LoginSessionChanged"), viewModel.Message);
                Assert.True(viewModel.CanEditCredentials);
                Assert.False(viewModel.HasPendingNavigation);
            }
            finally
            {
                result.TrySetResult(new NavigationResult(false));
                await submit;
            }
        }, token);
    }

    private static async Task VerifyDialogAsync(bool verified)
    {
        using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
        var verification = new TaskCompletionSource<LoginFailedReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        var authentication = new TestAuthenticationService { VerifyLoginAsync = token => verification.Task.WaitAsync(token) };
        var viewModel = new TestLoginViewModel(authentication, new RegionManager(), cache);
        viewModel.OnDialogOpened(new DialogParameters());
        viewModel.Login.UserName = "test-user";
        viewModel.Login.Password = "test-password";
        Assert.True(viewModel.CancelCommand.CanExecute());

        var submitted = viewModel.SubmitAsync();
        try
        {
            Assert.Equal(Messages.GetString("LoginVerifying"), viewModel.ProgressMessage);
            Assert.False(viewModel.CancelCommand.CanExecute());
            Assert.False(viewModel.ConfirmCommand.CanExecute());
            viewModel.CancelCommand.Execute();
            viewModel.ConfirmCommand.Execute();
            Assert.Null(viewModel.ClosedWith);
            Assert.Equal(1, authentication.LoginAttempts);
        }
        finally
        {
            verification.TrySetResult(verified ? LoginFailedReason.Succeed : LoginFailedReason.PasswordVerificationFailed);
            await submitted;
        }

        Assert.Equal(verified, await submitted);
        Assert.Equal(verified, authentication.IsAuthenticated);
        Assert.Empty(viewModel.ProgressMessage);
        Assert.True(viewModel.CancelCommand.CanExecute());
        if (verified)
        {
            Assert.Equal(ButtonResult.OK, viewModel.ClosedWith);
        }
        else
        {
            Assert.Null(viewModel.ClosedWith);
            viewModel.CancelCommand.Execute();
            Assert.Equal(ButtonResult.Cancel, viewModel.ClosedWith);
        }
    }

    private static async Task VerifyFailedSignInAsync(LoginFailedReason? reason, string messageKey)
    {
        using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
        var authentication = new TestAuthenticationService();
        await authentication.LoginAsync("current-user", "test-password");
        var currentUser = Assert.IsType<User>(authentication.User);
        var selectedTeam = new Team { Name = "selected team" };
        currentUser.Teams.Add(new Team { Name = "first team" });
        currentUser.Teams.Add(selectedTeam);
        await authentication.ChangeTeamAsync(selectedTeam);
        authentication.VerifyLoginAsync = _ => reason is { } failure
            ? Task.FromResult(failure)
            : Task.FromException<LoginFailedReason>(new InvalidOperationException("Test connection detail."));

        var viewModel = new TestLoginViewModel(authentication, new RegionManager(), cache);
        viewModel.OnDialogOpened(new DialogParameters());
        viewModel.Login.UserName = "test-user";
        viewModel.Login.Password = "test-password";

        Assert.False(await viewModel.SubmitAsync());

        Assert.Equal(Messages.GetString(messageKey), viewModel.Message);
        Assert.Same(currentUser, authentication.User);
        Assert.Same(selectedTeam, authentication.Team);
        Assert.Null(viewModel.ClosedWith);
        Assert.Empty(viewModel.ProgressMessage);
        Assert.True(viewModel.ConfirmCommand.CanExecute());
    }

    private static async Task VerifyRetryAsync(bool? switchAccount, CancellationToken token)
    {
        using var dryIoc = new DryIoc.Container(DryIocContainerExtension.DefaultRules);
        var container = new DryIocContainerExtension(dryIoc);
        container.Register<IRegionNavigationJournalEntry, RegionNavigationJournalEntry>();

        using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
        var authentication = new TestAuthenticationService();
        var region = new SingleActiveRegion { Name = "LoginRegion" };
        var regionManager = new RegionManager();
        regionManager.Regions.Add(region);
        var viewModel = new TestLoginViewModel(authentication, regionManager, cache);
        var loginPage = new ContentControl { DataContext = viewModel };
        var loader = new LoginContentLoader(loginPage);
        var navigation = new RegionNavigationService(container, loader, new RegionNavigationJournal()) { Region = region };
        region.NavigationService = navigation;

        var nextPageOpening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<NavigationResult> NavigateNextAsync()
        {
            nextPageOpening.TrySetResult();
            await release.Task.WaitAsync(token);
            var result = new TaskCompletionSource<NavigationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            navigation.RequestNavigate(new Uri("Next", UriKind.Relative), value => result.TrySetResult(value), new NavigationParameters());
            return await result.Task;
        }

        var parameters = new NavigationParameters { { nameof(LoginViewModel.NextNavigationAsync), (Func<Task<NavigationResult>>)NavigateNextAsync } };
        NavigationResult? entered = null;
        navigation.RequestNavigate(new Uri("Login", UriKind.Relative), value => entered = value, parameters);
        Assert.True(entered?.Success, entered?.Exception?.ToString());

        viewModel.Login.UserName = "test-user";
        viewModel.Login.Password = "test-password";
        Assert.True(viewModel.ConfirmCommand.CanExecute());
        var submitted = viewModel.SubmitAsync();
        try
        {
            await nextPageOpening.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(Messages.GetString("LoginOpeningNextPage"), viewModel.ProgressMessage);
            Assert.False(viewModel.CancelCommand.CanExecute());
        }
        finally
        {
            release.TrySetResult();
            await submitted;
        }

        Assert.False(await submitted);
        Assert.Empty(viewModel.ProgressMessage);
        Assert.Equal(Messages.GetString("LoginNavigationFailed"), viewModel.Message);
        Assert.Equal(1, loader.NextAttempts);
        Assert.Same(loginPage, Assert.Single(region.ActiveViews));
        Assert.True(viewModel.HasPendingNavigation);
        Assert.False(viewModel.CanEditCredentials);
        Assert.Empty(viewModel.Login.Password);
        Assert.True(viewModel.ConfirmCommand.CanExecute());

        if (switchAccount is { } shouldSwitchAccount)
        {
            var canConfirm = new List<(bool OnUiThread, bool CanExecute)>();
            viewModel.ConfirmCommand.CanExecuteChanged += (_, _) =>
                canConfirm.Add((loginPage.Dispatcher.CheckAccess(), viewModel.ConfirmCommand.CanExecute()));

            if (shouldSwitchAccount)
            {
                await Task.Run(() => authentication.LoginAsync("other-user", "test-password", token), token);
            }
            else
            {
                await authentication.LogoutAsync();
            }
            await loginPage.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);

            Assert.False(viewModel.HasPendingNavigation);
            Assert.Equal(1, loader.NextAttempts);
            Assert.Same(loginPage, Assert.Single(region.ActiveViews));
            Assert.Equal(Messages.GetString("LoginSessionChanged"), viewModel.Message);
            Assert.False(viewModel.ConfirmCommand.CanExecute());
            Assert.True(viewModel.CanEditCredentials);
            Assert.Equal((true, false), Assert.Single(canConfirm));
        }
        else
        {
            Assert.True(await viewModel.SubmitAsync());
            Assert.Equal(2, loader.NextAttempts);
            Assert.Same(loader.NextPage, Assert.Single(region.ActiveViews));
            Assert.Empty(viewModel.Message);
        }

        Assert.Equal(switchAccount == true ? 2 : 1, authentication.LoginAttempts);
        Assert.False(viewModel.HasPendingNavigation);
    }

    private sealed class TestLoginViewModel(IAuthenticationService authentication, IRegionManager regionManager, IBlobCache cache)
        : LoginViewModel(authentication, regionManager)
    {
        protected override IBlobCache RememberedAccountCache => cache;

        public ButtonResult? ClosedWith { get; private set; }

        protected override void Close(IDialogResult result) => ClosedWith = result.Result;

        public Task<bool> SubmitAsync() => ConfirmAsync();

        public void ConfigureActions(Action next, Action cancel)
        {
            NextAction = next;
            CancelAction = cancel;
        }
    }

    private sealed class LoginContentLoader(ContentControl loginPage) : IRegionNavigationContentLoader
    {
        public object NextPage { get; } = new();
        public int NextAttempts { get; private set; }

        public object LoadContent(IRegion region, NavigationContext context)
        {
            if (context.Uri.OriginalString == "Login")
            {
                region.Add(loginPage);
                return loginPage;
            }

            NextAttempts++;
            if (NextAttempts == 1) throw new InvalidOperationException("Test login navigation failure.");

            region.Add(NextPage);
            return NextPage;
        }
    }
}
