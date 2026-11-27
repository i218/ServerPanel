using Avalonia;
using System;

namespace ServerPanel.App;

sealed class Program
{
    internal static Services.PanelConfiguration? LoginConfiguration { get; private set; }
    internal static Services.PanelConfiguration? ResumeConfiguration { get; private set; }
    internal static bool ResumeHidden { get; private set; }
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--accounts-info")
        {
            try
            {
                var configuration = Services.PanelConfiguration.FromEnvironment();
                Services.RemoteAccessSettings.ApplySaved(configuration.DatabasePath);
                var instance = Guid.Parse(Environment.GetEnvironmentVariable("SERVERPANEL_INSTANCE_ID") ?? "");
                using var accounts = new Security.AccountAuthority(System.IO.Path.Combine(configuration.DatabasePath + ".security", "accounts.db"), instance,
                    Environment.GetEnvironmentVariable("SERVERPANEL_ACCOUNTS_OWNER_KEY") ?? "");
                using var output = new System.IO.FileStream(System.IO.Path.GetFullPath(args[1]), System.IO.FileMode.CreateNew, System.IO.FileAccess.Write);
                System.Text.Json.JsonSerializer.Serialize(output, new Connection.AccountServerInfo(instance, accounts.OwnerId, accounts.IssuerPublicKey),
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true });
            }
            catch { Console.Error.WriteLine("Cannot export account public configuration. Check identity/owner key, DPAPI account and a new output filename."); Environment.ExitCode = 1; }
            return;
        }
        if (args.Length == 2 && args[0] == "--apply-update")
        {
            Environment.ExitCode = Services.PanelUpdateInstaller.RunHelperAsync(args[1]).GetAwaiter().GetResult();
            return;
        }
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
        try
        {
            if (args.Length > 0 && args[0] == "--after-update")
            {
                if (args.Length != 5 || args[4] is not ("hidden" or "visible")) throw new ArgumentException("Invalid update restart arguments.");
                ResumeConfiguration = Services.WindowsLoginStartup.ParseArguments(["--windows-login", args[1], args[2], args[3]]);
                ResumeHidden = args[4] == "hidden";
            }
            if (args.Length > 0 && args[0] == "--windows-login")
                LoginConfiguration = Services.WindowsLoginStartup.ParseArguments(args);
            using var instance = Services.PanelInstanceLease.TryAcquire();
            if (instance is null) return;
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(LoginConfiguration is null && ResumeConfiguration is null ? args : []);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            Environment.ExitCode = 1;
        }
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
