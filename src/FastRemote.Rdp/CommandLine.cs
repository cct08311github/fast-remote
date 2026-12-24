using System.Text;

namespace FastRemote.Rdp;

/// <summary>The command line of a process of Windows, which is one text that the process takes apart again.</summary>
public static class CommandLine
{
    public static string For(string program, params IEnumerable<string> arguments)
    {
        // The name of the program is read up to the next quotation mark, and a path of Windows cannot have one.
        if (program.Contains('"') || program.Contains('\0')) throw new ArgumentException("A path cannot have this character.", nameof(program));
        var line = new StringBuilder().Append('"').Append(program).Append('"');
        foreach (var argument in arguments)
        {
            line.Append(' ');
            if (argument.Length > 0 && argument.AsSpan().IndexOfAny(" \t\n\v\"") < 0)
            {
                line.Append(argument);
                continue;
            }
            // Backslashes count twice only before a quotation mark.
            line.Append('"');
            var backslashes = 0;
            foreach (var c in argument)
            {
                if (c == '"') line.Append('\\', backslashes + 1);
                backslashes = c == '\\' ? backslashes + 1 : 0;
                line.Append(c);
            }
            line.Append('\\', backslashes).Append('"');
        }
        return line.ToString();
    }
}
