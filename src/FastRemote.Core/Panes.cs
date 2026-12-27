namespace FastRemote.Core;

/// <summary>How the main window is divided.</summary>
public enum PaneLayout { One, Columns, Rows, Four }

/// <summary>Where the menu of a tab puts it: beside the one in front, or under it.</summary>
public enum PaneSide { Right, Below }

/// <summary>The direction of a move from the place in front to the next one.</summary>
public enum PaneStep { Left, Right, Up, Down }

/// <summary>
/// Which tab of the main window is in which place of the split, and which place is in front. No controls,
/// so that every change can be tested: a mistake here would send what is typed to the wrong server.
/// A tab is in at most one place, and the place in front has a tab whenever there is any.
/// </summary>
public sealed class Panes<T> where T : class
{
    // In the order in which they were last in front, newest first: what fills a place that becomes empty.
    private readonly List<T> _recent = [];
    private T?[] _places = [null];

    public PaneLayout Layout { get; private set; }

    /// <summary>A copy. In Four the index is row * 2 + column.</summary>
    public IReadOnlyList<T?> Places => [.. _places];

    public int Front { get; private set; }

    public T? InFront => _places[Front];

    public bool IsSplit => Layout != PaneLayout.One;

    public int Count => _recent.Count;

    public bool MaySplit => Count > 1;

    public int PlaceOf(T tab) => Array.FindIndex(_places, placed => ReferenceEquals(placed, tab));

    /// <summary>A new tab, or one that comes back from its own window. It takes an empty place before it takes another's.</summary>
    public void Add(T tab)
    {
        if (Knows(tab))
        {
            Select(tab);
            return;
        }

        var empty = Array.IndexOf(_places, null);
        Front = empty < 0 ? Front : empty;
        _places[Front] = tab;
        _recent.Insert(0, tab);
    }

    public void Select(T tab)
    {
        MustKnow(tab);
        var place = PlaceOf(tab);
        if (place >= 0) Front = place;
        else _places[Front] = tab;
        Used(tab);
    }

    /// <summary>Closed, or gone to a window of its own. <paramref name="next"/> counts only without a split, where the caller knows which tab follows.</summary>
    public void Remove(T tab, T? next = null)
    {
        var known = _recent.FindIndex(one => ReferenceEquals(one, tab));
        if (known < 0) return;
        _recent.RemoveAt(known);

        var place = PlaceOf(tab);
        if (place >= 0) _places[place] = !IsSplit && next is not null && Knows(next) ? next : null;
        Fill();
    }

    /// <summary>The layout the person chose. A split needs two tabs.</summary>
    public void Arrange(PaneLayout layout)
    {
        if (layout != PaneLayout.One && !MaySplit) return;
        Divide(layout);
        Fill();
    }

    /// <summary>The layout that <see cref="Put"/> would make, to ask first whether the window is large enough for it.</summary>
    public PaneLayout LayoutFor(PaneSide side) => (Layout, side) switch
    {
        (PaneLayout.One, PaneSide.Right) => PaneLayout.Columns,
        (PaneLayout.One, PaneSide.Below) => PaneLayout.Rows,
        (PaneLayout.Columns, PaneSide.Below) or (PaneLayout.Rows, PaneSide.Right) => PaneLayout.Four,
        _ => Layout,
    };

    /// <summary>Puts a tab to the right of or under the place in front, and makes the split when there is none for that.</summary>
    public void Put(T tab, PaneSide side)
    {
        MustKnow(tab);
        if (!MaySplit) return;
        Divide(LayoutFor(side));

        var four = Layout == PaneLayout.Four;
        var target = side == PaneSide.Right
            ? (four ? Front / 2 * 2 + 1 : 1)
            : (four ? 2 + Front % 2 : 1);
        var from = PlaceOf(tab);
        if (from >= 0) _places[from] = _places[target];
        _places[target] = tab;
        Front = target;
        // Only now: filled before, another tab would sit where this one comes from or goes to.
        Fill();
    }

    /// <summary>The tab next to the one in front, or null when there is none in that direction.</summary>
    public T? Beside(PaneStep step)
    {
        var columns = Layout is PaneLayout.Columns or PaneLayout.Four ? 2 : 1;
        var (row, column) = (Front / columns, Front % columns);
        (row, column) = step switch
        {
            PaneStep.Left => (row, column - 1),
            PaneStep.Right => (row, column + 1),
            PaneStep.Up => (row - 1, column),
            _ => (row + 1, column),
        };
        var place = row * columns + column;
        return row >= 0 && column >= 0 && column < columns && place < _places.Length ? _places[place] : null;
    }

    private bool Knows(T tab) => _recent.Exists(one => ReferenceEquals(one, tab));

    private void MustKnow(T tab)
    {
        if (!Knows(tab)) throw new ArgumentException("This tab is not in the main window.", nameof(tab));
    }

    private void Used(T tab)
    {
        _recent.RemoveAt(_recent.FindIndex(one => ReferenceEquals(one, tab)));
        _recent.Insert(0, tab);
    }

