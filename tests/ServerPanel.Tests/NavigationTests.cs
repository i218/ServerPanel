using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.App.ViewModels;

namespace ServerPanel.Tests;

public sealed class NavigationTests
{
    [Fact]
    public void SectionsSwitchWithMatchingDetailsAndNotifyBindings()
    {
        using var model = new MainWindowViewModel();
        var notifications = new List<string?>();
        model.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);
        model.SelectedHost = new HostItemViewModel(new HostSnapshot("host", "Host", "Test", "", 0, 0, 0, 0, 0,
            "1", "Healthy", DateTimeOffset.UtcNow));
        Assert.True(model.IsHostsSection);
        Assert.True(model.ShowHostDetails);
        model.NavigateCommand.Execute("Services");
        Assert.True(model.IsServicesSection);
        Assert.False(model.ShowHostDetails);
        Assert.False(model.ShowServiceDetails);
        var profile = new ManagedServiceProfile("local", "Local", "unused.exe", "", "", DateTimeOffset.UtcNow);
        model.SelectedManagedService = new ManagedServiceItemViewModel(new ManagedServiceSnapshot(profile, false, null, "Stopped", null));
        Assert.True(model.ShowServiceDetails);
        model.ManagedServiceArguments = "unsaved draft";
        model.NavigateCommand.Execute("Events");
        Assert.True(model.IsEventsSection);
        Assert.Equal(2, model.ContentColumnSpan);
        Assert.False(model.ShowServiceDetails);
        Assert.False(model.ShowHostDetails);
        model.NavigateCommand.Execute("Services");
        Assert.True(model.ShowServiceDetails);
        Assert.Equal("unsaved draft", model.ManagedServiceArguments);
        Assert.Equal(1, model.ContentColumnSpan);
        model.NavigateCommand.Execute("Settings");
        Assert.True(model.IsSettingsSection);
        Assert.Equal(2, model.ContentColumnSpan);
        Assert.False(model.ShowServiceDetails);
        model.NavigateCommand.Execute("unknown");
        Assert.True(model.IsSettingsSection);
        Assert.Contains(nameof(model.IsServicesSection), notifications);
        Assert.Contains(nameof(model.ShowHostDetails), notifications);
        Assert.Contains(nameof(model.ShowServiceDetails), notifications);
        Assert.Contains(nameof(model.ContentColumnSpan), notifications);
        Assert.Contains(nameof(model.SectionTitle), notifications);
    }
}
