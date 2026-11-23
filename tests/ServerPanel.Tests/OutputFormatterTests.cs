using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class OutputFormatterTests
{
    private static readonly DateTimeOffset Time = new(2026, 10, 25, 15, 47, 5, TimeSpan.Zero);
    private static OutputLine Line(string text, string stream = "log", int offsetMs = 0) => new(offsetMs, stream, text, Time.AddMilliseconds(offsetMs));

    [Fact]
    public void UserExampleGroupsEachSecondWithWorstSeverityAndTransportSymbols()
    {
        var groups = OutputFormatter.Format([
            Line("[15:47:05.162] [log] INFO: Monitoring enabled; hostId=test"),
            Line("[15:47:05.999] [log] INFO: Client optional mode enabled"),
            Line("[15:55:51.240] [stdout] [SourceMovement] MP: state reports kept out of cmd.txt"),
            Line("[15:55:51.240] [log] WARNING: Command polling unavailable: IOException"),
            Line("[18:37:57.509] [stdout] [ZB] Transformed: zombie.CombatManager (new load)"),
            Line("[18:37:58.524] [stdout] [ZB] hasMultipleSignatures: false")]);
        Assert.Equal(4, groups.Count);
        Assert.Equal("15:47:05", groups[0].Timestamp);
        Assert.Equal(2, groups[0].Lines.Count);
        Assert.Equal("#69B9FF", groups[0].Color);
        Assert.Equal("#F5C26B", groups[1].Color);
        Assert.Equal("›", groups[1].Lines[0].Symbol);
        Assert.Equal("⚠", groups[1].Lines[1].Symbol);
        Assert.Equal("stdout", groups[1].Lines[0].Source);
        Assert.DoesNotContain("[stdout]", groups[1].Lines[0].Text);
        Assert.StartsWith("[SourceMovement]", groups[1].Lines[0].Text);
    }

    [Theory]
    [InlineData("INFO: ready", "log", OutputSeverity.Info)]
    [InlineData("info: Microsoft.Hosting.Lifetime[0]", "stdout", OutputSeverity.Info)]
    [InlineData("[INFO] ready", "stdout", OutputSeverity.Info)]
    [InlineData("[main] WARN class - retry", "stdout", OutputSeverity.Warning)]
    [InlineData("ERROR: failed", "stdout", OutputSeverity.Error)]
    [InlineData("FATAL broken", "log", OutputSeverity.Error)]
    [InlineData("CRITICAL: broken", "log", OutputSeverity.Error)]
    [InlineData("debug: detail", "log", OutputSeverity.Debug)]
    [InlineData("{\"level\":\"Warning\",\"message\":\"retry\"}", "log", OutputSeverity.Warning)]
    [InlineData("{\"@l\":\"Error\",\"@m\":\"broken\"}", "log", OutputSeverity.Error)]
    [InlineData("{\"LogLevel\":\"Information\",\"Message\":\"ready\"}", "log", OutputSeverity.Info)]
    [InlineData("{bad json", "log", OutputSeverity.Unknown)]
    [InlineData("errors=0 warnings=0", "stdout", OutputSeverity.Unknown)]
    [InlineData("no ERROR occurred", "stdout", OutputSeverity.Unknown)]
    [InlineData("unknown exception text", "stderr", OutputSeverity.Error)]
    [InlineData("INFO: diagnostics", "stderr", OutputSeverity.Info)]
    public void RecognizesCommonLevelsWithoutMatchingArbitraryWords(string text, string source, OutputSeverity expected) =>
        Assert.Equal(expected, OutputFormatter.DetectSeverity(text, source));

    [Fact]
    public void ErrorEscalatesWholeSecondAndResetsAtNextSecond()
    {
        var groups = OutputFormatter.Format([Line("INFO: first"), Line("WARN: retry", offsetMs: 500), Line("ERROR: broken", offsetMs: 999), Line("INFO: restored", offsetMs: 1000)]);
        Assert.Equal(2, groups.Count);
        Assert.Equal("#FF6B7A", groups[0].Color);
        Assert.Equal("#69B9FF", groups[1].Color);
        Assert.Equal("ℹ", groups[0].Lines[0].Symbol);
        Assert.Equal("✖", groups[0].Lines[2].Symbol);
    }

    [Fact]
    public void KeepsNonContiguousGroupsAndDatesSeparateWithoutSorting()
    {
        var records = new[] { Line("a"), Line("b", offsetMs: 1000), Line("c"), new OutputLine(4, "stdout", "next day", Time.AddDays(1)) };
        var groups = OutputFormatter.Format(records);
        Assert.Equal(4, groups.Count);
        Assert.Equal(new[] { "a", "b", "c", "next day" }, groups.SelectMany(g => g.Lines).Select(l => l.Text));
    }

    [Fact]
    public void IsoDateAndAnsiArePresentationOnlyAndDoNotMutateRawData()
    {
        var raw = Line("\u001b[31m2026-10-25T15:47:05.162Z ERROR: <script>literal</script>\u001b[0m");
        var groups = OutputFormatter.Format([raw, Line("2026-10-25T15:47:05.999Z INFO: later")]);
        var group = Assert.Single(groups);
        Assert.Equal(2, group.Lines.Count);
        Assert.StartsWith("ERROR:", group.Lines[0].Text);
        Assert.Contains("<script>literal</script>", group.Lines[0].Text);
        Assert.DoesNotContain('\u001b', group.Lines[0].Text);
        Assert.Contains('\u001b', raw.Text);
    }

    [Fact]
    public void EmptyOutputIsEmpty() => Assert.Empty(OutputFormatter.Format([]));

    [Fact]
    public void RepeatedSavingFinishSpansHoursWithExactCountAndUnchangedRawRecords()
    {
        var records = Enumerable.Range(0, 50).Select(i => Line("Saving finish", "stdout", i * 22 * 60 * 1000)).ToArray();
        var group = Assert.Single(OutputFormatter.Format(records));
        var line = Assert.Single(group.Lines);
        Assert.Equal(50, line.Count);
        Assert.Equal("×50", line.RepeatLabel);
        Assert.Equal("Saving finish", line.Text);
        var first = records[0].RecordedAtUtc.ToLocalTime();
        var last = records[^1].RecordedAtUtc.ToLocalTime();
        var format = first.Date == last.Date ? "HH:mm:ss" : "dd.MM.yyyy HH:mm:ss";
        Assert.Equal(first.ToString(format) + " – " + last.ToString(format), group.Timestamp);
        Assert.Equal(50, records.Length);
        Assert.All(records, record => Assert.Equal("Saving finish", record.Text));
    }

    [Fact]
    public void AChangedLineBreaksTheStackWithoutReordering()
    {
        var groups = OutputFormatter.Format([Line("heartbeat"), Line("heartbeat", offsetMs: 1000), Line("ERROR: failed", offsetMs: 2000), Line("heartbeat", offsetMs: 3000), Line("heartbeat", offsetMs: 4000)]);
        Assert.Equal(3, groups.Count);
        Assert.Equal(new[] { 2, 1, 2 }, groups.SelectMany(g => g.Lines).Select(l => l.Count));
        Assert.Equal("#FF6B7A", groups[1].Color);
    }

    [Fact]
    public void WrappedTimestampsAreExcludedFromRepeatIdentity()
    {
        var group = Assert.Single(OutputFormatter.Format([Line("[02:32:02.100] [stdout] Saving finish"), Line("[02:54:02.900] [stdout] Saving finish")]));
        Assert.Equal("02:32:02 – 02:54:02", group.Timestamp);
        Assert.Equal(2, Assert.Single(group.Lines).Count);
    }

    [Fact]
    public void RepeatsWithinOneSecondPreserveTheGroupsWorstLevel()
    {
        var group = Assert.Single(OutputFormatter.Format([Line("INFO: ready"), Line("INFO: ready", offsetMs: 300), Line("ERROR: failed", offsetMs: 500)]));
        Assert.Equal(2, group.Lines.Count);
        Assert.Equal(2, group.Lines[0].Count);
        Assert.Equal("#FF6B7A", group.Color);
        Assert.Equal("", group.Lines[1].RepeatLabel);
    }

    [Theory]
    [InlineData("same", "stderr")]
    [InlineData("Same", "stdout")]
    [InlineData("same ", "stdout")]
    public void StreamCaseAndWhitespaceChangesAreNotMerged(string secondText, string secondStream)
    {
        var groups = OutputFormatter.Format([Line("same", "stdout"), Line(secondText, secondStream, 1000)]);
        Assert.Equal(2, groups.Count);
        Assert.All(groups.SelectMany(g => g.Lines), line => Assert.Equal(1, line.Count));
    }

    [Fact]
    public void AStackDoesNotStealOtherLinesTimestamp()
    {
        var groups = OutputFormatter.Format([Line("other"), Line("repeat", offsetMs: 100), Line("repeat", offsetMs: 1500), Line("after", offsetMs: 1600)]);
        Assert.Equal(3, groups.Count);
        Assert.Equal(new[] { "other", "repeat", "after" }, groups.SelectMany(g => g.Lines).Select(l => l.Text));
        Assert.Equal(2, groups[1].Lines[0].Count);
    }

    [Fact]
    public void MidnightRangesIncludeBothDatesAndBackwardsTimeBreaksStack()
    {
        var a = new OutputLine(1, "stdout", "same", new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
        var b = a with { Sequence = 2, RecordedAtUtc = a.RecordedAtUtc.AddDays(1) };
        var group = Assert.Single(OutputFormatter.Format([a, b]));
        Assert.Contains(a.RecordedAtUtc.ToLocalTime().ToString("dd.MM.yyyy"), group.Timestamp);
        Assert.Contains(b.RecordedAtUtc.ToLocalTime().ToString("dd.MM.yyyy"), group.Timestamp);
        Assert.Equal(2, OutputFormatter.Format([b, a]).Count);
    }

    [Fact]
    public void RepeatCountOnlyCoversTheRetainedTail()
    {
        var records = Enumerable.Range(0, 501).Select(i => Line("heartbeat", offsetMs: i * 1000)).ToArray();
        var tail = records.TakeLast(LatestOutput.Capacity).ToArray();
        var line = Assert.Single(Assert.Single(OutputFormatter.Format(tail)).Lines);
        Assert.Equal(500, line.Count);
        Assert.Equal(tail[0].Sequence, line.FirstSequence);
        Assert.Equal(tail[^1].Sequence, line.LastSequence);
    }
}
