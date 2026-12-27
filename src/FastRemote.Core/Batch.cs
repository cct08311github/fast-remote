using System.Globalization;

namespace FastRemote.Core;

/// <summary>Why a pattern gives no hosts. The interface has the words for the person.</summary>
public enum BatchProblem { None, Empty, TooLong, Unclosed, Nested, BadRange, Backwards, TooMany, CountsDiffer, BadAddress, BadPort }

/// <summary>One host that a pattern would make. <paramref name="Port"/> is 0 for the usual one.</summary>
public sealed record BatchHost(string Name, string Address, int Port, bool AlreadyThere);

public sealed record BatchPreview(IReadOnlyList<BatchHost> Hosts, BatchProblem Problem, Protocol Protocol = Protocol.Rdp);

/// <summary>
/// Names for many hosts at once: server[01-20] counts and keeps the leading zeros, web{a,b} takes each word, and several of
/// them give every combination. The number of results is known before any of them is made.
/// </summary>
public static class Batch
{
    public const int Most = 500;
    private const int LongestPattern = 1000, MostDigits = 9;

    /// <summary>Part of a pattern: either words to choose from, or a range of numbers.</summary>
    private readonly record struct Part(string[]? Words, long First, int Count, int Width)
    {
        public string At(int i) => Words is { } words ? words[i] : (First + i).ToString(CultureInfo.InvariantCulture).PadLeft(Width, '0');
    }

    public static (IReadOnlyList<string> Results, BatchProblem Problem) Expand(string pattern)
    {
        if (pattern.Length > LongestPattern) return ([], BatchProblem.TooLong);
        var parts = new List<Part>();
        var total = 1L;
        var from = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c is ']' or '}') return ([], BatchProblem.Unclosed);
            if (c is not ('[' or '{')) continue;
            var end = pattern.IndexOf(c == '[' ? ']' : '}', i + 1);
            if (end < 0) return ([], BatchProblem.Unclosed);
            var inside = pattern.AsSpan(i + 1, end - i - 1);
            if (inside.IndexOfAny('[', '{') >= 0 || inside.IndexOfAny(']', '}') >= 0) return ([], BatchProblem.Nested);
            // An IPv6 address in brackets is an address, not a range.
            if (c == '[' && inside.Contains(':')) { i = end; continue; }

            Part part;
            if (c == '{')
            {
                var words = inside.ToString().Split(',');
                part = new Part(words, 0, words.Length, 0);
            }
            else
            {
                var dash = inside.IndexOf('-');
                if (dash < 0 || !Number(inside[..dash], out var first) || !Number(inside[(dash + 1)..], out var last)) return ([], BatchProblem.BadRange);
                if (last < first) return ([], BatchProblem.Backwards);
                if (last - first >= Most) return ([], BatchProblem.TooMany);
                var width = inside[0] == '0' && dash > 1 ? dash : 0;
                part = new Part(null, first, (int)(last - first) + 1, width);
            }
            if (i > from) parts.Add(new Part([pattern[from..i]], 0, 1, 0));
            parts.Add(part);
            // Stopped here, the product never grows past what a number can hold.
            if ((total *= part.Count) > Most) return ([], BatchProblem.TooMany);
            (i, from) = (end, end + 1);
        }
        if (from < pattern.Length) parts.Add(new Part([pattern[from..]], 0, 1, 0));

        var results = new string[total];
        var piece = new string[parts.Count];
        for (var n = 0; n < results.Length; n++)
        {
            // The last part turns fastest, as the wheels of a counter do.
            for (int p = parts.Count - 1, rest = n; p >= 0; p--)
            {
                piece[p] = parts[p].At(rest % parts[p].Count);
                rest /= parts[p].Count;
            }
            results[n] = string.Concat(piece);
        }
        return (results, BatchProblem.None);

        static bool Number(ReadOnlySpan<char> text, out long number)
        {
            number = 0;
            return text.Length <= MostDigits && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);
        }
    }

    /// <summary>
    /// What would be made, without making it. The two patterns go in step; without one for the names, each host is named
    /// after its address. A port in the address counts before <paramref name="port"/>.
    /// </summary>
    public static BatchPreview Preview(Inventory inventory, string names, string addresses, Protocol protocol, int port = 0)
    {
        static BatchPreview No(BatchProblem problem) => new([], problem);
        if (addresses.Trim().Length == 0) return No(BatchProblem.Empty);
        if (port is < 0 or > 65535) return No(BatchProblem.BadPort);
        var (where, wrong) = Expand(addresses.Trim());
        if (wrong != BatchProblem.None) return No(wrong);
        var (called, wrongName) = names.Trim().Length == 0 ? ([], BatchProblem.None) : Expand(names.Trim());
        if (wrongName != BatchProblem.None) return No(wrongName);
        if (called.Count != 0 && called.Count != where.Count) return No(BatchProblem.CountsDiffer);

        var seen = inventory.Hosts.Select(h => Import.Key(h.Protocol, h.Address, h.RealPort)).ToHashSet();
        var hosts = new List<BatchHost>(where.Count);
        for (var i = 0; i < where.Count; i++)
        {
            if (Address.Split(where[i]) is not { } parts) return No(BatchProblem.BadAddress);
            var number = parts.Port != 0 ? parts.Port : port;
            var name = called.Count == 0 ? "" : Clean.Text(called[i]);
            var real = new Host { Id = Guid.Empty, Name = "", Address = "", Protocol = protocol, Port = number }.RealPort;
            hosts.Add(new BatchHost(name.Length > 0 ? name : parts.Host, parts.Host, number, !seen.Add(Import.Key(protocol, parts.Host, real))));
        }
        // Said now, not left out later without a word.
        if (inventory.Hosts.Count + hosts.Count(h => !h.AlreadyThere) > Import.MostHosts) return No(BatchProblem.TooMany);
        return new BatchPreview(hosts, BatchProblem.None, protocol);
    }

    /// <summary>
    /// Makes the hosts of a preview that are not there yet, with the protocol of the preview. <paramref name="like"/> gives
    /// the group, account, tags and options; an account for another protocol is left out. None of them is approved for a saved
    /// password; that is for the interface to ask.
    /// </summary>
    public static Inventory Add(Inventory to, BatchPreview preview, Host like)
    {
        var hosts = to.Hosts.ToList();
        var seen = hosts.Select(h => Import.Key(h.Protocol, h.Address, h.RealPort)).ToHashSet();
        var account = to.Accounts.Any(a => a.Id == like.Account && a.Protocol != preview.Protocol) ? null : like.Account;
        foreach (var one in preview.Hosts)
        {
            var host = like with { Id = Guid.NewGuid(), Name = one.Name, Address = one.Address, Port = one.Port, Protocol = preview.Protocol, Account = account, Allowed = null };
            if (hosts.Count < Import.MostHosts && seen.Add(Import.Key(host.Protocol, host.Address, host.RealPort))) hosts.Add(host);
        }
        return hosts.Count == to.Hosts.Count ? to : to with { Hosts = hosts };
    }
}
