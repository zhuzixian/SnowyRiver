using SnowyRiver.Commons.Abstractions;

namespace SnowyRiver.ComponentModel.NotifyPropertyChanged;

public class ValueProvider<T> : NotifyPropertyChangedObject, IValueProvider<T>
{
    private T? _value;

    public ValueProvider()
    {
    }

    public ValueProvider(T? t)
    {
        SetProperty(ref _value, t, nameof(Value));
    }

    public virtual T? Value
    {
        get => _value;
        set => SetProperty(ref _value, value);
    }
}
