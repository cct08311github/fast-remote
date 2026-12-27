namespace FastRemote.Core;

/// <summary>Short words on a host, to find it by and to sort it into groups that fill themselves.</summary>
public static class Tags
{
    public const int Longest = 32, Most = 20;

    /// <summary>
    /// As they are kept: trimmed, short, each one once whatever its case, and not too many. A semicolon takes tags apart in
    /// an exported table, so it is not part of one.
    /// </summary>
    public static IReadOnlyList<string> Cleaned(IEnumerable<string?> tags) => new Words(
    [.. tags.Select(t => t is null ? "" : Clean.Text(t.Replace(';', ' '), Longest)).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(Most)]);

    /// <summary>A list that is equal to another with the same words, so that records which hold one compare by what is in them.</summary>
    private sealed class Words(string[] words) : System.Collections.ObjectModel.ReadOnlyCollection<string>(words)
    {
        public override bool Equals(object? other) => other is Words them && this.SequenceEqual(them, StringComparer.Ordinal);
        public override int GetHashCode() => this.Aggregate(0, (sum, word) => HashCode.Combine(sum, word));
    }
}

public sealed partial record Host
{
    /// <summary>Kept as <see cref="FastRemote.Core.Tags.Cleaned"/> leaves them, also when they come from a file.</summary>
    public IReadOnlyList<string> Tags { get => field ?? []; init => field = value is not null && FastRemote.Core.Tags.Cleaned(value) is { Count: > 0 } some ? some : null; }
}
