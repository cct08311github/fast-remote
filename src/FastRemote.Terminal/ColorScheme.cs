namespace FastRemote.Terminal;

/// <summary>
/// The colors of a terminal, as 0xRRGGBB, the color of a selection as 0xAARRGGBB. Only the first sixteen colors of a
/// program belong to a scheme; the others that it can ask for are the same everywhere.
/// </summary>
public sealed record ColorScheme(string Name, string Label, uint Front, uint Back, uint Cursor, uint Selection, IReadOnlyList<uint> Colors)
{
    /// <summary>The contrast, as WCAG counts it, that text in the colors of a scheme has at least.</summary>
    public const double LeastContrast = 3.0;

    // The sixteen colors of a program, then the usual front and the usual back. A color of the server's own has no slot.
    private const int UsualFront = 16, UsualBack = 17, Slots = 18, Own = -1;
    // With the scheme that they were worked out for, as a copy made with "with" takes this field along.
    private Tuple<ColorScheme, uint[]>? _fronts;

    // Without the field above, which says nothing about the colors.
    public bool Equals(ColorScheme? other) => other is not null && (Name, Label, Front, Back, Cursor, Selection, Colors)
        == (other.Name, other.Label, other.Front, other.Back, other.Cursor, other.Selection, other.Colors);

    public override int GetHashCode() => HashCode.Combine(Name, Label, Front, Back, Cursor, Selection, Colors);

    public static readonly ColorScheme Default = new("default", "預設", 0xD7DEE5, 0x12181E, 0xE8EDF2, 0x665E9BE0,
    [
        0x1B232B, 0xE0605A, 0x6FBF73, 0xD9B45B, 0x5E9BE0, 0xB98AE0, 0x52B8C4, 0xC9D1D9,
        0x66727E, 0xF2857F, 0x93D996, 0xF0D083, 0x8BBBF2, 0xD3AEF2, 0x82D6E0, 0xF4F7FA,
    ]);

    public static readonly IReadOnlyList<ColorScheme> All =
    [
        Default,
        new("light", "淺色", 0x1F2328, 0xFAFBFC, 0x1F2328, 0x552F7BD9,
        [
            0x000000, 0xC62828, 0x1B7F37, 0x8A6100, 0x0A58CA, 0x8250DF, 0x0A7682, 0x57606A,
            0x6E7781, 0xD1242F, 0x218739, 0x9A6700, 0x1C6FD6, 0x9A4FD0, 0x0C7D8C, 0x8C959F,
        ]),
        new("contrast", "高對比", 0xFFFFFF, 0x000000, 0xFFFF00, 0x883D8BFF,
        [
            0x3A3A3A, 0xFF5F5F, 0x3CE75A, 0xFFE14D, 0x6CA8FF, 0xFF7DFF, 0x3DE8F0, 0xE6E6E6,
            0x8A8A8A, 0xFF8A8A, 0x7CFF8F, 0xFFF08A, 0x9CC6FF, 0xFFA8FF, 0x8AF6FF, 0xFFFFFF,
        ]),
        new("warm", "暖色深底", 0xEADCC0, 0x231E1A, 0xEADCC0, 0x66D79921,
        [
            0x3C3530, 0xEA6F5E, 0xA9B665, 0xD8A657, 0x7DAEA3, 0xD3869B, 0x89B482, 0xD4BE98,
            0x7C6F64, 0xF58B7A, 0xC0CC80, 0xF0C06C, 0x97C6BB, 0xE6A0B4, 0xA4CF9D, 0xF5E9CF,
        ]),
    ];

    /// <summary>A name that is not known, from a newer version or an edited file, gives the usual colors.</summary>
    public static ColorScheme Named(string? name) => All.FirstOrDefault(s => s.Name == name) ?? Default;

