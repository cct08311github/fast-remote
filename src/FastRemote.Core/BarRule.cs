namespace FastRemote.Core;

/// <summary>
/// The bar over a picture tells the person which host they are connected to, and what kind of place it is. So no window of a
/// connection process stays on it, whatever its size or kind.
/// </summary>
public static class BarRule
{
    /// <summary>Whether this window lies on a part of the bar that can be seen: at least a pixel each way, and not cloaked.</summary>
    public static bool Covers(PlaceBox window, PlaceBox bar, bool isCloaked) => !isCloaked && Lies(window, window.Top, window.Bottom, bar);

    /// <summary>
    /// Whether a bar cannot be seen at all: one of the windows above it holds the whole of it. Only one alone counts, not
    /// several that hold it between them. A box that is empty or turned around holds nothing and is not hidden.
    /// </summary>
    public static bool IsHidden(PlaceBox bar, IEnumerable<PlaceBox> above) => HasArea(bar) && above.Any(window =>
        HasArea(window) && window.Left <= bar.Left && window.Top <= bar.Top && window.Right >= bar.Right && window.Bottom >= bar.Bottom);

    private static bool HasArea(PlaceBox box) => box.Right > box.Left && box.Bottom > box.Top;

    /// <summary>
    /// Whether a window on a bar is left where it is while a button is held, see <see cref="HeldWindow"/>: the window that is
    /// held, and every one while the held window is one of the program, which the person may be moving or sizing over it.
    /// </summary>
    public static bool Waits(nint window, nint held, bool isHeldOwn) => held != 0 && (window == held || isHeldOwn);

    // In long, so that no numbers that Windows or a test can name are too large.
    private static bool Lies(PlaceBox window, long top, long bottom, PlaceBox bar) =>
        Shared(window.Left, window.Right, bar.Left, bar.Right) >= 1 && Shared(top, bottom, bar.Top, bar.Bottom) >= 1;

    private static long Shared(long from, long to, long otherFrom, long otherTo) => Math.Min(to, otherTo) - Math.Max(from, otherFrom);

    /// <summary>
    /// The new top left corner of a window that covers a bar, or null when there is no place for it. It is not moved
    /// sideways. It goes right below or right above a bar, or at an end of the area, to a place where it covers none of them
    /// and is wholly inside the area from top to bottom: the nearest, and the lower of two that are as near. Null says that
    /// there is no such place: a window is not moved to where the person could not see all of it. With no bars there is
    /// nothing to move off, and the window's own place is returned.
    /// </summary>
    /// <param name="window">The window as it is now.</param>
    /// <param name="bars">All bars.</param>
    /// <param name="area">Where the window has to stay, on the monitor of the covered bar.</param>
    public static (int X, int Y)? Off(PlaceBox window, IReadOnlyList<PlaceBox> bars, PlaceBox area)
    {
        if (bars.Count == 0) return (window.Left, window.Top);
        var height = (long)window.Bottom - window.Top;
        // The ends of the area, for a bar that lies partly or wholly outside it.
        var place = bars.SelectMany(bar => new[] { bar.Bottom, bar.Top - height })
            .Concat([area.Top, area.Bottom - height])
            .Where(y => y is >= int.MinValue and <= int.MaxValue && y >= area.Top && y + height <= area.Bottom
                && !bars.Any(bar => Lies(window, y, y + height, bar)))
            .OrderBy(y => Math.Abs(y - window.Top))
            .ThenByDescending(y => y)
            .Select(y => (int?)y)
            .FirstOrDefault();
        return place is { } top ? (window.Left, top) : null;
    }
}

/// <summary>
/// How long the places of some bars have not been read. Nothing is known about what lies on those, so this may only last so long.
/// </summary>
public sealed class UnreadBars
{
    /// <summary>So long, without one look that reads them all, in milliseconds.</summary>
    public const int Most = 1000;

    private long? _since;

