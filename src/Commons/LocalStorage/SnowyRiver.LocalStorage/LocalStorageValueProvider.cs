using SnowyRiver.ComponentModel.NotifyPropertyChanged;
using SnowyRiver.LocalStorage.Interface;

namespace SnowyRiver.LocalStorage;
public class LocalStorageValueProvider<T>
    : ValueProvider<T>, ILocalStorageValueProvider<T>
{
    private readonly ILocalStorageService _localStorageService;
    private readonly object _valueGate = new();
    private T? _value;
    private long _valueRevision;

    public LocalStorageValueProvider(
        ILocalStorageService localStorageService,
        string? key = null,
        T? defaultValue = default)
    {
        _localStorageService = localStorageService;
        Key = string.IsNullOrWhiteSpace(key) ? null : key;

        if (defaultValue != null)
        {
            DefaultValue = defaultValue;
        }
    }


    public virtual async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await RefreshAsync(cancellationToken);
    }

    public virtual async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        var key = GetStorageKey();
        cancellationToken.ThrowIfCancellationRequested();
        var queue = LocalStorageSaveQueue.For(_localStorageService);

        LocalStorageSaveQueue.WriteReservation reservation;
        T? value;
        lock (_valueGate)
        {
            reservation = queue.ReserveWrite(key);
            value = _value;
            _valueRevision++;
        }

        using (reservation)
        {
            // Capture serialized data before awaiting a preceding save.
            var service = _localStorageService as LocalStorageService;
            var snapshot = service is null ? null : await service.SerializeItemAsync(value, cancellationToken);
            await reservation.Previous.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (service is null)
                await _localStorageService.SetItemAsync(key, value, cancellationToken);
            else
                await service.WriteSerializedItemAsync(key, snapshot!, cancellationToken);
        }
    }

    public virtual async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var key = GetStorageKey();
        cancellationToken.ThrowIfCancellationRequested();
        var queue = LocalStorageSaveQueue.For(_localStorageService);
        long revision;
        lock (_valueGate)
        {
            revision = ++_valueRevision;
        }

        var defaultValue = DefaultValue;
        while (true)
        {
            using var observation = queue.ObserveRefresh(key);
            await observation.PendingSaves.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentRevision(revision)) return;
            if (!observation.IsCurrent) continue;

            var value = await _localStorageService.GetItemOrDefaultAsync(key, defaultValue, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (UpdateValue(value, revision, observation)) return;
        }
    }

    public sealed override T? Value
    {
        get
        {
            lock (_valueGate)
            {
                return _value;
            }
        }
        set => UpdateValue(value);
    }

    public T? DefaultValue
    {
        get; 
        set;
    }

    protected virtual string? Key { get; }

    private bool IsCurrentRevision(long revision)
    {
        lock (_valueGate)
            return _valueRevision == revision;
    }

    private bool UpdateValue(T? value, long? refreshRevision = null,
        LocalStorageSaveQueue.RefreshObservation? observation = null)
    {
        lock (_valueGate)
        {
            // A newer refresh, edit, or save can make a pending read obsolete.
            if (refreshRevision is long revision && revision != _valueRevision) return true;
            if (observation is { IsCurrent: false }) return false;
            if (EqualityComparer<T?>.Default.Equals(_value, value)) return true;

            _value = value;
            _valueRevision++;
        }

        RaisePropertyChanged(nameof(Value));
        return true;
    }

    private string GetStorageKey()
    {
        var key = Key;
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("Configure a storage key before loading or saving a value.");

        return key;
    }
}
