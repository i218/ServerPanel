using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.App.ViewModels;

public partial class MainWindowViewModel
{
    partial void OnApplicationSearchChanged(string value)
    {
        RefreshFromRegistry();
    }

    partial void OnSelectedCategoryChanged(string value)
    {
        RefreshFromRegistry();
    }

    partial void OnSelectedEventPeriodChanged(string value)
    {
        RefreshManagedServiceEvents(SelectedManagedService?.Id);
        RefreshAllManagedServiceEvents();
        RefreshHostMessages();
        RequestSnapshot();
    }

    private (DateTimeOffset? From, DateTimeOffset? To) GetEventPeriod()
    {
        var duration = SelectedEventPeriod switch
        {
            "Last hour" => TimeSpan.FromHours(1),
            "Last 24 hours" => TimeSpan.FromDays(1),
            "Last 7 days" => TimeSpan.FromDays(7),
            _ => (TimeSpan?)null,
        };
        if (duration is null) return (null, null);
        var now = _timeProvider.GetUtcNow();
        return (now - duration.Value, now.AddTicks(1));
    }

    private void RefreshManagedServiceEvents(string? serviceId)
    {
        ManagedServiceEvents.Clear();
        if (serviceId is null) return;
        var period = GetEventPeriod();
        foreach (var serviceEvent in _backgroundRefresh is null ? _managedServices.GetEvents(serviceId, 20, period.From, period.To)
                     : _snapshot?.Query.ServiceId == serviceId ? _snapshot.ServiceEvents : [])
            ManagedServiceEvents.Add(new ManagedServiceEventItemViewModel(serviceEvent));
    }

    private void RefreshAllManagedServiceEvents()
    {
        var services = ReadServices().ToDictionary(service => service.Profile.Id,
            service => service.Profile, StringComparer.OrdinalIgnoreCase);
        AllManagedServiceEvents.Clear();
        var period = GetEventPeriod();
        foreach (var serviceEvent in _backgroundRefresh is null ? _managedServices.GetAllEvents(100, period.From, period.To) : _snapshot?.Events ?? [])
        {
            services.TryGetValue(serviceEvent.ServiceId, out var profile);
            if (profile is not null && !MatchesFilter(profile)) continue;
            if (profile is null && (SelectedCategory != "All categories" ||
                ApplicationSearch.Trim().Length > 0 &&
                !serviceEvent.ServiceId.Contains(ApplicationSearch.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
            AllManagedServiceEvents.Add(new ManagedServiceEventItemViewModel(serviceEvent,
                profile?.Name ?? "Removed service", profile?.Category ?? "Other"));
        }
    }

    private void RefreshCategories()
    {
        var selected = SelectedCategory;
        var categories = HostHierarchy.Build(_registry.GetHosts(), _timeProvider.GetUtcNow()).Select(node => node.RootCategory)
            .Concat(ReadServices().Select(service => service.Profile.Category))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(category => category, StringComparer.OrdinalIgnoreCase).ToArray();
        var desired = new[] { "All categories" }.Concat(categories).ToArray();
        if (Categories.SequenceEqual(desired, StringComparer.OrdinalIgnoreCase)) return;
        Categories.Clear();
        foreach (var category in desired) Categories.Add(category);
        SelectedCategory = desired.Contains(selected, StringComparer.OrdinalIgnoreCase) ? selected : "All categories";
    }

    private bool MatchesFilter(HostSnapshot host)
    {
        var ancestors = new List<HostSnapshot> { host };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { host.Id };
        for (var parent = host.ParentId; parent is not null && seen.Add(parent) && _registry.GetHost(parent) is { } item; parent = item.ParentId) ancestors.Add(item);
        return ancestors.Any(item => MatchesFilter(item.Name, item.Id, ancestors[^1].Category));
    }

    private bool MatchesFilter(ManagedServiceProfile service) => MatchesFilter(service.Name, service.Id, service.Category);

    private bool MatchesFilter(string name, string id, string category)
    {
        if (!string.IsNullOrWhiteSpace(SelectedCategory) && SelectedCategory != "All categories" &&
            !string.Equals(category, SelectedCategory, StringComparison.OrdinalIgnoreCase)) return false;
        var search = ApplicationSearch.Trim();
        return search.Length == 0 || name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            id.Contains(search, StringComparison.OrdinalIgnoreCase) || category.Contains(search, StringComparison.OrdinalIgnoreCase);
    }
}
