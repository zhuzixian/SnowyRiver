using System.Reflection;
using System.Text.Json.Serialization;

namespace SnowyRiver.ComponentModel.NotifyPropertyChanged;

using System.Runtime.CompilerServices;

public class TrackedNotifyPropertyChangedObject : NotifyPropertyChangedObject
{
    private readonly Dictionary<string, bool> _propertyTrackingCache = new();
    private readonly Stack<PropertyChangeRecord> _undoStack = new();
    private readonly Stack<PropertyChangeRecord> _redoStack = new();
    private bool _isUndoRedoOperation;

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    /// <summary>
    /// Gets the undo history as a read-only collection.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<PropertyChangeRecord> UndoHistory => _undoStack.ToList().AsReadOnly();

    /// <summary>
    /// Gets the redo history as a read-only collection.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<PropertyChangeRecord> RedoHistory => _redoStack.ToList().AsReadOnly();

    /// <summary>
    /// Gets the previous value of a specific property from the undo history.
    /// </summary>
    public object? GetPreviousValue(string? propertyName)
    {
        if (propertyName == null)
        {
            return null;
        }

        var record = _undoStack.FirstOrDefault(r => r.PropertyName == propertyName);
        return record?.Value;
    }

    /// <summary>
    /// Peeks at the most recent undo record without removing it.
    /// </summary>
    public PropertyChangeRecord? PeekUndoRecord()
    {
        return _undoStack.TryPeek(out var record) ? record : null;
    }

    /// <summary>
    /// Peeks at the most recent redo record without removing it.
    /// </summary>
    public PropertyChangeRecord? PeekRedoRecord()
    {
        return _redoStack.TryPeek(out var record) ? record : null;
    }

    /// <summary>
    /// Sets the property value and tracks history. Call this in property setters for proper undo/redo support.
    /// </summary>
    /// <typeparam name="T">Type of the property.</typeparam>
    /// <param name="field">Reference to the property's backing field.</param>
    /// <param name="value">The new value to set.</param>
    /// <param name="propertyName">The property name (automatically provided by CallerMemberName).</param>
    /// <returns>True if the value was changed, false otherwise.</returns>
    protected override bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        var previousValue = field;
        if (!TryUpdateValue(ref field, value)) return false;

        if (_isUndoRedoOperation || propertyName is null || !ShouldTrackProperty(propertyName))
        {
            RaisePropertyChanged(propertyName);
            return true;
        }

        _undoStack.Push(new PropertyChangeRecord(propertyName, previousValue));
        _redoStack.Clear();
        RaisePropertyChanged(propertyName);
        RaiseHistoryChanged();
        return true;
    }

    public bool ShouldTrackProperty(string? propertyName)
    {
        if (propertyName == null) return false;

        if (_propertyTrackingCache.TryGetValue(propertyName, out var shouldTrack))
            return shouldTrack;

        var property = GetType().GetProperty(propertyName);
        shouldTrack = property?.GetCustomAttribute<TrackHistoryAttribute>() != null;
        _propertyTrackingCache[propertyName] = shouldTrack;
        return shouldTrack;
    }

    public void Undo() => ReplayHistory(_undoStack, _redoStack);

    public void Redo() => ReplayHistory(_redoStack, _undoStack);

    private void ReplayHistory(Stack<PropertyChangeRecord> source, Stack<PropertyChangeRecord> destination)
    {
        if (_isUndoRedoOperation || !source.TryPeek(out var record)) return;

        _isUndoRedoOperation = true;
        try
        {
            var property = GetType().GetProperty(record.PropertyName);
            if (property?.CanWrite != true)
            {
                source.Pop();
                return;
            }

            var currentValue = property.GetValue(this);
            property.SetValue(this, record.Value);

            // A property change callback may have cleared the history during the replay.
            if (!source.TryPeek(out var currentRecord) || !ReferenceEquals(currentRecord, record)) return;

            destination.Push(record with { Value = currentValue });
            source.Pop();
            RaiseHistoryChanged();
        }
        finally
        {
            _isUndoRedoOperation = false;
        }
    }

    public void ClearHistory()
    {
        _undoStack.Clear();
        _redoStack.Clear();
        RaiseHistoryChanged();
    }

    private void RaiseHistoryChanged()
    {
        RaisePropertyChanged(nameof(UndoHistory));
        RaisePropertyChanged(nameof(CanUndo));
        RaisePropertyChanged(nameof(RedoHistory));
        RaisePropertyChanged(nameof(CanRedo));
    }

    public record PropertyChangeRecord(string PropertyName, object? Value);
}

[AttributeUsage(AttributeTargets.Property)]
public class TrackHistoryAttribute : Attribute { }

