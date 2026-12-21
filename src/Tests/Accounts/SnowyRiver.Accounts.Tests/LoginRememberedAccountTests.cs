using System.Reactive.Linq;
using System.Text.Json;
using Akavache;
using Akavache.SystemTextJson;
using Prism.Navigation.Regions;
using ReactiveUI.Primitives.Concurrency;
using SnowyRiver.Accounts.Modules.Manager.ViewModels;

namespace SnowyRiver.Accounts.Tests;

public sealed class LoginRememberedAccountTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LeavingLoginDiscardsThePendingAccountRead(bool dialog)
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(async () =>
        {
            using var cache = new DelayedAccountCache();
            var viewModel = new TestLoginViewModel(cache);
            var loading = viewModel.LoadRememberedAccountAsync(token);
            try
            {
                await cache.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                if (dialog)
                    viewModel.OnDialogClosed();
                else
                    viewModel.OnNavigatedFrom(new NavigationContext(null!, new Uri("Login", UriKind.Relative)));

                cache.AccountName.SetResult("old-user");
                await loading.WaitAsync(TimeSpan.FromSeconds(3), token);

                Assert.Empty(viewModel.Login.UserName);
                Assert.False(viewModel.RememberMe);
            }
            finally
            {
                cache.AccountName.TrySetResult("old-user");
                await loading;
            }
        }, token);
    }

    [Fact]
    public Task NewerAccountReadSupersedesAnOlderRead()
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(async () =>
        {
            using var firstCache = new DelayedAccountCache();
            using var secondCache = new DelayedAccountCache();
            var viewModel = new TestLoginViewModel(firstCache);
            var first = viewModel.LoadRememberedAccountAsync(token);
            Task? second = null;
            try
            {
                await firstCache.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                viewModel.Cache = secondCache;
                second = viewModel.LoadRememberedAccountAsync(token);

                firstCache.AccountName.SetResult("old-user");
                await first.WaitAsync(TimeSpan.FromSeconds(3), token);
                Assert.Empty(viewModel.Login.UserName);

                await secondCache.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                secondCache.AccountName.SetResult("new-user");
                await second.WaitAsync(TimeSpan.FromSeconds(3), token);
                Assert.Equal("new-user", viewModel.Login.UserName);
                Assert.True(viewModel.RememberMe);
            }
            finally
            {
                firstCache.AccountName.TrySetResult("old-user");
                secondCache.AccountName.TrySetResult("new-user");
                await first;
                if (second is not null) await second;
            }
        }, token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DelayedAutofillRespectsEditsRevertedWhileReading(bool editUserName)
    {
        var token = TestContext.Current.CancellationToken;
        return WpfTestThread.RunAsync(async () =>
        {
            using var cache = new DelayedAccountCache();
            var viewModel = new TestLoginViewModel(cache);
            var loading = viewModel.LoadRememberedAccountAsync(token);
            try
            {
                await cache.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
                if (editUserName)
                {
                    viewModel.Login.UserName = "manual-user";
                    viewModel.Login.UserName = string.Empty;
                }
                else
                {
                    viewModel.RememberMe = true;
                    viewModel.RememberMe = false;
                }

                cache.AccountName.SetResult("saved-user");
                await loading.WaitAsync(TimeSpan.FromSeconds(3), token);

                Assert.Equal(editUserName ? string.Empty : "saved-user", viewModel.Login.UserName);
                Assert.False(viewModel.RememberMe);
            }
            finally
            {
                cache.AccountName.TrySetResult("saved-user");
                await loading;
            }
        }, token);
    }

    private sealed class TestLoginViewModel(IBlobCache cache) : LoginViewModel(new TestAuthenticationService(), new RegionManager())
    {
        public IBlobCache Cache { get; set; } = cache;
        protected override IBlobCache RememberedAccountCache => Cache;

        public Task LoadRememberedAccountAsync(CancellationToken token) => LoadRememberUserAsync(token);
    }

    private sealed class DelayedAccountCache() : InMemoryBlobCacheBase(ImmediateSequencer.Instance, new SystemJsonSerializer()), IBlobCache
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> AccountName { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        IObservable<byte[]?> IBlobCache.Get(string key, Type type)
            => type == typeof(string) ? Observable.FromAsync<byte[]?>(ReadAccountAsync) : base.Get(key, type);

        private async Task<byte[]?> ReadAccountAsync(CancellationToken token)
        {
            Started.TrySetResult();
            return JsonSerializer.SerializeToUtf8Bytes(await AccountName.Task.WaitAsync(token));
        }
    }
}
