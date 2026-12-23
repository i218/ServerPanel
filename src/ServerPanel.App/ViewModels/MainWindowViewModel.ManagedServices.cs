using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.App.ViewModels;

public partial class MainWindowViewModel
{
    private void RefreshManagedServices()
    {
        var selectedId = SelectedManagedService?.Id;
        ManagedServices.Clear();
        string? previousCategory = null;
        foreach (var service in ReadServices().Where(service => MatchesFilter(service.Profile)))
        {
            ManagedServices.Add(new ManagedServiceItemViewModel(service,
                !string.Equals(previousCategory, service.Profile.Category, StringComparison.OrdinalIgnoreCase)));
            previousCategory = service.Profile.Category;
        }
        if (selectedId is not null)
            SelectedManagedService = ManagedServices.FirstOrDefault(service => service.Id == selectedId);
    }

    private void OnManagedServiceStateChanged(object? sender, EventArgs eventArgs) => RequestDataSnapshot();

    partial void OnSelectedManagedServiceChanged(ManagedServiceItemViewModel? value)
    {
        HasSelectedManagedService = value is not null;
        ManagedServiceStatus = value is null
            ? "Select a local service"
            : value.IsRunning ? $"{value.Status} · PID {value.ProcessId} · {value.Uptime}" : value.LastExit ?? "Stopped";
        if (!(_applyingSnapshot && _snapshotEditorServiceId is not null &&
              (value is null || value.Id == _snapshotEditorServiceId)))
        {
            ManagedServiceArguments = value?.Arguments ?? string.Empty;
            ManagedServiceWorkingDirectory = value?.WorkingDirectory ?? string.Empty;
            ManagedServiceCategory = value?.Category ?? "Other";
            ManagedServiceAutoRestart = value?.AutoRestart ?? false;
            ManagedServiceStartAtLogin = value?.StartAtLogin ?? false;
            ManagedServiceConsoleInputEnabled = value?.ConsoleInputEnabled ?? false;
            ManagedServiceMaxRestartAttempts = value?.MaxRestartAttempts ?? 3;
            ManagedServiceHealthCheckUrl = value?.HealthCheckUrl ?? string.Empty;
            ManagedServiceForceStop = value?.ForceStop ?? false;
            ManagedServiceStopTimeoutSeconds = value?.StopTimeoutSeconds ?? 3;
            ManagedServiceEnvironment = ServiceEnvironment.Format(value?.EnvironmentVariables, false);
            ManagedServiceSecretReferences = ServiceEnvironment.Format(value?.EnvironmentVariables, true);
        }
        RefreshManagedServiceEvents(value?.Id);
        if (value is not null && SelectedHost is not null)
            SelectedHost = null;
        RefreshOutput();
    }

    public async Task AddManagedService(string executablePath)
    {
        try
        {
            var profile = await Task.Run(() => _managedServices.AddExecutable(executablePath));
            _pendingServiceId = _backgroundRefresh is null ? null : profile.Id;
            RefreshManagedServices();
            SelectedManagedService = ManagedServices.FirstOrDefault(service => service.Id == profile.Id);
            RequestSnapshot();
            LastAction = $"Added local service {profile.Name}";
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand]
    private Task StartManagedService()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return Task.CompletedTask; }
        var id = SelectedManagedService.Id;
        return RunManagedServiceAction(() => _managedServices.Start(id), "Started");
    }

    [RelayCommand]
    private Task StopManagedService()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return Task.CompletedTask; }
        var id = SelectedManagedService.Id;
        return RunManagedServiceAction(() => _managedServices.Stop(id), "Stopped");
    }

    [RelayCommand]
    private Task RestartManagedService()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return Task.CompletedTask; }
        var id = SelectedManagedService.Id;
        return RunManagedServiceAction(() => _managedServices.Restart(id), "Restarted");
    }

    [RelayCommand]
    private async Task RemoveManagedService()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return; }
        var service = SelectedManagedService;
        try
        {
            await Task.Run(() => _managedServices.Remove(service.Id));
            SelectedManagedService = null;
            RefreshManagedServices();
            RequestSnapshot();
            LastAction = $"Removed {service.Name}";
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand]
    private async Task SaveManagedServiceSettings()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return; }
        try
        {
            var selectedId = SelectedManagedService.Id;
            var arguments = ManagedServiceArguments;
            var directory = ManagedServiceWorkingDirectory;
            var category = ManagedServiceCategory;
            var restart = ManagedServiceAutoRestart;
            var attempts = ManagedServiceMaxRestartAttempts;
            var health = ManagedServiceHealthCheckUrl;
            var force = ManagedServiceForceStop;
            var timeout = ManagedServiceStopTimeoutSeconds;
            var environment = ServiceEnvironment.Parse(ManagedServiceEnvironment, ManagedServiceSecretReferences);
            var login = ManagedServiceStartAtLogin;
            var console = ManagedServiceConsoleInputEnabled;
            await Task.Run(() => _managedServices.UpdateLaunchSettings(selectedId, arguments, directory,
                category, restart, attempts, health, force, timeout, environment, login, console));
            RefreshManagedServices();
            SelectedManagedService = ManagedServices.FirstOrDefault(service => service.Id == selectedId);
            LastAction = $"Saved launch settings for {SelectedManagedService?.Name}";
            RequestSnapshot();
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand]
    private async Task OpenManagedServiceLogs()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return; }
        try
        {
            var id = SelectedManagedService.Id;
            var name = SelectedManagedService.Name;
            await Task.Run(() => _managedServices.OpenLogDirectory(id));
            LastAction = $"Opened logs for {name}";
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand]
    private void ApplyPanelLoginStartup()
    {
        try
        {
            if (_loginStartup is null) throw new PlatformNotSupportedException("Windows startup is unavailable.");
            _loginStartup.Apply(PanelStartAtLogin);
            LastAction = PanelStartAtLogin ? "Windows startup enabled for this EXE and database" : "Windows startup disabled";
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand]
    private async Task BackupDatabase()
    {
        try { LastAction = $"Backup saved: {await Task.Run(_managedServices.CreateBackup)}"; }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    private async Task RunManagedServiceAction(Action action, string verb)
    {
        Interlocked.Increment(ref _activeServiceActions);
        var serviceName = SelectedManagedService?.Name ?? "service";
        LastAction = $"{verb} {serviceName}…";
        try
        {
            await Task.Run(action);
            RefreshManagedServices();
            RequestSnapshot();
            LastAction = $"{verb} {serviceName}";
        }
        catch (Exception exception) { LastAction = exception.Message; }
        finally { Interlocked.Decrement(ref _activeServiceActions); }
    }
}
