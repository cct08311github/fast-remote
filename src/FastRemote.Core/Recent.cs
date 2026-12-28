namespace FastRemote.Core;

/// <summary>When a host was last connected to.</summary>
public sealed record Visit(Guid Host, DateTimeOffset At);

public sealed partial record Inventory
{
    public const int MostRecent = 50;

    /// <summary>Newest first, each host once. A host in it may be gone; <see cref="RecentHosts"/> leaves those out.</summary>
    public IReadOnlyList<Visit> Recent
    {
        get => field ?? [];
        // A time well ahead of the clock would stay at the top for good. A day is left for clocks and time zones.
        init => field = value is null ? null : [.. value.Where(v => v is not null && v.At <= DateTimeOffset.UtcNow.AddDays(1))
            .OrderByDescending(v => v.At).DistinctBy(v => v.Host).Take(MostRecent)];
    }

    public Inventory Visited(Guid host, DateTimeOffset at)
    {
        var there = Hosts.Select(h => h.Id).ToHashSet();
        if (!there.Contains(host)) return this;
        return this with { Recent = [new Visit(host, at), .. Recent.Where(v => v.Host != host && there.Contains(v.Host))] };
    }

    public IReadOnlyList<(Host Host, DateTimeOffset At)> RecentHosts()
    {
        var hosts = new Dictionary<Guid, Host>();
        foreach (var host in Hosts) hosts[host.Id] = host;
        var result = new List<(Host, DateTimeOffset)>();
        foreach (var visit in Recent)
            if (hosts.TryGetValue(visit.Host, out var host)) result.Add((host, visit.At));
        return result;
    }
}
