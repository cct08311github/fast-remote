namespace FastRemote.Core;

/// <summary>How much of the screens the main window takes.</summary>
public enum FullScreenMode { Off, OneMonitor }

/// <summary>What is around the connection in front. The bar of full screen and the rest of the frame are never both there.</summary>
public readonly record struct FrameParts(bool Bar, bool Sidebar, bool Tabs, bool Status);

public static class FullScreenRule
{
    /// <summary>
    /// The bar is a row of its own above the picture, not something over it: the window of a connection cannot cover it, and
    /// the pointer always reaches it.
    /// </summary>
    public const int BarHeight = 32;

    public static FrameParts Parts(FullScreenMode mode) => mode == FullScreenMode.Off ? new(false, true, true, true) : new(true, false, false, false);

    /// <summary>Full screen is for the tab in front. Without one there is nothing to show, and nothing to leave it with.</summary>
    public static FullScreenMode Wanted(FullScreenMode asked, bool hasTab) => hasTab ? asked : FullScreenMode.Off;

    /// <summary>What F11 and the button do.</summary>
    public static FullScreenMode Toggle(FullScreenMode mode) => mode == FullScreenMode.Off ? FullScreenMode.OneMonitor : FullScreenMode.Off;

    /// <summary>
    /// Whether full screen is over because the system changed the window itself, like a shortcut of Windows that restores
    /// it. A minimized window comes back as it was.
    /// </summary>
    public static bool IsLeftBySystem(FullScreenMode mode, bool isFullScreen, bool isMinimized) => mode == FullScreenMode.OneMonitor && !isFullScreen && !isMinimized;
}
