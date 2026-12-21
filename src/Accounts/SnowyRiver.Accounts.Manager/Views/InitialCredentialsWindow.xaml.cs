using System;
using System.Windows;
using StartupResources = SnowyRiver.Accounts.Manager.Properties.Resources;

#nullable enable

namespace SnowyRiver.Accounts.Manager.Views;

public partial class InitialCredentialsWindow : Window
{
    private readonly bool _replacingLegacyPassword;

    public InitialCredentialsWindow(InitialCredentialSetup setup)
    {
        InitializeComponent();
        _replacingLegacyPassword = setup == InitialCredentialSetup.ReplaceLegacyPassword;
        Title = Text("InitialCredentialsTitle");
        Instructions.Text = Text(_replacingLegacyPassword ? "InitialCredentialsReplace" : "InitialCredentialsCreate");
        CurrentPasswordPanel.Visibility = _replacingLegacyPassword ? Visibility.Visible : Visibility.Collapsed;
        CurrentLabel.Content = Text("InitialCredentialsCurrent");
        NewLabel.Content = Text("InitialCredentialsNew");
        ConfirmLabel.Content = Text("InitialCredentialsConfirm");
        SaveButton.Content = Text("InitialCredentialsSave");
        CancelButton.Content = Text("InitialCredentialsCancel");
        Loaded += (_, _) => (_replacingLegacyPassword ? CurrentBox : NewBox).Focus();
    }

    internal string? CurrentPassword => _replacingLegacyPassword ? CurrentBox.Password : null;
    internal string NewPassword => NewBox.Password;

    internal void ClearPasswords()
    {
        CurrentBox.Clear();
        NewBox.Clear();
        ConfirmBox.Clear();
    }

    private void OnSave(object sender, RoutedEventArgs args)
    {
        if (DbMigrator.IsAcceptableInitialPassword(NewPassword)
            && string.Equals(NewPassword, ConfirmBox.Password, StringComparison.Ordinal)
            && (!_replacingLegacyPassword || !string.IsNullOrEmpty(CurrentPassword)))
        {
            DialogResult = true;
            return;
        }

        ValidationMessage.Text = Text("InitialCredentialsInvalid");
    }

    private static string Text(string key) => StartupResources.ResourceManager.GetString(key) ?? string.Empty;
}
