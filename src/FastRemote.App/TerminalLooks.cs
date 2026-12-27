using Avalonia.Media;
using FastRemote.Terminal;

namespace FastRemote.App;

/// <summary>The fonts of this computer that a terminal can use.</summary>
internal static class TerminalLooks
{
    private static HashSet<string>? _installed;

    /// <summary>The known fonts that are installed here.</summary>
    public static IReadOnlyList<string> Fonts => [.. TerminalFonts.Known.Where(IsInstalled)];

    private static bool IsInstalled(string name)
    {
        _installed ??= FontManager.Current.SystemFonts.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _installed.Contains(name);
    }

    public static bool CanUse(string name) => TerminalFonts.Allowed(name, IsInstalled) is not null;

    /// <summary>The chosen font in front of the usual ones, which give what it does not have. Anything else is the usual ones.</summary>
    public static FontFamily Family(string name) =>
        TerminalFonts.Allowed(name, IsInstalled) is { } chosen ? new FontFamily($"{chosen}, {Look.FixedNames}") : Look.Fixed;
}
