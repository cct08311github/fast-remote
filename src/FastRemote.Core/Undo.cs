namespace FastRemote.Core;

/// <summary>
/// Takes back the last deletions and changes of many hosts. Hosts, groups, smart groups and the defaults are remembered, never
/// accounts or accepted servers, so nothing here can bring back a password or an account that was removed or changed. It lives in memory only.
/// </summary>
public sealed class Undo
{
    private const int MostSteps = 10;
    private readonly List<Step> _steps = [];

    private sealed record Step(Inventory Before, Inventory After);

    public bool Can => _steps.Count > 0;

    /// <summary>Call this after a change that can be taken back. One that changed nothing to take back is not kept.</summary>
    public void Remember(Inventory before, Inventory after)
    {
        // An approval alone is not a change to take back.
        if (before.Hosts.Count == after.Hosts.Count && before.Hosts.Zip(after.Hosts).All(p => IsSameHost(p.First, p.Second))
            && before.Groups.SequenceEqual(after.Groups) && before.SmartGroups.SequenceEqual(after.SmartGroups) && before.Defaults == after.Defaults) return;
        _steps.Add(new Step(before, after));
        if (_steps.Count > MostSteps) _steps.RemoveAt(0);
    }

    /// <summary>
    /// The inventory with the last remembered change taken back. What was changed again since then stays as it is now. An
    /// approval does not come back with a change that is taken back.
    /// </summary>
    /// <param name="save">Writes it. When this throws, the step is kept, so that it can be tried again.</param>
    public Inventory Back(Inventory now, Action<Inventory>? save = null)
    {
        if (_steps.Count == 0) return now;
        var (before, after) = _steps[^1];

        var groups = Reverted(now.Groups, before.Groups, after.Groups, g => g.Id, (current, then) => current == then, (old, _) => old);
        var hosts = Reverted(now.Hosts, before.Hosts, after.Hosts, h => h.Id, IsSameHost, (old, current) => old with { Allowed = current?.Allowed });
        var smart = Reverted(now.SmartGroups, before.SmartGroups, after.SmartGroups, g => g.Id, (current, then) => current == then, (old, _) => old);

        // What the old entries point to may be gone by now.
        var accounts = now.Accounts.Select(a => a.Id).ToHashSet();
        var there = groups.Select(g => g.Id).ToHashSet();
        var gone = now.Groups.Where(g => !there.Contains(g.Id)).DistinctBy(g => g.Id).ToDictionary(g => g.Id, g => g.Parent);
        Guid? Existing(Guid? group)
        {
            for (var steps = 0; group is { } id && !there.Contains(id); steps++)
                group = steps <= gone.Count && gone.TryGetValue(id, out var parent) ? parent : null;
            return group;
        }

        groups = [.. groups.Select(g => g with { Parent = Existing(g.Parent), Account = g.Account is { } a && accounts.Contains(a) ? a : null })];
        var parents = Uncircled(groups, now.Groups);

        var result = (now with
        {
            Groups = [.. groups.Select(g => g with { Parent = parents[g.Id] })],
            Hosts = [.. hosts.Select(h => h with { Group = Existing(h.Group), Account = h.Account is { } a && accounts.Contains(a) ? a : null })],
            SmartGroups = smart,
            Defaults = now.Defaults == after.Defaults ? before.Defaults : now.Defaults,
        }).WithoutStaleApprovals();
        save?.Invoke(result);
        _steps.RemoveAt(_steps.Count - 1);
        return result;
    }

    /// <summary>
    /// The group around each group. A group moved since then could now be inside one that goes back into it, and such a
    /// circle would hide both. It is opened where this step moved a group: that one stays where it is now.
    /// </summary>
    private static Dictionary<Guid, Guid?> Uncircled(List<Group> groups, IReadOnlyList<Group> now)
    {
        var parents = groups.DistinctBy(g => g.Id).ToDictionary(g => g.Id, g => g.Parent);
        var current = now.DistinctBy(g => g.Id).ToDictionary(g => g.Id, g => g.Parent);
        foreach (var id in parents.Keys.ToArray())
            while (Circle(id) is { } circle)
            {
                var moved = circle.FirstOrDefault(g => current.TryGetValue(g, out var at) && at != parents[g] && (at is null || parents.ContainsKey(at.Value)));
                if (moved != Guid.Empty) parents[moved] = current[moved];
                else parents[id] = null;
            }
        return parents;

        // The members of the circle that the group is part of, or null.
        List<Guid>? Circle(Guid id)
        {
            var path = new List<Guid> { id };
            var seen = new HashSet<Guid>();
            for (var next = parents[id]; next is { } parent && parents.ContainsKey(parent) && seen.Add(parent); next = parents[parent])
            {
                if (parent == id) return path;
                path.Add(parent);
            }
            return null;
        }
    }

    // An approval given since does not make it another host.
    private static bool IsSameHost(Host a, Host b) => a with { Allowed = null } == b with { Allowed = null };

    private static List<T> Reverted<T>(IReadOnlyList<T> now, IReadOnlyList<T> before, IReadOnlyList<T> after, Func<T, Guid> id,
        Func<T, T, bool> unchanged, Func<T, T?, T> restore) where T : class
    {
        var old = before.DistinctBy(id).ToDictionary(id);
        var made = after.DistinctBy(id).ToDictionary(id);
        var result = new List<T>(now.Count);
        foreach (var item in now)
        {
            var had = old.GetValueOrDefault(id(item));
            var got = made.GetValueOrDefault(id(item));
            if (got is null || !unchanged(item, got)) result.Add(item);
            // Added by the change, so it goes; changed by it, so it goes back.
            else if (had is not null) result.Add(had == got ? item : restore(had, item));
        }
        var present = now.Select(id).ToHashSet();
        for (var i = 0; i < before.Count; i++)
            if (!made.ContainsKey(id(before[i])) && present.Add(id(before[i])))
                result.Insert(Math.Min(i, result.Count), restore(before[i], null));
        return result;
    }
}
