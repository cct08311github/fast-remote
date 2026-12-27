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
    /// <summary>
    /// The nearest place for the top left corner of the search that is wholly inside the working area and overlaps no prompt.
    /// Null when it overlaps none where it is, or when there is no such place.
    /// </summary>
    public static (int X, int Y)? Away(PlaceBox search, IReadOnlyList<PlaceBox> prompts, PlaceBox work)
    {
        if (!prompts.Any(search.Overlaps)) return null;
        var (width, height) = (search.Right - search.Left, search.Bottom - search.Top);
        // The nearest free place keeps a coordinate, or lies against an edge of a prompt or of the working area.
        int[] across = [search.Left, work.Left, work.Right - width, .. prompts.SelectMany(p => new[] { p.Left - width, p.Right })];
        int[] down = [search.Top, work.Top, work.Bottom - height, .. prompts.SelectMany(p => new[] { p.Top - height, p.Bottom })];
        (int X, int Y)? best = null;
        var nearest = long.MaxValue;
        foreach (var x in across)
            foreach (var y in down)
            {
                var there = new PlaceBox(x, y, x + width, y + height);
                if (x < work.Left || y < work.Top || there.Right > work.Right || there.Bottom > work.Bottom || prompts.Any(there.Overlaps)) continue;
                long dx = x - search.Left, dy = y - search.Top;
                if (dx * dx + dy * dy < nearest) (best, nearest) = ((x, y), dx * dx + dy * dy);
            }
        return best;
    }
}
