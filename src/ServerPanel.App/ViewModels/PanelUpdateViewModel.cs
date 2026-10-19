using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerPanel.App.Services;
using System.Net.Http;
using System.Text.Json;

namespace ServerPanel.App.ViewModels;

public partial class PanelUpdateViewModel : ViewModelBase, IDisposable
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly SemaphoreSlim _operation = new(1);
    private readonly PanelConfiguration _configuration;
    private readonly Action<string> _backup;
    private readonly Func<bool, bool> _canRestart;
    private readonly Action _exit;
    private string? _preparedExecutable;
    private bool _loading;
    private readonly string _settingsPath = Path.Combine(PanelUpdateInstaller.CacheRoot, "settings.json");
    public string VersionLabel => "ServerPanel " + PanelUpdateInstaller.CurrentVersion + " · stable · Windows x64";
    [ObservableProperty] private bool _automaticUpdates = true;
    [ObservableProperty] private string _status = "Automatic updates: checking at startup and every 6 hours; installing while in the tray.";
    [ObservableProperty] private bool _canInstall;
    [ObservableProperty] private bool _isInstalling;

    public PanelUpdateViewModel(PanelConfiguration configuration, Action<string> backup, Func<bool, bool> canRestart, Action exit)
    {
        _configuration = configuration;
        _backup = backup;
        _canRestart = canRestart;
        _exit = exit;
    }

    public void Start() => _ = Task.Run(RunAsync);

    partial void OnAutomaticUpdatesChanged(bool value)
    {
        if (!_loading) _ = Task.Run(SaveSettingsAsync);
    }

    private async Task SaveSettingsAsync()
    {
        try
        {
            await _operation.WaitAsync(_shutdown.Token);
            try
            {
                var enabled = await Dispatcher.UIThread.InvokeAsync(() => AutomaticUpdates);
                Directory.CreateDirectory(PanelUpdateInstaller.CacheRoot);
                var temporary = _settingsPath + ".tmp";
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(enabled), _shutdown.Token);
                File.Move(temporary, _settingsPath, overwrite: true);
            }
            finally { _operation.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { await PublishAsync(() => Status = "Could not save the automatic-update preference."); }
    }

    private async Task RunAsync()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var enabled = JsonSerializer.Deserialize<bool>(await File.ReadAllTextAsync(_settingsPath, _shutdown.Token));
                await PublishAsync(() => { _loading = true; AutomaticUpdates = enabled; _loading = false; });
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception)
        {
            // A damaged preference must not enable unattended installs.
            await PublishAsync(() => { _loading = true; AutomaticUpdates = false; _loading = false; Status = "Update preferences could not be read; automatic updates disabled."; });
        }
        var nextCheck = DateTimeOffset.MinValue;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), _shutdown.Token);
            while (!_shutdown.IsCancellationRequested)
            {
                var enabled = await Dispatcher.UIThread.InvokeAsync(() => AutomaticUpdates);
                if (enabled && DateTimeOffset.UtcNow >= nextCheck)
                {
                    nextCheck = DateTimeOffset.UtcNow.AddHours(6);
                    await CheckCoreAsync();
                }
                if (enabled && _preparedExecutable is not null && await Dispatcher.UIThread.InvokeAsync(() => _canRestart(true)))
                    await InstallCoreAsync(hidden: true);
                await Task.Delay(TimeSpan.FromSeconds(30), _shutdown.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand] private Task CheckForUpdates() => Task.Run(CheckCoreAsync);
    [RelayCommand] private Task InstallUpdate() => Task.Run(() => InstallCoreAsync(hidden: false));

    private async Task CheckCoreAsync()
    {
        if (!await _operation.WaitAsync(0, _shutdown.Token)) return;
        try
        {
            if (!PanelUpdateInstaller.IsSupported)
            {
                await PublishAsync(() => Status = "Self-update is available in the Windows x64 single-file release, not a development build.");
                return;
            }
            if (_preparedExecutable is not null) return;
            await PublishAsync(() => Status = "Checking GitHub Releases…");
            var client = new GitHubReleaseClient(_http);
            var release = await client.CheckAsync(Version.Parse(PanelUpdateInstaller.CurrentVersion), _shutdown.Token);
            if (release is null)
            {
                await PublishAsync(() => Status = "Up to date · checked " + DateTimeOffset.Now.ToString("g"));
                return;
            }
            await PublishAsync(() => Status = $"Downloading {release.Version} and verifying SHA-256…");
            var directory = Path.Combine(PanelUpdateInstaller.CacheRoot, Guid.NewGuid().ToString("N"));
            _preparedExecutable = await client.PrepareAsync(release, directory, _shutdown.Token);
            await PublishAsync(() => { CanInstall = true; Status = $"{release.Version} ready. Install now, or leave the panel in the tray for automatic installation."; });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            await PublishAsync(() => Status = exception is HttpRequestException
                ? "GitHub Releases unavailable. The current version is unchanged; retry later."
                : "Update could not be verified. The current version is unchanged.");
        }
        finally { _operation.Release(); }
    }

    private async Task InstallCoreAsync(bool hidden)
    {
        if (!await _operation.WaitAsync(0, _shutdown.Token)) return;
        try
        {
            if (_preparedExecutable is null || !await Dispatcher.UIThread.InvokeAsync(() => (!hidden || AutomaticUpdates) && _canRestart(hidden))) return;
            await PublishAsync(() => { IsInstalling = true; CanInstall = false; Status = "Backing up the database and preparing to restart…"; });
            PanelUpdateInstaller.StartHelper(_preparedExecutable, _configuration, hidden, _backup);
            await PublishAsync(_exit);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            _preparedExecutable = null;
            await PublishAsync(() => { IsInstalling = false; CanInstall = false; Status = "Installation could not start. Check folder permissions and free space, then check for updates again."; });
        }
        finally { _operation.Release(); }
    }

    private async Task PublishAsync(Action action)
    {
        if (!_shutdown.IsCancellationRequested)
            await Dispatcher.UIThread.InvokeAsync(() => { if (!_shutdown.IsCancellationRequested) action(); });
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _http.Dispose();
        // The in-flight operation owns the semaphore until its cancellation has completed.
    }
}
