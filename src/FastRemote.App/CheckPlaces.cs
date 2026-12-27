using Avalonia;
using Avalonia.VisualTree;

namespace FastRemote.App;

/// <summary>
/// Where the self-tests click in the main window. The places are named by what is there, not by how the layout holds it.
/// The part that runs on every system looks them up too, so that a change which hides one fails there.
/// </summary>
internal static class CheckPlaces
{
    /// <summary>A place on the name of a tab in the strip.</summary>
    public static PixelPoint OnHead(MainWindow window, Tab tab)
    {
        var head = window.HeadOf(tab) ?? throw new InvalidOperationException("The tab has no head in the strip.");
        return head.PointToScreen(new Point(30, head.Bounds.Height / 2));
    }

    public static bool IsOnHead(MainWindow window, Tab tab, PixelPoint place) =>
        window.HeadOf(tab) is { } head && window.InputHitTest(window.PointToClient(place)) is Visual hit && (hit == head || head.IsVisualAncestorOf(hit));
}
