using System.Text;

namespace FastRemote.Core;

/// <summary>What is to become of one line. Only a new one can be added.</summary>
public enum LineState { New, InList, Twice, Unusable, Full }

/// <summary>One line of what would be added. <paramref name="Group"/> is the path of the group the host would be in.</summary>
public sealed record PreviewLine(Guid Id, string Name, string Address, int Port, Protocol Protocol, string Group, LineState State)
{
    /// <summary>The user name the host would sign in with; empty when it is asked for when connecting.</summary>
    public string User { get; init; } = "";
    /// <summary>That account is the one of the group, not one that came with the line.</summary>
    public bool UserFromGroup { get; init; }
}

/// <summary>
/// Many hosts before they are added. <paramref name="After"/> is the list as it would be with all the new ones;
/// <see cref="Import.Save"/> takes from it only what the person has left in.
/// </summary>
public sealed record Preview(Inventory Before, Inventory After, IReadOnlyList<PreviewLine> Lines, ImportProblem Problem = ImportProblem.None)
{
    /// <summary>The hosts go under a new group of their own, not into the chosen one.</summary>
    public bool NewGroup { get; init; }
    /// <summary>Why some of the files gave nothing.</summary>
    public string Refused { get; init; } = "";

    public static Preview Empty(Inventory of) => new(of, of, []);
}

/// <summary>Why nothing at all was added.</summary>
public enum SaveProblem { None, GroupGone, TooManyGroups }

public sealed record Saved(Inventory Inventory, int Added, int Already, SaveProblem Problem = SaveProblem.None);

public static partial class Import
{
    /// <summary>
    /// Lines from the clipboard. They go into <paramref name="into"/>; when the first line names a column for the group,
    /// they are taken as a file is, under a new group of their own.
    /// </summary>
    public static Preview Pasted(Inventory now, string text, Protocol protocol, Guid? into, DateOnly? day = null, CancellationToken cancel = default)
    {
        if (text.Trim().Length == 0) return Preview.Empty(now);
        if (text.Length > LargestTable) return Preview.Empty(now) with { Problem = ImportProblem.TooLarge };
        // Leading tabs are empty cells, so only line ends are taken off.
        text = text.Trim('\r', '\n');
        var end = text.IndexOf('\n');
        var header = Rows(end < 0 ? text : text[..end])[0];
        var at = ColumnsOf(header);
        var lines = new List<PreviewLine>();
        Result result;
        var grouped = at.ContainsKey("address") && at.ContainsKey("group");
        if (grouped) result = Add(now, "貼上的清單", Encoding.UTF8.GetBytes(text), day, cancel, protocol, lines);
        else
        {
            var found = Table(text, cancel, protocol, true, out var problem);
            result = problem != ImportProblem.None ? new Result(now, 0, 0, 0, problem) : Merge(now, found, null, into, cancel, lines);
        }
        return Finished(now, result.Inventory, lines, result.Problem) with { NewGroup = grouped };
    }

    /// <summary>The hosts of one or more files, each as <see cref="Add(Inventory, string, byte[], DateOnly?, CancellationToken)"/> takes it.</summary>
    public static Preview Files(Inventory now, IReadOnlyList<(string Name, byte[] Bytes)> files, DateOnly? day = null, CancellationToken cancel = default)
    {
        var list = now;
        var lines = new List<PreviewLine>();
        var results = new List<(string File, Result Result)>();
        foreach (var (name, bytes) in files)
        {
            var some = new List<PreviewLine>();
            var result = Add(list, name, bytes, day, cancel, Protocol.Rdp, some);
            results.Add((name, result));
            // A refused file gives nothing, also not the lines that were read before the limit was met.
            if (result.Problem != ImportProblem.None) continue;
            lines.AddRange(some);
            list = result.Inventory;
        }
        return Finished(now, list, lines, ImportProblem.None) with { NewGroup = true, Refused = WhyRefused(results) };
    }

    /// <summary>Hosts from a pattern, into <paramref name="into"/>. They share nothing, as all that are added this way.</summary>
    public static (Preview Preview, BatchProblem Problem) Patterned(Inventory now, string names, string addresses, Protocol protocol, int port, Guid? into)
    {
        var batch = Batch.Preview(now, names, addresses, protocol, port);
        if (batch.Problem != BatchProblem.None) return (Preview.Empty(now), batch.Problem);
        var after = Batch.Add(now, batch, new Host { Id = Guid.Empty, Name = "", Address = "", Group = into, Options = SharesNothing });
        var made = after.Hosts.Skip(now.Hosts.Count).ToDictionary(h => Key(h.Protocol, h.Address, h.RealPort));
        var listed = now.Hosts.Select(h => Key(h.Protocol, h.Address, h.RealPort)).ToHashSet();
        var lines = batch.Hosts.Select(one =>
        {
            var real = new Host { Id = Guid.Empty, Name = "", Address = "", Protocol = protocol, Port = one.Port }.RealPort;
            var key = Key(protocol, one.Address, real);
            var isNew = !one.AlreadyThere && made.ContainsKey(key);
            var state = isNew ? LineState.New : listed.Contains(key) ? LineState.InList : one.AlreadyThere ? LineState.Twice : LineState.Full;
            return new PreviewLine(isNew ? made[key].Id : Guid.NewGuid(), one.Name, one.Address, real, protocol, "", state);
        }).ToList();
        return (Finished(now, after, lines, ImportProblem.None), BatchProblem.None);
    }

