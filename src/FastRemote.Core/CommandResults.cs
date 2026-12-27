namespace FastRemote.Core;

/// <summary>Hosts with the same result, shown once.</summary>
public sealed record CommandGroup(IReadOnlyList<int> Members, CommandResult Result);

/// <summary>One line that only one of two results has.</summary>
public readonly record struct LineDifference(bool Added, string Line);

/// <summary>Which hosts answered alike, and how the others differ.</summary>
public static class CommandResults
{
    public const int MostCompared = 2000;

    /// <summary>
    /// What counts in a comparison: line ends of Windows are line ends, and blanks at the end of a line and empty lines at
    /// the end of the text say nothing.
    /// </summary>
    public static string Comparable(string text) =>
        string.Join('\n', text.Replace("\r\n", "\n").Split('\n').Select(line => line.TrimEnd())).TrimEnd('\n');

    /// <summary>
    /// The groups: the failed ones first, then by size. Two results are alike when they ended the same way with the same
    /// code, output and errors. The members are places in <paramref name="results"/>, in that order.
    /// </summary>
    public static IReadOnlyList<CommandGroup> Group(IReadOnlyList<CommandResult> results) =>
    [
        .. results.Select((result, at) => (result, at))
            .GroupBy(x => (x.result.End, x.result.Why, x.result.Data.Exit, x.result.Data.Signal, Comparable(x.result.Data.Output), Comparable(x.result.Data.Error)))
            .Select(g => new CommandGroup([.. g.Select(x => x.at)], g.First().result))
            .OrderByDescending(g => g.Result.Failed).ThenByDescending(g => g.Members.Count).ThenBy(g => g.Members[0]),
    ];

    /// <summary>The group with the most hosts, which the others are compared with.</summary>
    public static CommandGroup Biggest(IReadOnlyList<CommandGroup> groups) => groups.OrderByDescending(g => g.Members.Count).ThenBy(g => g.Result.Failed).ThenBy(g => g.Members[0]).First();

    private static string[] Lines(CommandResult result)
    {
        var (output, error) = (Comparable(result.Data.Output), Comparable(result.Data.Error));
        IEnumerable<string> lines = output.Length > 0 ? output.Split('\n') : [];
        if (error.Length > 0) lines = lines.Concat(error.Split('\n').Select(line => "［錯誤輸出］" + line));
        return [.. lines];
    }

    /// <summary>
    /// The lines that are only in <paramref name="other"/> (added) or only in <paramref name="usual"/>, in the order of the
    /// text, found with the longest common sequence. Null when one of them is too long to compare.
    /// </summary>
    public static IReadOnlyList<LineDifference>? Difference(CommandResult usual, CommandResult other)
    {
        var (a, b) = (Lines(usual), Lines(other));
        if (a.Length > MostCompared || b.Length > MostCompared) return null;
        var start = 0;
        while (start < a.Length && start < b.Length && a[start] == b[start]) start++;
        var (endA, endB) = (a.Length, b.Length);
        while (endA > start && endB > start && a[endA - 1] == b[endB - 1]) (endA, endB) = (endA - 1, endB - 1);
        // Numbers in the place of the lines, so that each is compared as text once.
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        int Number(string line) => numbers.TryGetValue(line, out var n) ? n : numbers[line] = numbers.Count;
        var (x, y) = (a[start..endA].Select(Number).ToArray(), b[start..endB].Select(Number).ToArray());
        var common = new ushort[x.Length + 1, y.Length + 1];
        for (var i = x.Length - 1; i >= 0; i--)
            for (var j = y.Length - 1; j >= 0; j--)
                common[i, j] = x[i] == y[j] ? (ushort)(common[i + 1, j + 1] + 1) : Math.Max(common[i + 1, j], common[i, j + 1]);
        var found = new List<LineDifference>();
        for (int i = 0, j = 0; i < x.Length || j < y.Length;)
        {
            if (i < x.Length && j < y.Length && x[i] == y[j]) (i, j) = (i + 1, j + 1);
            else if (j >= y.Length || i < x.Length && common[i + 1, j] >= common[i, j + 1]) found.Add(new(false, a[start + i++]));
            else found.Add(new(true, b[start + j++]));
        }
        return found;
    }
}
