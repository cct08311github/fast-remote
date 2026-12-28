namespace FastRemote.Core;

/// <summary>What an activation of one of the windows of the program means for the tab in front.</summary>
public enum FrameActivation
{
    /// <summary>The tab in front stays the same, so everything is as with one window.</summary>
    AsBefore,
    /// <summary>
    /// The tab of that window is in front now, and the keyboard is held: no connection gets it until the program sees the
    /// person press on the picture or choose a tab.
    /// </summary>
    Wait,
    /// <summary>Something is asked or typed: the tab in front stays, and the keyboard is held.</summary>
    Refused,
}

/// <summary>
/// The rules for tabs in windows of their own. Only the tab in front, that of the window that was used last, may ever have
/// the keyboard.
/// </summary>
public static class FrameRule
{
    /// <summary>
    /// A window can become active without the person: Windows does it when another one goes away, and a connection can cause
    /// it for the window that it is in. So an activation never gives anybody the keyboard.
    /// </summary>
    /// <param name="isAnotherTab">The tab of that window is not the one in front.</param>
    /// <param name="isAsking">A window of the program asks something, or a card for a password has the typing.</param>
    public static FrameActivation OnActivation(bool isAnotherTab, bool isAsking) =>
        !isAnotherTab ? FrameActivation.AsBefore : isAsking ? FrameActivation.Refused : FrameActivation.Wait;

    /// <summary>
    /// Whether the keys are with a window of a connection that is inside none of the windows of the program. Such a window is
    /// a prompt of Windows to answer. A connection in the picture of any of them is not one.
    /// </summary>
    public static bool IsAway(nint root, bool isFrame, bool isConnection) => root != 0 && !isFrame && isConnection;
}
