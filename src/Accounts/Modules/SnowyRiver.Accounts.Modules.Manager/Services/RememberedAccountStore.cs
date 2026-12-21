using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Akavache;
using SnowyRiver.Accounts.Modules.Manager.Models;

namespace SnowyRiver.Accounts.Modules.Manager.Services;

internal static class RememberedAccountStore
{
    private static readonly SemaphoreSlim CacheLock = new(1, 1);

    public static async Task<string?> LoadAsync(IBlobCache cache, string legacyKey, bool enabled,
        CancellationToken cancellationToken)
    {
        await CacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var userNameKey = legacyKey + ".UserName";
            var savedUserName = enabled
                ? await cache.GetObject<string>(userNameKey)
                    .Catch<string?, KeyNotFoundException>(_ => Observable.Return<string?>(null))
                    .ToTask(cancellationToken).ConfigureAwait(false)
                : null;

            if (enabled && savedUserName is null)
            {
                var legacy = await cache.GetObject<Login>(legacyKey)
                    .Catch<Login?, KeyNotFoundException>(_ => Observable.Return<Login?>(null))
                    .Catch<Login?, JsonException>(_ => Observable.Return<Login?>(null))
                    .Catch<Login?, InvalidOperationException>(_ => Observable.Return<Login?>(null))
                    .ToTask(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(legacy?.UserName))
                {
                    savedUserName = legacy.UserName;
                    await cache.InsertObject(userNameKey, savedUserName)
                        .ToTask(cancellationToken).ConfigureAwait(false);
                }
            }

            await cache.InvalidateObject<Login>(legacyKey).ToTask(cancellationToken).ConfigureAwait(false);
            return savedUserName;
        }
        finally
        {
            CacheLock.Release();
        }
    }

    public static async Task SaveAsync(IBlobCache cache, string legacyKey, string? userName,
        CancellationToken cancellationToken)
    {
        await CacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var userNameKey = legacyKey + ".UserName";
            if (string.IsNullOrWhiteSpace(userName))
            {
                await cache.InvalidateObject<Login>(legacyKey).ToTask(cancellationToken).ConfigureAwait(false);
                await cache.InvalidateObject<string>(userNameKey).ToTask(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await cache.InsertObject(userNameKey, userName).ToTask(cancellationToken).ConfigureAwait(false);
                await cache.InvalidateObject<Login>(legacyKey).ToTask(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            CacheLock.Release();
        }
    }
}
