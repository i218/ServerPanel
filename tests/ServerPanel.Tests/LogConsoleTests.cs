using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.App.Views;

namespace ServerPanel.Tests;

public sealed class LogConsoleTests
{
    public sealed class TestApplication : Application
    {
        public override void Initialize() => Styles.Add(new FluentTheme());
    }
    public sealed class TestBuilder
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApplication>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }

    private static async Task Run(Action<Window, LogConsole> test)
    {
        await using var session = UiTestSession.Start();
        await session.Dispatch(() =>
        {
            var console = new LogConsole { ContextKey = "host/a" };
            SetRecords(console, 1, 100);
            var window = new Window { Width = 500, Height = 260, Content = console };
            window.Show();
            try { Pump(window); test(window, console); }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    private static void SetRecords(LogConsole console, int first, int count)
    {
        var now = new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);
        console.Records = Enumerable.Range(first, count).Select(i => new OutputLine(i, "stdout", $"line {i}", now.AddSeconds(i))).ToArray();
        console.RawText = string.Join(Environment.NewLine, console.Records.Select(r => r.Text));
        console.Groups = OutputFormatter.Format(console.Records);
    }

    private static void Pump(Window window)
    {
        for (var i = 0; i < 5; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
    }

    private static void Press(LogConsole console, Key key, bool shift = false) => console.RaiseEvent(new KeyEventArgs
    {
        RoutedEvent = InputElement.KeyDownEvent,
        Key = key,
        KeyModifiers = shift ? KeyModifiers.Shift : KeyModifiers.None,
    });

    [Fact]
    public Task ScrollBarsDoNotOverlapContent() => Run((window, console) =>
    {
        var viewer = console.FindControl<ScrollViewer>("Viewer")!;
        var bar = console.FindControl<ScrollBar>("VerticalBar")!;
        var horizontal = console.FindControl<ScrollBar>("HorizontalBar")!;
        var right = bar.TranslatePoint(default, console)!.Value.X;
        var bottom = horizontal.TranslatePoint(default, console)!.Value.Y;
        Assert.True(viewer.Bounds.Right <= right);
        Assert.True(viewer.Bounds.Bottom <= bottom);
        Assert.True(viewer.Extent.Height > viewer.Viewport.Height);
    });

    [Fact]
    public Task FollowingTracksNewLogsAndPlainUpRestoresTheBookmark() => Run((window, console) =>
    {
        var viewer = console.FindControl<ScrollViewer>("Viewer")!;
        console.FindControl<ScrollBar>("VerticalBar")!.Value = 250;
        Pump(window);
        var before = viewer.Offset.Y;
        Press(console, Key.Down, true); Pump(window);
        Assert.Equal(viewer.Extent.Height - viewer.Viewport.Height, viewer.Offset.Y, 1);
        SetRecords(console, 1, 150); Pump(window);
        Assert.Equal(viewer.Extent.Height - viewer.Viewport.Height, viewer.Offset.Y, 1);
        Assert.True(console.FindControl<TextBlock>("FollowingBadge")!.IsVisible);
        Press(console, Key.Up); Pump(window);
        Assert.Equal(before, viewer.Offset.Y, 1);
        Assert.False(console.FindControl<TextBlock>("FollowingBadge")!.IsVisible);
    });

    [Fact]
    public Task ManualScrollStopsFollowingAndRawViewUsesTheSameNavigation() => Run((window, console) =>
    {
        console.ShowRaw = true; Pump(window);
        var viewer = console.FindControl<ScrollViewer>("Viewer")!;
        Press(console, Key.Down, true); Pump(window);
        console.FindControl<ScrollBar>("VerticalBar")!.Value = 180; Pump(window);
        Assert.False(console.FindControl<TextBlock>("FollowingBadge")!.IsVisible);
        SetRecords(console, 1, 150); Pump(window);
        Assert.Equal(180, viewer.Offset.Y, 1);
        Press(console, Key.Up, true); Pump(window);
        Assert.Equal(0, viewer.Offset.Y);
        Press(console, Key.Down); Pump(window);
        Assert.Equal(180, viewer.Offset.Y, 1);
    });

    [Fact]
    public Task SelectionChangeOpensNewHostAtEndWithFreshFollowingState() => Run((window, console) =>
    {
        Press(console, Key.Down, true); Pump(window);
        console.ContextKey = "host/b";
        SetRecords(console, 200, 100); Pump(window);
        var viewer = console.FindControl<ScrollViewer>("Viewer")!;
        Assert.Equal(viewer.Extent.Height - viewer.Viewport.Height, viewer.Offset.Y, 1);
        Assert.True(console.FindControl<TextBlock>("FollowingBadge")!.IsVisible);
    });

    [Fact]
    public Task NativeMinimizeHidesWindowAndTrayRestorePreservesMaximizedState() => Run((window, _) =>
    {
        using var tray = new TrayWindowController(window);
        window.WindowState = WindowState.Maximized;
        window.WindowState = WindowState.Minimized;
        Assert.False(window.IsVisible);
        tray.Show(); Pump(window);
        Assert.True(window.IsVisible);
        Assert.Equal(WindowState.Maximized, window.WindowState);
    });

    [Fact]
    public Task ShrinkingTailKeepsTheSameRecordVisibleAndClampsExpiredBookmark() => Run((window, console) =>
    {
        console.ShowRaw = true; Pump(window);
        var viewer = console.FindControl<ScrollViewer>("Viewer")!;
        console.FindControl<ScrollBar>("VerticalBar")!.Value = 50 * 18; Pump(window);
        SetRecords(console, 21, 100); Pump(window);
        Assert.Equal(30 * 18, viewer.Offset.Y, 1);
        Press(console, Key.Down, true); Pump(window);
        SetRecords(console, 90, 100); Pump(window);
        Press(console, Key.Up); Pump(window);
        Assert.Equal(0, viewer.Offset.Y);
    });

    [Fact]
    public Task HiddenConsoleRetainsReadingPositionAcrossRefresh() => Run((window, console) =>
    {
        console.FindControl<ScrollBar>("VerticalBar")!.Value = 300; Pump(window);
        var viewer = console.FindControl<ScrollViewer>("Viewer")!;
        var before = viewer.Offset.Y;
        console.IsVisible = false;
        SetRecords(console, 1, 0); Pump(window);
        SetRecords(console, 1, 120);
        console.IsVisible = true; Pump(window);
        Assert.Equal(before, viewer.Offset.Y, 1);
    });

    [Fact]
    public Task FormattedReadingAnchorSurvivesAStackGrowingAcrossMidnight() => Run((window, console) =>
    {
        var now = new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);
        var records = Enumerable.Range(1, 200).Select(i => new OutputLine(i, "stdout", i <= 100 ? "repeat" : $"line {i}", now.AddSeconds(i))).ToArray();
        console.Records = records;
        console.Groups = OutputFormatter.Format(records);
        Pump(window);
        console.FindControl<ScrollBar>("VerticalBar")!.Value = 250;
        Pump(window);
        var viewer = console.FindControl<ScrollViewer>("Viewer")!;
        long TopRecord() => console.GetVisualDescendants().OfType<Control>()
            .Where(c => c.Tag is FormattedOutputLine && c.TranslatePoint(default, viewer)!.Value.Y + c.Bounds.Height > 0)
            .Select(c => ((FormattedOutputLine)c.Tag!).FirstSequence).First();
        var before = TopRecord();
        var changed = records.Select(r => r.Sequence >= 50 ? r with { RecordedAtUtc = r.RecordedAtUtc.AddDays(1) } : r).ToArray();
        console.Records = changed;
        console.Groups = OutputFormatter.Format(changed);
        Pump(window);
        Assert.Equal(before, TopRecord());
    });

    [Fact]
    public Task ShiftClickArrowsAndWheelUseTheSameBookmarkAndFollowingRules() => Run((window, console) =>
    {
        var viewer = console.FindControl<ScrollViewer>("Viewer")!;
        void Click(string name, bool shift)
        {
            var button = console.FindControl<Button>(name)!;
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            var modifiers = shift ? RawInputModifiers.Shift : RawInputModifiers.None;
            window.MouseDown(point, MouseButton.Left, modifiers);
            window.MouseUp(point, MouseButton.Left, modifiers);
            Pump(window);
        }
        console.FindControl<ScrollBar>("VerticalBar")!.Value = 250; Pump(window);
        Click("UpArrow", true);
        Assert.Equal(0, viewer.Offset.Y);
        Click("DownArrow", true);
        Assert.Equal(viewer.Extent.Height - viewer.Viewport.Height, viewer.Offset.Y, 1);
        Assert.True(console.FindControl<TextBlock>("FollowingBadge")!.IsVisible);
        var viewportPoint = viewer.TranslatePoint(new Point(40, 40), window)!.Value;
        window.MouseWheel(viewportPoint, new Vector(0, 1)); Pump(window);
        Assert.False(console.FindControl<TextBlock>("FollowingBadge")!.IsVisible);
        Click("DownArrow", false);
        Assert.Equal(250, viewer.Offset.Y, 1);
        Click("DownArrow", true);
        Click("UpArrow", false);
        Assert.Equal(250, viewer.Offset.Y, 1);
    });

    [Fact]
    public Task WideLinesScrollHorizontallyInBothFormattedAndRawModes() => Run((window, console) =>
    {
        console.Records = [new OutputLine(1, "stdout", new string('x', 4000), DateTimeOffset.UtcNow)];
        console.RawText = console.Records[0].Text;
        console.Groups = OutputFormatter.Format(console.Records);
        Pump(window);
        foreach (var raw in new[] { false, true })
        {
            console.ShowRaw = raw; Pump(window);
            var horizontal = console.FindControl<ScrollBar>("HorizontalBar")!;
            Assert.True(horizontal.Maximum > 100);
            horizontal.Value = 100; Pump(window);
            Assert.Equal(100, console.FindControl<ScrollViewer>("Viewer")!.Offset.X, 1);
        }
    });
}
