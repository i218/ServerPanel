using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core;
using Avalonia.Data.Core.Plugins;
using System.Linq;
using Avalonia.Markup.Xaml;
using ServerPanel.App.ViewModels;
using ServerPanel.App.Views;
using ServerPanel.App.Services;

namespace ServerPanel.App;

public partial class App : Application
{
    private readonly HostRegistry _registry = new();
    private PanelApiServer? _apiServer;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _apiServer = new PanelApiServer(_registry);
            _ = StartApiAsync(_apiServer);
            desktop.MainWindow = new MainWindow
            {
                DataContext = new MainWindowViewModel(_registry),
            };
            desktop.Exit += (_, _) => _apiServer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task StartApiAsync(PanelApiServer server)
    {
        try { await server.StartAsync(); }
        catch (Exception exception) { System.Diagnostics.Trace.WriteLine($"ServerPanel API failed to start: {exception}"); }
    }
}
