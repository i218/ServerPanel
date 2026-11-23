using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class ConsoleScrollNavigationTests
{
    private static readonly ConsoleScrollPosition Middle = new(42, 3, 250, 1000);

    [Fact]
    public void ShiftDownFollowsAndPlainUpReturnsToPreviouslyVisitedRecord()
    {
        var navigation = new ConsoleScrollNavigation();
        Assert.Equal(ConsoleScrollDestination.Bottom, navigation.Navigate(true, true, Middle).Destination);
        Assert.True(navigation.Following);
        var back = navigation.Navigate(false, false, new(900, 0, 2000, 2000));
        Assert.Equal(ConsoleScrollDestination.Bookmark, back.Destination);
        Assert.Equal(Middle, back.Position);
        Assert.False(navigation.Following);
    }

    [Fact]
    public void ShiftUpAndPlainDownAreSymmetric()
    {
        var navigation = new ConsoleScrollNavigation();
        Assert.Equal(ConsoleScrollDestination.Top, navigation.Navigate(false, true, Middle).Destination);
        var back = navigation.Navigate(true, false, new(1, 0, 0, 1000));
        Assert.Equal(ConsoleScrollDestination.Bookmark, back.Destination);
        Assert.Equal(Middle, back.Position);
        Assert.False(navigation.Following);
    }

    [Theory]
    [InlineData(false, ConsoleScrollDestination.Top)]
    [InlineData(true, ConsoleScrollDestination.Bottom)]
    public void WithoutBookmarkUsesCorrespondingBoundary(bool down, ConsoleScrollDestination expected)
    {
        var navigation = new ConsoleScrollNavigation();
        Assert.Equal(expected, navigation.Navigate(down, false, Middle).Destination);
        Assert.Equal(down, navigation.Following);
    }

    [Fact]
    public void RepeatedBoundaryJumpsKeepTheOriginalBookmark()
    {
        var navigation = new ConsoleScrollNavigation();
        navigation.Navigate(true, true, Middle);
        navigation.Navigate(true, true, new(100, 0, 1000, 1000));
        Assert.Equal(Middle, navigation.Navigate(false, false, new(100, 0, 1000, 1000)).Position);
        navigation.Navigate(false, true, Middle);
        navigation.Navigate(false, true, new(1, 0, 0, 1000));
        Assert.Equal(Middle, navigation.Navigate(true, false, new(1, 0, 0, 1000)).Position);
    }

    [Fact]
    public void ManualScrollStopsFollowingAndChangingHostClearsBookmarks()
    {
        var navigation = new ConsoleScrollNavigation();
        navigation.Navigate(true, true, Middle);
        navigation.ManualScroll();
        Assert.False(navigation.Following);
        navigation.Reset();
        Assert.Equal(ConsoleScrollDestination.Top, navigation.Navigate(false, false, Middle).Destination);
    }

    [Fact]
    public void AVisitToEndOfEmptyConsoleStillEnablesFollowing()
    {
        var navigation = new ConsoleScrollNavigation();
        navigation.Navigate(true, true, new(null, 0, 0, 0));
        Assert.True(navigation.Following);
        Assert.Equal(ConsoleScrollDestination.Top, navigation.Navigate(false, false, Middle).Destination);
    }

    [Fact]
    public void AnchorSurvivesStacksAndEvictedRecords()
    {
        (long, long)[] ranges = [(20, 30), (40, 50), (60, 60)];
        Assert.Equal(1, ConsoleScrollNavigation.FindRecord(ranges, 42));
        Assert.Equal(0, ConsoleScrollNavigation.FindRecord(ranges, 1));
        Assert.Equal(1, ConsoleScrollNavigation.FindRecord(ranges, 35));
        Assert.Equal(2, ConsoleScrollNavigation.FindRecord(ranges, 100));
        Assert.Equal(-1, ConsoleScrollNavigation.FindRecord([], 1));
    }
}
