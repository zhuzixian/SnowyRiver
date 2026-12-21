using SnowyRiver.ComponentModel.NotifyPropertyChanged;

using System.Text.Json.Serialization;

namespace SnowyRiver.Accounts.Modules.Manager.Models;
public class Login : NotifyPropertyChangedObject
{
    public string UserName
    {
        get;
        set => SetProperty(ref field, value);
    } = string.Empty;

    [JsonIgnore]
    public string Password
    {
        get;
        set => SetProperty(ref field, value);
    } = string.Empty;
}
