namespace FastRemote.Core;

/// <summary>A group that fills itself: every host for which all the conditions hold. A condition that is null or empty holds always.</summary>
public sealed record SmartGroup
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    /// <summary>The host has all of these.</summary>
    public IReadOnlyList<string> Tags { get => field ?? []; init => field = value is not null && FastRemote.Core.Tags.Cleaned(value) is { Count: > 0 } some ? some : null; }
    public Protocol? Protocol { get; init; }
    /// <summary>The place that counts for the host, also one from its groups. None asks for hosts without one.</summary>
    public Place? Place { get; init; }
    /// <summary>A part of the name or the address.</summary>
    public string? Text { get; init; }
    /// <summary>In this group, or in one inside it.</summary>
    public Guid? Group { get; init; }
    public bool? Favorite { get; init; }
}

public sealed partial record Inventory
{
    public IReadOnlyList<SmartGroup> SmartGroups { get => field ?? []; init; }

    /// <summary>The hosts of a group that fills itself, in the order of the list.</summary>
    public IReadOnlyList<Host> Matching(SmartGroup filter)
    {
        var text = Search.Fold(filter.Text ?? "").Trim();
        return [.. Hosts.Where(Holds)];

        bool Holds(Host host) =>
            (filter.Protocol is not { } protocol || host.Protocol == protocol)
            && (filter.Favorite is not { } favorite || host.Favorite == favorite)
            && filter.Tags.All(t => host.Tags.Contains(t, StringComparer.OrdinalIgnoreCase))
            && (text.Length == 0 || Search.Fold(host.Name).Contains(text, StringComparison.Ordinal) || Search.Fold(host.Address).Contains(text, StringComparison.Ordinal))
            && (filter.Group is not { } group || GroupsOf(host).Any(g => g.Id == group))
            && (filter.Place is not { } place || PlaceOf(host) == place);
    }
}
