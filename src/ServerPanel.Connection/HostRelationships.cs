namespace ServerPanel.Connection;

public sealed record HostReference(string Id, string? ParentId);

public static class HostRelationships
{
    // Missing parents are valid (arrival order and unavailable controllers); cycles are not.
    public static bool IsAcyclic(IEnumerable<HostReference> hosts)
    {
        var parents = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts) if (!parents.TryAdd(host.Id, host.ParentId)) return false;
        var state = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in parents.Keys)
        {
            var path = new List<string>(); string? next = id;
            while (next is not null && parents.ContainsKey(next))
            {
                state.TryGetValue(next, out var mark);
                if (mark == 1) return false;
                if (mark == 2) break;
                state[next] = 1; path.Add(next); next = parents[next];
            }
            foreach (var item in path) state[item] = 2;
        }
        return true;
    }
}
