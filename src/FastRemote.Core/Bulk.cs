namespace FastRemote.Core;

/// <summary>A new value for a field, which may itself be null. Without one, the field stays as it is.</summary>
public readonly record struct To<T>(T Value);

/// <summary>What to change at many hosts at once. Only what is set here is touched.</summary>
public sealed record HostChanges
{
    public To<Guid?>? Group { get; init; }
    public To<Guid?>? Account { get; init; }
    public IReadOnlyList<string> AddTags { get; init; } = [];
    public IReadOnlyList<string> RemoveTags { get; init; } = [];
    /// <summary>The options that have a value here are set to it.</summary>
    public HostOptions? Set { get; init; }
    /// <summary>These options go back to "from above".</summary>
    public IReadOnlyList<Option> Inherit { get; init; } = [];
    public bool? Favorite { get; init; }
    public string? Note { get; init; }
}

/// <summary>What of the changes could not be made, so that the person can be told.</summary>
/// <param name="NotFound">Chosen hosts that are not there.</param>
/// <param name="GroupGone">The group to move to is not there, so nothing was moved.</param>
/// <param name="AccountNotSet">Hosts that did not get the account: it is not there, or it is for another protocol.</param>
/// <param name="TagsNotAdded">Hosts that did not get every new tag, because they are full.</param>
public sealed record BulkSkipped(int NotFound, bool GroupGone, IReadOnlyList<Guid> AccountNotSet, IReadOnlyList<Guid> TagsNotAdded)
{
    public bool Nothing => NotFound == 0 && !GroupGone && AccountNotSet.Count == 0 && TagsNotAdded.Count == 0;
}

public sealed partial record Inventory
{
    // PHASE 2: the window has no way to change many hosts at once yet. When it gets one, it must show what
    // ChangeMany left out (BulkSkipped); a change that silently does less than was asked is not acceptable.
    /// <summary>
    /// Applies the changes to these hosts. An approval is forgotten when the change leads to another account. A group or an
    /// account that is not there is not set, and an account only goes to hosts of its protocol.
    /// </summary>
    public Inventory ChangeMany(IEnumerable<Guid> hosts, HostChanges changes) => ChangeMany(hosts, changes, out _);

    /// <summary>The same, and says what could not be done.</summary>
    public Inventory ChangeMany(IEnumerable<Guid> hosts, HostChanges changes, out BulkSkipped skipped)
    {
        var chosen = hosts.ToHashSet();
        var group = changes.Group is { } g && (g.Value is null || Groups.Any(x => x.Id == g.Value)) ? changes.Group : null;
        var account = changes.Account is { Value: { } id } ? Accounts.FirstOrDefault(a => a.Id == id) : null;
        var clearAccount = changes.Account is { Value: null };
        var add = Tags.Cleaned(changes.AddTags);
        var remove = Tags.Cleaned(changes.RemoveTags).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<Guid> noAccount = [], noTags = [];
        var there = 0;
        var next = (this with { Hosts = [.. Hosts.Select(h => chosen.Contains(h.Id) ? Changed(h) : h)] }).WithoutStaleApprovals();
        skipped = new(chosen.Count - there, changes.Group is not null && group is null, noAccount, noTags);
        return next;

        Host Changed(Host host)
        {
            there++;
            var next = host;
            if (changes.Account is { Value: not null } && (account is null || account.Protocol != host.Protocol)) noAccount.Add(host.Id);
            if (group is { } to) next = next with { Group = to.Value };
            if (clearAccount) next = next with { Account = null };
            else if (account is not null && account.Protocol == host.Protocol) next = next with { Account = account.Id };
            if (add.Count > 0 || remove.Count > 0) next = next with { Tags = [.. host.Tags.Where(t => !remove.Contains(t)), .. add] };
            if (add.Any(t => !next.Tags.Contains(t, StringComparer.OrdinalIgnoreCase))) noTags.Add(host.Id);
            if (changes.Set is not null || changes.Inherit.Count > 0) next = next with { Options = Merged(host.Options) };
            if (changes.Favorite is { } favorite) next = next with { Favorite = favorite };
            if (changes.Note is { } note) next = next with { Note = Clean.Text(note) };
            return next;
        }

        HostOptions? Merged(HostOptions? old)
        {
            var now = old ?? new HostOptions();
            if (changes.Set is { } set) now = set.Over(now);
            foreach (var option in changes.Inherit) now = now.Without(option) ?? new HostOptions();
            return now.IsEmpty ? null : now;
        }
    }
}
