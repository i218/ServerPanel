using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.App.ViewModels;

public sealed record MetricBarViewModel(double Height, double CpuPercent);

public sealed class HostCommandItemViewModel(HostCommand command)
{
    public string Status { get; } = $"{command.Action.ToUpperInvariant()} · {command.Status}";
    public string Expires { get; } = $"Valid until {command.ExpiresAtUtc?.ToLocalTime():HH:mm:ss}";
    public string? Result { get; } = command.Result;
}

public sealed class HostMessageItemViewModel(HostMessage message, string hostName)
{
    public string HostName { get; } = hostName;
    public string HostId { get; } = message.HostId;
    public string Message { get; } = message.Message;
    public string CreatedAt { get; } = message.CreatedAtUtc.ToLocalTime().ToString("dd.MM HH:mm:ss");
    public string Source { get; } = message.CommandId is null ? "MESSAGE" : "COMMAND REPLY";
    public string? CommandId { get; } = message.CommandId;
}

public sealed class ManagedServiceEventItemViewModel(ManagedServiceEvent serviceEvent,
    string serviceName = "", string category = "")
{
    public string Kind { get; } = serviceEvent.Kind.ToUpperInvariant();
    public string Message { get; } = serviceEvent.Message;
    public string CreatedAt { get; } = serviceEvent.CreatedAtUtc.ToLocalTime().ToString("dd.MM HH:mm:ss");
    public string KindColor { get; } = serviceEvent.Kind == "Error" ? "#FF6B7A" : "#9C91FF";
    public string ServiceName { get; } = serviceName;
    public string Category { get; } = category;
}

public sealed class ManagedServiceItemViewModel
{
    public ManagedServiceItemViewModel(ManagedServiceSnapshot snapshot, bool startsCategory = false)
    {
        Id = snapshot.Profile.Id;
        Name = snapshot.Profile.Name;
        ExecutablePath = snapshot.Profile.ExecutablePath;
        Arguments = snapshot.Profile.Arguments;
        WorkingDirectory = snapshot.Profile.WorkingDirectory;
        IsRunning = snapshot.IsRunning;
        CanWriteInput = snapshot.CanWriteInput;
        ProcessId = snapshot.ProcessId;
        ProcessStartedUtc = snapshot.Profile.ProcessStartedUtc;
        Status = snapshot.Status;
        StatusColor = snapshot.Status.StartsWith("Unhealthy", StringComparison.OrdinalIgnoreCase)
            ? "#FF6B7A"
            : IsRunning ? "#56D69A" : "#71839C";
        LastExit = snapshot.LastExit;
        Category = snapshot.Profile.Category;
        StartsCategory = startsCategory;
        AutoRestart = snapshot.Profile.AutoRestart;
        StartAtLogin = snapshot.Profile.StartAtLogin;
        ConsoleInputEnabled = snapshot.Profile.ConsoleInputEnabled;
        MaxRestartAttempts = snapshot.Profile.MaxRestartAttempts;
        HealthCheckUrl = snapshot.Profile.HealthCheckUrl;
        ForceStop = snapshot.Profile.ForceStop;
        StopTimeoutSeconds = snapshot.Profile.StopTimeoutSeconds;
        EnvironmentVariables = snapshot.Profile.EnvironmentVariables;
        Uptime = snapshot.IsRunning && snapshot.Profile.ProcessStartedUtc is { } started
            ? FormatManagedUptime(DateTimeOffset.UtcNow - started)
            : "—";
    }

    public string Id { get; }
    public string Name { get; }
    public string ExecutablePath { get; }
    public string Arguments { get; }
    public string WorkingDirectory { get; }
    public bool IsRunning { get; }
    public bool CanWriteInput { get; }
    public int? ProcessId { get; }
    public DateTimeOffset? ProcessStartedUtc { get; }
    public string Status { get; }
    public string StatusColor { get; }
    public string? LastExit { get; }
    public string Category { get; }
    public bool StartsCategory { get; }
    public bool AutoRestart { get; }
    public bool StartAtLogin { get; }
    public bool ConsoleInputEnabled { get; }
    public int MaxRestartAttempts { get; }
    public string HealthCheckUrl { get; }
    public bool ForceStop { get; }
    public int StopTimeoutSeconds { get; }
    public IReadOnlyList<ServiceEnvironmentVariable>? EnvironmentVariables { get; }
    public string Uptime { get; }

