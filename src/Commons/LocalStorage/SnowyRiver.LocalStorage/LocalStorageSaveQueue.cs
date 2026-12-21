using System.Runtime.CompilerServices;
using SnowyRiver.LocalStorage.Interface;

namespace SnowyRiver.LocalStorage;

internal sealed class LocalStorageSaveQueue
{
    private static readonly ConditionalWeakTable<object, LocalStorageSaveQueue> Queues = new();
    private static readonly AsyncLocal<WriteReservation?> ActiveWrite = new();
    private readonly Dictionary<string, (Task Tail, int Count)> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<RefreshObservation>> _refreshes = new(StringComparer.Ordinal);

    public static LocalStorageSaveQueue For(ILocalStorageService service)
    {
        object storage = service is LocalStorageService localStorage ? localStorage.StorageIdentity : service;
        return Queues.GetValue(storage, static _ => new LocalStorageSaveQueue());
    }

    public WriteReservation ReserveWrite(string key)
    {
        lock (_pending)
        {
            _pending.TryGetValue(key, out var pending);
            var previous = pending.Tail ?? Task.CompletedTask;
            ThrowIfNestedWait(previous);
            var reservation = new WriteReservation(this, key, previous, ActiveWrite.Value);
            // A canceled save still leaves later saves behind the active write.
            _pending[key] = (Task.WhenAll(previous, reservation.Completion), pending.Count + 1);
            if (_refreshes.Remove(key, out var refreshes))
            {
                foreach (var refresh in refreshes) refresh.Invalidate();
            }
            ActiveWrite.Value = reservation;
            return reservation;
        }
    }

    public RefreshObservation ObserveRefresh(string key)
    {
        lock (_pending)
        {
            _pending.TryGetValue(key, out var pending);
            ThrowIfNestedWait(pending.Tail);
            var observation = new RefreshObservation(this, key, pending.Tail ?? Task.CompletedTask);
            if (!_refreshes.TryGetValue(key, out var refreshes))
                _refreshes.Add(key, refreshes = []);
            refreshes.Add(observation);
            return observation;
        }
    }

    public sealed class RefreshObservation(LocalStorageSaveQueue queue, string key, Task pendingSaves) : IDisposable
    {
        private volatile bool _invalidated;
        public Task PendingSaves { get; } = pendingSaves;
        public bool IsCurrent => !_invalidated;
        public void Invalidate() => _invalidated = true;

        public void Dispose()
        {
            lock (queue._pending)
            {
                if (queue._refreshes.TryGetValue(key, out var refreshes) && refreshes.Remove(this) && refreshes.Count == 0)
                    queue._refreshes.Remove(key);
            }
        }
    }

    private static void ThrowIfNestedWait(Task? pending)
    {
        if (pending is null || pending.IsCompleted) return;

        // A storage callback can use an idle key. It cannot wait on a queue whose
        // active operation may be waiting for this callback to finish.
        for (var active = ActiveWrite.Value; active is not null; active = active.Parent)
        {
            if (!active.Completion.IsCompleted)
                throw new InvalidOperationException("A local storage callback cannot wait on a pending write.");
        }
    }

    public sealed class WriteReservation(LocalStorageSaveQueue queue, string key, Task previous, WriteReservation? parent)
        : IDisposable
    {
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Previous { get; } = previous;
        internal Task Completion => _completed.Task;
        internal WriteReservation? Parent { get; } = parent;

        public void Dispose()
        {
            ActiveWrite.Value = Parent;
            _completed.SetResult();
            queue.Complete(key);
        }
    }

    private void Complete(string key)
    {
        lock (_pending)
        {
            var pending = _pending[key];
            if (pending.Count == 1)
                _pending.Remove(key);
            else
                _pending[key] = (pending.Tail, pending.Count - 1);
        }
    }
}
