using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public enum OutputSeverity { Unknown, Debug, Info, Warning, Error }
public sealed record FormattedOutputLine(string Symbol, string Text, string Color, string Source, OutputSeverity Severity, int Count = 1)
{
    public long FirstSequence { get; init; }
    public long LastSequence { get; init; }
    public string RepeatLabel => Count > 1 ? $"×{Count}" : "";
    public IReadOnlyList<ConsoleSpan> Spans { get; init; } = [];
    public IReadOnlyList<ConsoleSpan> Prefix { get; init; } = [];
    public string PrefixText { get; init; } = "";
    public bool ShowPrefix { get; init; }
    public double PrefixOpacity => ShowPrefix ? 1 : 0;
    public string Identity { get; init; } = "";
    public string Category { get; init; } = "Server";
}
public sealed record FormattedOutputGroup(string Timestamp, string Color, string Symbol, IReadOnlyList<FormattedOutputLine> Lines);

/// <summary>Presentation only. Raw records remain unchanged; no terminal escapes or markup are executed.</summary>
public static class OutputFormatter
{
    private static readonly Regex Clock = new(@"^\[(?<time>\d{2}:\d{2}:\d{2}(?:[.,]\d{1,7})?)(?:\s+(?<level>TRACE|DEBUG|INFO|WARN|WARNING|ERROR|FATAL|SEVERE))?\]:? ?", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex Date = new(@"^\[?(?<time>\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})?)\]? ?", RegexOptions.NonBacktracking);
    private static readonly Regex Source = new(@"^\[(?<source>stdout|stderr|log)\] ?", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex Level = new(@"^(?:\[[^\]]{1,80}\]\s*){0,3}\[?(?<level>TRACE|DEBUG|DBG|INFORMATION|INFO|INF|WARNING|WARN|WRN|ERROR|ERR|FATAL|CRITICAL|CRIT)\]?(?:\s|:|\||$)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex ThreadLevel = new(@"^\[[^\]/]{1,80}/(?<level>TRACE|DEBUG|INFO|WARN|WARNING|ERROR|FATAL|SEVERE)\]", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex PrefixPattern = new(@"^\[[^\]\r\n]{1,160}\](?: \[[^\]\r\n]{1,160}\])?:? ?", RegexOptions.NonBacktracking);

    public static string Classify(OutputLine record)
    {
        var text = ConsoleColors.Plain(record.Text).TrimStart();
        var clock = Clock.Match(text); if (clock.Success) text = text[clock.Length..];
        var date = Date.Match(text); if (date.Success) text = text[date.Length..];
        var source = Source.Match(text); if (source.Success) text = text[source.Length..];
        if (text.StartsWith("> ", StringComparison.Ordinal)) return "Commands";
        if (text.StartsWith("[MIE]", StringComparison.OrdinalIgnoreCase)) return "Application";
        return record.Stream == "log" ? "Application" : "Server";
    }

    public static IReadOnlyList<FormattedOutputGroup> Format(IReadOnlyList<OutputLine> records)
    {
        var result = new List<FormattedOutputGroup>();
        var lines = new List<FormattedOutputLine>();
        DateTime? second = null;
        var worst = OutputSeverity.Unknown;
        FormattedOutputLine? pending = null;
        DateTime first = default, last = default;
        var count = 0;
        long firstSequence = 0, lastSequence = 0;
        string? lastPrefix = null;
        void Flush()
        {
            if (second is null) return;
            result.Add(new FormattedOutputGroup(second.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture), Color(worst), Symbol(worst, "log"), lines.ToArray()));
            lines.Clear(); second = null; worst = OutputSeverity.Unknown;
        }
        void FlushRun()
        {
            if (pending is null) return;
            var startSecond = new DateTime(first.Ticks - first.Ticks % TimeSpan.TicksPerSecond);
            var endSecond = new DateTime(last.Ticks - last.Ticks % TimeSpan.TicksPerSecond);
            if (count > 1 && startSecond != endSecond)
            {
                Flush();
                var format = first.Date == last.Date ? "HH:mm:ss" : "dd.MM.yyyy HH:mm:ss";
                var range = first.ToString(format, CultureInfo.InvariantCulture) + " – " + last.ToString(format, CultureInfo.InvariantCulture);
                result.Add(new FormattedOutputGroup(range, pending.Color, pending.Symbol, [pending with { Count = count, FirstSequence = firstSequence, LastSequence = lastSequence }]));
                return;
            }
            if (second != startSecond) { Flush(); second = startSecond; }
            worst = (OutputSeverity)Math.Max((int)worst, (int)pending.Severity);
            lines.Add(pending with { Count = count, FirstSequence = firstSequence, LastSequence = lastSequence });
        }
        foreach (var record in records)
        {
            var spans = ConsoleColors.Parse(record.Text);
            var text = string.Concat(spans.Select(span => span.Text));
            var cut = 0;
            string? clockLevel = null;
            var time = record.RecordedAtUtc.ToLocalTime().DateTime;
            var match = Clock.Match(text);
            if (match.Success && TimeSpan.TryParse(match.Groups["time"].Value.Replace(',', '.'), CultureInfo.InvariantCulture, out var clock) && clock < TimeSpan.FromDays(1))
            {
                time = time.Date + clock;
                clockLevel = match.Groups["level"].Value;
                cut += match.Length;
                text = text[match.Length..];
            }
            else
            {
                match = Date.Match(text);
                if (match.Success && DateTimeOffset.TryParse(match.Groups["time"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date))
                {
                    time = date.LocalDateTime;
                    cut += match.Length;
                    text = text[match.Length..];
                }
            }
            var source = record.Stream;
            var transport = Source.Match(text);
            if (transport.Success) { source = transport.Groups["source"].Value.ToLowerInvariant(); cut += transport.Length; text = text[transport.Length..]; }
            var severity = string.IsNullOrEmpty(clockLevel) ? DetectSeverity(text, source) : DetectSeverity(clockLevel + ":", source);
            var body = ConsoleColors.Skip(spans, cut);
            var prefixLength = PrefixPattern.Match(text).Length;
            var prefixText = text[..prefixLength].TrimEnd();
            if (Regex.IsMatch(prefixText, @"^\[(TRACE|DEBUG|INFO|WARN|WARNING|ERROR|FATAL)\]$", RegexOptions.IgnoreCase)) { prefixLength = 0; prefixText = ""; }
            var line = new FormattedOutputLine(Symbol(severity, source), text, Color(severity), source, severity)
            {
                Spans = ConsoleColors.Skip(body, prefixLength), Prefix = ConsoleColors.Take(body, prefixLength), PrefixText = prefixText,
                ShowPrefix = prefixLength > 0 && prefixText != lastPrefix,
                Identity = JsonSerializer.Serialize(body), Category = Classify(record)
            };
            lastPrefix = prefixLength > 0 ? prefixText : null;
            if (pending is not null && pending.Identity == line.Identity && pending.Source == line.Source && pending.Severity == line.Severity && time >= last)
            {
                last = time;
                lastSequence = record.Sequence;
                count++;
                continue;
            }
            FlushRun();
            pending = line; first = last = time; count = 1;
            firstSequence = lastSequence = record.Sequence;
        }
        FlushRun();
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
        label ??= ThreadLevel.Match(text) is { Success: true } thread ? thread.Groups["level"].Value : Level.Match(text).Groups["level"].Value;
        return label.ToUpperInvariant() switch
        {
            "FATAL" or "CRITICAL" or "CRIT" or "ERROR" or "ERR" or "SEVERE" => OutputSeverity.Error,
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
