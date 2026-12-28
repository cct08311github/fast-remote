namespace FastRemote.Core;

/// <summary>
/// Takes back the last deletions and changes of many hosts. Only what the step changed goes back; what has been changed or
/// made since stays. Passwords, approvals and accepted servers are never taken from before, so nothing removed comes back
/// and nothing given since is lost. It lives in memory only.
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
            && before.Groups.SequenceEqual(after.Groups) && before.SmartGroups.SequenceEqual(after.SmartGroups) && before.Snippets.SequenceEqual(after.Snippets) && before.Defaults == after.Defaults) return;
        _steps.Add((before, after, name));
        if (_steps.Count > MostSteps) _steps.RemoveAt(0);
    }

    /// <summary>The inventory as <see cref="Back"/> would leave it; the step stays.</summary>
    public Inventory Peek(Inventory now) => Peek(now, out _);

    public Inventory Peek(Inventory now, out UndoLoss lost)
    {
        lost = default;
        if (_steps.Count == 0) return now;
        var (before, after, _) = _steps[^1];
        var result = UndoMerge.Apply(before, after, now, out lost).WithoutStaleApprovals();
        // An approval also ends when the account or where the host leads goes back, so the two lists are compared.
        var allowed = now.Hosts.Where(h => h.Allowed is not null).Select(h => h.Id).ToHashSet();
        lost = lost with { Unapproved = lost.Unapproved + result.Hosts.Count(h => h.Allowed is null && allowed.Contains(h.Id)) };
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
