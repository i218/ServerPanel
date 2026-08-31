namespace ServerPanel.App.Services;

public static class PanelDataPaths
{
    public static string GetDefaultDatabasePath()
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
            throw new InvalidOperationException("The local application data directory is unavailable.");

        return Path.Combine(localData, "ServerPanel", "serverpanel.db");
    }
}
