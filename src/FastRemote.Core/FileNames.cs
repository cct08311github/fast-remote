using System.Globalization;
using System.Text;

namespace FastRemote.Core;

/// <summary>Names that come from a server, made safe for this computer and for the screen.</summary>
public static class FileNames
{
    public const int MostUnits = 200;

    private static readonly HashSet<string> Devices = new(
        [
            "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
            .. "0123456789¹²³".Select(digit => "COM" + digit),
            .. "0123456789¹²³".Select(digit => "LPT" + digit),
        ], StringComparer.OrdinalIgnoreCase);

    /// <summary>A name that is safe to create on Windows, always one part of a path, or null when there is none.</summary>
    public static string? Local(string name)
    {
        if (name is "" or "." or "..") return null;
        var clean = Trailing(Cut(Replace(name, '_', "<>:\"/\\|?*"), MostUnits));
        // Windows takes these as devices whatever follows the first dot.
        var dot = clean.IndexOf('.');
        if (Devices.Contains((dot < 0 ? clean : clean[..dot]).TrimEnd(' '))) clean = Trailing(Cut("_" + clean, MostUnits));
        return clean;
    }

    /// <summary>For the screen. A character that cannot be seen or turns the text around could make one name pass for another.</summary>
    public static string Shown(string name) => Replace(name, '\uFFFD', "");

    public static bool HasLoneSurrogate(string name)
    {
        for (var at = 0; at < name.Length; at++)
        {
            if (char.IsHighSurrogate(name[at]) && at + 1 < name.Length && char.IsLowSurrogate(name[at + 1])) at++;
            else if (char.IsSurrogate(name[at])) return true;
        }
        return false;
    }

    /// <summary>
    /// The name, or "name (2).ext" and so on until one is not taken. Whether case counts is for <paramref name="isTaken"/>
    /// to say: it does not for this computer, and does for the server.
    /// </summary>
    public static string Free(string name, Func<string, bool> isTaken) => Free(name, isTaken, null);

    /// <summary>
    /// As above. <paramref name="numbers"/> keeps where the search for each name got to, so that many equal names do not
    /// each search from the start. Only for names that are never given back.
    /// </summary>
    internal static string Free(string name, Func<string, bool> isTaken, Dictionary<string, int>? numbers)
    {
        if (!isTaken(name)) return name;
        var (stem, extension) = Split(name);
        for (var number = numbers?.GetValueOrDefault(name, 2) ?? 2; ; number++)
        {
            var tail = $" ({number}){extension}";
            var (units, bytes) = (MostUnits - tail.Length, 255 - Encoding.UTF8.GetByteCount(tail));
            // An extension that leaves no room for a letter before it is shortened like the rest of the name.
            var next = Start(stem, units, bytes).Length > 0 ? Cut(stem, units, bytes) + tail
                : Start(name, MostUnits - $" ({number})".Length, 255 - $" ({number})".Length) + $" ({number})";
            if (isTaken(next)) continue;
            if (numbers is not null) numbers[name] = number + 1;
            return next;
        }
    }

    /// <summary>Windows drops dots and spaces at the end of a name, so that its path would be that of another file.</summary>
    public static bool LosesItsEnd(string name) => name is [.., '.' or ' '];

    /// <summary>Whether this is so for any part of a Windows path. "." and ".." are not names.</summary>
    public static bool AnyLosesItsEnd(string path) => path.Split('\\', '/').Any(part => part is not ("." or "..") && LosesItsEnd(part));

    /// <summary>
    /// What a box that was filled with <see cref="Shown"/> of <paramref name="real"/> means: the real one while the person
    /// has not changed it, or what they typed.
    /// </summary>
    public static string Meant(string typed, string real) => typed == Shown(real) ? real : typed;

    /// <summary>At most so many UTF-16 units and UTF-8 bytes of the start, never with half of a character pair.</summary>
    internal static string Start(string text, int units, int bytes)
    {
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (length + rune.Utf16SequenceLength > units || (bytes -= rune.Utf8SequenceLength) < 0) break;
            length += rune.Utf16SequenceLength;
        }
        return text[..length];
    }

    private static (string Stem, string Extension) Split(string name) =>
        name.LastIndexOf('.') is var dot and > 0 ? (name[..dot], name[dot..]) : (name, "");

    /// <summary>Shortens before the extension, so that the file still opens with the same program.</summary>
    private static string Cut(string name, int units, int bytes = int.MaxValue)
    {
        if (name.Length <= units && (bytes == int.MaxValue || Encoding.UTF8.GetByteCount(name) <= bytes)) return name;
        var (stem, extension) = Split(name);
        var left = bytes == int.MaxValue ? bytes : bytes - Encoding.UTF8.GetByteCount(extension);
        return extension.Length < units && left > 0 ? Start(stem, units - extension.Length, left) + extension : Start(name, units, bytes);
    }

    // Windows drops dots and spaces at the end, so that "a." would be the file "a".
    private static string Trailing(string name)
    {
        var end = name.Length;
        while (end > 0 && name[end - 1] is '.' or ' ') end--;
        return name[..end] + new string('_', name.Length - end);
    }

    private static string Replace(string name, char by, string also)
    {
        var result = new StringBuilder(name.Length);
        for (var at = 0; at < name.Length;)
        {
            // A half of a character pair that stands alone does not decode.
            var whole = Rune.DecodeFromUtf16(name.AsSpan(at), out var rune, out var units) == System.Buffers.OperationStatus.Done;
            if (!whole) units = 1;
            if (!whole || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator || (rune.IsBmp && also.Contains((char)rune.Value)))
                result.Append(by);
            else result.Append(name, at, units);
            at += units;
        }
        return result.ToString();
    }
}
