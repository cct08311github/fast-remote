using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace FastRemote.Core;

/// <summary>A command that is kept to be used again in a terminal.</summary>
public sealed record Snippet
{
    public const int LongestName = 100, LongestText = 10_000, Most = 500;

    public static string Title(string name, string text) =>
        Clean.Text(name, LongestName) is { Length: > 0 } visible ? visible : Clean.Text(Cleaned(text).Trim().Split('\n')[0], LongestName);

    public required Guid Id { get; init; }
    /// <summary>One line.</summary>
    public required string Name { get; init => field = value is null ? null! : Clean.Text(value, LongestName); }
    /// <summary>What goes to the terminal. It can have several lines, with "\n" between them, and none at its end.</summary>
    public required string Text { get; init => field = value is null ? null! : Cleaned(value); }
    /// <summary>For the SSH hosts inside of this group, or for all of them when null.</summary>
    public Guid? Group { get; init; }
    /// <summary>Enter follows the text, so that it runs at once.</summary>
    public bool RunNow { get; init; }

    /// <summary>
    /// Only line ends and tabs stay of what cannot be seen, so that what the person reads is what is sent. A line end at the
    /// end would run a command that is meant to wait at the prompt, so it goes.
    /// </summary>
    public static string Cleaned(string text)
    {
        var result = new StringBuilder();
        foreach (var rune in text.AsSpan(0, Math.Min(text.Length, LongestText * 4)).ToString().ReplaceLineEndings("\n").EnumerateRunes())
        {
            if (rune.Value is not ('\n' or '\t') && Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format) continue;
            if (result.Length + rune.Utf16SequenceLength > LongestText) break;
            result.Append(rune.ToString());
        }
        var all = result.ToString();
        var end = all.TrimEnd();
        return all.AsSpan(end.Length).Contains('\n') ? end : all;
    }

    /// <summary>Whether <see cref="Cleaned"/> takes out characters that the person cannot see, which is worth saying.</summary>
    public static bool HasUnseen(string text) => text.ReplaceLineEndings("\n").EnumerateRunes().Any(IsUnseen);

    /// <summary>The text without them, for a box in which the person reads what will run. Line ends and tabs stay.</summary>
    public static string WithoutUnseen(string text) => string.Concat(text.ReplaceLineEndings("\n").EnumerateRunes().Where(rune => !IsUnseen(rune)).Select(rune => rune.ToString()));

    /// <summary>
    /// Which entry of a new list is chosen after the list has changed by itself. The entry without a command, which opens
    /// the editor, stays. A command stays only when nothing of it has changed; otherwise nothing is chosen, so that Enter
    /// never sends another command than the one that the person saw.
    /// </summary>
    public static int ChosenAfter(IReadOnlyList<Snippet?> before, int chosen, IReadOnlyList<Snippet?> after)
    {
        if (chosen < 0 || chosen >= before.Count) return -1;
        for (var i = 0; i < after.Count; i++)
            if (Equals(after[i], before[chosen])) return i;
        return -1;
    }

    private static bool IsUnseen(Rune rune) => rune.Value is not ('\n' or '\t') && Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format;
}

public sealed partial record Inventory
{
    [JsonIgnore]
    public IReadOnlyList<Snippet> Snippets { get => SavedSnippets ?? []; init => SavedSnippets = value; }

    // Not written while there is none, so that a list without saved commands reads as it did before there were any.
    [JsonInclude, JsonPropertyName("snippets")]
    internal IReadOnlyList<Snippet>? SavedSnippets
    {
        get;
        init => field = value is not { Count: > 0 } ? null : value.Count > Snippet.Most ? [.. value.Take(Snippet.Most)] : value;
    }

    /// <summary>Whether this command is in the list, unchanged. An editor that began with it may then write over it.</summary>
    public bool IsAsItWas(Snippet then) => Snippets.FirstOrDefault(s => s.Id == then.Id) == then;

    /// <summary>The commands that are offered at this host: those for all, and those for a group that it is inside of.</summary>
    public IReadOnlyList<Snippet> SnippetsFor(Host host)
    {
        var groups = GroupsOf(host).Select(g => g.Id).ToHashSet();
        return [.. Snippets.Where(s => s.Group is not { } group || groups.Contains(group))];
    }
}
