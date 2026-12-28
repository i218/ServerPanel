using System.Security.Cryptography;
using System.Text.Json;
using ServerPanel.Connection;

namespace ServerPanel.SecurityTool;

public static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "help") { Help(); return 0; }
            if (args[0] == "--self-test") { SelfTest(); return 0; }
            if (args[0] == "keygen")
            {
                if (args.Length != 2) throw new ArgumentException("keygen requires a new private-key filename.");
                var password = Password("New key password: ");
                if (password.Length < 12 || password != Password("Repeat password: ")) throw new ArgumentException("Use matching passwords of at least 12 characters.");
                using var generated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var bytes = generated.ExportEncryptedPkcs8PrivateKey(password, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000));
                using (var file = new StreamWriter(new FileStream(args[1], FileMode.CreateNew, FileAccess.Write))) file.Write(PemEncoding.WriteString("ENCRYPTED PRIVATE KEY", bytes));
                CryptographicOperations.ZeroMemory(bytes);
                using (var file = new StreamWriter(new FileStream(args[1] + ".public.txt", FileMode.CreateNew, FileAccess.Write))) file.Write(AccountCrypto.PublicKey(generated));
                Console.WriteLine(JsonSerializer.Serialize(new { publicKeyFile = args[1] + ".public.txt", ownerId = AccountCrypto.OwnerId(AccountCrypto.PublicKey(generated)) }, Json));
                return 0;
            }
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var index = 1; index < args.Length; index += 2)
            {
                if (index + 1 >= args.Length || !args[index].StartsWith("--") || !options.TryAdd(args[index], args[index + 1])) throw new ArgumentException("Use unique --name value options.");
            }
            string Required(string name) => options.TryGetValue("--" + name, out var value) ? value : throw new ArgumentException("Missing --" + name);
            var profile = JsonSerializer.Deserialize<AccountConnectionProfile>(File.ReadAllText(Required("config")), Json) ?? throw new ArgumentException("Invalid account profile.");
            using var key = ECDsa.Create(); key.ImportFromEncryptedPem(File.ReadAllText(Required("key")), Password("Key password: "));
            using (var publicCheck = AccountCrypto.OpenPublicKey(AccountCrypto.PublicKey(key))) { }
            using var client = new AccountClient(profile);
            if (args[0] == "redeem")
            {
                var reply = await client.ExecuteAsync("redeem", new { invitationToken = Password("Invitation token: ") }, key);
                using var data = AccountClient.RequireData(reply); Console.WriteLine(data.RootElement.GetRawText()); return 0;
            }
            var user = options.TryGetValue("--user", out var userText) ? Guid.Parse(userText) : AccountCrypto.OwnerId(AccountCrypto.PublicKey(key));
            var session = await client.LoginAsync(user, options.GetValueOrDefault("--device", "Command-line client"), key);
            if (args[0] == "command")
            {
                using var panel = new PanelConnectionClient(profile.Connection, () => session.Token, accountIssuerPublicKey: profile.IssuerPublicKey);
                var snapshot = await panel.GetSnapshotAsync();
                var kind = options.GetValueOrDefault("--kind", "service"); var id = Required("target"); var action = Required("action");
                var target = kind == "service"
                    ? snapshot.Services.Where(row => row.Id == id).Select(row => (row.Id, row.Name, row.RuntimeId)).Single()
                    : kind == "host" ? snapshot.Hosts.Where(row => row.Id == id).Select(row => (row.Id, row.Name, row.RuntimeId)).Single()
                    : throw new ArgumentException("--kind must be service or host.");
                var request = new ControlRequest(Guid.NewGuid(), profile.Connection.InstanceId, snapshot.ControlSessionId ?? throw new InvalidOperationException("Control unavailable."),
                    target.Id, action, target.RuntimeId ?? throw new InvalidOperationException("Target has no runtime identity."), DateTimeOffset.UtcNow.AddSeconds(55), kind);
                if (!ControlProtocol.Valid(request)) throw new ArgumentException("Action must be start, stop or restart.");
                Console.WriteLine(JsonSerializer.Serialize(new { request.RequestId, request.Action, request.TargetKind, request.ServiceId, target.Name, request.ExpectedRuntimeId, request.ExpiresAtUtc }, Json));
                Console.Write("Type YES to sign and send this command: ");
                if (Console.ReadLine() != "YES") { Console.WriteLine("Cancelled."); return 0; }
                request = AccountCrypto.SignCommand(request, session.Token, key);
                try { PrintResult(await panel.SubmitControlAsync(request)); }
                catch (ControlDeliveryUncertainException) { Console.WriteLine("Delivery uncertain; checking the same request ID."); }
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    while (true)
                    {
                        var result = await panel.GetControlStatusAsync(request.RequestId, deadline.Token);
                        if (result is not null && result.Request != request) throw new InvalidOperationException("Result payload mismatch.");
                        if (result is not null && ControlProtocol.Terminal(result.Status)) { PrintResult(result); return result.Status == "Succeeded" ? 0 : 2; }
                        await Task.Delay(1000, deadline.Token);
                    }
                }
                catch (OperationCanceledException)
                { Console.WriteLine("Result still pending. Retain request ID " + request.RequestId + "; do not create a replacement command blindly."); return 2; }
            }
            if (args[0] == "status")
            {
                using var panel = new PanelConnectionClient(profile.Connection, () => session.Token, accountIssuerPublicKey: profile.IssuerPublicKey);
                var result = await panel.GetControlStatusAsync(Guid.Parse(Required("request")));
                if (result is null) Console.WriteLine("No reachable route has this ID; this is not proof of non-execution."); else PrintResult(result);
                return 0;
            }
            if (args[0] == "snapshot")
            {
                using var panel = new PanelConnectionClient(profile.Connection, () => session.Token, accountIssuerPublicKey: profile.IssuerPublicKey);
                Console.WriteLine(JsonSerializer.Serialize(await panel.GetSnapshotAsync(), Json)); return 0;
            }
            object dataValue = args[0] switch
            {
                "invite" => new { publicKey = File.ReadAllText(Required("public-key")).Trim(), name = Required("name"), role = Required("role") },
                "revoke" => new { sessionId = Guid.Parse(Required("session")) },
                "revoke-all" => options.TryGetValue("--target-user", out var targetUser) ? new { userId = Guid.Parse(targetUser) } : new { userId = session.Claims.UserId },
                "disable-user" => new { userId = Guid.Parse(Required("target-user")) },
                "audit" => new { after = long.Parse(options.GetValueOrDefault("--after", "0"), System.Globalization.CultureInfo.InvariantCulture) },
                "sessions" or "users" => new { },
                _ => throw new ArgumentException("Unknown command. Use --help.")
            };
            var response = await client.ExecuteAsync(args[0], dataValue, key, session.Token);
            using var body = AccountClient.RequireData(response); Console.WriteLine(body.RootElement.GetRawText()); return 0;
        }
        catch (AccountOperationUncertainException exception) { Console.Error.WriteLine("Account result uncertain; operation ID: " + exception.Submission.Operation.Id); return 2; }
        catch (Exception) { Console.Error.WriteLine("Operation failed. Check configuration, key password, account permissions, signatures and connectivity. No automatic replacement command was created."); return 1; }
    }
    private static void PrintResult(ControlResult result) => Console.WriteLine(JsonSerializer.Serialize(new { result.Request.RequestId, result.Status, result.Code, result.UpdatedAtUtc, confirmedByPanel = result.Confirmation is not null }, Json));
    private static string Password(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected) throw new InvalidOperationException("A console is required for private input.");
        var characters = new List<char>();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return new string(characters.ToArray()); }
            if (key.Key == ConsoleKey.Backspace) { if (characters.Count > 0) characters.RemoveAt(characters.Count - 1); }
            else if (!char.IsControl(key.KeyChar) && characters.Count < 1024) characters.Add(key.KeyChar);
        }
    }
    public static void SelfTest()
    {
        using var issuer = ECDsa.Create(ECCurve.NamedCurves.nistP256); using var user = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var instance = Guid.NewGuid(); var claims = new AccountSession(instance, Guid.NewGuid(), Guid.NewGuid(), "operator", AccountCrypto.PublicKey(user), DateTimeOffset.UtcNow.AddMinutes(15));
        var token = AccountCrypto.Issue(claims, issuer, "ServerPanel/session/v1");
        if (AccountCrypto.ReadSession(token, AccountCrypto.PublicKey(issuer), instance) != claims) throw new CryptographicException();
        var request = AccountCrypto.SignCommand(new(Guid.NewGuid(), instance, Guid.NewGuid(), "test", "stop", "stopped", DateTimeOffset.UtcNow.AddSeconds(55)), token, user);
        if (!AccountCrypto.VerifyCommand(request, claims) || AccountCrypto.VerifyCommand(request with { Action = "restart" }, claims)) throw new CryptographicException();
        var snapshot = AccountCrypto.SignSnapshot(new(instance, DateTimeOffset.UtcNow, [], []), issuer);
        if (!AccountCrypto.VerifySnapshot(snapshot, AccountCrypto.PublicKey(issuer))) throw new CryptographicException();
        var encrypted = user.ExportEncryptedPkcs8PrivateKey("self-test password", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000));
        using var imported = ECDsa.Create(); imported.ImportEncryptedPkcs8PrivateKey("self-test password", encrypted, out _);
        CryptographicOperations.ZeroMemory(encrypted);
        if (AccountCrypto.PublicKey(imported) != AccountCrypto.PublicKey(user)) throw new CryptographicException();
        Console.WriteLine("Account cryptography self-test passed.");
    }
    private static void Help() => Console.WriteLine("""
        ServerPanel.SecurityTool
          keygen new-encrypted-private.pem
          snapshot|command|status|invite|redeem|sessions|revoke|revoke-all|users|disable-user|audit
            --config accounts-profile.json --key encrypted-private.pem [--user UUID]
        command: --kind service|host --target ID --action start|stop|restart (requires typed YES)
          Host controllers may also announce start-tree|stop-tree|restart-tree support.
          status: --request UUID
          invite: --public-key guest.public.txt --name DisplayName --role viewer|operator
          revoke: --session UUID; disable-user: --target-user UUID; audit: [--after sequence]
        Passwords and invitation tokens are read privately from the console, never command-line arguments.
        Bootstrap identity, issuer pin and backup/recovery requirements: docs/accounts.md.
        """);
}