    /// <summary>
    /// The colors, as 0xRRGGBB, in which a place is drawn. A program picks two of the sixteen colors without knowing what
    /// they look like here, so a pair from the scheme that cannot be read gets another front. Colors that the server gives
    /// itself are what it asked for, and two equal colors are how a program hides what it writes.
    /// </summary>
    public (uint Front, uint Back) ColorsOf(Cell cell)
    {
        var (front, frontSlot) = Of(cell.Front, UsualFront, Front, (cell.Style & Style.Bold) != 0);
        var (back, backSlot) = Of(cell.Back, UsualBack, Back, false);
        if ((cell.Style & Style.Inverse) != 0) (front, frontSlot, back, backSlot) = (back, backSlot, front, frontSlot);
        if (frontSlot != Own && backSlot != Own)
        {
            var fronts = _fronts;
            if (!ReferenceEquals(fronts?.Item1, this)) _fronts = fronts = Tuple.Create(this, ReadableFronts());
            front = fronts.Item2[frontSlot * Slots + backSlot];
        }
        // After the rule, so that faint text stays fainter than the rest.
        if ((cell.Style & Style.Faint) != 0) front = (front & 0xFEFEFE) / 2 + (back & 0xFEFEFE) / 2;
        return (front, back);
    }

    private (uint Color, int Slot) Of(uint color, int usualSlot, uint usual, bool bold)
    {
        if (color == 0) return (usual, usualSlot);
        if ((color & Cell.Exact) != 0) return (color & 0xFFFFFF, Own);
        var index = (int)(color & 0xFF);
        if (index < 16)
        {
            if (bold && index < 8) index += 8;
            return (Colors[index], index);
        }
        if (index >= 232) return ((uint)(8 + (index - 232) * 10) * 0x010101, Own);
        index -= 16;
        static uint Level(int n) => n == 0 ? 0 : 55 + (uint)n * 40;
        return (Level(index / 36) << 16 | Level(index / 6 % 6) << 8 | Level(index % 6), Own);
    }

    /// <summary>The front to draw for every pair of slots, worked out once, as drawing asks for it at every place.</summary>
    private uint[] ReadableFronts()
    {
        var fronts = new uint[Slots * Slots];
        uint At(int slot) => slot switch { UsualFront => Front, UsualBack => Back, _ => Colors[slot] };
        ReadOnlySpan<uint> others = [Front, Back, 0xFFFFFF, 0x000000];
        for (var f = 0; f < Slots; f++)
            for (var b = 0; b < Slots; b++)
            {
                var (front, back) = (At(f), At(b));
                if (front != back && Contrast(front, back) < LeastContrast)
                    foreach (var other in others)
                        if (Contrast(other, back) > Contrast(front, back))
                            front = other;
                fronts[f * Slots + b] = front;
            }
        return fronts;
    }

    private static double Contrast(uint a, uint b)
    {
        static double Part(uint value) => value / 255.0 is var v && v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        static double Light(uint color) => 0.2126 * Part(color >> 16 & 255) + 0.7152 * Part(color >> 8 & 255) + 0.0722 * Part(color & 255);
        var (x, y) = (Light(a) + 0.05, Light(b) + 0.05);
        return x > y ? x / y : y / x;
    }
}

public static class TerminalFonts
{
    /// <summary>The fonts that are offered where they are installed. Each has letters of one width.</summary>
    public static readonly IReadOnlyList<string> Known =
        ["Cascadia Mono", "Cascadia Code", "Consolas", "Courier New", "DejaVu Sans Mono", "JetBrains Mono", "Sarasa Mono TC", "Noto Sans Mono CJK TC", "MingLiU", "細明體"];

    /// <summary>
    /// The font to use for a name from the list of hosts, or null for the usual one. Only a name from <see cref="Known"/>
    /// that is installed counts: a file must not make the program load something from elsewhere, which names with signs
    /// such as # / : or a comma could ask for.
    /// </summary>
    public static string? Allowed(string? name, Func<string, bool> isInstalled) =>
        name is not null && name.IndexOfAny(['#', '/', ':', ',']) < 0 && Known.Contains(name) && isInstalled(name) ? name : null;
}
