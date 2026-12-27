namespace FastRemote.Core;

/// <summary>What an activation of one of the windows of the program means for the keyboard.</summary>
public enum FrameActivation
{
    /// <summary>The tab in front stays the same, so everything is as with one window.</summary>
    AsBefore,
    /// <summary>A press on a picture brought its window up: that chooses its tab.</summary>
    Choose,
    /// <summary>Another tab is in front now, and nothing gives its connection the keyboard until the person clicks it.</summary>
    Wait,
}

/// <summary>
/// The rules for tabs in windows of their own. Only the tab in front, that of the window that was used last, may ever have
/// the keyboard.
/// </summary>
public static class FrameRule
{
    /// <summary>
    /// Windows also activates a window by itself, when another one or a question goes away. What is typed then was meant for
    /// another computer, so a change of the tab in front alone gives nobody the keyboard.
    /// </summary>
    public static FrameActivation OnActivation(bool isAnotherTab, bool isPressOnPicture) =>
        !isAnotherTab ? FrameActivation.AsBefore : isPressOnPicture ? FrameActivation.Choose : FrameActivation.Wait;

    /// <summary>
    /// Whether the keys are with a window of a connection that is inside none of the windows of the program. Such a window is
    /// a prompt of Windows to answer. A connection in the picture of any of them is not one.
    /// </summary>
    public static bool IsAway(nint root, bool isFrame, bool isConnection) => root != 0 && !isFrame && isConnection;
}
