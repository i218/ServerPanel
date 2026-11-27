using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ServerPanel.App.Services;
using ServerPanel.Connection;
using ServerPanel.Security;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ServerPanel.App.ViewModels;
using ServerPanel.App.Views;

namespace ServerPanel.Tests;

public sealed class AccountGuiTests
{
    private static readonly Guid Instance = Guid.Parse("d878b5e1-4622-4cff-92a3-3863bb9ed966");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static ECDsa Key() => ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static AccountReply Operate(AccountAuthority authority, ECDsa key, string kind, object data)
    {
        var op = new AccountOperation(Guid.NewGuid(), Instance, kind, JsonSerializer.Serialize(data, Json), DateTimeOffset.UtcNow.AddSeconds(55),
            AccountCrypto.PublicKey(key), AccountCrypto.Hash(AccountCrypto.Secret()), null, "");
        return authority.Handle(AccountCrypto.SignOperation(op, key), "test");
    }
    private static string Login(AccountAuthority authority, ECDsa key, Guid id)
    {
        using var challenge = AccountClient.RequireData(Operate(authority, key, "challenge", new { userId = id }));
        using var login = AccountClient.RequireData(Operate(authority, key, "login", new { challengeId = challenge.RootElement.GetProperty("challengeId").GetGuid(), nonce = challenge.RootElement.GetProperty("nonce").GetString(), device = "GUI test" }));
        return login.RootElement.GetProperty("token").GetString()!;
    }
    [Fact]
    public void LocalInvitationsAreCancelableAndCannotGrantOwner()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key(); using var guest = Key();
        using var authority = new AccountAuthority(fixture.File("accounts.db"), Instance, AccountCrypto.PublicKey(owner));
        Assert.Throws<ArgumentException>(() => authority.CreateLocalInvitation(AccountCrypto.PublicKey(guest), "Guest", "owner"));
        var token = authority.CreateLocalInvitation(AccountCrypto.PublicKey(guest), "Guest", "operator");
        var invite = Assert.Single(authority.ReadLocalAdministration().Invitations);
        Assert.Equal(AccountCrypto.Hash(token), invite.Id);
        authority.CancelLocalInvitation(invite.Id);
        Assert.Equal("Failed", Operate(authority, guest, "redeem", new { invitationToken = token }).Status);
        Assert.True(Assert.Single(authority.ReadLocalAdministration().Invitations).Invite.Used);
        Assert.Contains(authority.ReadLocalAdministration().Audit, row => row.Source == "local-gui" && row.Event == "local:cancel-invite");
    }
    [Fact]
    public void LocalRoleChangesAndDisableRevokeSessionsWithoutResettingIdentity()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key(); using var guest = Key();
        var path = fixture.File("accounts.db");
        using var authority = new AccountAuthority(path, Instance, AccountCrypto.PublicKey(owner), sessionMinutes: 30, invitationHours: 2);
        var invitation = authority.CreateLocalInvitation(AccountCrypto.PublicKey(guest), "Guest", "operator");
        Assert.InRange((Assert.Single(authority.ReadLocalAdministration().Invitations).Invite.ExpiresAtUtc - DateTimeOffset.UtcNow).TotalHours, 1.99, 2.01);
        using var member = AccountClient.RequireData(Operate(authority, guest, "redeem", new { invitationToken = invitation }));
        var user = member.RootElement.GetProperty("userId").GetGuid(); var token = Login(authority, guest, user);
        Assert.InRange((authority.ValidateSession(token)!.ExpiresAtUtc - DateTimeOffset.UtcNow).TotalMinutes, 29.9, 30.1);
        authority.UpdateLocalUser(user, "Renamed", "viewer", false);
        Assert.Null(authority.ValidateSession(token));
        var next = Login(authority, guest, user); Assert.Equal("viewer", authority.ValidateSession(next)!.Role);
        authority.RevokeLocalSession(authority.ValidateSession(next)!.SessionId); Assert.Null(authority.ValidateSession(next));
        var third = Login(authority, guest, user); authority.RevokeLocalUserSessions(user); Assert.Null(authority.ValidateSession(third));
        var fourth = Login(authority, guest, user); authority.UpdateLocalUser(user, "Renamed", "viewer", true); Assert.Null(authority.ValidateSession(fourth));
        Assert.Equal("Failed", Operate(authority, guest, "challenge", new { userId = user }).Status);
        Assert.Throws<ArgumentException>(() => authority.UpdateLocalUser(authority.OwnerId, "Root", "viewer", true));
        authority.UpdateLocalUser(user, "Renamed", "viewer", false);
        Assert.Null(authority.ValidateSession(fourth)); Assert.NotNull(authority.ValidateSession(Login(authority, guest, user)));
        using var reopened = new AccountAuthority(path, Instance, AccountCrypto.PublicKey(owner));
        Assert.Equal(authority.IssuerPublicKey, reopened.IssuerPublicKey); Assert.Null(reopened.ValidateSession(token));
    }
    [Fact]
    public void GuiSettingsRoundTripProtectedSecretsAndRejectIdentityDowngradeAndCorruption()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key(); using var other = Key();
        var database = fixture.File("panel.db");
        using var authority = new AccountAuthority(Path.Combine(database + ".security", "accounts.db"), Instance, AccountCrypto.PublicKey(owner));
        var settings = new RemoteAccessSettings(true, false, Instance.ToString(), AccountCrypto.PublicKey(owner), "https://panel.example.com", "https://relay.example.com/", AccountCrypto.Secret(), false, SessionMinutes: 30);
        Assert.Throws<InvalidOperationException>(() => (settings with { AccountsEnabled = false }).Save(database, settings));
        Assert.Throws<InvalidOperationException>(() => (settings with { OwnerPublicKey = AccountCrypto.PublicKey(other) }).Save(database, settings));
        Assert.Throws<ArgumentException>(() => (settings with { RelayUrls = "http://public.example.com/" }).Save(database, settings));
        Assert.Throws<ArgumentException>(() => (settings with { PerIpLimit = 0 }).Save(database, settings));
        settings.Save(database, settings);
        var path = RemoteAccessSettings.SettingsPath(database); var protectedBytes = File.ReadAllBytes(path);
        Assert.DoesNotContain(settings.AgentToken, Encoding.UTF8.GetString(protectedBytes));
        var original = settings.EnvironmentValues().Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            RemoteAccessSettings.ApplySaved(database);
            Assert.Equal(settings, RemoteAccessSettings.FromEnvironment()); Assert.Null(PanelRemoteOptions.FromEnvironment());
            File.WriteAllBytes(path, protectedBytes[..^4]);
            Assert.Throws<CryptographicException>(() => RemoteAccessSettings.ApplySaved(database));
            Assert.Equal(settings, RemoteAccessSettings.FromEnvironment());
        }
        finally { foreach (var entry in original) Environment.SetEnvironmentVariable(entry.Key, entry.Value); }
    }
    [Theory]
    [InlineData(0, "just now")]
    [InlineData(-30, "just now")]
    [InlineData(59, "59s ago")]
    [InlineData(60, "1m 0s ago")]
    [InlineData(37213, "10h 20m ago")]
    [InlineData(86401, "1d 0h ago")]
    public void ActivityAgeUsesReadableUnits(int seconds, string expected)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(expected, HumanTime.Ago(now.AddSeconds(-seconds), now));
    }
    [Fact]
    public async Task MessageTabRemainsVisibleWithoutScrollingPastLongCommandHistory()
    {
        await using var session = UiTestSession.Start();
        await session.Dispatch(() =>
        {
            var registry = new HostRegistry(); registry.RecordHeartbeat("test", new("Test", SessionId: Guid.NewGuid().ToString("N")));
            for (var i = 0; i < 20; i++) registry.EnqueueCommand("test", "stop");
            registry.RecordMessage("test", new("Players online: confirm shutdown."));
            using var manager = new ManagedServiceManager(null);
            using var model = new MainWindowViewModel(registry, manager, startStatusTimer: false);
            var window = new MainWindow { DataContext = model };
            try
            {
                window.Show(); model.HostActivityTabIndex = 1;
                for (var i = 0; i < 5; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
                var tabs = window.FindControl<TabControl>("HostActivityTabs")!;
                Assert.Equal(1, tabs.SelectedIndex);
                var message = tabs.GetVisualDescendants().OfType<TextBlock>().Single(row => row.Text == "Players online: confirm shutdown.");
                var point = message.TranslatePoint(default, window)!.Value;
                Assert.InRange(point.Y, 0, window.Height - message.Bounds.Height);
                Assert.DoesNotContain(tabs.GetVisualDescendants().OfType<TextBlock>(), row => row.Text?.StartsWith("STOP ·") == true && row.IsVisible);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }
    [Fact]
    public async Task AccountEditorKeepsDraftAcrossRefreshAndOwnerKeyCanBeCreatedWithoutCli()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key(); using var guest = Key();
        using var authority = new AccountAuthority(fixture.File("accounts.db"), Instance, AccountCrypto.PublicKey(owner));
        var invitation = authority.CreateLocalInvitation(AccountCrypto.PublicKey(guest), "Guest", "viewer");
        using var member = AccountClient.RequireData(Operate(authority, guest, "redeem", new { invitationToken = invitation }));
        var user = member.RootElement.GetProperty("userId").GetGuid();
        await using var session = UiTestSession.Start();
        await session.Dispatch<bool>(async () =>
        {
            using var model = new SecuritySettingsViewModel(fixture.File("panel.db"), authority);
            await model.RefreshAsync(); model.SelectedUser = model.Users.Single(row => row.Id == user.ToString());
            Assert.Equal("Guest", model.UserName); model.UserName = "Unsaved draft";
            var selectedRow = model.SelectedUser;
            await model.RefreshAsync(); Assert.Equal("Unsaved draft", model.UserName); Assert.Same(selectedRow, model.SelectedUser);
            model.UserRole = "operator"; await model.SaveUserCommand.ExecuteAsync(null);
            Assert.Equal("operator", authority.ReadLocalAdministration().Users.Single(row => row.Id == user).Role);
            var keyPath = fixture.File("new-owner.pem");
            using var setup = new SecuritySettingsViewModel(fixture.File("new-installation.db"), null)
            { KeyPassword = "a long test password", KeyPasswordConfirmation = "a long test password" };
            await setup.CreateOwnerKeyAsync(keyPath);
            using var imported = ECDsa.Create(); imported.ImportFromEncryptedPem(await File.ReadAllTextAsync(keyPath), "a long test password");
            Assert.Equal(AccountCrypto.PublicKey(imported), setup.OwnerPublicKey);
            Assert.True(setup.AccountsEnabled); Assert.Empty(setup.KeyPassword); Assert.Empty(setup.KeyPasswordConfirmation);
            setup.KeyPassword = setup.KeyPasswordConfirmation = "another test password";
            await setup.CreateOwnerKeyAsync(keyPath); // Never overwrite an existing key.
            Assert.Equal(AccountCrypto.PublicKey(imported), setup.OwnerPublicKey);
            Assert.Contains("never overwritten", setup.SettingsStatus);
            return true;
        }, CancellationToken.None);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ServerPanel.AccountGui.Tests", Guid.NewGuid().ToString("N"));
        public string File(string name) => Path.Combine(_root, name);
        public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    }
}
