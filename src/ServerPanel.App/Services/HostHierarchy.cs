using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed class HostHierarchyNode(HostSnapshot host)
{
    public HostSnapshot Host { get; } = host;
    public HostHierarchyNode? Parent { get; internal set; }
    public List<HostHierarchyNode> Children { get; } = [];
    public int Depth { get; internal set; }
    public string RootCategory { get; internal set; } = host.Category;
    public string? UnavailableAncestor { get; internal set; }
    public string OwnState { get; internal set; } = "OFFLINE";
    public bool Ready { get; internal set; }
    public bool FreshForControl { get; internal set; }
    public int Descendants { get; internal set; }
    public int ReadyDescendants { get; internal set; }
    public string Summary => UnavailableAncestor is { } ancestor
        ? $"No link via {ancestor}" + (Descendants > 0 ? $" · {ReadyDescendants}/{Descendants} descendants ready" : "")
        : Descendants > 0 ? $"{ReadyDescendants}/{Descendants} descendants ready" : "";
}

public static class HostHierarchy
{
    public static IReadOnlyList<HostHierarchyNode> Build(IReadOnlyList<HostSnapshot> hosts, DateTimeOffset now)
    {
        var nodes = hosts.ToDictionary(host => host.Id, host => new HostHierarchyNode(host), StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes.Values)
        {
            if (node.Host.ParentId is not { } parentId) continue;
            if (!nodes.TryGetValue(parentId, out var parent)) { node.UnavailableAncestor = parentId; continue; }
            node.Parent = parent; parent.Children.Add(node);
        }
        static IOrderedEnumerable<HostHierarchyNode> Ordered(IEnumerable<HostHierarchyNode> items) => items
            .OrderBy(node => node.Host.Category, StringComparer.OrdinalIgnoreCase).ThenBy(node => node.Host.Name, StringComparer.OrdinalIgnoreCase);
        var ordered = new List<HostHierarchyNode>(nodes.Count);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(HostHierarchyNode root)
        {
            var work = new Stack<(HostHierarchyNode Node, int Depth, string Category, string? Lost)>();
            work.Push((root, 0, root.Host.Category, root.UnavailableAncestor));
            while (work.TryPop(out var item))
            {
                var node = item.Node;
                if (!visited.Add(node.Host.Id)) continue;
                node.Depth = item.Depth; node.RootCategory = item.Category; node.UnavailableAncestor = item.Lost;
                var age = now - node.Host.LastSeenUtc;
                node.FreshForControl = age <= TimeSpan.FromSeconds(30);
                node.OwnState = age <= TimeSpan.FromSeconds(15) ? "ONLINE" : age <= TimeSpan.FromSeconds(45) ? "STALE" : "OFFLINE";
                node.Ready = node.OwnState == "ONLINE" && node.UnavailableAncestor is null &&
                    !new[] { "Stopped", "Stopping", "Starting", "Failed", "Unhealthy", "Offline" }.Any(label => node.Host.Health.StartsWith(label, StringComparison.OrdinalIgnoreCase));
                ordered.Add(node);
                foreach (var child in Ordered(node.Children).Reverse())
                    work.Push((child, item.Depth + 1, item.Category, item.Lost ?? (node.OwnState == "OFFLINE" ? node.Host.Name : null)));
            }
        }
        foreach (var root in Ordered(nodes.Values.Where(node => node.Parent is null))) Walk(root);
        // Damaged/imported data must remain inspectable even if it bypassed heartbeat cycle checks.
        foreach (var remaining in Ordered(nodes.Values)) if (!visited.Contains(remaining.Host.Id))
        { remaining.UnavailableAncestor = "invalid parent cycle"; Walk(remaining); }
        foreach (var node in ordered.AsEnumerable().Reverse())
            if (node.Parent is { } parent && parent.Depth < node.Depth)
            { parent.Descendants += node.Descendants + 1; parent.ReadyDescendants += node.ReadyDescendants + (node.Ready ? 1 : 0); }
        return ordered;
    }
}
