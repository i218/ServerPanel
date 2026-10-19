using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace ServerPanel.App.Services;

public sealed record PanelUpdatePlan(string Target, string TargetHash, string NewHash, int ParentId, long ParentStartedTicks,
    DateTimeOffset CreatedAtUtc, PanelConfiguration Configuration, bool Hidden);

public static class PanelUpdateInstaller
{
    public static string CacheRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ServerPanel", "updates");
    public static string CurrentVersion => typeof(PanelUpdateInstaller).Assembly.GetName().Version!.ToString(3);
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Empty Assembly.Location intentionally detects a single-file deployment.")]
    public static bool IsSupported => OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture ==
        System.Runtime.InteropServices.Architecture.X64 && string.IsNullOrEmpty(typeof(PanelUpdateInstaller).Assembly.Location) &&
        string.Equals(Path.GetFileName(Environment.ProcessPath), "ServerPanel.App.exe", StringComparison.OrdinalIgnoreCase);

    public static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    // Everything that can fail before shutdown is prepared here, including a consistent SQLite backup.
    public static void StartHelper(string preparedExecutable, PanelConfiguration configuration, bool hidden, Action<string> backup)
    {
        if (!IsSupported) throw new InvalidOperationException("Self-update requires the Windows x64 single-file release.");
        var target = Environment.ProcessPath!;
        var directory = Path.GetDirectoryName(preparedExecutable)!;
        var helper = Path.Combine(directory, "helper.exe");
        File.Copy(target, helper, overwrite: false);
        using var parent = Process.GetCurrentProcess();
        var plan = new PanelUpdatePlan(target, Hash(target), Hash(preparedExecutable), parent.Id, parent.StartTime.ToUniversalTime().Ticks,
            DateTimeOffset.UtcNow, configuration, hidden);
        // Probe write access before closing the running panel. No elevation is requested.
        var probe = Path.Combine(Path.GetDirectoryName(target)!, ".serverpanel-update-" + Guid.NewGuid().ToString("N"));
        using (File.Create(probe)) { }
        File.Delete(probe);
        var backupDirectory = Path.Combine(Path.GetDirectoryName(configuration.DatabasePath)!, "backups");
        Directory.CreateDirectory(backupDirectory);
        backup(Path.Combine(backupDirectory, "before-update-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".db"));
        var planPath = Path.Combine(directory, "install.json");
        File.WriteAllText(planPath, JsonSerializer.Serialize(plan));
        var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory };
        start.ArgumentList.Add("--apply-update");
        start.ArgumentList.Add(planPath);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the update helper.");
        var ready = Path.Combine(directory, "ready.txt");
        var deadline = Stopwatch.StartNew();
        while (!File.Exists(ready))
        {
            if (process.WaitForExit(100)) throw new InvalidOperationException("The update helper exited before becoming ready.");
            if (deadline.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("The update helper did not become ready; the panel remains running.");
        }
    }

    public static async Task<int> RunHelperAsync(string planPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(planPath))!;
        try
        {
            var helper = Path.GetFullPath(Environment.ProcessPath!);
            if (Path.GetFileName(planPath) != "install.json" || helper != Path.Combine(directory, "helper.exe") ||
                !directory.StartsWith(Path.GetFullPath(CacheRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid update helper location.");
            var plan = JsonSerializer.Deserialize<PanelUpdatePlan>(await File.ReadAllTextAsync(planPath)) ?? throw new InvalidDataException("Missing update plan.");
            ValidatePlan(plan, directory);
            try
            {
                using var parent = Process.GetProcessById(plan.ParentId);
                if (parent.StartTime.ToUniversalTime().Ticks != plan.ParentStartedTicks ||
                    !string.Equals(parent.MainModule?.FileName, plan.Target, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Update parent identity changed.");
                await File.WriteAllTextAsync(Path.Combine(directory, "ready.txt"), "Ready to wait for the verified panel process.");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                await parent.WaitForExitAsync(timeout.Token);
            }
            catch (ArgumentException) { /* The exact parent has already exited. */ }
            Install(plan, directory, start =>
            {
                using var launched = Process.Start(start) ?? throw new InvalidOperationException("Could not restart ServerPanel.");
            });
            await File.WriteAllTextAsync(Path.Combine(directory, "result.txt"), "Update installed successfully.");
            return 0;
        }
        catch (Exception exception)
        {
            try { await File.WriteAllTextAsync(Path.Combine(directory, "result.txt"), "Update failed: " + exception.Message); }
            catch (Exception) { /* Do not hide the original exit status if diagnostics cannot be written. */ }
            return 1;
        }
    }

    public static void ValidatePlan(PanelUpdatePlan plan, string directory)
    {
        if (DateTimeOffset.UtcNow - plan.CreatedAtUtc is var age && (age < TimeSpan.Zero || age > TimeSpan.FromMinutes(10)) ||
            !Path.IsPathFullyQualified(plan.Target) || Path.GetFileName(plan.Target) != "ServerPanel.App.exe" ||
            !Path.IsPathFullyQualified(plan.Configuration.DatabasePath) || plan.Configuration.ApiPort is < 0 or > 65535 ||
            plan.Configuration.RetentionDays is < 1 or > 3650 || plan.ParentId <= 0 ||
            !Hash(plan.Target).Equals(plan.TargetHash, StringComparison.Ordinal) ||
            !Hash(Path.Combine(directory, "new.exe")).Equals(plan.NewHash, StringComparison.Ordinal))
            throw new InvalidDataException("Update plan is expired, invalid, or files have changed.");
    }

    public static void Install(PanelUpdatePlan plan, string directory, Action<ProcessStartInfo> launch)
    {
        var candidate = Path.Combine(Path.GetDirectoryName(plan.Target)!, ".serverpanel-update-" + Guid.NewGuid().ToString("N") + ".exe");
        var previous = plan.Target + ".previous-" + Guid.NewGuid().ToString("N");
        var replaced = false;
        try
        {
            ValidatePlan(plan, directory);
            File.Copy(Path.Combine(directory, "new.exe"), candidate, overwrite: false);
            if (Hash(candidate) != plan.NewHash) throw new InvalidDataException("Staged executable hash changed.");
            File.Replace(candidate, plan.Target, previous);
            replaced = true;
            launch(RestartInfo(plan));
        }
        catch
        {
            if (replaced)
            {
                File.Replace(previous, plan.Target, null);
                launch(RestartInfo(plan));
            }
            else if (File.Exists(plan.Target) && Hash(plan.Target) == plan.TargetHash)
                launch(RestartInfo(plan));
            throw;
        }
        finally
        {
            if (File.Exists(candidate)) File.Delete(candidate);
        }
    }

    private static ProcessStartInfo RestartInfo(PanelUpdatePlan plan)
    {
        var start = new ProcessStartInfo(plan.Target) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(plan.Target)!, CreateNoWindow = true };
        foreach (var argument in new[] { "--after-update", plan.Configuration.DatabasePath, plan.Configuration.ApiPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     plan.Configuration.RetentionDays.ToString(System.Globalization.CultureInfo.InvariantCulture), plan.Hidden ? "hidden" : "visible" })
            start.ArgumentList.Add(argument);
        return start;
    }
}
