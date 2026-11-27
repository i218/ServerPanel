using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using ServerPanel.App.ViewModels;
using ServerPanel.Connection;
using System.Text.Json;

namespace ServerPanel.App.Views;

public partial class SecuritySettingsView : UserControl
{
    public SecuritySettingsView() => InitializeComponent();
    private async void CreateOwnerKey(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not SecuritySettingsViewModel model || TopLevel.GetTopLevel(this) is not { } window) return;
        try
        {
            var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Save a new encrypted owner key", SuggestedFileName = "serverpanel-owner.pem", DefaultExtension = "pem" });
            if (file?.TryGetLocalPath() is { } path) await model.CreateOwnerKeyAsync(path);
            else model.KeyPassword = "";
        }
        catch { model.KeyPassword = ""; model.SettingsStatus = "Key file selection failed."; }
    }
    private async void CopyInvitation(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not SecuritySettingsViewModel model || string.IsNullOrEmpty(model.InvitationToken)) return;
        try { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) { await clipboard.SetTextAsync(model.InvitationToken); model.AccountStatus = "Invitation token copied. Send it securely to its intended device."; } }
        catch { model.AccountStatus = "Clipboard unavailable."; }
    }
    private async void CopyTrust(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not SecuritySettingsViewModel model || !model.AccountsAvailable) return;
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                var info = new AccountServerInfo(Guid.Parse(model.InstanceId), AccountCrypto.OwnerId(model.OwnerPublicKey), model.IssuerPublicKey);
                await clipboard.SetTextAsync(JsonSerializer.Serialize(info, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
                model.SettingsStatus = "Public trust configuration copied. Verify/transfer it through a trusted channel.";
            }
        }
        catch { model.SettingsStatus = "Could not copy the public configuration."; }
    }
    private void GenerateAgentKey(object? sender, RoutedEventArgs args)
    { if (DataContext is SecuritySettingsViewModel model) { model.AgentToken = AccountCrypto.Secret(); model.SettingsStatus = "New agent secret prepared. Configure the same secret on the relay before saving/restarting."; } }
    private async void CopyAgentKey(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not SecuritySettingsViewModel model || string.IsNullOrEmpty(model.AgentToken)) return;
        try { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) { await clipboard.SetTextAsync(model.AgentToken); model.SettingsStatus = "Agent secret copied. Configure it only on the intended relay; keep it out of client profiles."; } }
        catch { model.SettingsStatus = "Clipboard unavailable."; }
    }
}
