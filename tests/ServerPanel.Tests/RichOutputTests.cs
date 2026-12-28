using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.App.ViewModels;
using ServerPanel.App.Views;

namespace ServerPanel.Tests;

public sealed class RichOutputTests
{
    private static OutputLine Row(long id, string text, string stream = "stdout") => new(id, stream, text, DateTimeOffset.UtcNow.AddSeconds(id));
    [Fact]
    public void AnsiAndMinecraftKeepColorBoldResetAndLiteralText()
    {
        var ansi = ConsoleColors.Parse("\u001b[31mred\u001b[1mbold\u001b[22mnormal\u001b[38;5;196mindexed\u001b[38;2;12;34;56mrgb\u001b[0mreset");
        Assert.Equal(new[] { "red", "bold", "normal", "indexed", "rgb", "reset" }, ansi.Select(span => span.Text));
        Assert.True(ansi[1].Bold); Assert.False(ansi[2].Bold); Assert.Equal("#FF0000", ansi[3].Color); Assert.Equal("#0C2238", ansi[4].Color); Assert.Null(ansi[5].Color);
        var minecraft = ConsoleColors.Parse("§cRed §lbold§r reset §x§1§2§3§4§5§6hex");
        Assert.Equal("Red bold reset hex", string.Concat(minecraft.Select(span => span.Text)));
        Assert.True(minecraft[1].Bold); Assert.Equal("#123456", minecraft[^1].Color);
        Assert.Equal("#0C2238", Assert.Single(ConsoleColors.Parse("\u001b[38:2::12:34:56mrgb")).Color);
        Assert.DoesNotContain(ConsoleColors.Parse("\u001b[30mdark"), span => span.Color == "#000000");
    }
    [Fact]
    public void TerminalOperationsAndHyperlinksAreDiscardedInsteadOfExecuted()
    {
        var text = "\u001b]0;window title\a\u001b[2J\u001b]8;;https://example.com\a<script>literal</script>\u001b]8;;\u001b\\\u001b[0m";
        Assert.Equal("<script>literal</script>", ConsoleColors.Plain(text));
        Assert.Empty(ConsoleColors.Parse("\u001b[38;2;"));
        Assert.Equal("plain", ConsoleColors.Plain("plain\u001b]unterminated"));
    }
    [Fact]
    public void PearlAndThreadLevelsKeepPrefixesAndBannerIndentation()
    {
        var groups = OutputFormatter.Format([
            Row(1, "\u001b[33;1m[08:06:26 WARN]: [skinsrestorer]: --------------------------------\u001b[0m"),
            Row(2, "[08:06:26 INFO]: [skinsrestorer]:     +==================+"),
            Row(3, "[08:06:27 INFO]: [skinsrestorer]:     | SkinsRestorer   |"),
            Row(4, "[08:06:27] [Server thread/ERROR] [minecraft/DedicatedServer]: failed"),
            Row(5, "plain"), Row(6, "[FancyNpcs] ready")]);
        var lines = groups.SelectMany(group => group.Lines).ToArray();
        Assert.Equal(OutputSeverity.Warning, lines[0].Severity); Assert.Equal(OutputSeverity.Error, lines[3].Severity);
        Assert.Equal("#F5C26B", groups[0].Color);
        Assert.True(lines[0].ShowPrefix); Assert.False(lines[1].ShowPrefix); Assert.False(lines[2].ShowPrefix);
        Assert.Equal("    +==================+", string.Concat(lines[1].Spans.Select(span => span.Text)));
        Assert.Equal("[Server thread/ERROR] [minecraft/DedicatedServer]:", lines[3].PrefixText);
        Assert.True(lines[3].ShowPrefix); Assert.Empty(lines[4].Prefix); Assert.True(lines[5].ShowPrefix);
        Assert.True(lines[0].Spans[0].Bold); Assert.NotNull(lines[0].Prefix[0].Color);
        Assert.Equal("    banner", Assert.Single(Assert.Single(OutputFormatter.Format([Row(9, "[08:06:26]     banner")])).Lines).Text);
    }
    [Fact]
    public void DifferentColorsDoNotStackButEqualStyledMessagesKeepRangeAndCount()
    {
        var groups = OutputFormatter.Format([Row(1, "[08:00:00] \u001b[31m[Plugin]: same"), Row(2, "[08:00:01] \u001b[32m[Plugin]: same"), Row(3, "[08:00:02] \u001b[32m[Plugin]: same")]);
        var lines = groups.SelectMany(group => group.Lines).ToArray();
        Assert.Equal(2, lines.Length); Assert.Equal(1, lines[0].Count); Assert.Equal(2, lines[1].Count);
        Assert.Equal(2, lines[1].FirstSequence); Assert.Equal(3, lines[1].LastSequence);
        Assert.Equal("08:00:01 – 08:00:02", groups[^1].Timestamp);
    }
    [Fact]
    public void OutputFiltersWorkOnCleanTextWhileKeepingOriginalRecords()
    {
        var registry = new HostRegistry(); var session = Guid.NewGuid().ToString("N");
        registry.RecordHeartbeat("test", new("Test", SessionId: session));
        registry.RecordOutput("test", new([new("\u001b[31mserver\u001b[0m"), new("[MIE] launching", "log"), new("> glist", "log")], session));
        using var manager = new ManagedServiceManager(null); using var model = new MainWindowViewModel(registry, manager, startStatusTimer: false);
        model.DetailsTabIndex = 1; Assert.Equal(3, model.OutputRecords.Count); Assert.DoesNotContain('\u001b', model.OutputText);
        model.SelectedOutputFilter = "Commands"; Assert.Contains("> glist", Assert.Single(model.OutputRecords).Text);
        model.SelectedOutputFilter = "Application"; Assert.Contains("[MIE]", Assert.Single(model.OutputRecords).Text);
        model.SelectedOutputFilter = "Server"; Assert.Contains('\u001b', Assert.Single(model.OutputRecords).Text);
        Assert.Equal(3, registry.GetOutput("test").Count);
    }
    [Fact]
    public async Task RichTextIsSelectableAndOpacityReservesPrefixWidth()
    {
        await using var session = UiTestSession.Start();
        await session.Dispatch(() =>
        {
            var visible = new ConsoleText { Spans = [new("[Plugin]: ", "#FF5555", true)] };
            var hidden = new ConsoleText { Spans = visible.Spans, Opacity = 0 };
            visible.Measure(new(1000, 100)); hidden.Measure(new(1000, 100));
            Assert.Equal(visible.DesiredSize.Width, hidden.DesiredSize.Width);
            var run = Assert.IsType<Run>(Assert.Single(visible.Inlines!)); Assert.Equal(FontWeight.Bold, run.FontWeight); Assert.NotNull(run.Foreground);
        }, CancellationToken.None);
    }
}
