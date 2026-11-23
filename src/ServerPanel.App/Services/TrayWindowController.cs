using Avalonia;
using Avalonia.Controls;

namespace ServerPanel.App.Services;

public sealed class TrayWindowController : IDisposable
{
    private readonly Window _window;
    private WindowState _restoreState;

    public TrayWindowController(Window window)
    {
        _window = window;
        _restoreState = window.WindowState == WindowState.Minimized ? WindowState.Normal : window.WindowState;
        window.PropertyChanged += OnWindowChanged;
    }

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property != Window.WindowStateProperty) return;
        if (_window.WindowState == WindowState.Minimized) _window.Hide();
        else _restoreState = _window.WindowState;
    }

    public void Show()
    {
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = _restoreState;
        if (!_window.IsVisible) _window.Show();
        _window.Activate();
    }

    public void Dispose() => _window.PropertyChanged -= OnWindowChanged;
}
