using System.Globalization;
using System.Text;

namespace FastRemote.Core;

/// <summary>
/// Text that a connection process has written and the program shows or keeps. A process that a server has taken over could
/// write anything there, so it is made one short line, and on a card it is said whose words they are.
/// </summary>
public static class ReportedText
{
    public const int MostOnCard = 200, MostOfVersion = 40;

    /// <summary>One line of at most <paramref name="most"/> characters, without control and direction characters.</summary>
    public static string Line(string? text, int most)
    {
        var line = new StringBuilder();
        foreach (var rune in (text ?? "").EnumerateRunes())
        {
            var kind = Rune.GetUnicodeCategory(rune);
            // Format characters are the ones that turn the direction of what follows, and those that cannot be seen.
            if (kind == UnicodeCategory.Format) continue;
            var isBreak = kind is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
            if (line.Length + (isBreak ? 1 : rune.Utf16SequenceLength) > most) break;
            if (isBreak) line.Append(' ');
            else line.Append(rune.ToString());
        }
        return line.ToString().Trim();
    }

    /// <summary>For a card. Its own marks cannot end the quotation early.</summary>
    public static string OnCard(string? text) =>
        Line(text, MostOnCard) is { Length: > 0 } line ? $"連線程序回報：「{line.Replace('「', '『').Replace('」', '』')}」" : "";
}
