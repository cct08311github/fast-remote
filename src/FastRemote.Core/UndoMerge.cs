namespace FastRemote.Core;

/// <summary>What taking a step back cannot put back, as numbers of hosts, groups and rule groups.</summary>
/// <param name="ChangedSince">Changed again since the step: what was changed since stays.</param>
/// <param name="GoneSince">Removed since the step, so it stays removed.</param>
/// <param name="ToTop">The group it was in is gone, or would now be inside itself.</param>
/// <param name="NoAccount">The account it had is gone.</param>
/// <param name="Unapproved">Comes back, or goes back, without what the person allowed for it.</param>
public readonly record struct UndoLoss(int ChangedSince, int GoneSince, int ToTop, int NoAccount, int Unapproved);

/// <summary>
/// Three ways: the list before the step, right after it, and now. Only what the step changed and nothing has changed since
/// goes back; everything else stays as it is now. A property added to a host, a group or a rule group has to be listed
/// here; a test goes over all of them. A saved command goes back as a whole.
/// </summary>
internal sealed class UndoMerge
{
    private readonly HashSet<Guid> _changed = [], _gone = [], _top = [], _noAccount = [], _unapproved = [];
    private Guid _item;

    public UndoLoss Loss => new(_changed.Count, _gone.Count, _top.Count, _noAccount.Count, _unapproved.Count);

    public static Inventory Apply(Inventory before, Inventory after, Inventory now, out UndoLoss loss)
    {
        var merge = new UndoMerge();
        var accounts = now.Accounts.Select(a => a.Id).ToHashSet();
        var groups = merge.Items(before.Groups, after.Groups, now.Groups, g => g.Id, merge.Group, g => g);
        var hosts = merge.Items(before.Hosts, after.Hosts, now.Hosts, h => h.Id, merge.Host, h =>
        {
            if (h.Allowed is not null) merge._unapproved.Add(h.Id);
            return h with { Allowed = null };
        });
        var rules = merge.Items(before.SmartGroups, after.SmartGroups, now.SmartGroups, s => s.Id, merge.Rule, s => s);
        var snippets = merge.Items(before.Snippets, after.Snippets, now.Snippets, s => s.Id, merge.Snippet, s => s);

        Guid? Account(Guid id, Guid? account)
        {
            if (account is not { } a || accounts.Contains(a)) return account;
            merge._noAccount.Add(id);
            return null;
        }

        var there = groups.Select(g => g.Id).ToHashSet();
        Guid? Existing(Guid id, Guid? group)
        {
            if (group is not { } g || there.Contains(g)) return group;
            merge._top.Add(id);
            return null;
        }

        groups = [.. groups.Select(g => g with { Account = Account(g.Id, g.Account), Parent = Existing(g.Id, g.Parent) })];
        groups = merge.WithoutCycles(groups, now);
        hosts = [.. hosts.Select(h => h with { Account = Account(h.Id, h.Account), Group = Existing(h.Id, h.Group) })];
        // One whose group is gone does not run by itself on every host from then on.
        snippets = [.. snippets.Select(s => s.Group is null || there.Contains(s.Group.Value) ? s : s with { Group = Existing(s.Id, s.Group), RunNow = false })];

        loss = merge.Loss;
        return now with { Hosts = hosts, Groups = groups, SmartGroups = rules, Snippets = snippets, Defaults = merge.Options(before.Defaults, after.Defaults, now.Defaults) };
    }

    /// <summary>In the order from before, then what has been made since.</summary>
    private T[] Items<T>(IReadOnlyList<T> before, IReadOnlyList<T> after, IReadOnlyList<T> now, Func<T, Guid> id, Func<T, T, T, T> merge, Func<T, T> returned) where T : class
    {
        var then = after.DistinctBy(id).ToDictionary(id);
        var present = now.DistinctBy(id).ToDictionary(id);
        var result = new List<T>();
        var seen = new HashSet<Guid>();
        foreach (var old in before)
        {
            var key = id(old);
            if (!seen.Add(key)) continue;
            var had = then.GetValueOrDefault(key);
            var has = present.GetValueOrDefault(key);
            _item = key;
            if (had is null) result.Add(has ?? returned(old));
            else if (has is not null) result.Add(merge(old, had, has));
            else if (!ReferenceEquals(old, had) && !old.Equals(had)) _gone.Add(key);
        }
        // What the step itself made goes; what was made after it stays.
        result.AddRange(now.Where(n => !seen.Contains(id(n)) && !then.ContainsKey(id(n))));
        return [.. result];
    }

