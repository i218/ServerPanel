using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.App.ViewModels;

public partial class MainWindowViewModel
{
    [ObservableProperty] private string _outputText = string.Empty;

    [ObservableProperty] private string _outputSummary = "No captured output yet";

    [ObservableProperty] private IReadOnlyList<FormattedOutputGroup> _outputGroups = [];

    [ObservableProperty] private bool _showRawOutput;

    [ObservableProperty] private string _consoleInputText = string.Empty;

    [ObservableProperty] private string _consoleInputStatus = string.Empty;

    [ObservableProperty] private bool _canSendConsoleInput;

    private string? _consoleTarget;

    public string? ConsoleContextKey => _consoleTarget;

    [ObservableProperty] private IReadOnlyList<OutputLine> _outputRecords = [];
    public IReadOnlyList<string> OutputFilters { get; } = ["All output", "Server", "Application", "Commands"];
    [ObservableProperty] private string _selectedOutputFilter = "All output";
    private IReadOnlyList<OutputLine> _unfilteredOutput = [];
    partial void OnSelectedOutputFilterChanged(string value) => ApplyOutput(_unfilteredOutput, force: true);

    private void RefreshConsoleTarget()
    {
        if (_applyingSnapshot) return;
        var key = ShowHostDetails && SelectedHost is { } host ? $"host/{host.Id}/{host.SessionId}" :
            ShowServiceDetails && SelectedManagedService is { } service ? $"service/{service.Id}/{service.ProcessId}/{service.ProcessStartedUtc:O}" : null;
        if (_consoleTarget != key)
        {
            _consoleTarget = key;
            OnPropertyChanged(nameof(ConsoleContextKey));
            ConsoleInputText = string.Empty;
            ConsoleInputStatus = string.Empty;
        }
        var wasAvailable = CanSendConsoleInput;
        CanSendConsoleInput = ShowHostDetails && SelectedHost is { SupportsConsoleInput: true, SessionId: not null, Status: "ONLINE" } ||
            ShowServiceDetails && SelectedManagedService is { CanWriteInput: true, IsRunning: true };
        if (CanSendConsoleInput && !wasAvailable) ConsoleInputStatus = string.Empty;
        if (!CanSendConsoleInput)
            ConsoleInputStatus = ShowHostDetails ? "Client must announce supportsConsoleInput=true and a sessionId in a fresh heartbeat."
                : "stdin unavailable: start/restart this service through the panel. Reattached processes have no stdin pipe.";
    }

    [RelayCommand]
    private async Task SendConsoleInput()
    {
        var key = _consoleTarget;
        var text = ConsoleInputText;
        var host = ShowHostDetails ? SelectedHost : null;
        var service = ShowServiceDetails ? SelectedManagedService : null;
        try
        {
            if (!CanSendConsoleInput) throw new InvalidOperationException("Console input is unavailable for this selection.");
            ConsoleInput.Validate(text);
            if (host is not null)
            {
                await Task.Run(() =>
                {
                    _registry.EnqueueCommand(host.Id, "console", text, host.SessionId);
                });
            }
            else if (service is { ProcessId: { } pid, ProcessStartedUtc: { } started })
                await Task.Run(() => _managedServices.SendInputAsync(service.Id, pid, started, text));
            else throw new InvalidOperationException("The selected process is not running.");
            if (_consoleTarget != key) return;
            if (ConsoleInputText == text) ConsoleInputText = string.Empty;
            ConsoleInputStatus = host is null ? "Written to stdin; execution is not confirmed." : "Console command queued for this session (valid for 60s). Await the client's ACK/output.";
            RequestDataSnapshot();
        }
        catch (Exception exception)
        {
            if (_consoleTarget == key) ConsoleInputStatus = exception is OperationCanceledException
                ? "Console write timed out; delivery is uncertain. Do not resend without checking the process output."
                : exception.Message;
        }
    }

    private int _outputRefreshPending;

    private int _outputTabVisible;

    [RelayCommand] private void OpenSelectedRecord() { DetailsTabIndex = 0; RefreshOutput(); }

    partial void OnDetailsTabIndexChanged(int value)
    {
        Volatile.Write(ref _outputTabVisible, value == 1 ? 1 : 0);
        RefreshOutput();
    }

    private void OnOutputChanged(object? sender, EventArgs args)
    {
        if (_backgroundRefresh is not null)
        {
            if (Volatile.Read(ref _outputTabVisible) == 1) _backgroundRefresh.Request();
            return;
        }
        if (Interlocked.Exchange(ref _outputRefreshPending, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            try { RefreshOutput(); }
            finally { Volatile.Write(ref _outputRefreshPending, 0); }
        });
    }

    private void RefreshOutput()
    {
        RefreshConsoleTarget();
        RequestSnapshot();
        if (_backgroundRefresh is not null)
        {
            var matches = _snapshot?.Query is { } query && query.ReadOutput && DetailsTabIndex == 1 &&
                (ShowHostDetails && query.HostId == SelectedHost?.Id || ShowServiceDetails && query.ServiceId == SelectedManagedService?.Id);
            ApplyOutput(matches ? _snapshot!.Output : []);
            return;
        }
        IReadOnlyList<OutputLine> lines = ShowHostDetails && SelectedHost is { } host
            ? _registry.GetOutput(host.Id)
            : ShowServiceDetails && SelectedManagedService is { } service
                ? _managedServices.GetOutput(service.Id) : [];
        ApplyOutput(lines);
    }

    private void ApplyOutput(IReadOnlyList<OutputLine> lines, bool force = false)
    {
        _unfilteredOutput = lines;
        var total = lines.Count;
        if (SelectedOutputFilter != "All output") lines = lines.Where(line => OutputFormatter.Classify(line) == SelectedOutputFilter).ToArray();
        OutputSummary = total == 0 ? "No captured output yet · client hosts must send output through the API"
            : $"Showing {lines.Count} of latest {total} / {LatestOutput.Capacity} records" + (lines.Count == 0 ? " · no matching records" : " · older output is overwritten");
        var text = string.Join(Environment.NewLine, lines.Select(line => $"[{line.RecordedAtUtc.ToLocalTime():HH:mm:ss.fff}] [{line.Stream}] {ConsoleColors.Plain(line.Text)}"));
        if (force || OutputText != text || !OutputRecords.SequenceEqual(lines))
        {
            OutputRecords = lines.ToArray();
            OutputText = text;
            OutputGroups = OutputFormatter.Format(lines);
        }
    }
}
