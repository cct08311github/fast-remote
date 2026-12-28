namespace FastRemote.Terminal;

public enum TerminalKey { Up, Down, Right, Left, Home, End, Insert, Delete, PageUp, PageDown, F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12, Enter, Backspace, Tab, Escape }

/// <summary>What a terminal of the kind xterm sends for the keys that are not text.</summary>
public static class Keys
{
    public static string Sequence(TerminalKey key, bool shift = false, bool alt = false, bool control = false, bool applicationArrows = false)
    {
        var modifier = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (control ? 4 : 0);
        return key switch
        {
            TerminalKey.Enter => alt ? "\e\r" : "\r",
            TerminalKey.Backspace => (alt ? "\e" : "") + (control ? "\b" : "\u007F"),
            TerminalKey.Tab => shift ? "\e[Z" : "\t",
            TerminalKey.Escape => "\e",
            TerminalKey.Up => Letter('A', applicationArrows),
            TerminalKey.Down => Letter('B', applicationArrows),
            TerminalKey.Right => Letter('C', applicationArrows),
            TerminalKey.Left => Letter('D', applicationArrows),
            TerminalKey.Home => Letter('H', applicationArrows),
            TerminalKey.End => Letter('F', applicationArrows),
            >= TerminalKey.F1 and <= TerminalKey.F4 => Letter((char)('P' + (key - TerminalKey.F1)), true),
            TerminalKey.Insert => Number(2),
            TerminalKey.Delete => Number(3),
            TerminalKey.PageUp => Number(5),
            TerminalKey.PageDown => Number(6),
            TerminalKey.F5 => Number(15),
            >= TerminalKey.F6 and <= TerminalKey.F10 => Number(17 + (key - TerminalKey.F6)),
            _ => Number(23 + (key - TerminalKey.F11)),
        };
        string Letter(char final, bool application) => modifier > 1 ? $"\e[1;{modifier}{final}" : application ? $"\eO{final}" : $"\e[{final}";
        string Number(int number) => modifier > 1 ? $"\e[{number};{modifier}~" : $"\e[{number}~";
    }

    /// <summary>The control character for a letter or one of the signs @ [ \ ] ^ _ and ?.</summary>
    public static string? Control(char c) => char.ToUpperInvariant(c) switch
    {
        >= '@' and <= '_' and var upper => ((char)(upper - '@')).ToString(),
        ' ' => "\0",
        '?' => "\u007F",
        _ => null,
    };
}

public static class Paste
{
    /// <summary>
    /// Makes text from the clipboard safe to send: a web page can hide control characters in what looks like a harmless
    /// command, so only line ends and tabs stay.
    /// </summary>
    public static string Prepare(string text, bool bracketed)
    {
        var clean = new string([.. text.ReplaceLineEndings("\r").Where(c => c is '\r' or '\t' || !char.IsControl(c))]);
        return bracketed ? $"\e[200~{clean}\e[201~" : clean;
    }

    /// <summary>Whether something in the text acts as Enter, which a single line can do too.</summary>
    public static bool EndsALine(string text) => text.ReplaceLineEndings("\r").Contains('\r');

    public static int Lines(string text) => text.TrimEnd('\r', '\n').ReplaceLineEndings("\n").Count(c => c == '\n') + 1;
}
