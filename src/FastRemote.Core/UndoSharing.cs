namespace FastRemote.Core;

public sealed partial record Inventory
{
    private readonly record struct Shared(bool Clipboard, bool Printers, bool SerialPorts, bool SmartCards, string Drives)
    {
        public static Shared Of(Settings s) => new(s.Clipboard.Value, s.Printers.Value, s.SerialPorts.Value, s.SmartCards.Value, string.Concat(s.Drives.Value.Order()));

        public Shared And(Shared other) => new(Clipboard && other.Clipboard, Printers && other.Printers, SerialPorts && other.SerialPorts, SmartCards && other.SmartCards,
            string.Concat(Drives.Where(other.Drives.Contains)));
    }

    /// <summary>
    /// The most that may be shared after the step is taken back. Where the step changed the sharing and nothing has since,
    /// that is what was shared before it. Where the step left the sharing alone, it is what is shared now. Otherwise, and
    /// for what is no longer there, only what is shared both before the step and now. What the list before did not have shares
    /// no more than it does now.
    /// </summary>
    private static Shared Limit(Shared was, Shared then, Shared present, bool there) =>
        !there ? was.And(present) : was == then ? present : present == then ? was : was.And(present);

    /// <summary>
    /// This is the list as <see cref="Undo"/> puts it back; it is returned with nothing shared that may not be. Sharing
    /// never shares more than <see cref="Limit"/> says. The defaults are those of the present, as no step changes them.
    /// </summary>
    /// <param name="before">The list before the step that is taken back.</param>
    /// <param name="after">The list right after that step.</param>
    /// <param name="now">The list at present.</param>
    /// <param name="held">The names of the hosts and groups that were kept from sharing something.</param>
    public Inventory TakenBack(Inventory before, Inventory after, Inventory now, out IReadOnlyList<string> held)
    {
        var result = this with { Defaults = now.Defaults };
        var names = new List<string>();

        // Outer groups first: what is written at one holds for all that is inside it.
        foreach (var id in result.Groups.OrderBy(g => result.GroupsOf(new Host { Id = Guid.Empty, Name = "", Address = "", Group = g.Id }).Count()).Select(g => g.Id).ToArray())
        {
            static Settings In(Inventory list, Group otherwise) =>
                list.Groups.FirstOrDefault(g => g.Id == otherwise.Id) is { } there ? list.SettingsInside(there.Parent, there.Options) : list.SettingsInside(otherwise.Parent, otherwise.Options);
            var group = result.Groups.First(g => g.Id == id);
            // One made since the step shares no more than it does now, wherever the step's groups go back to.
            var limit = before.Groups.FirstOrDefault(g => g.Id == id) is { } old
                ? Limit(Shared.Of(before.SettingsInside(old.Parent, old.Options)), Shared.Of(In(after, old)), Shared.Of(In(now, old)), now.Groups.Any(g => g.Id == id))
                : Shared.Of(In(now, group));
            var back = Shared.Of(result.SettingsInside(group.Parent, group.Options));
            var options = NoMore(group.Options, back, limit);
            if (ReferenceEquals(options, group.Options)) continue;
            result = result with { Groups = [.. result.Groups.Select(g => g.Id == id ? g with { Options = options } : g)] };
            names.Add(group.Name);
        }

        var was = before.Hosts.DistinctBy(h => h.Id).ToDictionary(h => h.Id);
        var then = after.Hosts.DistinctBy(h => h.Id).ToDictionary(h => h.Id);
        var at = now.Hosts.DistinctBy(h => h.Id).ToDictionary(h => h.Id);
        var written = new Dictionary<Guid, HostOptions?>();
        foreach (var host in result.Hosts)
        {
            // One that the step removed is looked at where it was, among what was there then and is there now.
            var limit = was.TryGetValue(host.Id, out var old)
                ? Limit(Shared.Of(before.SettingsOf(old)), Shared.Of(after.SettingsOf(then.GetValueOrDefault(host.Id, old))),
                    Shared.Of(now.SettingsOf(at.GetValueOrDefault(host.Id, old))), at.ContainsKey(host.Id))
                : Shared.Of(now.SettingsOf(at.GetValueOrDefault(host.Id, host)));
            var options = NoMore(host.Options, Shared.Of(result.SettingsOf(host)), limit);
            if (!ReferenceEquals(options, host.Options)) { written[host.Id] = options; names.Add(host.Name); }
        }
        held = names;
        return written.Count == 0 ? result : result with { Hosts = [.. result.Hosts.Select(h => written.TryGetValue(h.Id, out var options) ? h with { Options = options } : h)] };

        static HostOptions? NoMore(HostOptions? own, Shared would, Shared limit)
        {
            if (would == would.And(limit)) return own;
            var next = own ?? new HostOptions();
            if (would.Clipboard && !limit.Clipboard) next = next with { Clipboard = false };
            if (would.Printers && !limit.Printers) next = next with { Printers = false };
            if (would.SerialPorts && !limit.SerialPorts) next = next with { SerialPorts = false };
            if (would.SmartCards && !limit.SmartCards) next = next with { SmartCards = false };
            if (would.Drives.Any(d => !limit.Drives.Contains(d))) next = next with { Drives = string.Concat(would.Drives.Where(limit.Drives.Contains)) };
            return next;
        }
    }
}
