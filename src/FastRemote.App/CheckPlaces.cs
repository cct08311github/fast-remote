using Avalonia;
using Avalonia.Input;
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

    /// <summary>Places where a press does nothing, the best first: the status line, or else the edge of the sidebar.</summary>
    public static IEnumerable<PixelPoint> Harmless(MainWindow window)
    {
        var (foot, side) = (window.StatusLine, window.Side);
        return new[] { 0.5, 0.4, 0.6, 0.3, 0.7, 0.2 }.Select(part => foot.PointToScreen(new Point(foot.Bounds.Width * part, foot.Bounds.Height / 2)))
            .Concat(new[] { 2, 4, 6 }.Select(down => side.PointToScreen(new Point(side.Bounds.Width / 2, down))));
    }

    public static bool IsHarmless(MainWindow window, PixelPoint place) => window.InputHitTest(window.PointToClient(place)) is Visual hit
        && (hit == window.Side || hit == window.StatusLine || window.StatusLine.IsVisualAncestorOf(hit));
}
