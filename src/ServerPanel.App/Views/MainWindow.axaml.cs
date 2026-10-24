using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.ComponentModel;
using ServerPanel.App.Services;
using ServerPanel.App.ViewModels;

namespace ServerPanel.App.Views;

public partial class MainWindow : Window
{
    private readonly ForceStopHold _forceStopHold = new();
    private readonly DispatcherTimer _holdTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private IPointer? _shiftGesturePointer;
    private MainWindowViewModel? _holdModel;
    private Button _stopButton = null!;

    public MainWindow()
    {
        InitializeComponent();
        _stopButton = this.FindControl<Button>("LocalStopButton")!;
        _stopButton.AddHandler(PointerPressedEvent, OnStopPressed, RoutingStrategies.Tunnel);
        _stopButton.AddHandler(PointerReleasedEvent, OnStopReleased, RoutingStrategies.Tunnel);
        _stopButton.PointerCaptureLost += (_, _) => CancelHold();
        _stopButton.PointerExited += (_, _) => CancelHold();
        _stopButton.PointerMoved += (_, args) =>
        {
            if (_forceStopHold.Target is not null &&
                (!args.KeyModifiers.HasFlag(KeyModifiers.Shift) || !args.GetCurrentPoint(_stopButton).Properties.IsLeftButtonPressed))
                CancelHold();
        };
        AddHandler(KeyUpEvent, (_, args) =>
        {
            if (args.Key is Key.LeftShift or Key.RightShift) CancelHold();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => CancelHold();
        Closing += (_, _) => CancelHold();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && !IsVisible) CancelHold();
        };
        _holdTimer.Tick += OnHoldTick;
    }

    private void OnStopPressed(object? sender, PointerPressedEventArgs args)
    {
        if (args.GetCurrentPoint(_stopButton).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        CancelHold();
        _shiftGesturePointer = null;
        if (!args.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        args.Handled = true; // Never turn a short Shift-click into an ordinary Stop.
        _shiftGesturePointer = args.Pointer;
        args.Pointer.Capture(_stopButton);
        if (DataContext is not MainWindowViewModel model || model.GetSelectedForceStopTarget() is not { } target) return;
        _holdModel = model;
        model.PropertyChanged += OnHoldSelectionChanged;
        _forceStopHold.Begin(target);
        model.LocalStopCaption = "Kill in 5s";
        _holdTimer.Start();
    }

    private void OnStopReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (_shiftGesturePointer != args.Pointer) return;
        args.Handled = true;
        CancelHold();
        _shiftGesturePointer = null;
        args.Pointer.Capture(null);
    }

    private void OnHoldSelectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        // A collection refresh can briefly clear selection; the timer validates the final process identity.
        if (_holdModel?.IsApplyingSnapshot == true) return;
        if (_holdModel?.GetSelectedForceStopTarget() != _forceStopHold.Target) CancelHold();
    }

    private async void OnHoldTick(object? sender, EventArgs args)
    {
        var model = _holdModel;
        if (model is null) { CancelHold(); return; }
        var target = _forceStopHold.Update(model.GetSelectedForceStopTarget(),
            IsActive && IsVisible && _shiftGesturePointer?.Captured == _stopButton);
        if (target is not null)
        {
            CancelHold();
            await model.ForceStopManagedServiceAsync(target);
        }
        else if (_forceStopHold.Target is null) CancelHold();
        else model.LocalStopCaption = $"Kill in {_forceStopHold.RemainingSeconds}s";
    }

    private void CancelHold()
    {
        _holdTimer.Stop();
        _forceStopHold.Cancel();
        if (_holdModel is not null)
        {
            _holdModel.PropertyChanged -= OnHoldSelectionChanged;
            _holdModel.LocalStopCaption = "Stop";
            _holdModel = null;
        }
    }

    private async void ConsoleInputKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || args.KeyModifiers != KeyModifiers.None || DataContext is not MainWindowViewModel model) return;
        args.Handled = true;
        if (model.CanSendConsoleInput && !model.SendConsoleInputCommand.IsRunning)
            await model.SendConsoleInputCommand.ExecuteAsync(null);
    }

    private async void AddManagedServiceClick(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select a local application executable",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Applications")
                {
                    Patterns = OperatingSystem.IsWindows() ? ["*.exe"] : ["*"],
                },
            ],
        });
        if (files.Count == 0)
            return;

        var path = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            viewModel.LastAction = "The selected application does not have a local file path";
            return;
        }

        await viewModel.AddManagedService(path);
    }
}
