using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class ServiceEnvironmentTests
{
    [Fact]
    public void EditorRoundTripsValuesAndNamesWithoutResolvingReferences()
    {
        var variables = ServiceEnvironment.Parse("URL=http://127.0.0.1:5000\nEMPTY=\nOPTIONS= a=b ",
            "BOT_TOKEN=SERVERPANEL_TEST_MISSING_SOURCE");
        Assert.Equal(" a=b ", variables[2].Value);
        Assert.Equal("", variables[1].Value);
        Assert.Equal("", variables[3].Value);
        Assert.Equal("BOT_TOKEN=SERVERPANEL_TEST_MISSING_SOURCE", ServiceEnvironment.Format(variables, true));
        Assert.Equal(variables, ServiceEnvironment.Parse(ServiceEnvironment.Format(variables, false),
            ServiceEnvironment.Format(variables, true)));
        Assert.Empty(ServiceEnvironment.Parse("", ""));
    }

    [Theory]
    [InlineData("BAD-NAME=x", "")]
    [InlineData("1NAME=x", "")]
    [InlineData("A=x\na=y", "")]
    [InlineData("A=x", "a=SOURCE")]
    [InlineData("NO_EQUALS", "")]
    [InlineData("", "A=")]
    [InlineData("", "A=literal-secret-value")]
    public void EditorRejectsInvalidOrDuplicateNames(string literals, string references) =>
        Assert.Throws<ArgumentException>(() => ServiceEnvironment.Parse(literals, references));

    [Fact]
    public void ReferencesCannotContainLiteralValuesAndErrorsDoNotEchoValues()
    {
        var exception = Assert.Throws<ArgumentException>(() => ServiceEnvironment.Normalize([
            new ServiceEnvironmentVariable("TOKEN", "sensitive-sentinel", "SOURCE")]));
        Assert.DoesNotContain("sensitive-sentinel", exception.Message);
        Assert.Throws<ArgumentException>(() => ServiceEnvironment.Normalize([
            new ServiceEnvironmentVariable("VALUE", "bad\0value")]));
        Assert.Throws<ArgumentException>(() => ServiceEnvironment.Normalize(
            Enumerable.Range(0, 129).Select(index => new ServiceEnvironmentVariable($"V{index}"))));
    }

    [Fact]
    public void ResolvedSecretsNeverReplacePersistedReferenceNames()
    {
        var directory = CreateDirectory();
        var sourceName = "SERVERPANEL_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(sourceName, "synthetic-secret-sentinel");
        try
        {
            var path = Path.Combine(directory, "panel.db");
            using (var store = new SqlitePanelStore(path))
            {
                store.SaveManagedService(new ManagedServiceProfile("test", "Test", "test.exe", "", directory,
                    DateTimeOffset.UtcNow, EnvironmentVariables: ServiceEnvironment.Parse("PLAIN=value", $"TOKEN={sourceName}")));
                var profile = Assert.Single(store.LoadManagedServices());
                Assert.Equal("synthetic-secret-sentinel", ServiceEnvironment.Resolve(profile.EnvironmentVariables)["TOKEN"]);
                store.SaveManagedService(profile);
                store.CreateBackup(Path.Combine(directory, "backup.db"));
            }
            SqlitePanelStore.RestoreToNewDatabase(Path.Combine(directory, "backup.db"), Path.Combine(directory, "restored.db"));
            using (var backupStore = new SqlitePanelStore(Path.Combine(directory, "restored.db")))
            {
                var restoredReference = Assert.Single(backupStore.LoadManagedServices()).EnvironmentVariables![1];
                Assert.Equal(sourceName, restoredReference.SourceVariable);
                Assert.Equal("", restoredReference.Value);
            }
            using var restored = new SqlitePanelStore(path);
            var settings = Assert.Single(restored.LoadManagedServices()).EnvironmentVariables!;
            Assert.Equal("value", settings[0].Value);
            Assert.Equal(sourceName, settings[1].SourceVariable);
            Assert.Equal("", settings[1].Value);
            using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "backup.db")};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT environment_json FROM managed_services;";
            var json = (string)command.ExecuteScalar()!;
            Assert.Contains(sourceName, json);
            Assert.DoesNotContain("synthetic-secret-sentinel", json);
        }
        finally
        {
            Environment.SetEnvironmentVariable(sourceName, null);
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void MissingRequiredSourcePreventsProcessAndRecordsNoValue()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = CreateDirectory();
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            using var manager = new ManagedServiceManager(store);
            var profile = manager.AddExecutable(PowerShellPath());
            var source = "SERVERPANEL_MISSING_" + Guid.NewGuid().ToString("N");
            manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"Start-Sleep -Seconds 60\"",
                directory, "Tests", false, 3, "", environmentVariables: ServiceEnvironment.Parse("", $"TOKEN={source}"));
            var exception = Assert.Throws<InvalidOperationException>(() => manager.Start(profile.Id));
            Assert.Contains(source, exception.Message);
            Assert.False(Assert.Single(manager.GetServices()).IsRunning);
            Assert.Null(Assert.Single(store.LoadManagedServices()).ProcessId);
            Assert.DoesNotContain(manager.GetEvents(profile.Id), item => item.Kind == "Started");
            Assert.Contains(manager.GetEvents(profile.Id), item => item.Kind == "Error");
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task ChildOverridesAreIsolatedAndRestartResolvesSecretAgain()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = CreateDirectory();
        var suffix = Guid.NewGuid().ToString("N");
        var plain = "SP_PLAIN_" + suffix;
        var target = "SP_TARGET_" + suffix;
        var source = "SP_SOURCE_" + suffix;
        Environment.SetEnvironmentVariable(plain, "parent");
        Environment.SetEnvironmentVariable(source, "synthetic-secret-first");
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            using var manager = new ManagedServiceManager(store);
            var first = manager.AddExecutable(PowerShellPath());
            var second = manager.AddExecutable(PowerShellPath());
            // Emit only an ordinary value and a boolean comparison, never the secret.
            var arguments = $"-NoProfile -Command \"Write-Output ($env:{plain} + '|' + [bool]($env:{target} -eq $env:{source})); Start-Sleep -Seconds 60\"";
            manager.UpdateLaunchSettings(first.Id, arguments, directory, "Tests", false, 3, "", true,
                environmentVariables: ServiceEnvironment.Parse($"{plain}=alpha", $"{target}={source}"));
            manager.UpdateLaunchSettings(second.Id, arguments, directory, "Tests", false, 3, "", true);
            try
            {
                manager.Start(first.Id);
                manager.Start(second.Id);
                await WaitForLog(manager, first.Id, "alpha|True");
                await WaitForLog(manager, second.Id, "parent|False");
                Assert.Equal("parent", Environment.GetEnvironmentVariable(plain));
                Assert.Null(Environment.GetEnvironmentVariable(target));
                Environment.SetEnvironmentVariable(source, "synthetic-secret-second");
                manager.Restart(first.Id);
                await WaitForLog(manager, first.Id, "alpha|True", 2);
                var output = File.ReadAllText(Path.Combine(manager.GetLogDirectory(first.Id), "stdout.log"));
                Assert.DoesNotContain("synthetic-secret", output);
                Assert.All(manager.GetEvents(first.Id), item => Assert.DoesNotContain("synthetic-secret", item.Message));
                var pid = manager.GetServices().Single(item => item.Profile.Id == first.Id).ProcessId;
                Environment.SetEnvironmentVariable(source, null);
                Assert.Throws<InvalidOperationException>(() => manager.Restart(first.Id));
                Assert.Equal(pid, manager.GetServices().Single(item => item.Profile.Id == first.Id).ProcessId);
            }
            finally { manager.Stop(first.Id); manager.Stop(second.Id); }
        }
        finally
        {
            Environment.SetEnvironmentVariable(plain, null);
            Environment.SetEnvironmentVariable(source, null);
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void V6MigrationPreservesStopSettingsAndStartsWithEmptyEnvironment()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "panel.db");
        try
        {
            using (var store = new SqlitePanelStore(path))
                store.SaveManagedService(new ManagedServiceProfile("test", "Test", "test.exe", "--flag", directory,
                    DateTimeOffset.UtcNow, ForceStop: true, StopTimeoutSeconds: 15));
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE managed_services DROP COLUMN console_input_enabled; ALTER TABLE host_commands DROP COLUMN input; DROP TABLE latest_output; ALTER TABLE hosts DROP COLUMN session_id; ALTER TABLE host_commands DROP COLUMN expires_at_utc; ALTER TABLE host_commands DROP COLUMN target_session_id; DROP TABLE host_messages; ALTER TABLE managed_services DROP COLUMN environment_json; ALTER TABLE managed_services DROP COLUMN start_at_login; ALTER TABLE hosts DROP COLUMN parent_id; ALTER TABLE hosts DROP COLUMN supports_branch_control; PRAGMA user_version=6;";
                command.ExecuteNonQuery();
            }
            using var migrated = new SqlitePanelStore(path);
            var profile = Assert.Single(migrated.LoadManagedServices());
            Assert.True(profile.ForceStop);
            Assert.Equal(15, profile.StopTimeoutSeconds);
            Assert.Empty(profile.EnvironmentVariables!);
            Assert.Single(Directory.GetFiles(Path.Combine(directory, "backups"), "*.db"));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    private static async Task WaitForLog(ManagedServiceManager manager, string id, string expected, int count = 1)
    {
        var path = Path.Combine(manager.GetLogDirectory(id), "stdout.log");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (File.Exists(path) && File.ReadAllText(path).Split(expected).Length - 1 >= count) return;
            await Task.Delay(50);
        }
        Assert.Fail("Expected child output did not arrive.");
    }

    private static string PowerShellPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
        "WindowsPowerShell", "v1.0", "powershell.exe");

    private static string CreateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
