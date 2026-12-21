using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using SnowyRiver.ComponentModel.NotifyPropertyChanged;

namespace SnowyRiver.Configuration;
public abstract class JsonConfiguration:TrackedNotifyPropertyChangedObject
{
    private const int MaxDirectReadBytes = 64 * 1024;
    private static readonly SemaphoreSlim[] FileLocks = Enumerable.Range(0, 32)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly Dictionary<string, Task> PendingCommits = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private JsonConfigurationOptions? _options;

    [JsonIgnore] 
    public string Path { get; set; } = string.Empty;

    protected virtual string DefaultPath => $"Configs/{GetType().Name}.json";

    [JsonIgnore] 
    public JsonConfigurationOptions Options
    {
        get => LazyInitializer.EnsureInitialized(ref _options, static () => new());
        set => Volatile.Write(ref _options, value);
    }

    protected virtual JsonConfigurationOptions DefaultOptions => GlobalOptions;

    [JsonIgnore]
    public static JsonConfigurationOptions GlobalOptions { get; set; } = new();

    [JsonIgnore]
    public string Json => JsonSerializer.Serialize(this, GetType(), Options.SerializerOptions);

    public event Action<JsonConfiguration>? Reading;
    public event Action<JsonConfiguration>? Creating;
    public event Action<JsonConfiguration>? Loaded;
    public event Action<JsonConfiguration>? BeforeSave;
    public event Action<JsonConfiguration>? AfterSave;

    protected virtual void OnReading() => Reading?.Invoke(this);

    protected virtual void OnCreating() => Creating?.Invoke(this);

    protected virtual void OnLoaded() => Loaded?.Invoke(this);

    protected virtual void OnBeforeSave() => BeforeSave?.Invoke(this);

    protected virtual void OnAfterSave() => AfterSave?.Invoke(this);

    public static T? Load<T>() where T : JsonConfiguration, new()
    {
        var config = new T();
        return Load(config.DefaultPath, config.DefaultOptions, config);
    }

    public static T? Load<T>(string path) where T : JsonConfiguration, new()
    {
        var config = new T();
        return Load(path, config.DefaultOptions, config);
    }

    public static T? Load<T>(JsonConfigurationOptions options) where T : JsonConfiguration, new()
    {
        var config = new T();
        return Load(config.DefaultPath, options, config);
    }

    public static T? Load<T>(string path, JsonConfigurationOptions options) where T : JsonConfiguration, new()
        => Load<T>(path, options, null);

    private static T? Load<T>(string path, JsonConfigurationOptions options, T? instance) where T : JsonConfiguration, new()
    {
        JsonContent? json;
        try
        {
            json = ReadJson(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            json = null;
        }

        T? config = null;
        if (json is { } content)
            config = Deserialize<T>(content, path, options);
        else if (options.CreateNew)
        {
            config = instance ?? new T();
            PrepareNew(config, path, options);
            if (options.SaveNew && !config.SaveFile(config.Path, config.Options, createOnly: true))
                config = Deserialize<T>(ReadJson(path), path, options);
            else
                config.ClearHistory();
        }
        config?.OnLoaded();
        return config;
    }

    public static T? Read<T>() where T : JsonConfiguration, new()
    {
        var config = new T();
        return Read<T>(config.DefaultPath, config.DefaultOptions);
    }

    public static T? Read<T>(string path) where T : JsonConfiguration, new() => Read<T>(path, new T().DefaultOptions);

    public static T? Read<T>(JsonConfigurationOptions options) where T : JsonConfiguration, new() => Read<T>(new T().DefaultPath, options);

    public static T? Read<T>(string path, JsonConfigurationOptions options) where T : JsonConfiguration, new()
        => Deserialize<T>(ReadJson(path), path, options);

    private static JsonContent ReadJson(string path)
    {
        var source = System.IO.Path.GetFullPath(path);
        var fileLock = GetFileLock(source);
        FileStream stream;
        fileLock.Wait();
        try
        {
            stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 1);
        }
        finally
        {
            fileLock.Release();
        }

        using (stream)
        {
            var length = stream.CanSeek ? stream.Length : -1;
            if (length is >= 0 and <= MaxDirectReadBytes)
            {
                // The extra byte detects growth between measuring the file and reading it.
                var buffer = new byte[(int)length + 1];
                var bytesRead = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                var bytes = buffer.AsSpan(0, bytesRead);
                if (bytesRead < buffer.Length && Utf8.IsValid(bytes))
                {
                    var preamble = Encoding.UTF8.Preamble;
                    var offset = bytes.StartsWith(preamble) ? preamble.Length : 0;
                    return new JsonContent(buffer.AsMemory(offset, bytesRead - offset), null);
                }

                stream.Position = 0;
            }

            using var reader = new StreamReader(stream);
            return new JsonContent(default, reader.ReadToEnd());
        }
    }

