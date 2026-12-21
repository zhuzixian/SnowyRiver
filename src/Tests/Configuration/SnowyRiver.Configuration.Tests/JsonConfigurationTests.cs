using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SnowyRiver.Configuration.Tests;

public sealed class JsonConfigurationTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("SnowyRiver.Configuration.Tests-");

    [Fact]
    public void FirstLoadCreatesItsDirectoryAndSavesDefaults()
    {
        var path = Path.Combine(_directory.FullName, "Configs", "Nested", "settings.json");

        var config = JsonConfiguration.Load<TestConfiguration>(path);

        Assert.NotNull(config);
        Assert.Equal(path, config.Path);
        Assert.Equal(0, JsonConfiguration.Read<TestConfiguration>(path)?.Version);
    }

    [Fact]
    public async Task FirstLoadUsesTheConfigurationSavedDuringCreation()
    {
        var token = TestContext.Current.CancellationToken;
        using var release = new ManualResetEventSlim();
        var creating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newer = CreateVersion(99);
        var load = Task.Run(() => DelayedConfiguration.LoadWithCreationCallback(newer.Path, () =>
        {
            creating.SetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5), token));
        }), token);
        try
        {
            await creating.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            newer.Save();
        }
        finally
        {
            release.Set();
            await load;
        }

        Assert.Equal(99, (await load)?.Version);
        Assert.Equal(99, JsonConfiguration.Read<TestConfiguration>(newer.Path)?.Version);
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task ConcurrentFirstLoadsKeepTheirCreationCallbacksSeparate()
    {
        var token = TestContext.Current.CancellationToken;
        using var bothCreating = new Barrier(2);
        var loads = new[] { 98, 99 }.Select(version => Task.Factory.StartNew(() =>
        {
            var saved = new TestConfiguration
            {
                Path = Path.Combine(_directory.FullName, $"settings-{version}.json"),
                Version = version,
            };
            return DelayedConfiguration.LoadWithCreationCallback(saved.Path, () =>
            {
                Assert.True(bothCreating.SignalAndWait(TimeSpan.FromSeconds(5), token));
                saved.Save();
            });
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        var loaded = await Task.WhenAll(loads);

        Assert.Equal(new[] { 98, 99 }, loaded.Select(config => Assert.IsType<DelayedConfiguration>(config).Version));
        Assert.Equal(2, _directory.GetFiles().Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewConfigurationUsesDefaultsFromItsOwnInstance(bool load)
    {
        var config = load
            ? JsonConfiguration.Load<InstanceDefaultsConfiguration>()
            : JsonConfiguration.Create<InstanceDefaultsConfiguration>();

        Assert.NotNull(config);
        Assert.Equal(config.InstancePath, config.Path);
        Assert.Same(config.InstanceOptions, config.Options);
    }

    [Fact]
    public void JsonAndToStringUseTheSameOptionsAsSave()
    {
        var config = CreateVersion(1);
        config.Description = "配置";
        config.Options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        config.Save();

        var savedJson = File.ReadAllText(config.Path);
        Assert.Equal(savedJson, config.Json);
        Assert.Equal(savedJson, config.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopiedOptionsCanBeCustomizedIndependently(bool useOriginalFirst)
    {
        var original = new JsonConfigurationOptions { CreateNew = false, SaveNew = false };
        if (useOriginalFirst)
        {
            CreateVersion(1).Save(original);
        }

        var copy = new JsonConfigurationOptions(original);
        Assert.Equal(original.CreateNew, copy.CreateNew);
        Assert.Equal(original.SaveNew, copy.SaveNew);
        Assert.Single(copy.SerializerOptions.Converters);

        copy.SerializerOptions.WriteIndented = false;
        copy.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        copy.SerializerOptions.Converters.Clear();

        Assert.True(original.SerializerOptions.WriteIndented);
        Assert.Null(original.SerializerOptions.PropertyNamingPolicy);
        Assert.Single(original.SerializerOptions.Converters);
    }

    [Fact]
    public async Task QueuedSavesRecoverFromCanceledAndFailedPredecessorsOverMultipleRounds()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var unrelatedPath = Path.Combine(_directory.FullName, "independent.json");
        for (var round = 0; round < 16; round++)
        {
            var baseline = CreateVersion(5 * round);
            baseline.Save();
            var old = CreateVersion(baseline.Version + 1);
            var canceled = CreateVersion(baseline.Version + 2);
            var failing = CreateVersion(baseline.Version + 3);
            var latest = CreateVersion(baseline.Version + 4);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            using var cancelWaiting = CancellationTokenSource.CreateLinkedTokenSource(token);
            var failOld = round % 2 == 0;
            old.BeforeSave += _ =>
            {
                started.SetResult();
                release.Wait(token);
                if (failOld) throw new IOException("Injected failure before serialization.");
            };
            var failSerialization = new JsonConfigurationOptions();
            failSerialization.SerializerOptions.Converters.Insert(0, new TestIntConverter(
                () => throw new JsonException("Injected serialization failure.")));

            var olderSave = Task.Run(() => old.SaveAsync(token), token);
            Task newestSave;
            try
            {
                await started.Task.WaitAsync(token);
                var canceledSave = canceled.SaveAsync(cancelWaiting.Token);
                var failedSave = failing.SaveAsync(failSerialization, token);
                newestSave = latest.SaveAsync(token);
                Assert.False(newestSave.IsCompleted);

                await cancelWaiting.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledSave.WaitAsync(token));
                await Assert.ThrowsAsync<JsonException>(() => failedSave.WaitAsync(token));
                await baseline.SaveAsync(unrelatedPath, token).WaitAsync(token);
                Assert.Equal(baseline.Version, JsonConfiguration.Read<TestConfiguration>(baseline.Path)?.Version);
            }
            finally
            {
                release.Set();
            }

            if (failOld)
                await Assert.ThrowsAsync<IOException>(() => olderSave.WaitAsync(token));
            else
                await olderSave.WaitAsync(token);
            await newestSave.WaitAsync(token);

            var saved = JsonConfiguration.Read<TestConfiguration>(latest.Path);
            Assert.Equal(latest.Version, saved?.Version);
            Assert.Equal(latest.Description, saved?.Description);
            Assert.Equal(2, _directory.GetFiles().Length);
        }
    }

    [Fact]
    public async Task FailedReplacementLeavesThePreviousFileAndAllowsRetry()
    {
        if (!OperatingSystem.IsWindows()) return;
        var token = TestContext.Current.CancellationToken;
        var first = CreateVersion(1);
        first.Save();
        var retry = CreateVersion(2);

        using (File.Open(first.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => retry.SaveAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal(1, JsonConfiguration.Read<TestConfiguration>(first.Path)?.Version);
            Assert.Single(_directory.GetFiles());
        }

        await retry.SaveAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(2, JsonConfiguration.Read<TestConfiguration>(first.Path)?.Version);
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task PreCanceledSaveSkipsSaveEventsAndKeepsThePreviousValue()
    {
        var config = CreateVersion(1);
        config.Save();
        config.Version = 2;
        var beforeSave = 0;
        var afterSave = 0;
        config.BeforeSave += _ => beforeSave++;
        config.AfterSave += _ => afterSave++;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => config.SaveAsync(new CancellationToken(canceled: true)));

        Assert.Equal(0, beforeSave);
        Assert.Equal(0, afterSave);
        Assert.Equal(1, JsonConfiguration.Read<TestConfiguration>(config.Path)?.Version);
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task CancellationDuringSerializationKeepsThePreviousCommit()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var config = CreateVersion(1);
        config.Save();
        config.Version = 2;
        var options = new JsonConfigurationOptions();
        options.SerializerOptions.Converters.Insert(0, new TestIntConverter(cancellation.Cancel));
        var afterSave = 0;
        config.AfterSave += _ => afterSave++;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => config.SaveAsync(options, cancellation.Token));

        Assert.Equal(0, afterSave);
        Assert.Equal(1, JsonConfiguration.Read<TestConfiguration>(config.Path)?.Version);
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task CancellationWhileWaitingToCommitCleansUpBeforeTheLockIsReleased()
    {
        var config = CreateVersion(1);
        config.Save();
        var savedJson = File.ReadAllText(config.Path);
        config.Version = 2;
        var afterSave = 0;
        config.AfterSave += _ => afterSave++;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var fileLock = JsonConfiguration.GetFileLock(config.Path);
        await fileLock.WaitAsync(deadline.Token);
        Task? saving = null;

        try
        {
            saving = Task.Run(() => config.SaveAsync(cancellation.Token), deadline.Token);
            await WaitForClosedTemporaryFileAsync(config.Path, deadline.Token);
            Assert.False(saving.IsCompleted);

            cancellation.Cancel();

            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                saving.WaitAsync(TimeSpan.FromSeconds(2), deadline.Token));
            Assert.Equal(cancellation.Token, error.CancellationToken);
            Assert.Equal(0, afterSave);
            Assert.Equal(savedJson, File.ReadAllText(config.Path));
            Assert.Single(_directory.GetFiles());
        }
        finally
        {
            cancellation.Cancel();
            fileLock.Release();
            if (saving is not null)
            {
                try
                {
                    await saving.WaitAsync(deadline.Token);
                }
                catch (OperationCanceledException ex) when (ex.CancellationToken == cancellation.Token)
                {
                }
            }
        }
    }

    private async Task WaitForClosedTemporaryFileAsync(string destination, CancellationToken cancellationToken)
    {
        while (true)
        {
            var temporaryFile = _directory.EnumerateFiles().SingleOrDefault(file => file.FullName != destination);
            if (temporaryFile is not null)
            {
                try
                {
                    using var stream = temporaryFile.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (stream.Length > 0)
                    {
                        return;
                    }
                }
                catch (IOException)
                {
                    // The serializer still owns the file until it is ready for commit.
                }
            }

            await Task.Delay(10, cancellationToken);
        }
    }

    [Fact]
    public void SerializationFailureKeepsThePreviousCommit()
    {
        var config = CreateVersion(1);
        config.Save();
        config.Version = 2;
        var options = new JsonConfigurationOptions();
        var failure = new InvalidOperationException("test serialization failure");
        options.SerializerOptions.Converters.Insert(0, new TestIntConverter(() => throw failure));

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => config.Save(options)));

        Assert.Equal(1, JsonConfiguration.Read<TestConfiguration>(config.Path)?.Version);
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task NestedSaveOfTheSameFileFailsAndTheNextSaveCanCommit()
    {
        var token = TestContext.Current.CancellationToken;
        var first = CreateVersion(1);
        first.BeforeSave += _ => CreateVersion(2).Save();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.Run(() => first.SaveAsync(token), token).WaitAsync(TimeSpan.FromSeconds(5), token));

        await CreateVersion(3).SaveAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(3, JsonConfiguration.Read<TestConfiguration>(first.Path)?.Version);
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task ConcurrentCrossFileSaveCallbacksCannotDeadlockEachOther()
    {
        var token = TestContext.Current.CancellationToken;
        var first = CreateVersion(1);
        var second = CreateVersion(2);
        second.Path = Path.Combine(_directory.FullName, "other.json");
        using var bothStarted = new Barrier(2);
        first.BeforeSave += _ =>
        {
            Assert.True(bothStarted.SignalAndWait(TimeSpan.FromSeconds(5), token));
            CreateVersion(3).Save(second.Path);
        };
        second.BeforeSave += _ =>
        {
            Assert.True(bothStarted.SignalAndWait(TimeSpan.FromSeconds(5), token));
            CreateVersion(4).Save(first.Path);
        };

        var failures = await Task.WhenAll(
            Task.Run(() => Record.Exception(first.Save), token),
            Task.Run(() => Record.Exception(second.Save), token)).WaitAsync(TimeSpan.FromSeconds(10), token);
        Assert.Contains(failures, error => error is InvalidOperationException);
        Assert.All(failures, error => Assert.True(error is null or InvalidOperationException));

        CreateVersion(5).Save(first.Path);
        CreateVersion(6).Save(second.Path);
        Assert.Equal(5, JsonConfiguration.Read<TestConfiguration>(first.Path)?.Version);
        Assert.Equal(6, JsonConfiguration.Read<TestConfiguration>(second.Path)?.Version);
    }

    [Fact]
    public async Task NewerSaveCommitsAfterAnOlderSlowSerializer()
    {
        var token = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var options = new JsonConfigurationOptions();
        options.SerializerOptions.Converters.Insert(0, new TestIntConverter(() =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10), token));
        }));
        var older = Task.Run(() => CreateVersion(1).SaveAsync(options, token), token);
        Task newer = Task.CompletedTask;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            newer = CreateVersion(2).SaveAsync(token);
            Assert.False(newer.IsCompleted);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(older, newer).WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        Assert.Equal(2, JsonConfiguration.Read<TestConfiguration>(CreateVersion(0).Path)?.Version);
    }

    [Fact]
    public async Task SynchronousSaveCanFollowAnAsyncSaveOnTheSameSynchronizationContext()
    {
        var token = TestContext.Current.CancellationToken;
        using var releaseFirst = new ManualResetEventSlim();
        var firstReserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synchronousSaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synchronousSaveFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new PausedSynchronizationContext();
        var first = CreateVersion(1);
        var second = CreateVersion(2);
        var third = CreateVersion(3);
        first.BeforeSave += _ =>
        {
            firstReserved.SetResult();
            releaseFirst.Wait(token);
        };
        third.BeforeSave += _ => synchronousSaveStarted.SetResult();
        var firstSave = Task.Run(first.Save, token);
        Task? secondSave = null;
        var uiThread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                secondSave = second.SaveAsync(token);
                third.Save();
                synchronousSaveFinished.SetResult();
            }
            catch (Exception error)
            {
                synchronousSaveFinished.TrySetException(error);
            }
        }) { IsBackground = true };

        try
        {
            await firstReserved.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            uiThread.Start();
            await synchronousSaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            releaseFirst.Set();

            // The caller cannot service its synchronization context while it is inside Save().
            await synchronousSaveFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(3, JsonConfiguration.Read<TestConfiguration>(first.Path)?.Version);
        }
        finally
        {
            releaseFirst.Set();
            context.Resume();
            await firstSave.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (secondSave is not null)
                await secondSave.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
    }

    [Fact]
    public async Task ConcurrentFirstSavesLeaveOneCompleteConfiguration()
    {
        var token = TestContext.Current.CancellationToken;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writers = Enumerable.Range(1, 24).Select(version => Task.Run(async () =>
        {
            var config = CreateVersion(version);
            await start.Task.WaitAsync(token);
            if (version % 2 == 0)
                await config.SaveAsync(token);
            else
                config.Save();
        }, token)).ToArray();

        start.SetResult();
        await Task.WhenAll(writers);

        var stored = JsonConfiguration.Read<TestConfiguration>(CreateVersion(0).Path);
        Assert.NotNull(stored);
        Assert.InRange(stored.Version, 1, writers.Length);
        Assert.Equal($"version {stored.Version}", stored.Description);
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task ReadsDuringReplacementAlwaysSeeACompleteVersion()
    {
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = CreateVersion(0);
        first.Save();
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var config = JsonConfiguration.Read<TestConfiguration>(first.Path);
                Assert.NotNull(config);
                Assert.Equal($"version {config.Version}", config.Description);
                readStarted.TrySetResult();
            }
        }, token);

        try
        {
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            for (var version = 1; version <= 30; version++)
            {
                await CreateVersion(version).SaveAsync(token);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await reader;
        }

        Assert.Equal(30, JsonConfiguration.Read<TestConfiguration>(first.Path)?.Version);
        Assert.Single(_directory.GetFiles());
    }

    [Theory]
    [InlineData("utf-8", false)]
    [InlineData("utf-8", true)]
    [InlineData("utf-16", true)]
    [InlineData("utf-16BE", true)]
    [InlineData("utf-32", true)]
    [InlineData("utf-32BE", true)]
    public async Task ReadAcceptsUtf8AndExistingUnicodeConfigurations(string encodingName, bool hasPreamble)
    {
        var token = TestContext.Current.CancellationToken;
        var config = CreateVersion(3);
        var encoding = hasPreamble ? Encoding.GetEncoding(encodingName) : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await File.WriteAllTextAsync(config.Path, """{"Version":3,"Description":"旧配置"}""", encoding, token);

        var options = new JsonConfigurationOptions();
        var stored = JsonConfiguration.Load<TestConfiguration>(config.Path, options);

        Assert.NotNull(stored);
        Assert.Same(options, stored.Options);
        Assert.Equal("旧配置", stored.Description);
        Assert.Equal(3, stored.Version);
    }

    [Fact]
    public async Task ReadPreservesTheTextReaderReplacementForInvalidUtf8()
    {
        var token = TestContext.Current.CancellationToken;
        var path = CreateVersion(3).Path;
        byte[] bytes = [.. "{\"Version\":3,\"Description\":\"甲"u8, 0xff, .. "乙\"}"u8];
        await File.WriteAllBytesAsync(path, bytes, token);

        var stored = JsonConfiguration.Read<TestConfiguration>(path);

        Assert.NotNull(stored);
        Assert.Equal("甲\uFFFD乙", stored.Description);
    }

    [Fact]
    public void ReadAcceptsLargeUtf8Configuration()
    {
        var config = CreateVersion(3);
        config.Description = new string('甲', 40_000);
        config.Save();

        var stored = JsonConfiguration.Read<TestConfiguration>(config.Path);

        Assert.NotNull(stored);
        Assert.Equal(3, stored.Version);
        Assert.Equal(config.Description, stored.Description);
    }

    [Fact]
    public async Task LoadDoesNotReplaceAnExistingJsonNullWithDefaults()
    {
        var path = CreateVersion(0).Path;
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, "null", token);

        Assert.Null(JsonConfiguration.Load<TestConfiguration>(path));
        Assert.Equal("null", await File.ReadAllTextAsync(path, token));
    }

    [Fact]
    public async Task LoadingMalformedJsonPreservesTheFile()
    {
        var token = TestContext.Current.CancellationToken;
        var path = CreateVersion(0).Path;
        const string malformedJson = "{";
        await File.WriteAllTextAsync(path, malformedJson, token);

        Assert.Throws<JsonException>(() => JsonConfiguration.Load<TestConfiguration>(path));

        Assert.Equal(malformedJson, await File.ReadAllTextAsync(path, token));
        Assert.Single(_directory.GetFiles());
    }

    private TestConfiguration CreateVersion(int version)
        => new()
        {
            Path = Path.Combine(_directory.FullName, "settings.json"),
            Version = version,
            Description = $"version {version}",
        };

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class TestConfiguration : JsonConfiguration
    {
        public int Version { get; set; }
        public string Description { get; set; } = string.Empty;
    }

    private sealed class DelayedConfiguration : JsonConfiguration
    {
        private static readonly AsyncLocal<Action?> CreationCallback = new();
        public int Version { get; set; } = 7;

        internal static DelayedConfiguration? LoadWithCreationCallback(string path, Action callback)
        {
            var previous = CreationCallback.Value;
            CreationCallback.Value = callback;
            try
            {
                return Load<DelayedConfiguration>(path);
            }
            finally
            {
                CreationCallback.Value = previous;
            }
        }

        protected override void OnCreating() => CreationCallback.Value?.Invoke();
    }

    private sealed class InstanceDefaultsConfiguration : JsonConfiguration
    {
        internal string InstancePath { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
        internal JsonConfigurationOptions InstanceOptions { get; } = new() { SaveNew = false };

        protected override string DefaultPath => InstancePath;
        protected override JsonConfigurationOptions DefaultOptions => InstanceOptions;
    }

    private sealed class TestIntConverter(Action writing) : JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetInt32();

        public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
        {
            writing();
            writer.WriteNumberValue(value);
        }
    }

    private sealed class PausedSynchronizationContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _pending = new();
        private bool _resumed;

        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (_pending)
            {
                if (!_resumed)
                {
                    _pending.Enqueue((callback, state));
                    return;
                }
            }

            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }

        public void Resume()
        {
            lock (_pending)
            {
                _resumed = true;
                while (_pending.TryDequeue(out var item))
                    ThreadPool.QueueUserWorkItem(_ => item.Callback(item.State));
            }
        }
    }
}