    /// <summary>Changes the number of places and keeps each tab where the person expects it. Empty places are left for <see cref="Fill"/>.</summary>
    private void Divide(PaneLayout layout)
    {
        if (layout == Layout) return;
        var front = InFront;
        var places = new T?[layout switch { PaneLayout.One => 1, PaneLayout.Four => 4, _ => 2 }];
        if (layout == PaneLayout.One || Layout == PaneLayout.One)
        {
            places[0] = front;
        }
        else if (layout == PaneLayout.Four)
        {
            places[0] = _places[0];
            places[Layout == PaneLayout.Rows ? 2 : 1] = _places[1];
        }
        else if (Layout == PaneLayout.Four)
        {
            T?[] placed = [.. _places.Where(one => one is not null)];
            Array.Copy(placed, places, Math.Min(placed.Length, 2));
            if (!places.Any(one => ReferenceEquals(one, front))) places[1] = front;
        }
        else
        {
            Array.Copy(_places, places, 2);
        }

        Layout = layout;
        _places = places;
        Front = front is null ? 0 : PlaceOf(front);
    }

    /// <summary>Gives empty places the tabs used last, and makes sure that the place in front has one.</summary>
    private void Fill()
    {
        if (Count <= 1)
        {
            Layout = PaneLayout.One;
            _places = [_recent.FirstOrDefault()];
            Front = 0;
            return;
        }

        for (var place = 0; place < _places.Length; place++)
        {
            _places[place] ??= _recent.Find(one => PlaceOf(one) < 0);
        }

        if (InFront is null) Front = PlaceOf(_recent.First(one => PlaceOf(one) >= 0));
        Used(InFront!);
    }
}

/// <summary>Where the places and the lines between them are. Plain numbers, so that it is tested without a window.</summary>
public static class PaneAreas
{
    public const double LeastWidth = 240;
    public const double LeastHeight = 140;
    public const double Gap = 6;

    public readonly record struct PaneBox(double Left, double Top, double Width, double Height);

    public static bool Fits(PaneLayout layout, double width, double height)
    {
        if (layout == PaneLayout.One) return true;
        var columns = SideBySide(layout) ? 2 : 1;
        var rows = Stacked(layout) ? 2 : 1;
        return width >= columns * LeastWidth + (columns - 1) * Gap && height >= rows * LeastHeight + (rows - 1) * Gap;
    }

    /// <summary>The share of the first of two. Half when there is not room for both at their least size.</summary>
    public static double Share(double share, double length, double least)
    {
        if (!double.IsFinite(share) || !double.IsFinite(length) || !double.IsFinite(least)) return 0.5;
        var usable = length - Gap;
        if (usable <= 0 || least * 2 >= usable) return 0.5;
        var edge = Math.Max(0, least / usable);
        return Math.Clamp(share, edge, 1 - edge);
    }

    /// <summary>In index order. <paramref name="across"/> is the share of the left column, <paramref name="down"/> that of the top row.</summary>
    public static IReadOnlyList<PaneBox> Places(PaneLayout layout, double width, double height, double across, double down)
    {
        (width, height) = (Length(width), Length(height));
        var (left, right) = SideBySide(layout) ? Halves(across, width, LeastWidth) : (new Span(0, width), default);
        var (top, bottom) = Stacked(layout) ? Halves(down, height, LeastHeight) : (new Span(0, height), default);
        PaneBox Box(Span x, Span y) => new(x.Start, y.Start, x.Size, y.Size);
        return layout switch
        {
            PaneLayout.Columns => [Box(left, top), Box(right, top)],
            PaneLayout.Rows => [Box(left, top), Box(left, bottom)],
            PaneLayout.Four => [Box(left, top), Box(right, top), Box(left, bottom), Box(right, bottom)],
            _ => [Box(left, top)],
        };
    }

    /// <summary>The gap between the columns over the full height, and the one between the rows over the full width.</summary>
    public static (PaneBox? Upright, PaneBox? Level) Lines(PaneLayout layout, double width, double height, double across, double down)
    {
        (width, height) = (Length(width), Length(height));
        PaneBox? upright = null;
        PaneBox? level = null;
        if (SideBySide(layout))
        {
            var (left, right) = Halves(across, width, LeastWidth);
            upright = new(left.Size, 0, right.Start - left.Size, height);
        }

        if (Stacked(layout))
        {
            var (top, bottom) = Halves(down, height, LeastHeight);
            level = new(0, top.Size, width, bottom.Start - top.Size);
        }

        return (upright, level);
    }

    /// <summary>The share for a line that is dragged so that its middle is at <paramref name="position"/>.</summary>
    public static double ShareAt(double position, double length)
    {
        var share = (position - Gap / 2) / (length - Gap);
        return length > Gap && double.IsFinite(share) ? Math.Clamp(share, 0, 1) : 0.5;
    }

    private readonly record struct Span(double Start, double Size);

    private static bool SideBySide(PaneLayout layout) => layout is PaneLayout.Columns or PaneLayout.Four;

    private static bool Stacked(PaneLayout layout) => layout is PaneLayout.Rows or PaneLayout.Four;

    private static double Length(double length) => double.IsFinite(length) && length > 0 ? length : 0;

    private static (Span First, Span Second) Halves(double share, double length, double least)
    {
        var gap = Math.Min(Gap, length);
        var usable = length - gap;
        var first = Math.Min(Math.Round(usable * Share(share, length, least)), Math.Floor(usable));
        // Rounding must not take the last part of a point from the least size of either.
        if (usable >= least * 2) first = Math.Clamp(first, least, Math.Floor(usable - least));
        return (new(0, first), new(first + gap, usable - first));
    }
}