    private static string FormatManagedUptime(TimeSpan uptime) => uptime.TotalDays >= 1
        ? $"{(int)uptime.TotalDays}d {uptime.Hours}h"
        : uptime.TotalHours >= 1 ? $"{uptime.Hours}h {uptime.Minutes}m" : $"{Math.Max(0, uptime.Minutes)}m {uptime.Seconds}s";
}

public sealed class HostItemViewModel
{
    public HostItemViewModel(HostSnapshot snapshot, bool startsCategory = false, HostHierarchyNode? node = null, bool expanded = true, Action<string>? toggle = null)
    {
        Id = snapshot.Id; Name = snapshot.Name; Environment = snapshot.Environment; Address = snapshot.Address;
        SessionId = snapshot.SessionId; SupportsConsoleInput = snapshot.SupportsConsoleInput;
        CpuPercent = snapshot.CpuPercent; Memory = $"{snapshot.MemoryMb:N0} MB";
        RequestRate = $"{snapshot.RequestsPerMinute:N0} rpm"; ErrorRate = $"{snapshot.ErrorRatePercent:N2}%";
        Version = snapshot.Version; Health = snapshot.Health; Uptime = FormatUptime(snapshot.UptimeSeconds);
        var age = DateTimeOffset.UtcNow - snapshot.LastSeenUtc;
        Status = node?.OwnState ?? (age <= TimeSpan.FromSeconds(15) ? "ONLINE" : age <= TimeSpan.FromSeconds(45) ? "STALE" : "OFFLINE");
        StatusColor = Status switch { "ONLINE" => "#56D69A", "STALE" => "#F6C85F", _ => "#FF6B7A" };
        LastSeen = HumanTime.Ago(snapshot.LastSeenUtc, DateTimeOffset.UtcNow);
        LastSeenAt = snapshot.LastSeenUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss zzz");
        Category = snapshot.Category;
        StartsCategory = startsCategory;
        ParentId = snapshot.ParentId; SupportsBranchControl = snapshot.SupportsBranchControl;
        Indent = new Avalonia.Thickness((node?.Depth ?? 0) * 16, 0, 0, 0);
        HasChildren = node?.Children.Count > 0; BranchSummary = node?.Summary ?? "";
        BranchSummaryColor = node is not null && node.UnavailableAncestor is null && node.ReadyDescendants == node.Descendants ? "#56D69A" : "#F6C85F";
        ExpansionSymbol = expanded ? "▾" : "▸";
        ToggleBranchCommand = new CommunityToolkit.Mvvm.Input.RelayCommand(() => toggle?.Invoke(Id));
        CanManageBranch = SupportsBranchControl && SessionId is not null && (node?.FreshForControl ?? age <= TimeSpan.FromSeconds(30)) && node?.UnavailableAncestor is null;
        if (node?.UnavailableAncestor is not null) { Status = "NO LINK"; StatusColor = "#F6C85F"; }
        else if (Status == "ONLINE" && snapshot.Health.StartsWith("Stopped", StringComparison.OrdinalIgnoreCase)) { Status = "STOPPED"; StatusColor = "#8A9BAE"; }
    }

    public string Id { get; }
    public string Name { get; }
    public string Environment { get; }
    public string Address { get; }
    public double CpuPercent { get; }
    public string Memory { get; }
    public string RequestRate { get; }
    public string ErrorRate { get; }
    public string Version { get; }
    public string Health { get; }
    public string Uptime { get; }
    public string Status { get; }
    public string StatusColor { get; }
    public string LastSeen { get; }
    public string LastSeenAt { get; }
    public string? ParentId { get; }
    public bool SupportsBranchControl { get; }
    public bool CanManageBranch { get; }
    public bool HasChildren { get; }
    public string BranchSummary { get; }
    public string BranchSummaryColor { get; }
    public bool HasBranchSummary => BranchSummary.Length != 0;
    public Avalonia.Thickness Indent { get; }
    public string ExpansionSymbol { get; }
    public System.Windows.Input.ICommand ToggleBranchCommand { get; }
    public string? SessionId { get; }
    public bool SupportsConsoleInput { get; }
    public string Category { get; }
    public bool StartsCategory { get; }

    private static string FormatUptime(long seconds)
    {
        var uptime = TimeSpan.FromSeconds(seconds);
        return uptime.TotalDays >= 1 ? $"{uptime.Days}d {uptime.Hours}h" : $"{uptime.Hours}h {uptime.Minutes}m";
    }
}