    /// <summary>At every look. Whether it has been too long.</summary>
    public bool Look(bool isAllRead, bool hasConnections, long now)
    {
        if (isAllRead || !hasConnections)
        {
            _since = null;
            return false;
        }
        _since ??= now;
        return now - _since >= Most;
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

    /// <summary>A longer time over which they are counted as well, in milliseconds.</summary>
    public const int Long = 60_000;

    /// <summary>
    /// So many moves within <see cref="Long"/> are put up with. It ends one that comes back too slowly for <see cref="Most"/>
    /// and still is on the bar again and again.
    /// </summary>
    public const int MostInLong = 60;

    /// <summary>
    /// For so long within <see cref="Long"/>, in milliseconds, the windows of a connection are left on a bar because a button
    /// is held. Longer than a drag usually takes. The limit is deliberate: a looser one would let a connection process cover the
    /// bar for longer. Once it is used up, dragging back again and again ends the connection by the number of times.
    /// </summary>
    public const int MostHeld = 5000;

    /// <summary>
    /// So long within <see cref="Span"/>, in milliseconds, a connection may be seen with a window for which there is no
    /// place off the bars, before it is ended. A window that was just made may not have its size yet.
    /// </summary>
    public const int NoRoomFor = 300;

    /// <summary>One look counts for no more than this, the longest time between two looks.</summary>
    public const int Step = 250;

    private sealed class Moves
    {
        public readonly Queue<long> Times = [];
        public readonly Dictionary<nint, long> Last = [];
        public long? MovedAt, StayedAt;
        public readonly Queue<(long At, int For)> Stayed = [];
        public int Total;
        public long? NoRoomAt;
        public readonly Queue<(long At, int For)> NoRoom = [];
        public int NoRoomTotal;
    }

    private readonly Dictionary<T, Moves> _all = [];

    /// <summary>A window of this connection covers the bar now: whether to move it, and whether to end the connection.</summary>
    /// <param name="isCounted">Whether this move is one of those that can end the connection.</param>
    public (bool Move, bool End) Act(T who, nint window, long now, bool isCounted = true)
    {
        if (!_all.TryGetValue(who, out var its)) _all[who] = its = new();
        if (its.Last.TryGetValue(window, out var before) && now - before < Apart) return default;
        // Only those that still hold a move back, so that a process which makes new windows does not fill this up.
        foreach (var (old, at) in its.Last)
            if (now - at >= Apart) its.Last.Remove(old);
        (its.Last[window], its.MovedAt) = (now, now);
        if (!isCounted) return (true, false);
        while (its.Times.TryPeek(out var first) && now - first >= Long) its.Times.Dequeue();
        its.Times.Enqueue(now);
        return (true, its.Times.Count > MostInLong || its.Times.Count(at => now - at < Span) > Most);
    }

    /// <summary>
    /// A window of this connection covers a bar and there is no place for it: whether it has been seen so for
    /// <see cref="NoRoomFor"/> within <see cref="Span"/>. The time since the look before counts only when that look saw
    /// it too, once however many of its windows are there. For the connection, so another window does not start the time
    /// again.
    /// </summary>
    /// <param name="since">Since the look before, in milliseconds.</param>
    public bool HasNoRoom(T who, long now, long since)
    {
        if (!_all.TryGetValue(who, out var its)) _all[who] = its = new();
        if (its.NoRoomAt != now)
        {
            while (its.NoRoom.TryPeek(out var first) && now - first.At >= Span) its.NoRoomTotal -= its.NoRoom.Dequeue().For;
            // A first look, or one after a time out of sight, counts nothing: how long it was there is not known.
            var time = now - its.NoRoomAt <= since ? (int)Math.Clamp(since, 0, Step) : 0;
            if (time > 0)
            {
                its.NoRoom.Enqueue((now, time));
                its.NoRoomTotal += time;
            }
            its.NoRoomAt = now;
        }
        return its.NoRoomTotal >= NoRoomFor;
    }

    /// <summary>
    /// A window of this connection is on a bar while a button is held: whether it may stay at this look. The time since the
    /// look before counts against <see cref="MostHeld"/>, once however many of its windows are there.
    /// </summary>
    /// <param name="since">Since the look before, in milliseconds.</param>
    public bool Stays(T who, long now, long since)
    {
        if (!_all.TryGetValue(who, out var its)) _all[who] = its = new();
        if (its.StayedAt == now) return true;
        while (its.Stayed.TryPeek(out var first) && now - first.At >= Long) its.Total -= its.Stayed.Dequeue().For;
        var time = (int)Math.Clamp(since, 0, Step);
        if (its.Total + time > MostHeld) return false;
        its.Stayed.Enqueue((now, time));
        (its.Total, its.StayedAt) = (its.Total + time, now);
        return true;
    }

    /// <summary>Whether a window of any connection was moved within <see cref="Span"/>, and can so come back.</summary>
    public bool HasMovedRecently(long now) => _all.Values.Any(its => now - its.MovedAt < Span);

    /// <summary>The connection has ended.</summary>
    public void Forget(T who) => _all.Remove(who);
}

/// <summary>
/// The window that the person may be dragging: the one that was under the pointer when a button went down, for as long as
/// it is held. It is not moved off a bar meanwhile, within what <see cref="BarGuard{T}.Stays"/> allows.
/// </summary>
public sealed class HeldWindow
{
    /// <summary>
    /// The press is seen at a look. Only when the look before was no longer ago than this, in milliseconds, is what is under
    /// the pointer taken for what was pressed on.
    /// </summary>
    public const int Seen = 100;

    private long? _lookedAt;
    private nint _window;
    private bool _isOwn;

    /// <summary>
    /// At every look. The window that is held now, or 0, and whether the press was on a part of it that is the program's own.
    /// </summary>
    /// <param name="isDown">Any button.</param>
    /// <param name="wasPressed">Since the look before.</param>
    /// <param name="pressedOn">The top window that the program finds under the pointer at a new press, else 0.</param>
    /// <param name="isPressOwn">At a new press: what is right under the pointer belongs to the program, not only the top window.</param>
    public (nint Window, bool IsOwn) Look(bool isDown, bool wasPressed, nint pressedOn, bool isPressOwn, long now)
    {
        var isKnown = now - _lookedAt <= Seen;
        _lookedAt = now;
        if (wasPressed || !isDown) _window = 0;
        // A press on a window of the program also counts after a slow look.
        if (pressedOn != 0) (_window, _isOwn) = (isDown && (isKnown || isPressOwn) ? pressedOn : 0, isPressOwn);
        return _window != 0 ? (_window, _isOwn) : default;
    }
}
