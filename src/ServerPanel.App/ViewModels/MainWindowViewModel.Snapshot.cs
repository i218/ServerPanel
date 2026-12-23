using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.App.ViewModels;

public partial class MainWindowViewModel
{
    public void SetWindowVisible(bool visible)
    {
        if (visible) Interlocked.Exchange(ref _fullSnapshotRequested, 1);
        _backgroundRefresh?.SetEnabled(visible);
        Security?.SetVisible(visible && IsSettingsSection);
    }

    private void RequestSnapshot()
    {
        if (!_applyingSnapshot) RequestDataSnapshot();
    }

    private void RequestDataSnapshot()
    {
        Interlocked.Exchange(ref _fullSnapshotRequested, 1);
        _backgroundRefresh?.Request();
    }

    private PanelUiQuery CaptureQuery()
    {
        var period = GetEventPeriod();
        return new PanelUiQuery(ShowHostDetails ? SelectedHost?.Id : null,
            ShowServiceDetails ? SelectedManagedService?.Id : null, DetailsTabIndex == 1, period.From, period.To,
            Interlocked.Exchange(ref _fullSnapshotRequested, 0) == 0 && _snapshot is not null);
    }

    private IReadOnlyList<ManagedServiceSnapshot> ReadServices() => _backgroundRefresh is null
        ? _managedServices.GetServices() : _snapshot?.Services ?? [];

    private async Task<PanelUiSnapshot> LoadSnapshotAsync(CancellationToken cancellation)
    {
        var request = await Dispatcher.UIThread.InvokeAsync(() => (Query: CaptureQuery(), Previous: _snapshot), DispatcherPriority.Background, cancellation);
        cancellation.ThrowIfCancellationRequested();
        return await Task.Run(() => PanelUiSnapshot.Read(_registry, _managedServices, request.Query, request.Previous), cancellation).ConfigureAwait(false);
    }

    private void ApplySnapshot(PanelUiSnapshot snapshot)
    {
        _snapshot = snapshot;
        _snapshotEditorServiceId = SelectedManagedService?.Id;
        _applyingSnapshot = true;
        try
        {
            if (snapshot.Query.OutputOnly) { RefreshOutput(); return; }
            RefreshFromRegistry();
            if (_pendingServiceId is { } id && ManagedServices.FirstOrDefault(service => service.Id == id) is { } added)
            {
                _pendingServiceId = null;
                SelectedManagedService = added;
                RequestDataSnapshot();
            }
        }
        finally { _applyingSnapshot = false; _snapshotEditorServiceId = null; RefreshConsoleTarget(); }
    }
}
