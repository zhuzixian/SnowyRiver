using SnowyRiver.ComponentModel.NotifyPropertyChanged.FluentValidation;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using SnowyRiver.ComponentModel.NotifyPropertyChanged;

namespace SnowyRiver.WorkFlows;
public class WorkFlow<TKey, TState, TStepKey, TStep, TStepState>
    : ValidatableNotifyPropertyChangedObject<WorkFlow<TKey, TState, TStepKey, TStep, TStepState>>
     where TStep : WorkStep<TStepKey, TStepState>

{
    public TKey Id
    {
        get;
        set => SetProperty(ref field, value);
    } = default!;

    [TrackHistory]
    public string Name
    {
        get;
        set => SetProperty(ref field, value);
    } = string.Empty;

    [TrackHistory]
    public ObservableCollection<TStep> Steps
    {
        get;
        set => SetProperty(ref field, value);
    } = [];

    [TrackHistory]
    public bool Enable
    {
        get;
        set => SetProperty(ref field, value);
    } = true;

    [JsonIgnore]
    public DateTime? StartTime
    {
        get;
        set => SetProperty(ref field, value);
    }

    [JsonIgnore]
    public DateTime? EndTime
    {
        get;
        set => SetProperty(ref field, value);
    }

    [JsonIgnore]
    public TState? State
    {
        get;
        set => SetProperty(ref field, value);
    }
}
