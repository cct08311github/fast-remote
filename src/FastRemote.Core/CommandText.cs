using System.Globalization;
using System.Text;

namespace FastRemote.Core;

/// <summary>
/// Text that a server wrote, made safe to show and to copy: nothing in it can move the cursor, turn the direction of the
/// text or hide. Colors are taken out; every other such character becomes a sign that can be seen.
/// </summary>
public static class CommandText
{
    public static string Shown(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var at = 0; at < text.Length;)
        {
            var c = text[at];
            if (c == '\e' && ColorEnd(text, at) is > 0 and var after) { at = after; continue; }
            if (c == '\r' && at + 1 < text.Length && text[at + 1] == '\n') { at++; continue; }
            // A half of a character pair that stands alone comes out as the replacement sign.
            Rune.DecodeFromUtf16(text.AsSpan(at), out var rune, out var used);
            at += used;
            Append(result, rune);
        }
        return result.ToString();
    }

    /// <summary>The same, on one line and no longer than <paramref name="most"/> characters.</summary>
    public static string Line(string text, int most)
    {
        var line = Shown(FileNames.Start(text, most, int.MaxValue)).Replace('\n', ' ').Replace('\t', ' ');
        return FileNames.Start(line, most, int.MaxValue);
    }

    // Where a sequence that only sets colors ends: ESC [ numbers m. 0 for anything else.
    private static int ColorEnd(string text, int at)
    {
        if (at + 1 >= text.Length || text[at + 1] != '[') return 0;
        for (var i = at + 2; i < text.Length && i < at + 64; i++)
        {
            if (text[i] == 'm') return i + 1;
            if (text[i] is not (>= '0' and <= '9' or ';' or ':')) return 0;
        }
        return 0;
    }

    private static void Append(StringBuilder result, Rune rune)
    {
        var value = rune.Value;
        if (value is '\n' or '\t') result.Append((char)value);
        // The pictures that Unicode has for the control characters.
        else if (value < 0x20) result.Append((char)(0x2400 + value));
        else if (value == 0x7F) result.Append('\u2421');
        else if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            result.Append(CultureInfo.InvariantCulture, $"⟨U+{value:X4}⟩");
        else result.Append(rune.ToString());
    }
}
