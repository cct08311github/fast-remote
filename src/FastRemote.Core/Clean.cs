using System.Globalization;
using System.Text;

namespace FastRemote.Core;

/// <summary>Text from a file or another program, made safe to show and to approve by reading it.</summary>
internal static class Clean
{
    /// <summary>
    /// Takes out what cannot be seen or changes how the rest reads, such as the marks that turn the direction of the text.
    /// Line ends and tabs become a space, so that the words around them stay apart.
    /// </summary>
    public static string Text(string text, int most = 200)
    {
        var result = new StringBuilder(Math.Min(text.Length, most));
        // Only so much is looked at, or a long run of unseen characters would be walked through again for every host.
        var look = text.AsSpan(0, (int)Math.Min(text.Length, (long)most * 8));
        // A half of a character pair that stands alone comes out of the runes as the replacement sign.
        foreach (var rune in look.EnumerateRunes())
        {
            var next = rune.Value is '\t' or '\n' or '\r' or 0x2028 or 0x2029 ? new Rune(' ') : rune;
            if (Rune.GetUnicodeCategory(next) is UnicodeCategory.Control or UnicodeCategory.Format) continue;
            if (result.Length == 0 && Rune.IsWhiteSpace(next)) continue;
            if (result.Length + next.Utf16SequenceLength > most) break;
            result.Append(next.ToString());
        }
        return result.ToString().TrimEnd();
    }
}