    private static Preview Finished(Inventory before, Inventory after, List<PreviewLine> lines, ImportProblem problem)
    {
        if (problem != ImportProblem.None) return Preview.Empty(before) with { Problem = problem };
        var hosts = after.Hosts.ToDictionary(h => h.Id);
        var groups = after.Groups.ToDictionary(g => g.Id);
        var paths = new Dictionary<Guid, string>();
        string Path(Guid? id)
        {
            if (id is not { } group || !groups.ContainsKey(group)) return "";
            if (!paths.TryGetValue(group, out var path))
                paths[group] = path = string.Join(" / ", after.GroupsOf(new Host { Id = Guid.Empty, Name = "", Address = "", Group = group }).Select(g => g.Name).Reverse());
            return path;
        }
        PreviewLine Complete(PreviewLine line)
        {
            if (line.State != LineState.New || !hosts.TryGetValue(line.Id, out var host)) return line;
            var account = after.AccountOf(host);
            var user = account is null ? "" : account.Domain.Length > 0 ? $"{account.Domain}\\{account.User}" : account.User;
            return line with { Group = Path(host.Group), User = user, UserFromGroup = account is not null && host.Account is null };
        }
        return new Preview(before, after, [.. lines.Select(Complete)]);
    }

    /// <summary>
    /// The list with the chosen lines of a preview, put into the list as it is now: what is there by now is not added again,
    /// and only the groups and accounts that a chosen host needs are made. No host gets an approval, a password or a
    /// certificate record. Nothing is added when a group that was chosen is gone.
    /// </summary>
    public static Saved Save(Inventory now, Preview preview, IReadOnlySet<Guid> chosen)
    {
        var hosts = now.Hosts.ToList();
        var groups = now.Groups.ToList();
        var accounts = now.Accounts.ToList();
        var seen = hosts.Select(h => Key(h.Protocol, h.Address, h.RealPort)).ToHashSet();
        var here = groups.Select(g => g.Id).ToHashSet();
        var before = preview.Before.Groups.Select(g => g.Id).ToHashSet();
        var after = preview.After.Groups.ToDictionary(g => g.Id);
        var wanted = preview.After.Accounts.ToDictionary(a => a.Id);
        var had = preview.Before.Hosts.Select(h => h.Id).ToHashSet();
        var taken = new Dictionary<Guid, Guid>();
        var (added, already) = (0, 0);
        foreach (var host in preview.After.Hosts)
        {
            if (had.Contains(host.Id) || !chosen.Contains(host.Id)) continue;
            if (!seen.Add(Key(host.Protocol, host.Address, host.RealPort)) || hosts.Count >= MostHosts) { already++; continue; }
            // From the group of the host outwards, until one that is in the list.
            var missing = new Stack<Group>();
            for (var id = host.Group; id is { } one && !here.Contains(one); )
            {
                if (before.Contains(one) || !after.TryGetValue(one, out var group) || missing.Count > MostGroups + 1) return new Saved(now, 0, 0, SaveProblem.GroupGone);
                missing.Push(group);
                id = group.Parent;
            }
            foreach (var group in missing)
            {
                groups.Add(group);
                here.Add(group.Id);
            }
            hosts.Add(host with { Account = AccountFor(host.Account), Allowed = null });
            added++;
        }
        if (groups.Count > MostGroupsInAll) return new Saved(now, 0, 0, SaveProblem.TooManyGroups);
        return added == 0 ? new Saved(now, 0, already) : new Saved(now with { Hosts = hosts, Groups = groups, Accounts = accounts }, added, already);

        // Only an account without a password is shared with what is there.
        Guid? AccountFor(Guid? id)
        {
            if (id is not { } one || !wanted.TryGetValue(one, out var account)) return null;
            if (taken.TryGetValue(one, out var already)) return already;
            var same = accounts.FirstOrDefault(a => a.Secret is null && a.Protocol == account.Protocol && Same(a.User, account.User) && Same(a.Domain, account.Domain));
            if (same is null)
            {
                same = account with { Id = accounts.Any(a => a.Id == one) ? Guid.NewGuid() : one, Secret = null, Refused = false };
                accounts.Add(same);
            }
            return taken[one] = same.Id;
        }
    }
}
