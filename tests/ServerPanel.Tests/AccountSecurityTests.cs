using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Services;
using ServerPanel.Connection;
using ServerPanel.RemoteControl;
using ServerPanel.Relay;
using ServerPanel.Security;

namespace ServerPanel.Tests;

public sealed class AccountSecurityTests
{
    private static readonly Guid Instance = Guid.Parse("d878b5e1-4622-4cff-92a3-3863bb9ed966");
    private const string Reader = "abcdefghijklmnopqrstuvwxyz0123456789_READER_123";
    private const string Operator = "abcdefghijklmnopqrstuvwxyz0123456789_OPERATOR_123";
    private const string Agent = "abcdefghijklmnopqrstuvwxyz0123456789_AGENT_123";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static ECDsa Key() => ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static AccountOperation Op(ECDsa key, string kind, object data, string? token = null) =>
        AccountCrypto.SignOperation(new(Guid.NewGuid(), Instance, kind, JsonSerializer.Serialize(data, Json), DateTimeOffset.UtcNow.AddSeconds(55),
            AccountCrypto.PublicKey(key), AccountCrypto.Hash(AccountCrypto.Secret()), token, ""), key);
    private static JsonDocument Data(AccountAuthority authority, AccountOperation op)
    {
        var reply = authority.Handle(op, "test");
        Assert.Equal("Complete", reply.Status);
        Assert.Equal(reply with { Confirmation = null }, AccountCrypto.Read<AccountReply>(reply.Confirmation!, authority.IssuerPublicKey, "ServerPanel/account-reply/v1"));
        return JsonDocument.Parse(reply.Data!);
    }
    private static string Login(AccountAuthority authority, ECDsa key, Guid user)
    {
        using var challenge = Data(authority, Op(key, "challenge", new { userId = user }));
        using var login = Data(authority, Op(key, "login", new { challengeId = challenge.RootElement.GetProperty("challengeId").GetGuid(),
            nonce = challenge.RootElement.GetProperty("nonce").GetString(), device = "test device" }));
        return login.RootElement.GetProperty("token").GetString()!;
    }
    private static ControlRequest Command(Guid session) => new(Guid.NewGuid(), Instance, session, "test", "start", "stopped", DateTimeOffset.UtcNow.AddSeconds(55));

    [Fact]
    public void SignaturesBindEveryCommandFieldAndSnapshotsAndRejectOtherKeys()
    {
        using var key = Key(); using var issuer = Key(); using var other = Key();
        var claims = new AccountSession(Instance, Guid.NewGuid(), Guid.NewGuid(), "operator", AccountCrypto.PublicKey(key), DateTimeOffset.UtcNow.AddMinutes(15));
        var token = AccountCrypto.Issue(claims, issuer, "ServerPanel/session/v1");
        var command = AccountCrypto.SignCommand(Command(Guid.NewGuid()), token, key);
        Assert.True(AccountCrypto.VerifyCommand(command, claims));
        foreach (var changed in new[] { command with { Action = "stop" }, command with { ServiceId = "other" }, command with { RequestId = Guid.NewGuid() },
            command with { PanelSessionId = Guid.NewGuid() }, command with { InstanceId = Guid.NewGuid() }, command with { TargetKind = "host" },
            command with { ExpectedRuntimeId = "other" }, command with { ExpiresAtUtc = command.ExpiresAtUtc.AddSeconds(1) } })
            Assert.False(AccountCrypto.VerifyCommand(changed, claims));
        Assert.Null(AccountCrypto.ReadSession(token, AccountCrypto.PublicKey(other), Instance));
        var snapshot = AccountCrypto.SignSnapshot(new(Instance, DateTimeOffset.UtcNow, [], [new("test", "Test", "Other", false, "stopped")]), issuer);
        Assert.True(AccountCrypto.VerifySnapshot(snapshot, AccountCrypto.PublicKey(issuer)));
        Assert.False(AccountCrypto.VerifySnapshot(snapshot with { Services = [new("test", "Tricked name", "Other", false, "stopped")] }, AccountCrypto.PublicKey(issuer)));
    }

