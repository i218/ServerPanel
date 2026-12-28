using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.App.Views;

public partial class LogConsole : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<FormattedOutputGroup>> GroupsProperty =
        AvaloniaProperty.Register<LogConsole, IReadOnlyList<FormattedOutputGroup>>(nameof(Groups), []);
    public static readonly StyledProperty<IReadOnlyList<OutputLine>> RecordsProperty =
        AvaloniaProperty.Register<LogConsole, IReadOnlyList<OutputLine>>(nameof(Records), []);
    public static readonly StyledProperty<string> RawTextProperty = AvaloniaProperty.Register<LogConsole, string>(nameof(RawText), "");
    public static readonly StyledProperty<bool> ShowRawProperty = AvaloniaProperty.Register<LogConsole, bool>(nameof(ShowRaw));
    public static readonly StyledProperty<string?> ContextKeyProperty = AvaloniaProperty.Register<LogConsole, string?>(nameof(ContextKey));
    public IReadOnlyList<FormattedOutputGroup> Groups { get => GetValue(GroupsProperty); set => SetValue(GroupsProperty, value); }
    public IReadOnlyList<OutputLine> Records { get => GetValue(RecordsProperty); set => SetValue(RecordsProperty, value); }
    public string RawText { get => GetValue(RawTextProperty); set => SetValue(RawTextProperty, value); }
    public bool ShowRaw { get => GetValue(ShowRawProperty); set => SetValue(ShowRawProperty, value); }
    public string? ContextKey { get => GetValue(ContextKeyProperty); set => SetValue(ContextKeyProperty, value); }

    private readonly ConsoleScrollNavigation _navigation = new();
    private ScrollViewer? _viewer;
    private ScrollBar _vertical = null!, _horizontal = null!;
    private TextBlock _following = null!;
    private bool _syncing, _pending, _reset, _restoreQueued, _captureQueued;
    private ConsoleScrollPosition? _stable;
    private ConsoleScrollPosition? _restore;
    private double Maximum => Math.Max(0, _viewer!.Extent.Height - _viewer.Viewport.Height);

    public LogConsole()
    {
        InitializeComponent();
        _viewer = this.FindControl<ScrollViewer>("Viewer")!;
        _vertical = this.FindControl<ScrollBar>("VerticalBar")!;
        _horizontal = this.FindControl<ScrollBar>("HorizontalBar")!;
        _following = this.FindControl<TextBlock>("FollowingBadge")!;
        WireArrow(this.FindControl<Button>("UpArrow")!, down: false);
        WireArrow(this.FindControl<Button>("DownArrow")!, down: true);
        _vertical.PropertyChanged += (_, args) =>
        {
            if (args.Property == RangeBase.ValueProperty && !_syncing)
            {
                if (_vertical.Value < _viewer.Offset.Y - 0.5) StopFollowing();
                _viewer.Offset = new Vector(_viewer.Offset.X, _vertical.Value);
            }
        };
        _horizontal.PropertyChanged += (_, args) =>
        {
            if (args.Property == RangeBase.ValueProperty && !_syncing)
                _viewer.Offset = new Vector(_horizontal.Value, _viewer.Offset.Y);
        };
        AddHandler(PointerWheelChangedEvent, (_, args) => { if (args.Delta.Y > 0) StopFollowing(); }, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnConsoleKeyDown, RoutingStrategies.Tunnel);
        _viewer.ScrollChanged += (_, args) =>
        {
            if ((args.ExtentDelta != default || args.ViewportDelta != default) && !_pending)
                QueueRestore();
            SyncBars();
            if (!_pending) QueueCapture();
        };
        LayoutUpdated += (_, _) =>
        {
            if (_pending && IsEffectivelyVisible && _viewer.Viewport.Height > 0) ScheduleRestore();
            SyncBars();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_viewer is null) return;
        if (change.Property == ContextKeyProperty)
        {
            _navigation.Reset(); _stable = _restore = null; _reset = true; _pending = true;
            InvalidateArrange();
            ScheduleRestore();
        }
        else if (change.Property == GroupsProperty || change.Property == RecordsProperty ||
                 change.Property == RawTextProperty || change.Property == ShowRawProperty)
            QueueRestore();
    }

    private void QueueRestore()
    {
        if (!_pending) _restore = _stable ?? CapturePosition();
        _pending = true;
        InvalidateArrange();
        ScheduleRestore();
    }

    private void ScheduleRestore()
    {
        if (_restoreQueued) return;
        _restoreQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _restoreQueued = false;
            if (!_pending || !IsEffectivelyVisible || _viewer!.Viewport.Height <= 0) return;
            var offset = _reset || _navigation.Following ? Maximum : Resolve(_restore);
            _pending = _reset = false;
            _viewer.Offset = new Vector(_viewer.Offset.X, Math.Clamp(offset, 0, Maximum));
            SyncBars();
            QueueCapture();
        }, DispatcherPriority.Background);
    }

    private void QueueCapture()
    {
        if (_captureQueued) return;
        _captureQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _captureQueued = false;
            if (!_pending && IsEffectivelyVisible) _stable = CapturePosition();
        }, DispatcherPriority.Background);
    }

    private void WireArrow(Button button, bool down)
    {
        button.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (!args.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
            args.Handled = true; // Suppress the ordinary Click, including Shift-click's default scroll step.
            button.Focus();
            Navigate(down, args.KeyModifiers.HasFlag(KeyModifiers.Shift));
        }, RoutingStrategies.Tunnel);
        button.Click += (_, _) => Navigate(down, shift: false); // Keyboard/automation activation.
    }

    private void OnConsoleKeyDown(object? sender, KeyEventArgs args)
    {
        if ((args.Key is Key.Up or Key.Down) && (args.KeyModifiers & ~KeyModifiers.Shift) == 0)
        {
            args.Handled = true;
            Navigate(args.Key == Key.Down, args.KeyModifiers.HasFlag(KeyModifiers.Shift));
        }
        else if (args.Key is Key.PageUp or Key.PageDown or Key.Home or Key.End)
        {
            if (args.Key is Key.PageUp or Key.Home) StopFollowing();
            if (args.Key is Key.Home or Key.End)
                Navigate(args.Key == Key.End, shift: true);
            else
                _viewer!.Offset = new Vector(_viewer.Offset.X, Math.Clamp(_viewer.Offset.Y +
                    (args.Key == Key.PageDown ? 1 : -1) * _viewer.Viewport.Height, 0, Maximum));
            args.Handled = true;
        }
    }

    private void Navigate(bool down, bool shift)
    {
        var request = _navigation.Navigate(down, shift, CapturePosition());
        _pending = _reset = false;
        var offset = request.Destination switch
        {
            ConsoleScrollDestination.Top => 0,
            ConsoleScrollDestination.Bottom => Maximum,
            _ => Resolve(request.Position),
        };
        _viewer!.Offset = new Vector(_viewer.Offset.X, offset);
        QueueCapture();
        SyncBars();
    }

    private void StopFollowing()
    {
        _navigation.ManualScroll();
        _pending = _reset = false;
        if (_viewer is not null) _stable = CapturePosition();
        if (_following is not null) _following.IsVisible = false;
    }

    private List<(Control Control, FormattedOutputLine Line, double Y)> Rows() => this.GetVisualDescendants()
        .OfType<Control>().Where(control => control.IsVisible && control.Tag is FormattedOutputLine)
        .Select(control => (Control: control, Line: (FormattedOutputLine)control.Tag!, Y: control.TranslatePoint(default, _viewer!)?.Y ?? 0))
        .ToList();

    private ConsoleScrollPosition CapturePosition()
    {
        var offset = _viewer!.Offset.Y;
        if (ShowRaw && Records.Count > 0)
        {
            var index = Math.Clamp((int)(offset / 18), 0, Records.Count - 1);
            return new(Records[index].Sequence, offset - index * 18, offset, Maximum);
        }
        var rows = Rows();
        var row = rows.FirstOrDefault(row => row.Y + row.Control.Bounds.Height > 0);
        return new(row.Control is null ? null : row.Line.FirstSequence, row.Control is null ? 0 : -row.Y, offset, Maximum);
    }

    private double Resolve(ConsoleScrollPosition? position)
    {
        if (position is null) return _viewer!.Offset.Y;
        if (position.Sequence is not { } sequence) return Math.Clamp(position.Offset, 0, Maximum);
        if (ShowRaw)
        {
            var index = ConsoleScrollNavigation.FindRecord(Records.Select(r => (r.Sequence, r.Sequence)).ToArray(), sequence);
            return index < 0 ? 0 : Math.Clamp(index * 18 + position.WithinRecord, 0, Maximum);
        }
        var rows = Rows();
        var found = ConsoleScrollNavigation.FindRecord(rows.Select(r => (r.Line.FirstSequence, r.Line.LastSequence)).ToArray(), sequence);
        if (found < 0) return 0;
        var target = rows[found];
        return Math.Clamp(_viewer!.Offset.Y + target.Y + Math.Clamp(position.WithinRecord, -_viewer.Viewport.Height, Math.Max(0, target.Control.Bounds.Height - 1)), 0, Maximum);
    }

    private void SyncBars()
    {
        if (_viewer is null) return;
        _syncing = true;
        try
        {
            _vertical.Maximum = Maximum;
            _vertical.ViewportSize = _viewer.Viewport.Height;
            _vertical.LargeChange = _viewer.Viewport.Height;
            _vertical.Value = _viewer.Offset.Y;
            _horizontal.Maximum = Math.Max(0, _viewer.Extent.Width - _viewer.Viewport.Width);
            _horizontal.ViewportSize = _viewer.Viewport.Width;
            _horizontal.LargeChange = _viewer.Viewport.Width;
            _horizontal.Value = _viewer.Offset.X;
            _following.IsVisible = _navigation.Following;
        }
        finally { _syncing = false; }
    }
}
