using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ServerPanel.App.Services;

public interface ILoginStartupEntry
{
    string? Read();
    void Write(string command);
    void Delete();
}

public sealed class WindowsLoginStartup(ILoginStartupEntry entry, string executable, PanelConfiguration configuration)
{
    public bool IsEnabled => entry.Read() is { } command && IsOwned(command);

    public void Apply(bool enabled)
    {
        var existing = entry.Read();
        if (existing is not null && !IsOwned(existing))
            throw new InvalidOperationException("The ServerPanel startup entry is not recognized; it was not changed.");
        if (enabled) entry.Write(BuildCommand(executable, configuration));
        else if (existing is not null) entry.Delete();
    }

    public static string BuildCommand(string executable, PanelConfiguration configuration)
    {
        var path = Path.GetFullPath(executable);
        if (!string.Equals(Path.GetFileName(path), "ServerPanel.App.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidOperationException("Run ServerPanel.App.exe from a permanent folder before enabling Windows startup.");
        var database = Path.GetFullPath(configuration.DatabasePath);
        if (path.Contains('"') || database.Contains('"') || path.Contains('\0') || database.Contains('\0'))
            throw new ArgumentException("Startup paths cannot contain quotes or null characters.");
        var command = $"\"{path}\" --windows-login \"{database}\" {configuration.ApiPort.ToString(CultureInfo.InvariantCulture)} {configuration.RetentionDays.ToString(CultureInfo.InvariantCulture)}";
        if (command.Length > 260)
            throw new InvalidOperationException("Windows startup command exceeds 260 characters; use shorter executable/database paths.");
        return command;
    }

    public static PanelConfiguration ParseArguments(string[] args)
    {
        if (args.Length != 4 || args[0] != "--windows-login" || !Path.IsPathFullyQualified(args[1]) ||
            !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 0 or > 65535 ||
            !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out var retention) || retention is < 1 or > 3650)
            throw new ArgumentException("Usage: --windows-login absolute-database-path api-port retention-days");
        return new PanelConfiguration(Path.GetFullPath(args[1]), port, retention);
    }

    private static bool IsOwned(string command) => command.StartsWith('"') &&
        command.Contains("ServerPanel.App.exe\" --windows-login \"", StringComparison.OrdinalIgnoreCase);
}

[SupportedOSPlatform("windows")]
public sealed class CurrentUserLoginStartupEntry : ILoginStartupEntry
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ServerPanel";

    public string? Read()
    {
        RequireWindows();
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        var value = key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return value is null ? null : value as string ?? "Unrecognized startup entry";
    }

    public void Write(string command)
    {
        RequireWindows();
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true);
        key.SetValue(ValueName, command, RegistryValueKind.String);
    }

    public void Delete()
    {
        RequireWindows();
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows startup is supported only on Windows.");
    }
}
