namespace FastRemote.Core;

/// <summary>
/// Takes back the last deletions and changes of many hosts, by putting back the hosts, groups, smart groups and defaults as
/// they were before. What was changed since then goes back with them. Passwords, approvals and accepted servers are never
/// taken from before: those of the present stay, so nothing removed comes back and nothing given since is lost. It lives in
/// memory only.
/// </summary>
public sealed class Undo
{
    private const int MostSteps = 10;
    private readonly List<(Inventory Before, Inventory After, string Name)> _steps = [];

    public bool Can => _steps.Count > 0;

    /// <summary>The step that <see cref="Back"/> would take back.</summary>
    public (Inventory Before, Inventory After, string Name)? Last => Can ? _steps[^1] : null;

    /// <summary>Call this after a change that can be taken back. One that changed nothing to take back is not kept.</summary>
    public void Remember(Inventory before, Inventory after, string name = "")
    {
        // An approval alone is not a change to take back.
        if (before.Hosts.Select(h => h with { Allowed = null }).SequenceEqual(after.Hosts.Select(h => h with { Allowed = null }))
            && before.Groups.SequenceEqual(after.Groups) && before.SmartGroups.SequenceEqual(after.SmartGroups) && before.Defaults == after.Defaults) return;
        _steps.Add((before, after, name));
        if (_steps.Count > MostSteps) _steps.RemoveAt(0);
    }

    /// <summary>The inventory as <see cref="Back"/> would leave it; the step stays.</summary>
    public Inventory Peek(Inventory now)
    {
        if (_steps.Count == 0) return now;
        var before = _steps[^1].Before;
        var accounts = now.Accounts.Select(a => a.Id).ToHashSet();
        Guid? Existing(Guid? account) => account is { } a && accounts.Contains(a) ? a : null;
        var present = now.Hosts.DistinctBy(h => h.Id).ToDictionary(h => h.Id);
        // What the person allowed for a host belongs to where it leads, and stays only when that is still the same.
        Host Restored(Host old) => old with
        {
            Account = Existing(old.Account),
            Allowed = present.GetValueOrDefault(old.Id) is { } current && current.Protocol == old.Protocol && current.Address == old.Address && current.Port == old.Port
                ? current.Allowed : null,
        };

        var result = (now with
        {
            Hosts = [.. before.Hosts.Select(Restored)],
            Groups = [.. before.Groups.Select(g => g with { Account = Existing(g.Account) })],
            SmartGroups = before.SmartGroups,
            Defaults = before.Defaults,
        }).WithoutStaleApprovals();
        return result;
    }

    /// <summary>The inventory with the last remembered change taken back.</summary>
    /// <param name="save">Writes it. When this throws, the step is kept, so that it can be tried again.</param>
    public Inventory Back(Inventory now, Action<Inventory>? save = null)
    {
        if (_steps.Count == 0) return now;
        var result = Peek(now);
        save?.Invoke(result);
        _steps.RemoveAt(_steps.Count - 1);
        return result;
    }
}
