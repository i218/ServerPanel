using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public enum OutputSeverity { Unknown, Debug, Info, Warning, Error }
public sealed record FormattedOutputLine(string Symbol, string Text, string Color, string Source, OutputSeverity Severity);
public sealed record FormattedOutputGroup(string Timestamp, string Color, string Symbol, IReadOnlyList<FormattedOutputLine> Lines);

/// <summary>Presentation only. Raw records remain unchanged; no terminal escapes or markup are executed.</summary>
public static class OutputFormatter
{
    private static readonly Regex Ansi = new(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.NonBacktracking);
    private static readonly Regex Clock = new(@"^\[(?<time>\d{2}:\d{2}:\d{2}(?:[.,]\d{1,7})?)\]\s*", RegexOptions.NonBacktracking);
    private static readonly Regex Date = new(@"^\[?(?<time>\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})?)\]?\s*", RegexOptions.NonBacktracking);
    private static readonly Regex Source = new(@"^\[(?<source>stdout|stderr|log)\]\s*", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex Level = new(@"^(?:\[[^\]]{1,80}\]\s*){0,3}\[?(?<level>TRACE|DEBUG|DBG|INFORMATION|INFO|INF|WARNING|WARN|WRN|ERROR|ERR|FATAL|CRITICAL|CRIT)\]?(?:\s|:|\||$)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    public static IReadOnlyList<FormattedOutputGroup> Format(IReadOnlyList<OutputLine> records)
    {
        var result = new List<FormattedOutputGroup>();
        var lines = new List<FormattedOutputLine>();
        DateTime? second = null;
        var worst = OutputSeverity.Unknown;
        void Flush()
        {
            if (second is null) return;
            result.Add(new FormattedOutputGroup(second.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture), Color(worst), Symbol(worst, "log"), lines.ToArray()));
        }
        foreach (var record in records)
        {
            var text = new string(Ansi.Replace(record.Text, "").Where(c => !char.IsControl(c) || c == '\t').ToArray());
            var time = record.RecordedAtUtc.ToLocalTime().DateTime;
            var match = Clock.Match(text);
            if (match.Success && TimeSpan.TryParse(match.Groups["time"].Value.Replace(',', '.'), CultureInfo.InvariantCulture, out var clock) && clock < TimeSpan.FromDays(1))
            {
                time = time.Date + clock;
                text = text[match.Length..];
            }
            else
            {
                match = Date.Match(text);
                if (match.Success && DateTimeOffset.TryParse(match.Groups["time"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date))
                {
                    time = date.LocalDateTime;
                    text = text[match.Length..];
                }
            }
            var source = record.Stream;
            var transport = Source.Match(text);
            if (transport.Success) { source = transport.Groups["source"].Value.ToLowerInvariant(); text = text[transport.Length..]; }
            var severity = DetectSeverity(text, source);
            var currentSecond = new DateTime(time.Ticks - time.Ticks % TimeSpan.TicksPerSecond);
            if (second != currentSecond)
            {
                Flush(); lines.Clear(); worst = OutputSeverity.Unknown; second = currentSecond;
            }
            worst = (OutputSeverity)Math.Max((int)worst, (int)severity);
            lines.Add(new FormattedOutputLine(Symbol(severity, source), text, Color(severity), source, severity));
        }
        Flush();
        return result;
    }

    public static OutputSeverity DetectSeverity(string text, string source)
    {
        text = text.TrimStart();
        string? label = null;
        if (text.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 });
                foreach (var property in document.RootElement.EnumerateObject())
                    if (property.Name.ToLowerInvariant() is "level" or "loglevel" or "severity" or "@l" or "log.level" && property.Value.ValueKind == JsonValueKind.String)
                        label = property.Value.GetString();
            }
            catch (JsonException) { /* Malformed/unstructured JSON stays plain text. */ }
        }
        label ??= Level.Match(text).Groups["level"].Value;
        return label.ToUpperInvariant() switch
        {
            "FATAL" or "CRITICAL" or "CRIT" or "ERROR" or "ERR" => OutputSeverity.Error,
            "WARNING" or "WARN" or "WRN" => OutputSeverity.Warning,
            "INFORMATION" or "INFO" or "INF" => OutputSeverity.Info,
            "TRACE" or "DEBUG" or "DBG" => OutputSeverity.Debug,
            _ => source == "stderr" ? OutputSeverity.Error : OutputSeverity.Unknown,
        };
    }

    private static string Color(OutputSeverity severity) => severity switch
    {
        OutputSeverity.Error => "#FF6B7A",
        OutputSeverity.Warning => "#F5C26B",
        OutputSeverity.Info => "#69B9FF",
        _ => "#8A9BAE",
    };
    private static string Symbol(OutputSeverity severity, string source) => severity switch
    {
        OutputSeverity.Error => "✖",
        OutputSeverity.Warning => "⚠",
        OutputSeverity.Info => "ℹ",
        OutputSeverity.Debug => "·",
        _ => source == "stdout" ? "›" : "•",
    };
}
