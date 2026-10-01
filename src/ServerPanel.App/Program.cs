using Avalonia;
using System;

namespace ServerPanel.App;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] is "--backup" or "--restore")
        {
            try
            {
                if (args[0] == "--backup" && args.Length == 2)
                {
                    var configuration = Services.PanelConfiguration.FromEnvironment();
                    using var store = new Services.SqlitePanelStore(configuration.DatabasePath, configuration.RetentionDays);
                    store.CreateBackup(args[1]);
                }
                else if (args[0] == "--restore" && args.Length == 3)
                    Services.SqlitePanelStore.RestoreToNewDatabase(args[1], args[2]);
                else throw new ArgumentException("Usage: --backup new-file.db or --restore backup.db new-file.db");
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception.Message);
                Environment.ExitCode = 1;
            }
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
