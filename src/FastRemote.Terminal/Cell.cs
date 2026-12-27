namespace FastRemote.Terminal;

[Flags]
public enum Style : byte
{
    None = 0, Bold = 1, Faint = 2, Italic = 4, Underline = 8, Inverse = 16, Hidden = 32, Strike = 64,
    /// <summary>Only on the last place of a line: the line was full and the text goes on in the next one. It draws nothing.</summary>
    Wrapped = 128,
}

/// <summary>
/// One place on the screen. A color is 0 for the usual one, 0x01000000 + index for the palette and 0x02RRGGBB for any other.
/// A wide character has its text in the first place, and the second one has <see cref="Tail"/>. <see cref="Filler"/> is a place
/// that a wide character left empty because it did not fit; it shows nothing and is not part of any copy.
/// </summary>
public record struct Cell(int Text, uint Front, uint Back, Style Style)
{
    public const int Tail = -1;
    /// <summary>A control character, which no server can put in a cell, and blank for everything that looks for blanks.</summary>
    public const int Filler = '\v';
    public const uint Palette = 0x01000000, Exact = 0x02000000;
    public static readonly Cell Empty = new(' ', 0, 0, Style.None);
}

public static class CharacterWidth
{
    // The wide blocks of Unicode's East Asian Width, first and last, in order.
    private static readonly int[] Wide =
    [
        0x1100, 0x115F, 0x231A, 0x231B, 0x23E9, 0x23EC, 0x23F0, 0x23F0, 0x23F3, 0x23F3, 0x25FD, 0x25FE, 0x2614, 0x2615, 0x2648, 0x2653,
        0x267F, 0x267F, 0x2693, 0x2693, 0x26A1, 0x26A1, 0x26AA, 0x26AB, 0x26BD, 0x26BE, 0x26C4, 0x26C5, 0x26CE, 0x26CE, 0x26D4, 0x26D4,
        0x26EA, 0x26EA, 0x26F2, 0x26F3, 0x26F5, 0x26F5, 0x26FA, 0x26FA, 0x26FD, 0x26FD, 0x2705, 0x2705, 0x270A, 0x270B, 0x2728, 0x2728,
        0x274C, 0x274C, 0x274E, 0x274E, 0x2753, 0x2755, 0x2757, 0x2757, 0x2795, 0x2797, 0x27B0, 0x27B0, 0x27BF, 0x27BF, 0x2B1B, 0x2B1C,
        0x2B50, 0x2B50, 0x2B55, 0x2B55, 0x2E80, 0x303E, 0x3041, 0x3247, 0x3250, 0x4DBF, 0x4E00, 0xA4CF, 0xA960, 0xA97F, 0xAC00, 0xD7A3,
        0xF900, 0xFAFF, 0xFE10, 0xFE19, 0xFE30, 0xFE6F, 0xFF01, 0xFF60, 0xFFE0, 0xFFE6, 0x16FE0, 0x18DFF, 0x1AFF0, 0x1B2FF,
        0x1F004, 0x1F004, 0x1F0CF, 0x1F0CF, 0x1F18E, 0x1F18E, 0x1F191, 0x1F19A, 0x1F200, 0x1F320, 0x1F32D, 0x1F335, 0x1F337, 0x1F37C,
        0x1F37E, 0x1F393, 0x1F3A0, 0x1F3CA, 0x1F3CF, 0x1F3D3, 0x1F3E0, 0x1F3F0, 0x1F3F4, 0x1F3F4, 0x1F3F8, 0x1F43E, 0x1F440, 0x1F440,
        0x1F442, 0x1F4FC, 0x1F4FF, 0x1F53D, 0x1F54B, 0x1F54E, 0x1F550, 0x1F567, 0x1F57A, 0x1F57A, 0x1F595, 0x1F596, 0x1F5A4, 0x1F5A4,
        0x1F5FB, 0x1F64F, 0x1F680, 0x1F6C5, 0x1F6CC, 0x1F6CC, 0x1F6D0, 0x1F6D2, 0x1F6D5, 0x1F6D7, 0x1F6DC, 0x1F6DF, 0x1F6EB, 0x1F6EC,
        0x1F6F4, 0x1F6FC, 0x1F7E0, 0x1F7EB, 0x1F7F0, 0x1F7F0, 0x1F90C, 0x1F93A, 0x1F93C, 0x1F945, 0x1F947, 0x1F9FF, 0x1FA70, 0x1FAFF,
        0x20000, 0x2FFFD, 0x30000, 0x3FFFD,
    ];

    /// <summary>0 for marks that sit on the character before them, 2 for Chinese characters and emoji, otherwise 1.</summary>
    public static int Of(int character)
    {
        if (character < 0x300) return character is 0xAD ? 0 : 1;
        var (low, high) = (0, Wide.Length / 2 - 1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (character < Wide[middle * 2]) high = middle - 1;
            else if (character > Wide[middle * 2 + 1]) low = middle + 1;
            else return 2;
        }
        return System.Text.Rune.IsValid(character) && System.Text.Rune.GetUnicodeCategory(new System.Text.Rune(character)) is
            System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.EnclosingMark or System.Globalization.UnicodeCategory.Format ? 0 : 1;
    }
}
