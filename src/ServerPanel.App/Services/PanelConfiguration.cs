using System.Globalization;

namespace ServerPanel.App.Services;

public sealed record PanelConfiguration(string DatabasePath, int ApiPort, int RetentionDays)
{
    public string ApiAddress => $"http://127.0.0.1:{ApiPort}";

    public static PanelConfiguration FromEnvironment()
    {
        var databasePath = Environment.GetEnvironmentVariable("SERVERPANEL_DATABASE_PATH");
        if (string.IsNullOrWhiteSpace(databasePath))
            databasePath = PanelDataPaths.GetDefaultDatabasePath();

        return new PanelConfiguration(
            Path.GetFullPath(databasePath),
            ReadBoundedInteger("SERVERPANEL_API_PORT", 5088, 1, 65535),
            ReadBoundedInteger("SERVERPANEL_RETENTION_DAYS", 30, 1, 3650));
    }

    private static int ReadBoundedInteger(string name, int fallback, int minimum, int maximum)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) ||
            result < minimum || result > maximum)
            throw new InvalidOperationException($"{name} must be an integer from {minimum} to {maximum}.");
        return result;
    }
}
