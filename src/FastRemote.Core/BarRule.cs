namespace FastRemote.Core;

/// <summary>
/// The bar over a picture tells the person which host they are connected to, and what kind of place it is. So no window of a
/// connection process stays on it, whatever its size or kind.
/// </summary>
public static class BarRule
{
    /// <summary>Whether this window lies on a part of the bar that can be seen: at least a pixel each way, and not cloaked.</summary>
    public static bool Covers(PlaceBox window, PlaceBox bar, bool isCloaked) =>
        !isCloaked && Math.Min(window.Right, bar.Right) - Math.Max(window.Left, bar.Left) >= 1
        && Math.Min(window.Bottom, bar.Bottom) - Math.Max(window.Top, bar.Top) >= 1;

    /// <summary>
    /// The new top left corner of a window that covers a bar. It is not moved sideways. It goes right below or right above
    /// one of the bars, to a place where it covers none of them: the nearest that is wholly inside the area from top to
    /// bottom, else the one where the most of its height is inside. The lower of two that are equally good.
    /// </summary>
    /// <param name="window">The window as it is now.</param>
    /// <param name="bars">All bars, at least one. Right below the lowest is always free, so there is always a place.</param>
    /// <param name="area">The monitor of the covered bar.</param>
    public static (int X, int Y) Off(PlaceBox window, IReadOnlyList<PlaceBox> bars, PlaceBox area)
    {
        var height = window.Bottom - window.Top;
        var y = bars.SelectMany(bar => new[] { bar.Bottom, bar.Top - height })
            .Where(y => !bars.Any(bar => Covers(new(window.Left, y, window.Right, y + height), bar, false)))
            .OrderByDescending(y => y >= area.Top && (long)y + height <= area.Bottom)
            // Among those that are wholly inside, all have the same height there, and the nearest counts.
            .ThenByDescending(y => Math.Max(0, Math.Min((long)y + height, area.Bottom) - Math.Max(y, area.Top)))
            .ThenBy(y => y >= area.Top && (long)y + height <= area.Bottom ? Math.Abs((long)y - window.Top) : 0)
            .ThenByDescending(y => y)
            .First();
        return (window.Left, y);
    }
}

/// <summary>
/// How often a window of a connection is moved off the bar, and when that connection is ended. The moves are counted for the
/// connection and not for the window, so another window does not start the count again.
/// </summary>
public sealed class BarGuard<T> where T : notnull
{
    /// <summary>
    /// The least time between two moves of one window, in milliseconds. A move does not wait for the other process, so it
    /// needs a moment to show. Each window has its own, so that every one that comes is moved at once.
    /// </summary>
    public const int Apart = 100;

    /// <summary>The time over which the moves of a connection are counted, in milliseconds.</summary>
    public const int Span = 10_000;

    /// <summary>
    /// So many moves within <see cref="Span"/> are put up with, and the next one ends the connection. A window that comes up
    /// on the bar by chance is moved once; one that keeps coming back reaches this in a few seconds.
    /// </summary>
    public const int Most = 20;

    private sealed class Moves
    {
        public readonly Queue<long> Times = [];
        public readonly Dictionary<nint, long> Last = [];
    }

    private readonly Dictionary<T, Moves> _all = [];

    /// <summary>A window of this connection covers the bar now: whether to move it, and whether to end the connection.</summary>
    public (bool Move, bool End) Act(T who, nint window, long now)
    {
        if (!_all.TryGetValue(who, out var its)) _all[who] = its = new();
        if (its.Last.TryGetValue(window, out var before) && now - before < Apart) return default;
        // Only those that still hold a move back, so that a process which makes new windows does not fill this up.
        foreach (var (old, at) in its.Last)
            if (now - at >= Apart) its.Last.Remove(old);
        while (its.Times.TryPeek(out var first) && now - first >= Span) its.Times.Dequeue();
        its.Times.Enqueue(now);
        its.Last[window] = now;
        return (true, its.Times.Count > Most);
    }

    /// <summary>The connection has ended.</summary>
    public void Forget(T who) => _all.Remove(who);
}
