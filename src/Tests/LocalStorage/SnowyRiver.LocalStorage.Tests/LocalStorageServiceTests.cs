using System.Text.Json;
using Akavache;
using Akavache.SystemTextJson;
using SnowyRiver.ComponentModel.NotifyPropertyChanged;
using SnowyRiver.LocalStorage.Akavache;
using SnowyRiver.LocalStorage.Interface;

namespace SnowyRiver.LocalStorage.Tests;

public class LocalStorageServiceTests
{
    [Fact]
    public async Task StorageCallbackCanWriteAnIdleKey()
    {
        var token = TestContext.Current.CancellationToken;
        LocalStorageService service = null!;
        var committed = new List<string>();
        var provider = new StorageProviderStub
        {
            Write = async data =>
            {
                if (data == "outer") await service.SetItemAsStringAsync("independent", "inner", token);
                committed.Add(data);
            }
        };
        service = new LocalStorageService(new Serializer.JsonSerializer(new()), provider);

        await service.SetItemAsStringAsync("shared", "outer", token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(["inner", "outer"], committed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReentrantStorageCallbackFailsBeforeItCanWaitForItsOwnWrite(bool refresh)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        watchdog.CancelAfter(TimeSpan.FromSeconds(2));
        var token = watchdog.Token;
        LocalStorageService service = null!;
        LocalStorageValueProvider<int> value = null!;
        var committed = new List<string>();
        var provider = new StorageProviderStub
        {
            Write = async data =>
            {
                if (data == "1")
                {
                    if (refresh) await value.RefreshAsync(token);
                    else await service.SetItemAsStringAsync("shared", "2", token);
                }
                committed.Add(data);
            }
        };
        service = new LocalStorageService(new Serializer.JsonSerializer(new()), provider);
        value = new LocalStorageValueProvider<int>(service, "shared");

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetItemAsStringAsync("shared", "1", token).AsTask());
        await service.SetItemAsStringAsync("shared", "3", token);
        Assert.Equal(["3"], committed);
    }

    [Fact]
    public async Task OrderedWritesAndRefreshRecoverFromCanceledAndFailedSavesOverMultipleRounds()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        for (var round = 0; round < 16; round++)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancelWaiting = CancellationTokenSource.CreateLinkedTokenSource(token);
            var failOld = round % 2 == 0;
            var writes = new List<string>();
            var persisted = "0";
            var storage = new StorageProviderStub
            {
                Read = () => ValueTask.FromResult<string?>(persisted),
                Write = async data =>
                {
                    if (data == "1")
                    {
                        started.SetResult();
                        await release.Task.WaitAsync(token);
                        if (failOld) throw new IOException("Injected failure in the active write.");
                    }
                    if (data == "3") throw new IOException("Injected failure in a queued write.");
                    persisted = data;
                    writes.Add(data);
                }
            };
            var serializer = new Serializer.JsonSerializer(new());
            var first = new LocalStorageService(serializer, storage);
            var second = new LocalStorageService(serializer, storage);
            var latest = new LocalStorageValueProvider<int>(second, "shared") { Value = 4 };
            var reader = new LocalStorageValueProvider<int>(first, "shared");
            var oldSave = first.SetItemAsync("shared", 1, token).AsTask();
            await started.Task.WaitAsync(token);
            var canceled = second.SetItemAsync("shared", 2, cancelWaiting.Token).AsTask();
            var failing = first.SetItemAsync("shared", 3, token).AsTask();
            var newer = latest.SaveAsync(token);
            var refresh = reader.RefreshAsync(token);
            try
            {
                await cancelWaiting.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(token));
                Assert.False(newer.IsCompleted);
                Assert.False(refresh.IsCompleted);
                Assert.Equal(0, storage.Reads);
            }
            finally
            {
                release.SetResult();
            }

