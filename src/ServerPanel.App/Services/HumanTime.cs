namespace ServerPanel.App.Services;

public static class HumanTime
{
    public static string Duration(TimeSpan value)
    {
        if (value < TimeSpan.Zero) value = TimeSpan.Zero;
        if (value.TotalDays >= 1) return $"{(long)value.TotalDays}d {value.Hours}h";
        if (value.TotalHours >= 1) return $"{value.Hours}h {value.Minutes}m";
        if (value.TotalMinutes >= 1) return $"{value.Minutes}m {value.Seconds}s";
        return $"{value.Seconds}s";
    }
    public static string Ago(DateTimeOffset at, DateTimeOffset now) => now - at < TimeSpan.FromSeconds(2) ? "just now" : Duration(now - at) + " ago";
    public static string Until(DateTimeOffset at, DateTimeOffset now) => at <= now ? "expired" : "in " + Duration(at - now);
}