    private readonly record struct JsonContent(ReadOnlyMemory<byte> Utf8, string? Text);

    private static T? Deserialize<T>(JsonContent json, string path, JsonConfigurationOptions options) where T : JsonConfiguration
    {
        var config = json.Text is { } text
            ? JsonSerializer.Deserialize<T>(text, options.SerializerOptions)
            : JsonSerializer.Deserialize<T>(json.Utf8.Span, options.SerializerOptions);
        if (config != null)
        {
            config.OnReading();
            config.Path = path;
            config.Options = options;
            config.ClearHistory();
        }
        return config;
    }

    public static T Create<T>() where T : JsonConfiguration, new()
    {
        var config = new T();
        return InitializeNew(config, config.DefaultPath, config.DefaultOptions);
    }

    public static T Create<T>(string path) where T : JsonConfiguration, new()
    {
        var config = new T();
        return InitializeNew(config, path, config.DefaultOptions);
    }

    public static T Create<T>(JsonConfigurationOptions options) where T : JsonConfiguration, new()
    {
        var config = new T();
        return InitializeNew(config, config.DefaultPath, options);
    }

    public static T Create<T>(string path, JsonConfigurationOptions options) where T : JsonConfiguration, new()
        => InitializeNew(new T(), path, options);

    private static T InitializeNew<T>(T config, string path, JsonConfigurationOptions options) where T : JsonConfiguration
    {
        PrepareNew(config, path, options);
        if (options.SaveNew)
            config.Save();
        config.ClearHistory();
        return config;
    }

    private static void PrepareNew(JsonConfiguration config, string path, JsonConfigurationOptions options)
    {
        config.OnCreating();
        config.Path = path;
        config.Options = options;
    }

    public void Save() => Save(Path, Options);
    public void Save(string path) => Save(path, Options);
    public void Save(JsonConfigurationOptions options) => Save(Path, options);
    public virtual void Save(string path, JsonConfigurationOptions options)
        => SaveFile(path, options, createOnly: false);

    private bool SaveFile(string path, JsonConfigurationOptions options, bool createOnly)
    {
        var destination = System.IO.Path.GetFullPath(path);
        using (var order = new CommitOrder(destination))
        {
            OnBeforeSave();
            using var pending = CreatePendingSave(destination);
            JsonSerializer.Serialize(pending.Stream, this, GetType(), options.SerializerOptions);
            if (!pending.Commit(createOnly, order.Previous)) return false;
        }
        OnAfterSave();
        return true;
    }

    public async Task SaveAsync(CancellationToken cancellationToken) => await SaveAsync(Path, Options, cancellationToken);
    public async Task SaveAsync(string path, CancellationToken cancellationToken) => await SaveAsync(path, Options, cancellationToken);
    public async Task SaveAsync(JsonConfigurationOptions options, CancellationToken cancellationToken) => await SaveAsync(Path, options, cancellationToken);

    public virtual async Task SaveAsync(string path, JsonConfigurationOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var destination = System.IO.Path.GetFullPath(path);
        await SaveFileAsync(destination, options, cancellationToken);
        OnAfterSave();
    }