    [Fact]
    public void InvitationsAreKeyBoundSingleUseRolesAndRevocationAreDurableAndAudited()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key(); using var viewer = Key(); using var thief = Key();
        var path = fixture.File("panel.security", "accounts.db");
        Guid viewerId; string viewerToken;
        using (var authority = new AccountAuthority(path, Instance, AccountCrypto.PublicKey(owner)))
        {
            var ownerToken = Login(authority, owner, authority.OwnerId);
            using var invitation = Data(authority, Op(owner, "invite", new { publicKey = AccountCrypto.PublicKey(viewer), name = "Viewer", role = "viewer" }, ownerToken));
            var inviteSecret = invitation.RootElement.GetProperty("invitationToken").GetString()!;
            Assert.Equal("Failed", authority.Handle(Op(thief, "redeem", new { invitationToken = inviteSecret }), "test").Status);
            var redeem = Op(viewer, "redeem", new { invitationToken = inviteSecret });
            using var member = Data(authority, redeem); viewerId = member.RootElement.GetProperty("userId").GetGuid();
            using var duplicate = Data(authority, redeem);
            Assert.Equal(viewerId, duplicate.RootElement.GetProperty("userId").GetGuid());
            Assert.Equal("Failed", authority.Handle(Op(viewer, "redeem", new { invitationToken = inviteSecret }), "test").Status);
            viewerToken = Login(authority, viewer, viewerId);
            var viewerClaims = authority.ValidateSession(viewerToken)!;
            Assert.Equal("viewer", viewerClaims.Role);
            Assert.False(authority.VerifyControl(AccountCrypto.SignCommand(Command(Guid.NewGuid()), viewerToken, viewer)));
            Assert.Equal("Failed", authority.Handle(Op(viewer, "invite", new { }, viewerToken), "test").Status);
            using var revoked = Data(authority, Op(owner, "revoke", new { sessionId = viewerClaims.SessionId }, ownerToken));
            Assert.Null(authority.ValidateSession(viewerToken));
            using var audit = Data(authority, Op(owner, "audit", new { after = 0 }, ownerToken));
            var rows = audit.RootElement.EnumerateArray().ToArray();
            Assert.Contains(rows, row => row.GetProperty("userId").GetGuid() == viewerId && row.GetProperty("event").GetString() == "account:login");
            Assert.Contains(rows, row => row.GetProperty("outcome").GetString() == "denied");
        }
        using var reopened = new AccountAuthority(path, Instance, AccountCrypto.PublicKey(owner));
        Assert.Null(reopened.ValidateSession(viewerToken));
        Assert.Throws<InvalidOperationException>(() => new AccountAuthority(path, Instance, AccountCrypto.PublicKey(thief)));
    }

    [Fact]
    public async Task DirectAccountsReplaceLegacyKeysAndRevocationRejectsQueuedAndUnsignedCommands()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key();
        using var authority = new AccountAuthority(fixture.File("panel.security", "accounts.db"), Instance, AccountCrypto.PublicKey(owner));
        var calls = 0;
        await using var control = new PanelControlService(new(fixture.File("panel.security", "control.db"), Instance), _ => Interlocked.Increment(ref calls),
            authorize: authority.VerifyControl, confirm: authority.Confirm, audit: authority.AuditCommand);
        await using var server = new PanelApiServer(new HostRegistry(), 0, new PanelRemoteOptions(Instance, Reader, [], Operator), control: control, accounts: authority);
        await server.StartAsync();
        var origin = new Uri(server.ListeningAddress!);
        using var raw = new HttpClient { BaseAddress = origin };
        raw.DefaultRequestHeaders.Authorization = new("Bearer", Operator);
        Assert.Equal(HttpStatusCode.Unauthorized, (await raw.GetAsync("/api/v1/panel/info")).StatusCode);
        using var client = new AccountClient(new(new(Instance, [new(origin, AllowPrivateHttp: true)]), authority.IssuerPublicKey));
        var login = await client.LoginAsync(authority.OwnerId, "test", owner);
        using var sdk = new PanelConnectionClient(new(Instance, [new(origin, AllowPrivateHttp: true)]), () => login.Token, accountIssuerPublicKey: authority.IssuerPublicKey);
        var snapshot = await sdk.GetSnapshotAsync(); Assert.NotNull(snapshot.Signature);
        var command = AccountCrypto.SignCommand(Command(control.SessionId), login.Token, owner);
        raw.DefaultRequestHeaders.Authorization = new("Bearer", login.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await raw.PostAsJsonAsync("/api/v1/panel/commands", command with { Action = "restart" })).StatusCode);
        await sdk.SubmitControlAsync(command);
        await Wait(() => control.Get(command.RequestId)?.Status == "Succeeded");
        var result = (await sdk.GetControlStatusAsync(command.RequestId))!;
        Assert.NotNull(result.Confirmation); Assert.Equal(1, calls);
        using var revoked = AccountClient.RequireData(await client.ExecuteAsync("revoke", new { sessionId = login.Claims.SessionId }, owner, login.Token));
        Assert.Throws<UnauthorizedAccessException>(() => control.Accept(AccountCrypto.SignCommand(Command(control.SessionId), login.Token, owner)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await raw.GetAsync("/api/v1/panel/snapshot")).StatusCode);
    }

    [Fact]
    public async Task RealRelayCarriesLoginSignedCommandAndRevocationWithoutPrivateKeys()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key();
        using var authority = new AccountAuthority(fixture.File("panel.security", "accounts.db"), Instance, AccountCrypto.PublicKey(owner));
        var calls = 0;
        await using var control = new PanelControlService(new(fixture.File("panel.security", "control.db"), Instance), _ => Interlocked.Increment(ref calls),
            authorize: authority.VerifyControl, confirm: authority.Confirm, audit: authority.AuditCommand);
        var options = new RelayOptions(Instance, Agent, Reader, [], null, fixture.File("relay.security", "control.db"), authority.IssuerPublicKey);
        await using var relay = RelayHost.Build(options, "http://127.0.0.1:0"); await relay.StartAsync();
        var origin = new Uri(relay.Urls.Single());
        var source = new PanelSnapshotSource(Instance, new HostRegistry(), null, control, authority);
        await using var connector = new PanelRelayConnector(new(origin, ConnectionRoute.Relay, true), Instance, Agent,
            _ => Task.FromResult((source.Info(), authority.ConfirmSnapshot(source.Capture() with { Services = [new("test", "Test", "Other", false, "stopped")] }))),
            interval: TimeSpan.FromSeconds(1), acceptControl: request => control.Accept(request, "relay"), getControl: control.Get,
            accountHandler: operation => authority.Handle(operation, "relay"));
        connector.Start(); await Wait(() => connector.State == RelayConnectionState.Online);
        using var raw = new HttpClient { BaseAddress = origin };
        raw.DefaultRequestHeaders.Authorization = new("Bearer", Reader);
        Assert.Equal(HttpStatusCode.Unauthorized, (await raw.GetAsync("/api/v1/panel/info")).StatusCode);
        using var accountClient = new AccountClient(new(new(Instance, [new(origin, ConnectionRoute.Relay, true)]), authority.IssuerPublicKey));
        var login = await accountClient.LoginAsync(authority.OwnerId, "relay test", owner);
        using var sdk = new PanelConnectionClient(new(Instance, [new(origin, ConnectionRoute.Relay, true)]), () => login.Token, accountIssuerPublicKey: authority.IssuerPublicKey);
        Assert.NotNull((await sdk.GetSnapshotAsync()).Signature);
        var command = AccountCrypto.SignCommand(Command(control.SessionId), login.Token, owner);
        await sdk.SubmitControlAsync(command);
        await Wait(async () => (await sdk.GetControlStatusAsync(command.RequestId))!.Status == "Succeeded");
        Assert.Equal(1, calls);
        using var revoked = AccountClient.RequireData(await accountClient.ExecuteAsync("revoke", new { sessionId = login.Claims.SessionId }, owner, login.Token));
        Assert.False(authority.VerifyControl(command));
        await connector.DisposeAsync(); await relay.StopAsync();
    }

    [Fact]
    public async Task UnauthenticatedAttemptsAreLimitedBeforeAuthorizationAndSpoofedForwardedAddressesDoNotBypass()
    {
        await using var relay = RelayHost.Build(new RelayOptions(Instance, Agent, Reader), "http://127.0.0.1:0");
        await relay.StartAsync(); using var http = new HttpClient { BaseAddress = new Uri(relay.Urls.Single()) };
        for (var i = 0; i < 600; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/panel/info"); request.Headers.Add("X-Forwarded-For", "192.0.2." + i);
            using var response = await http.SendAsync(request); Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        using var limited = await http.GetAsync("/api/v1/panel/info"); Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter); await relay.StopAsync();
    }

    [Fact]
    public async Task RevokedSessionCannotExecutePreviouslyQueuedCommandAndAuditIsAppendOnly()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key();
        var path = fixture.File("panel.security", "accounts.db");
        using var authority = new AccountAuthority(path, Instance, AccountCrypto.PublicKey(owner));
        var token = Login(authority, owner, authority.OwnerId);
        var session = authority.ValidateSession(token)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(); var calls = 0;
        await using var control = new PanelControlService(new(fixture.File("panel.security", "control.db"), Instance), _ =>
        {
            Interlocked.Increment(ref calls); entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        }, authorize: authority.VerifyControl, confirm: authority.Confirm, audit: authority.AuditCommand);
        var first = AccountCrypto.SignCommand(Command(control.SessionId), token, owner);
        var second = AccountCrypto.SignCommand(Command(control.SessionId), token, owner);
        try
        {
            control.Accept(first); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); control.Accept(second);
            using var revoked = Data(authority, Op(owner, "revoke", new { sessionId = session.SessionId }, token));
        }
        finally { release.Set(); }
        await Wait(() => control.Get(second.RequestId)?.Status == "Rejected"); Assert.Equal(1, calls);
        var fresh = Login(authority, owner, authority.OwnerId);
        using var audit = Data(authority, Op(owner, "audit", new { after = 0 }, fresh));
        Assert.Contains(audit.RootElement.EnumerateArray(), row => row.GetProperty("requestId").ValueKind == JsonValueKind.String &&
            row.GetProperty("requestId").GetGuid() == second.RequestId && row.GetProperty("userId").GetGuid() == authority.OwnerId);
        using var db = new SqliteConnection($"Data Source={path};Pooling=False"); db.Open(); using var mutate = db.CreateCommand();
        mutate.CommandText = "DELETE FROM auth_audit"; Assert.Throws<SqliteException>(() => mutate.ExecuteNonQuery());
    }

    [Fact]
    public async Task DirectApiAlsoLimitsFailedAuthenticationBeforeTokenChecks()
    {
        await using var server = new PanelApiServer(new HostRegistry(), 0, new PanelRemoteOptions(Instance, Reader));
        await server.StartAsync(); using var http = new HttpClient { BaseAddress = new Uri(server.ListeningAddress!) };
        for (var i = 0; i < 600; i++) { using var response = await http.GetAsync("/api/v1/panel/info"); Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode); }
        using var limited = await http.GetAsync("/api/v1/panel/info"); Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        using var legacy = await http.GetAsync("/health"); Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
    }

    [Fact]
    public async Task UnsignedRelayCommandsAndForgedResultsFailClosed()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key(); using var attacker = Key();
        using var authority = new AccountAuthority(fixture.File("panel.security", "accounts.db"), Instance, AccountCrypto.PublicKey(owner));
        var calls = 0;
        await using var control = new PanelControlService(new(fixture.File("panel.security", "control.db"), Instance), _ => Interlocked.Increment(ref calls),
            authorize: authority.VerifyControl, confirm: authority.Confirm, audit: authority.AuditCommand);
        var unsigned = Command(control.SessionId);
        Assert.Equal("Rejected", control.Accept(unsigned, "relay").Status);
        var token = Login(authority, owner, authority.OwnerId);
        var valid = AccountCrypto.SignCommand(Command(control.SessionId), token, owner);
        var forged = AccountCrypto.SignCommand(valid, token, attacker);
        Assert.Equal("Rejected", control.Accept(forged, "relay").Status);
        Assert.Equal(0, calls);

        var options = new RelayOptions(Instance, Agent, Reader, [], null, fixture.File("relay.security", "control.db"), authority.IssuerPublicKey);
        var state = new RelayState(options); var publisher = Guid.NewGuid();
        state.Register(new(Instance, publisher));
        var snapshot = authority.ConfirmSnapshot(new(Instance, DateTimeOffset.UtcNow, [], [new("test", "Test", "Other", false, "stopped")], control.SessionId, authority.ExportDirectory()));
        var info = new PanelInfo(1, Instance, "1.20.0", ["snapshot", "service-control"], control.SessionId);
        var legacy = new RelayState(new(Instance, Agent, Reader)); legacy.Register(new(Instance, publisher));
        Assert.Equal(RelayAcceptance.Invalid, legacy.Publish(new(Instance, publisher, 1, info, snapshot)));
        Assert.Equal(RelayAcceptance.Invalid, state.Publish(new(Instance, publisher, 1, info, snapshot with { Services = [new("test", "Forged name", "Other", false, "stopped")] })));
        Assert.Equal(RelayAcceptance.Accepted, state.Publish(new(Instance, publisher, 1, info, snapshot)));
        state.QueueControl(valid);
        var result = authority.Confirm(new(valid, "Succeeded", "completed", DateTimeOffset.UtcNow));
        Assert.Throws<UnauthorizedAccessException>(() => state.Exchange(new(Instance, publisher, [result with { Status = "Failed" }])));
        Assert.Throws<UnauthorizedAccessException>(() => state.Exchange(new(Instance, publisher, [result with { Confirmation = null }])));
        state.Exchange(new(Instance, publisher, [result]));
        Assert.Equal(result, state.GetControl(valid.RequestId));
    }

    [Fact]
    public void LoginNonceCannotBeReusedAndDisabledUserCannotLogInAgain()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key(); using var guest = Key();
        using var authority = new AccountAuthority(fixture.File("panel.security", "accounts.db"), Instance, AccountCrypto.PublicKey(owner));
        var ownerToken = Login(authority, owner, authority.OwnerId);
        using var invite = Data(authority, Op(owner, "invite", new { publicKey = AccountCrypto.PublicKey(guest), name = "Guest", role = "operator" }, ownerToken));
        using var member = Data(authority, Op(guest, "redeem", new { invitationToken = invite.RootElement.GetProperty("invitationToken").GetString() }));
        var user = member.RootElement.GetProperty("userId").GetGuid();
        using var challenge = Data(authority, Op(guest, "challenge", new { userId = user }));
        var data = new { challengeId = challenge.RootElement.GetProperty("challengeId").GetGuid(), nonce = challenge.RootElement.GetProperty("nonce").GetString(), device = "guest" };
        using var login = Data(authority, Op(guest, "login", data));
        var token = login.RootElement.GetProperty("token").GetString()!;
        Assert.NotNull(authority.ValidateSession(token));
        Assert.Equal("Failed", authority.Handle(Op(guest, "login", data), "test").Status);
        using var disabled = Data(authority, Op(owner, "disable-user", new { userId = user }, ownerToken));
        Assert.Null(authority.ValidateSession(token));
        Assert.Equal("Failed", authority.Handle(Op(guest, "challenge", new { userId = user }), "test").Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevocationPreventsHostDeliveryBeforeLease(bool persistent)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key();
        using var authority = new AccountAuthority(fixture.File("panel.security", "accounts.db"), Instance, AccountCrypto.PublicKey(owner));
        using var store = persistent ? new SqlitePanelStore(fixture.File("data", "panel.db")) : null;
        var registry = new HostRegistry(store); var hostSession = Guid.NewGuid().ToString("N");
        registry.RecordHeartbeat("test", new("Test", SessionId: hostSession));
        await using var control = new PanelControlService(new(fixture.File("panel.security", "control.db"), Instance), _ => throw new Exception(), registry,
            authority.VerifyControl, authority.Confirm, authority.AuditCommand);
        var token = Login(authority, owner, authority.OwnerId);
        var command = AccountCrypto.SignCommand(Command(control.SessionId) with { Action = "stop", TargetKind = "host", ExpectedRuntimeId = "session:" + hostSession }, token, owner);
        control.Accept(command); await Wait(() => control.Get(command.RequestId)?.Status == "HostQueued");
        using var revoked = Data(authority, Op(owner, "revoke-all", new { }, token));
        Assert.Empty(registry.LeaseCommands("test", TimeSpan.FromSeconds(5), hostSession));
        Assert.Equal("Rejected", control.Get(command.RequestId)!.Status);
    }

    [Fact]
    public void AddressOverflowDoesNotConsumeOtherPeersGlobalBudget()
    {
        var limits = new PreAuthLimits(perAddress: 2, total: 3);
        Assert.True(limits.Admit("first")); Assert.True(limits.Admit("first"));
        Assert.False(limits.Admit("first")); Assert.True(limits.Admit("second"));
        Assert.False(limits.Admit("third"));
    }

    [Fact]
    public async Task FullAuditPageWithLongUnicodeTargetsRemainsVerifiableOverHttp()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(); using var owner = Key();
        using var authority = new AccountAuthority(fixture.File("panel.security", "accounts.db"), Instance, AccountCrypto.PublicKey(owner));
        var token = Login(authority, owner, authority.OwnerId);
        for (var i = 0; i < 100; i++)
        {
            var request = AccountCrypto.SignCommand(Command(Guid.NewGuid()) with { ServiceId = new string('\u670d', 128) }, token, owner);
            authority.AuditCommand(request, "admitted:Indeterminate", "panel-host");
        }
        await using var server = new PanelApiServer(new HostRegistry(), 0, new PanelRemoteOptions(Instance, Reader), accounts: authority);
        await server.StartAsync();
        using var client = new AccountClient(new(new(Instance, [new(new Uri(server.ListeningAddress!), AllowPrivateHttp: true)]), authority.IssuerPublicKey));
        var reply = await client.ExecuteAsync("audit", new { after = 2 }, owner, token);
        Assert.True(reply.Confirmation!.Length > 64 * 1024);
        using var page = AccountClient.RequireData(reply);
        Assert.Equal(100, page.RootElement.GetArrayLength());
    }

    private static Task Wait(Func<bool> ready) => Wait(() => Task.FromResult(ready()));
    private static async Task Wait(Func<Task<bool>> ready)
    { using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)); while (!await ready()) await Task.Delay(20, deadline.Token); }
    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ServerPanel.Security.Tests", Guid.NewGuid().ToString("N"));
        public string File(string directory, string file) => Path.Combine(_root, directory, file);
        public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    }
}