    private T Pick<T>(T before, T after, T now, IEqualityComparer<T>? same = null)
    {
        same ??= EqualityComparer<T>.Default;
        if (same.Equals(now, after)) return before;
        if (!same.Equals(before, after) && !same.Equals(now, before)) _changed.Add(_item);
        return now;
    }

    private static readonly IEqualityComparer<IReadOnlyList<string>> Tags =
        EqualityComparer<IReadOnlyList<string>>.Create((a, b) => a!.SequenceEqual(b!), _ => 0);

    private HostOptions? Options(HostOptions? before, HostOptions? after, HostOptions? now)
    {
        var merged = HostOptions.Of(o => Pick(before?[o], after?[o], now?[o]));
        return merged.IsEmpty ? null : merged;
    }

    private Host Host(Host before, Host after, Host now)
    {
        var next = now with
        {
            Name = Pick(before.Name, after.Name, now.Name),
            Address = Pick(before.Address, after.Address, now.Address),
            Protocol = Pick(before.Protocol, after.Protocol, now.Protocol),
            Port = Pick(before.Port, after.Port, now.Port),
            Group = Pick(before.Group, after.Group, now.Group),
            Account = Pick(before.Account, after.Account, now.Account),
            Note = Pick(before.Note, after.Note, now.Note),
            Favorite = Pick(before.Favorite, after.Favorite, now.Favorite),
            KeyFile = Pick(before.KeyFile, after.KeyFile, now.KeyFile),
            Tags = Pick(before.Tags, after.Tags, now.Tags, Tags),
            Options = Options(before.Options, after.Options, now.Options),
        };
        // What the person allowed is never taken from before, and goes when the host leads elsewhere.
        return next.Protocol == now.Protocol && next.Address == now.Address && next.Port == now.Port ? next : next with { Allowed = null };
    }

    private Group Group(Group before, Group after, Group now) => now with
    {
        Name = Pick(before.Name, after.Name, now.Name),
        Parent = Pick(before.Parent, after.Parent, now.Parent),
        Account = Pick(before.Account, after.Account, now.Account),
        Place = Pick(before.Place, after.Place, now.Place),
        Options = Options(before.Options, after.Options, now.Options),
    };

    private SmartGroup Rule(SmartGroup before, SmartGroup after, SmartGroup now) => now with
    {
        Name = Pick(before.Name, after.Name, now.Name),
        Tags = Pick(before.Tags, after.Tags, now.Tags, Tags),
        Protocol = Pick(before.Protocol, after.Protocol, now.Protocol),
        Place = Pick(before.Place, after.Place, now.Place),
        Text = Pick(before.Text, after.Text, now.Text),
        Group = Pick(before.Group, after.Group, now.Group),
        Favorite = Pick(before.Favorite, after.Favorite, now.Favorite),
    };

    /// <summary>
    /// As a whole: its text, where it counts and whether it runs at once belong together, and a mix of two of them would be
    /// a command that nobody has seen.
    /// </summary>
    private Snippet Snippet(Snippet before, Snippet after, Snippet now) => Pick(before, after, now);

    /// <summary>A group that went back into one now inside it stays where it is now, and failing that goes to the top.</summary>
    private Group[] WithoutCycles(Group[] groups, Inventory now)
    {
        var parents = groups.DistinctBy(g => g.Id).ToDictionary(g => g.Id, g => g.Parent);
        bool Loops(Guid start)
        {
            var seen = new HashSet<Guid>();
            for (var at = parents.GetValueOrDefault(start); at is { } up; at = parents.GetValueOrDefault(up))
            {
                if (up == start) return true;
                if (!seen.Add(up)) return false;
            }
            return false;
        }
        var present = now.Groups.DistinctBy(g => g.Id).ToDictionary(g => g.Id, g => g.Parent);
        foreach (var group in groups)
            if (present.TryGetValue(group.Id, out var parent) && parent != parents[group.Id] && Loops(group.Id)) { parents[group.Id] = parent; _top.Add(group.Id); }
        foreach (var group in groups)
            if (Loops(group.Id)) { parents[group.Id] = null; _top.Add(group.Id); }
        return [.. groups.Select(g => g with { Parent = parents[g.Id] })];
    }
}
