namespace FastRemote.Core;

/// <summary>How much of the screens the main window takes.</summary>
public enum FullScreenMode { Off, OneMonitor, AllMonitors }

/// <summary>A monitor, or a part of the desktop, in pixels. Left of or above the primary monitor the numbers are negative.</summary>
public readonly record struct ScreenArea(int Left, int Top, int Width, int Height, double Scaling = 1)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
}

/// <summary>Why the window is not spread over all monitors.</summary>
public enum SpanRefusal { None, OneMonitor, TooLarge, BarInTheMiddle }

/// <param name="Area">The rectangle around all monitors.</param>
/// <param name="Bar">The monitor that the window was on, from the corner of <paramref name="Area"/>. The bar is as wide as it.</param>
/// <param name="IsBarAtBottom">The bar is at the lower edge, because that monitor reaches only that one.</param>
public readonly record struct Span(SpanRefusal Refusal, ScreenArea Area = default, ScreenArea Bar = default, bool IsBarAtBottom = false);

/// <summary>What is around the connection in front. The bar of full screen and the rest of the frame are never both there.</summary>
public readonly record struct FrameParts(bool Bar, bool Sidebar, bool Tabs, bool Status);

public static class FullScreenRule
{
    /// <summary>
    /// The bar is a row of its own above the picture, not something over it: the window of a connection cannot cover it, and
    /// the pointer always reaches it.
    /// </summary>
    public const int BarHeight = 32;

    /// <summary>
    /// What the bar says of its keys. When another program has Ctrl+Alt+Break, only the button is named: with a remote screen
    /// that has the keyboard, F11 goes there.
    /// </summary>
    public static string Hint(bool isKeyRefused, string usual) => isKeyRefused ? "Ctrl+Alt+Break 被其他程式使用中，請按右邊的「離開全螢幕」" : usual;

    public static bool CanSearch(bool fullScreen, bool inFront, bool answering, bool searchOpen) =>
        fullScreen && inFront && !answering && !searchOpen;

    public static FrameParts Parts(FullScreenMode mode) => mode == FullScreenMode.Off ? new(false, true, true, true) : new(true, false, false, false);

    /// <summary>Full screen is for the tab in front. Without one there is nothing to show, and nothing to leave it with.</summary>
    public static FullScreenMode Wanted(FullScreenMode asked, bool hasTab) => hasTab ? asked : FullScreenMode.Off;

    /// <summary>What F11 and the button do.</summary>
    public static FullScreenMode Toggle(FullScreenMode mode) => mode == FullScreenMode.Off ? FullScreenMode.OneMonitor : FullScreenMode.Off;

    /// <summary>
    /// Whether full screen is over because the system changed the window itself, like a shortcut of Windows that restores
    /// it. A minimized window comes back as it was.
    /// </summary>
    public static bool IsLeftBySystem(FullScreenMode mode, bool isFullScreen, bool isMinimized, bool isNormal) =>
        !isMinimized && (mode == FullScreenMode.OneMonitor && !isFullScreen || mode == FullScreenMode.AllMonitors && !isNormal);

    /// <summary>
    /// One remote desktop as large as the rectangle around all monitors. The remote computer sees one large screen. What no
    /// monitor shows, beside a lower one for example, is part of it all the same. Monitors can have different scalings: the
    /// remote desktop has one of them.
    /// <para>
    /// The bar is a row of the window and stays on the monitor that the window was on, so that monitor has to reach the upper
    /// or the lower edge of the rectangle.
    /// </para>
    /// </summary>
    /// <param name="screens">All monitors, the primary one first.</param>
    /// <param name="home">The monitor that the window is on. The primary one when it is gone.</param>
    /// <param name="least">2, or 1 for the checks on a computer with one monitor.</param>
    public static Span Spread(IReadOnlyList<ScreenArea> screens, ScreenArea home, int least = 2)
    {
        if (screens.Count < Math.Max(1, least)) return new(SpanRefusal.OneMonitor);
        var (left, top) = (screens.Min(s => s.Left), screens.Min(s => s.Top));
        var area = new ScreenArea(left, top, screens.Max(s => s.Right) - left, screens.Max(s => s.Bottom) - top);
        // The bar takes its height from the picture.
        if (area.Width > DesktopSize.Largest || area.Height > DesktopSize.Largest) return new(SpanRefusal.TooLarge, area);
        home = HomeOf(screens, home);
        if (home.Top != area.Top && home.Bottom != area.Bottom) return new(SpanRefusal.BarInTheMiddle, area);
        return new(SpanRefusal.None, area, home with { Left = home.Left - area.Left, Top = home.Top - area.Top }, home.Top != area.Top);
    }

    /// <summary>
    /// The monitor of the bar: the one that covers most of where the window was, so that a change of its resolution or
    /// scaling keeps it. The primary one, the first, when none covers any of it.
    /// </summary>
    public static ScreenArea HomeOf(IReadOnlyList<ScreenArea> screens, ScreenArea home)
    {
        if (screens.Count == 0 || screens.Contains(home)) return home;
        long Shared(ScreenArea s) => (long)Math.Max(0, Math.Min(s.Right, home.Right) - Math.Max(s.Left, home.Left))
            * Math.Max(0, Math.Min(s.Bottom, home.Bottom) - Math.Max(s.Top, home.Top));
        // The first of equals stays first.
        return screens.OrderByDescending(Shared).First();
    }

    /// <summary>When a monitor goes away or moves. Where all can no longer be covered, full screen is that of one monitor.</summary>
    public static FullScreenMode AfterChange(FullScreenMode mode, SpanRefusal now) =>
        mode == FullScreenMode.AllMonitors && now != SpanRefusal.None ? FullScreenMode.OneMonitor : mode;

    /// <summary>
    /// Where the window goes after it was spread over all monitors: where it was, if its title can still be reached there,
    /// else the middle of the primary monitor.
    /// </summary>
    /// <param name="was">The old place of the window.</param>
    /// <param name="screens">All monitors, the primary one first.</param>
    public static (int Left, int Top) Reachable(ScreenArea was, IReadOnlyList<ScreenArea> screens)
    {
        const int wide = 100, high = 20;
        if (screens.Count == 0 || screens.Any(s => Math.Min(was.Right, s.Right) - Math.Max(was.Left, s.Left) >= wide
            && Math.Min(was.Top + BarHeight, s.Bottom) - Math.Max(was.Top, s.Top) >= high)) return (was.Left, was.Top);
        var main = screens[0];
        return (main.Left + Math.Max(0, (main.Width - was.Width) / 2), main.Top + Math.Max(0, (main.Height - was.Height) / 2));
    }
}