            if (failOld)
                await Assert.ThrowsAsync<IOException>(() => oldSave.WaitAsync(token));
            else
                await oldSave.WaitAsync(token);
            await Assert.ThrowsAsync<IOException>(() => failing.WaitAsync(token));
            await Task.WhenAll(newer, refresh).WaitAsync(token);
            Assert.Equal(failOld ? ["4"] : ["1", "4"], writes);
            Assert.Equal(4, reader.Value);
            await second.SetItemAsync("shared", 5, token).AsTask().WaitAsync(token);
            Assert.Equal(5, await first.GetItemAsync<int>("shared", token));
        }
    }

    [Fact]
    public async Task ReadAndRemoveDoNotCheckExistenceFirst()
    {
        var token = TestContext.Current.CancellationToken;
        var provider = new StorageProviderStub();
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), provider);

        Assert.Equal("value", await service.GetItemAsStringAsync("existing", token));
        Assert.Null(await service.GetItemAsStringAsync("missing", token));
        await service.RemoveItemAsync("existing", token);
        await service.RemoveItemAsync("missing", token);

        Assert.Equal(2, provider.Reads);
        Assert.Equal(2, provider.Removals);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task ValueProviderRejectsMissingKeysBeforeUsingStorage(string? key)
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new StorageProviderStub();
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<string>(service, key);

        await Assert.ThrowsAsync<InvalidOperationException>(() => value.InitializeAsync(token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => value.SaveAsync(token));
        Assert.Equal(0, storage.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValueProviderUsesEitherTheConfiguredOrOverriddenKey(bool useOverride)
    {
        var token = TestContext.Current.CancellationToken;
        using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), new LocalStorageProvider(cache));
        var value = useOverride ? new DerivedValueProvider(service) : new LocalStorageValueProvider<string>(service, "configured");
        var expectedKey = useOverride ? "overridden" : "configured";

        value.Value = "saved value";
        await value.SaveAsync(token);
        Assert.Equal("saved value", await service.GetItemAsync<string>(expectedKey, token));

        value.Value = "temporary value";
        await value.InitializeAsync(token);
        Assert.Equal("saved value", value.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavesUseTheValueCapturedWhenQueued(bool firstSaveFails)
    {
        var token = TestContext.Current.CancellationToken;
        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new List<string>();
        var storage = new StorageProviderStub
        {
            Write = async data =>
            {
                if (data == "1") await firstWrite.Task;
                written.Add(data);
            }
        };
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<int>(service, "number") { Value = 1 };

        var firstSave = value.SaveAsync(token);
        value.Value = 2;
        var secondSave = value.SaveAsync(token);
        value.Value = 3;

        if (firstSaveFails)
        {
            firstWrite.SetException(new IOException("The first write failed."));
            await Assert.ThrowsAsync<IOException>(() => firstSave);
        }
        else
        {
            firstWrite.SetResult();
            await firstSave;
        }
        await secondSave.WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.Equal(firstSaveFails ? ["2"] : ["1", "2"], written);
        Assert.Equal(3, value.Value);
    }

    [Fact]
    public async Task QueuedSaveSerializesMutableValuesBeforeWaiting()
    {
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<int>();
        var storage = new StorageProviderStub
        {
            Write = async data =>
            {
                var number = JsonSerializer.Deserialize<MutableValue>(data)!.Number;
                if (number == 1) await release.Task;
                writes.Add(number);
            }
        };
        var service = new LocalStorageService(new Serializer.JsonSerializer(new()), storage);
        var provider = new LocalStorageValueProvider<MutableValue>(service, "mutable") { Value = new() { Number = 1 } };
        var first = provider.SaveAsync(token);
        var pendingValue = new MutableValue { Number = 2 };
        provider.Value = pendingValue;
        var second = provider.SaveAsync(token);
        pendingValue.Number = 3;
        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.Equal([1, 2], writes);
    }

    [Fact]
    public async Task RefreshThatOverlapsAnotherProviderCommitUsesTheLatestStoredValue()
    {
        var token = TestContext.Current.CancellationToken;
        var oldRead = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = "1";
        var reads = 0;
        var storage = new StorageProviderStub
        {
            Read = () => ++reads == 1 ? new(oldRead.Task) : ValueTask.FromResult<string?>(persisted),
            Write = data =>
            {
                persisted = data;
                return ValueTask.CompletedTask;
            }
        };
        var serializer = new Serializer.JsonSerializer(new());
        var reader = new LocalStorageValueProvider<int>(new LocalStorageService(serializer, storage), "shared");
        var writer = new LocalStorageService(serializer, storage);

        var refresh = reader.RefreshAsync(token);
        await writer.SetItemAsync("shared", 2, token);
        oldRead.SetResult("1");
        await refresh.WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.Equal(2, reader.Value);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task CancelingSnapshotPreparationReleasesTheQueueEvenIfTheSerializerKeepsRunning()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var slow = new GatedSerializer(ignoreCancellation: true);
        var writes = new List<string>();
        var storage = new StorageProviderStub { Write = data => { writes.Add(data); return ValueTask.CompletedTask; } };
        var service = new LocalStorageService(slow, storage);
        var older = service.SetItemAsync("number", 1, cancellation.Token).AsTask();
        try
        {
            await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => older.WaitAsync(TimeSpan.FromSeconds(5), token));
            await service.SetItemAsStringAsync("number", "2", token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(["2"], writes);
        }
        finally
        {
            slow.Release.SetResult();
        }
    }

    [Fact]
    public async Task DifferentAkavacheProvidersSerializeWritesToTheSameCache()
    {
        var token = TestContext.Current.CancellationToken;
        using var cache = new InMemoryBlobCache(new SystemJsonSerializer());
        var slow = new GatedSerializer();
        var firstService = new LocalStorageService(slow, new LocalStorageProvider(cache));
        var secondService = new LocalStorageService(new Serializer.JsonSerializer(new()), new LocalStorageProvider(cache));
        var first = new LocalStorageValueProvider<int>(firstService, "shared") { Value = 1 };
        var older = first.SaveAsync(token);
        Task newer = Task.CompletedTask;
        try
        {
            await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            newer = secondService.SetItemAsync("shared", 2, token).AsTask();
            Assert.False(newer.IsCompleted);
        }
        finally
        {
            slow.Release.SetResult();
            await Task.WhenAll(older, newer).WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        Assert.Equal(2, await secondService.GetItemAsync<int>("shared", token));
    }

    private sealed class MutableValue
    {
        public int Number { get; set; }
    }

    private sealed class GatedSerializer(bool ignoreCancellation = false) : Serializer.Interfaces.IJsonSerializer
    {
        private readonly Serializer.JsonSerializer _serializer = new(new());
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string> SerializeAsync<T>(T data, CancellationToken cancellationToken)
        {
            Entered.SetResult();
            await Release.Task.WaitAsync(ignoreCancellation ? CancellationToken.None : cancellationToken);
            return await _serializer.SerializeAsync(data, cancellationToken);
        }

        public Task<T?> DeserializeAsync<T>(string? data, CancellationToken cancellationToken) =>
            _serializer.DeserializeAsync<T>(data, cancellationToken);
    }

    [Fact]
    public async Task ProvidersSharingAStorageKeySaveInCallOrder()
    {
        var token = TestContext.Current.CancellationToken;
        var continueFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = "0";
        var storage = new StorageProviderStub
        {
            Read = () => ValueTask.FromResult<string?>(persisted),
            Write = async data =>
            {
                if (data == "1") await continueFirstWrite.Task;
                persisted = data;
            }
        };
        var serializer = new Serializer.JsonSerializer(new JsonSerializerOptions());
        var first = new LocalStorageValueProvider<int>(new LocalStorageService(serializer, storage), "number") { Value = 1 };
        var second = new LocalStorageValueProvider<long>(new LocalStorageService(serializer, storage), "number") { Value = 2 };

        var firstSave = first.SaveAsync(token);
        var secondSave = second.SaveAsync(token);
        var refresh = first.RefreshAsync(token);
        try
        {
            Assert.False(secondSave.IsCompleted);
            Assert.Equal(0, storage.Reads);
        }
        finally
        {
            continueFirstWrite.SetResult();
            await Task.WhenAll(firstSave, secondSave, refresh).WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.Equal("2", persisted);
        Assert.Equal(2, first.Value);
    }

    [Fact]
    public async Task CancelingAQueuedSaveStillKeepsLaterSavesBehindTheActiveWrite()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new List<string>();
        var storage = new StorageProviderStub
        {
            Write = async data =>
            {
                if (data == "1") await firstWrite.Task;
                written.Add(data);
            }
        };
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<int>(service, "number") { Value = 1 };

        var firstSave = value.SaveAsync(token);
        Task lastSave;
        try
        {
            value.Value = 2;
            var canceledSave = value.SaveAsync(cancellation.Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => canceledSave.WaitAsync(TimeSpan.FromSeconds(5), token));

            value.Value = 3;
            lastSave = value.SaveAsync(token);
        }
        finally
        {
            firstWrite.SetResult();
        }

        await Task.WhenAll(firstSave, lastSave).WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(["1", "3"], written);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshReadsThePersistedValueAfterAnEarlierSaveFinishes(bool saveFails)
    {
        var token = TestContext.Current.CancellationToken;
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = "0";
        var storage = new StorageProviderStub
        {
            Read = () => ValueTask.FromResult<string?>(persisted),
            Write = async data =>
            {
                await write.Task;
                persisted = data;
            }
        };
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<int>(service, "number") { Value = 1 };

        var save = value.SaveAsync(token);
        var refresh = value.RefreshAsync(token);
        var readsWhileSaving = storage.Reads;

        if (saveFails)
        {
            write.SetException(new IOException("The save failed."));
            await Assert.ThrowsAsync<IOException>(() => save);
        }
        else
        {
            write.SetResult();
            await save;
        }
        await refresh.WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.Equal(saveFails ? 0 : 1, value.Value);
        Assert.Equal(0, readsWhileSaving);
        Assert.Equal(1, storage.Reads);
    }

    [Fact]
    public async Task AnEarlierRefreshCannotOverwriteTheValueCapturedByASave()
    {
        var token = TestContext.Current.CancellationToken;
        var read = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = new StorageProviderStub
        {
            Read = () => new ValueTask<string?>(read.Task),
            Write = _ => ValueTask.CompletedTask
        };
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<int>(service, "number") { Value = 1 };

        var refresh = value.RefreshAsync(token);
        try
        {
            await value.SaveAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            read.SetResult("0");
        }
        await refresh;

        Assert.Equal(1, value.Value);
    }

    [Fact]
    public async Task CancelingARefreshWaitingForASaveSkipsTheStorageRead()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = new StorageProviderStub { Write = _ => new ValueTask(write.Task) };
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<int>(service, "zero") { Value = 1 };

        var save = value.SaveAsync(token);
        try
        {
            var refresh = value.RefreshAsync(cancellation.Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => refresh.WaitAsync(TimeSpan.FromSeconds(5), token));
        }
        finally
        {
            write.SetResult();
        }
        await save;

        Assert.Equal(0, storage.Reads);
        Assert.Equal(1, value.Value);
    }

    [Theory]
    [InlineData("absent", 25)]
    [InlineData("missing", 25)]
    [InlineData("zero", 0)]
    public async Task ValueProviderDistinguishesMissingEntriesFromStoredZero(string key, int expected)
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new StorageProviderStub();
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<int>(service, key, defaultValue: 25);

        await value.InitializeAsync(token);

        Assert.Equal(expected, value.Value);
        Assert.Equal(1, storage.Reads);
    }

    [Fact]
    public async Task ValueProviderSupportsServicesThatReturnClrDefaultsForMissingEntries()
    {
        var token = TestContext.Current.CancellationToken;
        var service = new LegacyStorageService();
        var missing = new LocalStorageValueProvider<int>(service, "missing", defaultValue: 25);
        var stored = new LocalStorageValueProvider<int>(service, "zero", defaultValue: 25);

        await missing.InitializeAsync(token);
        await stored.InitializeAsync(token);

        Assert.Equal(25, missing.Value);
        Assert.Equal(0, stored.Value);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("null")]
    public async Task RefreshPublishesOnlyTheFinalValueWhenUsingTheDefault(string key)
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new StorageProviderStub();
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<string>(service, key, defaultValue: "fallback") { Value = "previous" };
        var published = new List<string?>();
        value.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(value.Value)) published.Add(value.Value);
        };

        await value.RefreshAsync(token);
        await value.RefreshAsync(token);

        Assert.Equal("fallback", Assert.Single(published));
        Assert.Equal("fallback", value.Value);
        Assert.Equal(2, storage.Reads);
    }

    [Fact]
    public async Task InvalidStoredDataLeavesTheCurrentValueInPlace()
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new StorageProviderStub();
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<int>(service, "corrupt", defaultValue: 25) { Value = 10 };

        await Assert.ThrowsAsync<JsonException>(() => value.RefreshAsync(token));

        Assert.Equal(10, value.Value);
        Assert.Equal(1, storage.Reads);
    }

    [Fact]
    public async Task SlowerRefreshCannotOverwriteASecondRefresh()
    {
        var token = TestContext.Current.CancellationToken;
        var firstRead = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new Queue<Task<string?>>([firstRead.Task, Task.FromResult<string?>("2")]);
        var storage = new StorageProviderStub { Read = () => new ValueTask<string?>(reads.Dequeue()) };
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<int>(service, "number");
        var published = new List<int>();
        value.PropertyChanged += (_, _) => published.Add(value.Value);

        var firstRefresh = value.RefreshAsync(token);
        try
        {
            await value.RefreshAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            firstRead.SetResult("1");
        }
        await firstRefresh;

        Assert.Equal(2, value.Value);
        Assert.Equal(2, Assert.Single(published));
    }

    [Fact]
    public async Task InitializationPreservesEditsMadeWhileReading()
    {
        var token = TestContext.Current.CancellationToken;
        var read = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = new StorageProviderStub { Read = () => new ValueTask<string?>(read.Task) };
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<int>(service, "number") { Value = 7 };
        ValueProvider<int> editor = value;
        var published = new List<int>();
        value.PropertyChanged += (_, _) => published.Add(value.Value);

        var initialization = value.InitializeAsync(token);
        editor.Value = 8;
        editor.Value = 7;
        read.SetResult("1");
        await initialization;

        Assert.Equal(7, value.Value);
        Assert.Equal([8, 7], published);

        await value.RefreshAsync(token);
        Assert.Equal(1, value.Value);
    }

    [Fact]
    public async Task CanceledRefreshDoesNotPublishTheDefaultAfterReading()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var read = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = new StorageProviderStub { Read = () => new ValueTask<string?>(read.Task) };
        var service = new LocalStorageService(new Serializer.JsonSerializer(new JsonSerializerOptions()), storage);
        var value = new LocalStorageValueProvider<int>(service, "number", defaultValue: 7) { Value = 10 };

        var refresh = value.RefreshAsync(cancellation.Token);
        await cancellation.CancelAsync();
        read.SetResult(null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        Assert.Equal(10, value.Value);
    }

    private sealed class DerivedValueProvider(ILocalStorageService service) : LocalStorageValueProvider<string>(service)
    {
        protected override string Key => "overridden";
    }

    private sealed class LegacyStorageService : ILocalStorageService
    {
        public ValueTask<T?> GetItemAsync<T>(string key, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(default(T));

        public ValueTask<bool> ContainKeyAsync(string key, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(key == "zero");

        public ValueTask<string?> GetItemAsStringAsync(string key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask RemoveItemAsync(string key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask SetItemAsync<T>(string key, T data, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask SetItemAsStringAsync(string key, string data, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class StorageProviderStub : ILocalStorageProvider
    {
        public Func<ValueTask<string?>>? Read { get; init; }
        public Func<string, ValueTask>? Write { get; init; }
        public int Reads { get; private set; }
        public int Removals { get; private set; }

        public ValueTask<bool> ContainKeyAsync(string key, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("A read or removal must not first check for existence.");

        public ValueTask<string?> GetItemAsync(string key, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (Read is { } read) return read();

            return key switch
            {
                "missing" => ValueTask.FromException<string?>(new KeyNotFoundException()),
                "absent" => ValueTask.FromResult<string?>(null),
                "zero" => ValueTask.FromResult<string?>("0"),
                "null" => ValueTask.FromResult<string?>("null"),
                "corrupt" => ValueTask.FromResult<string?>("{invalid-json"),
                _ => ValueTask.FromResult<string?>("value")
            };
        }

        public ValueTask RemoveItemAsync(string key, CancellationToken cancellationToken = default)
        {
            Removals++;
            return key == "missing"
                ? ValueTask.FromException(new KeyNotFoundException())
                : ValueTask.CompletedTask;
        }

        public ValueTask SetItemAsync(string key, string data, CancellationToken cancellationToken = default)
            => Write?.Invoke(data) ?? throw new NotSupportedException();
    }
}