    private async Task SaveFileAsync(string destination, JsonConfigurationOptions options, CancellationToken cancellationToken)
    {
        // A synchronous save can wait for this slot on the caller's synchronization context.
        using var order = new CommitOrder(destination);
        OnBeforeSave();
        cancellationToken.ThrowIfCancellationRequested();
        var pending = CreatePendingSave(destination, useAsync: true);
        await using (pending.ConfigureAwait(false))
        {
            await JsonSerializer.SerializeAsync(pending.Stream, this, GetType(), options.SerializerOptions,
                cancellationToken).ConfigureAwait(false);
            await pending.CommitAsync(order.Previous, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static SemaphoreSlim GetFileLock(string path)
        => FileLocks[(StringComparer.OrdinalIgnoreCase.GetHashCode(path) & int.MaxValue) % FileLocks.Length];

    private static PendingSave CreatePendingSave(string destination, bool useAsync = false)
    {
        var directory = System.IO.Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = System.IO.Path.Combine(directory, System.IO.Path.GetRandomFileName());
        return new PendingSave(destination, temporaryPath, useAsync);
    }

    private sealed class CommitOrder : IDisposable
    {
        private static readonly AsyncLocal<CommitOrder?> ActiveSave = new();
        private readonly string _destination;
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _tail;
        private readonly CommitOrder? _parent;

        public CommitOrder(string destination)
        {
            _destination = destination;
            _parent = ActiveSave.Value;
            var isNested = false;
            for (var active = _parent; active is not null; active = active._parent)
            {
                if (active._finished.Task.IsCompleted) continue;
                isNested = true;
                if (PendingCommits.Comparer.Equals(destination, active._destination))
                    throw new InvalidOperationException("A configuration save cannot wait for a nested save of the same file.");
            }

            lock (PendingCommits)
            {
                Previous = PendingCommits.GetValueOrDefault(destination) ?? Task.CompletedTask;
                if (isNested && !Previous.IsCompleted)
                    throw new InvalidOperationException("A nested configuration save cannot wait for a file with a pending save.");
                _tail = Task.WhenAll(Previous, _finished.Task);
                PendingCommits[destination] = _tail;
            }
            ActiveSave.Value = this;
        }

        public Task Previous { get; }

        public void Dispose()
        {
            ActiveSave.Value = _parent;
            _finished.SetResult();
            // A canceled save can finish early. Leave its predecessor in the chain.
            if (_tail.IsCompleted)
                RemoveCompletedTail();
            else
                _ = _tail.ContinueWith(_ => RemoveCompletedTail(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private void RemoveCompletedTail()
        {
            lock (PendingCommits)
            {
                if (ReferenceEquals(PendingCommits.GetValueOrDefault(_destination), _tail))
                    PendingCommits.Remove(_destination);
            }
        }
    }

    private sealed class PendingSave(string destination, string temporaryPath, bool useAsync) : IDisposable, IAsyncDisposable
    {
        private bool _committed;

        public FileStream Stream { get; } = new(temporaryPath, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, bufferSize: 4096, useAsync);

        public bool Commit(bool createOnly, Task previous)
        {
            Stream.Dispose();
            previous.GetAwaiter().GetResult();

            var fileLock = GetFileLock(destination);
            fileLock.Wait();
            try
            {
                if (createOnly)
                {
                    try
                    {
                        File.Move(temporaryPath, destination);
                    }
                    catch (IOException) when (File.Exists(destination))
                    {
                        return false;
                    }

                    _committed = true;
                    return true;
                }

                CommitFile();
                return true;
            }
            finally
            {
                fileLock.Release();
            }
        }

        public async Task CommitAsync(Task previous, CancellationToken cancellationToken)
        {
            await Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            await Stream.DisposeAsync().ConfigureAwait(false);
            await previous.WaitAsync(cancellationToken).ConfigureAwait(false);

            var fileLock = GetFileLock(destination);
            await fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                CommitFile();
            }
            finally
            {
                fileLock.Release();
            }
        }

        private void CommitFile()
        {
            if (File.Exists(destination))
            {
                File.Replace(temporaryPath, destination, destinationBackupFileName: null);
            }
            else
            {
                try
                {
                    File.Move(temporaryPath, destination);
                }
                catch (IOException) when (File.Exists(destination))
                {
                    File.Replace(temporaryPath, destination, destinationBackupFileName: null);
                }
            }

            _committed = true;
        }

        public void Dispose()
        {
            try
            {
                Stream.Dispose();
            }
            finally
            {
                DeleteUncommittedFile();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Stream.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                DeleteUncommittedFile();
            }
        }

        private void DeleteUncommittedFile()
        {
            if (!_committed)
                File.Delete(temporaryPath);
        }
    }

    public override string ToString() => Json;
}
