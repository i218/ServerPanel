namespace ServerPanel.App.Services;

public sealed record ConsoleScrollPosition(long? Sequence, double WithinRecord, double Offset, double Maximum);
public enum ConsoleScrollDestination { Top, Bottom, Bookmark }
public sealed record ConsoleScrollRequest(ConsoleScrollDestination Destination, ConsoleScrollPosition? Position = null);

/// <summary>New contexts follow the tail; top/bottom jumps retain independent reading bookmarks.</summary>
public sealed class ConsoleScrollNavigation
{
    private ConsoleScrollPosition? _beforeTop;
    private ConsoleScrollPosition? _beforeBottom;
    public bool Following { get; private set; } = true;

    public ConsoleScrollRequest Navigate(bool down, bool shift, ConsoleScrollPosition current)
    {
        if (!shift && (down ? _beforeTop : _beforeBottom) is { } bookmark)
        {
            Following = false;
            return new(ConsoleScrollDestination.Bookmark, bookmark);
        }
        if (down)
        {
            if (current.Offset < current.Maximum - 0.5) _beforeBottom = current;
            Following = true;
            return new(ConsoleScrollDestination.Bottom);
        }
        if (current.Offset > 0.5) _beforeTop = current;
        Following = false;
        return new(ConsoleScrollDestination.Top);
    }

    public void ManualScroll() => Following = false;
    public void Reset() { _beforeTop = _beforeBottom = null; Following = true; }

    public static int FindRecord(IReadOnlyList<(long First, long Last)> ranges, long sequence)
    {
        for (var index = 0; index < ranges.Count; index++)
            if (sequence <= ranges[index].Last) return index;
        return ranges.Count - 1;
    }
}
