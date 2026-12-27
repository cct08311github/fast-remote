namespace FastRemote.Core;

public sealed partial record Inventory
{
    /// <summary>Whether a group can be put into <paramref name="into"/>, null for the top: never into itself or into one of its own.</summary>
    public bool MayMoveGroup(Guid group, Guid? into)
    {
        if (Groups.All(g => g.Id != group)) return false;
        var seen = new HashSet<Guid>();
        for (var next = into; next is { } id; )
        {
            if (id == group || !seen.Add(id) || Groups.FirstOrDefault(g => g.Id == id) is not { } above) return false;
            next = above.Parent;
        }
        return true;
    }

    /// <summary>
    /// Puts hosts and groups into a group, or to the top. What is there already or cannot go there stays. An approval ends
    /// where the move leads to another account. The same inventory when nothing moves. What a move would newly share is seen
    /// to where the list is changed, see <see cref="WithoutNewSharing"/>.
    /// </summary>
    public Inventory Moved(IEnumerable<Guid> hosts, IEnumerable<Guid> groups, Guid? into)
    {
        if (into is { } target && Groups.All(g => g.Id != target)) return this;
        var chosen = hosts.ToHashSet();
        chosen.IntersectWith(Hosts.Where(h => h.Group != into).Select(h => h.Id));
        var moving = groups.Where(id => MayMoveGroup(id, into) && Groups.First(g => g.Id == id).Parent != into).ToHashSet();
        if (chosen.Count == 0 && moving.Count == 0) return this;
        var next = moving.Count == 0 ? this : this with { Groups = [.. Groups.Select(g => moving.Contains(g.Id) ? g with { Parent = into } : g)] };
        if (chosen.Count > 0) next = next.ChangeMany(chosen, new HostChanges { Group = new To<Guid?>(into) });
        return next.WithoutStaleApprovals();
    }

    /// <summary>Removes these hosts from the list. The same inventory when none of them is there.</summary>
    public Inventory WithoutHosts(IEnumerable<Guid> hosts)
    {
        var gone = hosts.ToHashSet();
        return Hosts.Any(h => gone.Contains(h.Id)) ? this with { Hosts = [.. Hosts.Where(h => !gone.Contains(h.Id))] } : this;
    }
}
