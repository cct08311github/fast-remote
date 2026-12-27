namespace FastRemote.Core;

/// <summary>A rectangle on the desktop, in pixels. Right and Bottom are the first pixels outside of it.</summary>
public readonly record struct PlaceBox(int Left, int Top, int Right, int Bottom)
{
    public bool Overlaps(PlaceBox other) => Left < other.Right && other.Left < Right && Top < other.Bottom && other.Top < Bottom;

    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

/// <summary>
/// Where the search goes so that it lies on no prompt of Windows: a person who searches has to see and reach a prompt that
/// waits.
/// </summary>
public static class SearchPlace
{
    /// <summary>So far to each side of the pointer the search does not go, in pixels: a click there is meant for what is below.</summary>
    public const int PointerRoom = 48;

    /// <summary>So often the search moves while it is open. Whoever moves a prompt cannot chase it about for longer.</summary>
    public const int Moves = 3;

    /// <summary>
    /// The nearest place for the top left corner of the search that is wholly inside the working area, overlaps no prompt and
    /// is not under the pointer or close to it. Null when it overlaps no prompt where it is, or when there is no such place.
    /// </summary>
    public static (int X, int Y)? Away(PlaceBox search, IReadOnlyList<PlaceBox> prompts, PlaceBox work, (int X, int Y) pointer)
    {
        if (!prompts.Any(search.Overlaps)) return null;
        var (width, height) = (search.Right - search.Left, search.Bottom - search.Top);
        PlaceBox[] taken = [.. prompts, new(pointer.X - PointerRoom, pointer.Y - PointerRoom, pointer.X + PointerRoom + 1, pointer.Y + PointerRoom + 1)];
        // The nearest free place keeps a coordinate, or lies against an edge of what is taken or of the working area.
        int[] across = [search.Left, work.Left, work.Right - width, .. taken.SelectMany(p => new[] { p.Left - width, p.Right })];
        int[] down = [search.Top, work.Top, work.Bottom - height, .. taken.SelectMany(p => new[] { p.Top - height, p.Bottom })];
        (int X, int Y)? best = null;
        var nearest = long.MaxValue;
        foreach (var x in across)
            foreach (var y in down)
            {
                var there = new PlaceBox(x, y, x + width, y + height);
                if (x < work.Left || y < work.Top || there.Right > work.Right || there.Bottom > work.Bottom || taken.Any(there.Overlaps)) continue;
                long dx = x - search.Left, dy = y - search.Top;
                if (dx * dx + dy * dy < nearest) (best, nearest) = ((x, y), dx * dx + dy * dy);
            }
        return best;
    }
}
