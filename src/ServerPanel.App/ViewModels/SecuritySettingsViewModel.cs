using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerPanel.App.Services;
using ServerPanel.Connection;
using ServerPanel.Security;

namespace ServerPanel.App.ViewModels;

public sealed partial class SecurityRow(string id, string label) : ObservableObject
{
    public string Id { get; } = id;
    [ObservableProperty] private string _label = label;
}

public partial class SecuritySettingsViewModel : ViewModelBase, IDisposable
{
    private readonly string _databasePath;
    private readonly AccountAuthority? _authority;
    private readonly RemoteAccessSettings _current;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private AccountAdministration? _snapshot;
    private bool _refreshing;
    private bool _disposed;
    private bool _visible;
    private bool _loading;
    public bool AccountsAvailable => _authority is not null;
    public bool IdentityLocked { get; }
    public bool CanChangeIdentity => !IdentityLocked;
    public string IssuerPublicKey => _authority?.IssuerPublicKey ?? "Available after enabling accounts and restarting the panel.";
    public IReadOnlyList<string> Roles { get; } = ["viewer", "operator"];
    public ObservableCollection<SecurityRow> Users { get; } = [];
    public ObservableCollection<SecurityRow> Invitations { get; } = [];
    public ObservableCollection<SecurityRow> Sessions { get; } = [];
    public ObservableCollection<SecurityRow> Audit { get; } = [];
    [ObservableProperty] private bool _accountsEnabled;
    [ObservableProperty] private bool _directEnabled;
    [ObservableProperty] private string _instanceId = "";
    [ObservableProperty] private string _ownerPublicKey = "";
    [ObservableProperty] private string _webOrigins = "";
    [ObservableProperty] private string _relayUrls = "";
    [ObservableProperty] private string _agentToken = "";
    [ObservableProperty] private bool _allowPrivateHttp;
    [ObservableProperty] private string _perIpLimit = "600";
    [ObservableProperty] private string _globalLimit = "6000";
    [ObservableProperty] private string _sessionMinutes = "15";
    [ObservableProperty] private string _invitationHours = "24";
    [ObservableProperty] private string _keyPassword = "";
    [ObservableProperty] private string _keyPasswordConfirmation = "";
    [ObservableProperty] private string _settingsStatus = "Changes apply after the next panel restart.";
    [ObservableProperty] private string _accountStatus = "Accounts are disabled. Enable them below and restart the panel.";
    [ObservableProperty] private string _inviteName = "";
    [ObservableProperty] private string _inviteRole = "viewer";
    [ObservableProperty] private string _invitePublicKey = "";
    [ObservableProperty] private string _invitationToken = "";
    [ObservableProperty] private SecurityRow? _selectedUser;
    [ObservableProperty] private SecurityRow? _selectedInvitation;
    [ObservableProperty] private SecurityRow? _selectedSession;
    [ObservableProperty] private string _userName = "";
    [ObservableProperty] private string _userRole = "viewer";
    [ObservableProperty] private bool _userDisabled;
    [ObservableProperty] private bool _isBusy;
    public bool CanEditUser => SelectedUser is { } row && _authority is not null && row.Id != _authority.OwnerId.ToString();
    public bool HasSelectedUser => SelectedUser is not null;
    public bool IsOwnerSelected => SelectedUser is { } row && _authority is not null && row.Id == _authority.OwnerId.ToString();
    public SecuritySettingsViewModel(string databasePath, AccountAuthority? authority)
    {
        _databasePath = databasePath; _authority = authority; _current = RemoteAccessSettings.FromEnvironment();
        IdentityLocked = authority is not null || File.Exists(Path.Combine(databasePath + ".security", "accounts.db"));
        AccountsEnabled = _current.AccountsEnabled; DirectEnabled = _current.DirectEnabled;
        InstanceId = _current.InstanceId.Length == 0 ? Guid.NewGuid().ToString() : _current.InstanceId;
        OwnerPublicKey = _current.OwnerPublicKey; WebOrigins = _current.WebOrigins; RelayUrls = _current.RelayUrls; AgentToken = _current.AgentToken;
        AllowPrivateHttp = _current.AllowPrivateHttp; PerIpLimit = _current.PerIpLimit.ToString(); GlobalLimit = _current.GlobalLimit.ToString();
        SessionMinutes = _current.SessionMinutes.ToString(); InvitationHours = _current.InvitationHours.ToString();
        if (authority is not null) AccountStatus = "Local Windows user administers this installation. Remote access still requires device signatures.";
        _timer.Tick += (_, _) => { if (!IsBusy) _ = RefreshAsync(); };
    }
    public void SetVisible(bool value)
    {
        if (_disposed) return; _visible = value;
        if (value) { _ = RefreshAsync(); _timer.Start(); }
        else { _timer.Stop(); InvitationToken = ""; KeyPassword = ""; KeyPasswordConfirmation = ""; }
    }
    partial void OnSelectedUserChanged(SecurityRow? value)
    {
        OnPropertyChanged(nameof(CanEditUser)); OnPropertyChanged(nameof(HasSelectedUser));
        OnPropertyChanged(nameof(IsOwnerSelected));
        if (_refreshing) return;
        var user = _snapshot?.Users.FirstOrDefault(user => user.Id.ToString() == value?.Id);
        UserName = user?.Name ?? ""; UserRole = user?.Role ?? "viewer"; UserDisabled = user?.Disabled ?? false;
    }
    public async Task RefreshAsync()
    {
        if (_disposed || _loading || _authority is null) return; _loading = true;
        try
        {
            var snapshot = await Task.Run(_authority.ReadLocalAdministration);
            if (_disposed) return;
            _snapshot = snapshot; var now = DateTimeOffset.UtcNow;
            var userId = SelectedUser?.Id; var invitationId = SelectedInvitation?.Id; var sessionId = SelectedSession?.Id;
            _refreshing = true;
            try
            {
                Replace(Users, snapshot.Users.Select(user => new SecurityRow(user.Id.ToString(), $"{user.Name} · {user.Role} · {(user.Disabled ? "disabled" : "enabled")}\n{user.Id}")));
                Replace(Invitations, snapshot.Invitations.Select(row => new SecurityRow(row.Id, $"{row.Invite.Name} · {row.Invite.Role} · {(row.Invite.Used ? "used / cancelled" : HumanTime.Until(row.Invite.ExpiresAtUtc, now))}\nKey: {AccountCrypto.Hash(row.Invite.PublicKey)[..16]}")));
                Replace(Sessions, snapshot.Sessions.Select(row => new SecurityRow(row.Claims.SessionId.ToString(), $"{snapshot.Users.FirstOrDefault(user => user.Id == row.Claims.UserId)?.Name ?? "Unknown"} · {row.Device} · {(row.Revoked ? "revoked" : HumanTime.Until(row.Claims.ExpiresAtUtc, now))}\n{row.Claims.SessionId}")));
                Replace(Audit, snapshot.Audit.Select(row => new SecurityRow(row.Id.ToString(), $"{row.AtUtc.ToLocalTime():dd.MM HH:mm:ss} · {HumanTime.Ago(row.AtUtc, now)} · {snapshot.Users.FirstOrDefault(user => user.Id == row.UserId)?.Name ?? "Unverified"}\n{row.Event} · {row.Outcome} · {row.Source}{(row.TargetId is null ? "" : " · " + row.TargetId)}")));
                SelectedUser = Users.FirstOrDefault(row => row.Id == userId);
                SelectedInvitation = Invitations.FirstOrDefault(row => row.Id == invitationId);
                SelectedSession = Sessions.FirstOrDefault(row => row.Id == sessionId);
            }
            finally { _refreshing = false; }
        }
        catch (Exception) { if (!_disposed) AccountStatus = "Could not read account state. Check the protected account database."; }
        finally { _loading = false; }
    }
    private static void Replace(ObservableCollection<SecurityRow> target, IEnumerable<SecurityRow> rows)
    {
        var incoming = rows.ToArray(); var ids = incoming.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = target.Count - 1; i >= 0; i--) if (!ids.Contains(target[i].Id)) target.RemoveAt(i);
        for (var i = 0; i < incoming.Length; i++)
        {
            var existing = target.FirstOrDefault(row => row.Id == incoming[i].Id);
            if (existing is null) target.Insert(i, incoming[i]);
            else { existing.Label = incoming[i].Label; var old = target.IndexOf(existing); if (old != i) target.Move(old, i); }
        }
    }

    private async Task ChangeAsync(Action action, string success)
    {
        if (IsBusy || _authority is null || _disposed) return; IsBusy = true;
        try { await Task.Run(action); if (!_disposed) { AccountStatus = success; await RefreshAsync(); } }
        catch (ArgumentException error) { AccountStatus = error.Message; }
        catch (InvalidOperationException error) { AccountStatus = error.Message; }
        catch (Exception error) when (error is CryptographicException or FormatException) { AccountStatus = "Enter a valid P-256 device public key (Base64 SPKI)."; }
        catch (Exception) { AccountStatus = "Operation failed; account state was not reset. Check access to the protected database."; }
        finally { IsBusy = false; }
    }
    [RelayCommand] private async Task CreateInvitation()
    {
        var key = InvitePublicKey.Trim(); var name = InviteName; var role = InviteRole; string? token = null;
        InvitationToken = "";
        await ChangeAsync(() => token = _authority!.CreateLocalInvitation(key, name, role), "Invitation created. Copy the token now and send it securely to its intended device.");
        if (token is not null && !_disposed && _visible) InvitationToken = token;
    }
    [RelayCommand] private Task CancelInvitation()
    {
        var id = SelectedInvitation?.Id;
        if (id is null) { AccountStatus = "Select an invitation."; return Task.CompletedTask; }
        InvitationToken = "";
        return ChangeAsync(() => _authority!.CancelLocalInvitation(id), "Invitation closed.");
    }
    [RelayCommand] private Task SaveUser()
    {
        if (!CanEditUser || SelectedUser is null) return Task.CompletedTask;
        var id = Guid.Parse(SelectedUser.Id); var name = UserName; var role = UserRole; var disabled = UserDisabled;
        return ChangeAsync(() => _authority!.UpdateLocalUser(id, name, role, disabled), "Account saved. Role changes/disabling revoke its sessions.");
    }
    [RelayCommand] private Task RevokeSession()
    {
        if (SelectedSession is null) { AccountStatus = "Select a session."; return Task.CompletedTask; }
        var id = Guid.Parse(SelectedSession.Id);
        return ChangeAsync(() => _authority!.RevokeLocalSession(id), "Session revoked. Already started actions cannot be undone.");
    }
    [RelayCommand] private Task RevokeUserSessions()
    {
        if (SelectedUser is null) return Task.CompletedTask; var id = Guid.Parse(SelectedUser.Id);
        return ChangeAsync(() => _authority!.RevokeLocalUserSessions(id), "All sessions of the selected account were revoked.");
    }
    [RelayCommand] private async Task SaveSettings()
    {
        if (IsBusy) return; IsBusy = true;
        try
        {
            var settings = new RemoteAccessSettings(AccountsEnabled, DirectEnabled, InstanceId.Trim(), OwnerPublicKey.Trim(), WebOrigins.Trim(), RelayUrls.Trim(), AgentToken.Trim(), AllowPrivateHttp,
                int.Parse(PerIpLimit), int.Parse(GlobalLimit), int.Parse(SessionMinutes), int.Parse(InvitationHours));
            await Task.Run(() => settings.Save(_databasePath, _current));
            SettingsStatus = "Saved securely for this Windows user. Restart the panel to apply connection/security settings.";
        }
        catch (Exception error) when (error is FormatException or OverflowException) { SettingsStatus = "Enter whole numbers for request limits and lifetimes."; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { SettingsStatus = error.Message; }
        catch (Exception) { SettingsStatus = "Could not save protected settings. Check Windows account and directory permissions."; }
        finally { IsBusy = false; }
    }
    public async Task CreateOwnerKeyAsync(string path)
    {
        if (IsBusy) return;
        if (IdentityLocked) { SettingsStatus = "The enrolled owner identity is fixed."; return; }
        IsBusy = true;
        var password = KeyPassword; var confirmation = KeyPasswordConfirmation; KeyPassword = ""; KeyPasswordConfirmation = "";
        try
        {
            if (password.Length < 12 || password != confirmation) throw new ArgumentException("Use matching owner key passwords of at least 12 characters.");
            var publicKey = await Task.Run(() =>
            {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var bytes = key.ExportEncryptedPkcs8PrivateKey(password, new(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000));
                try { using var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write)); file.Write(PemEncoding.WriteString("ENCRYPTED PRIVATE KEY", bytes)); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
                return AccountCrypto.PublicKey(key);
            });
            OwnerPublicKey = publicKey; AccountsEnabled = true;
            SettingsStatus = "Encrypted owner key saved. Back it up separately, then save settings and restart the panel.";
        }
        catch (ArgumentException error) { SettingsStatus = error.Message; }
        catch (Exception) { SettingsStatus = "Could not create key. Choose a new file in a private directory; existing keys are never overwritten."; }
        finally { IsBusy = false; }
    }
    public void Dispose() { _disposed = true; _timer.Stop(); KeyPassword = ""; KeyPasswordConfirmation = ""; InvitationToken = ""; AgentToken = ""; }
}
