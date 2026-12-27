using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>
/// The bar over a picture, in full screen and in a window of one tab. It is made once, and only what differs is changed: a
/// connection can report its state at any moment, and a button that is made anew under the pointer loses the click.
/// </summary>
internal sealed class FrameBar : Border
{
    private readonly Border _square = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _name = Look.Text("", weight: FontWeight.SemiBold), _place = Look.Text("", Look.Quiet, 12, FontWeight.SemiBold),
        _detail = Look.Text("", Look.Quiet, 12), _sharing = Look.Text("", Look.Quiet, 12);
    private readonly TextBlock _hint;
    private Place? _shownPlace;

    public FrameBar(string hint, params Button[] buttons)
    {
        (Height, Background, Padding, BorderThickness) = (FullScreenRule.BarHeight, Look.Panel, new Thickness(10, 0), new Thickness(0, 0, 0, 3));
        var name = Look.Row(8, _square, _name, _place, _detail, _sharing);
        _hint = Look.Text(hint, Look.Quiet, 12);
        (_hint.TextTrimming, _hint.Margin, _hint.VerticalAlignment) = (TextTrimming.CharacterEllipsis, new Thickness(8, 0), VerticalAlignment.Center);
        var right = Look.Row(8);
        right.Children.AddRange(buttons);
        DockPanel.SetDock(right, Dock.Right);
        _hint.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(name, Dock.Left);
        name.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Center;
        // In a bar that is too narrow the buttons get their room first, then the name, which tells where the person is, and
        // the hint gets what is left and is cut short.
        name.ClipToBounds = true;
        Child = new DockPanel { Children = { right, name, _hint } };
    }

    /// <summary>A button of the bar. It takes no keyboard focus from a terminal.</summary>
    public static Button Action(string text, Action click)
    {
        var button = Look.Button(text, click, "quiet");
        (button.Height, button.Focusable) = (24, false);
        return button;
    }

    public void Hint(string hint) => Set(_hint, hint);

    public void Show(Tab tab, Place place)
    {
        Set(_name, tab.Host.Name);
        Set(_detail, tab.Detail);
        Set(_sharing, tab.Sharing);
        if (place == _shownPlace) return;
        _shownPlace = place;
        _square.Child = Look.Square(place);
        Set(_place, place == Place.None ? "" : Look.Name(place));
        _place.Foreground = Look.Of(place);
        BorderBrush = place == Place.None ? Look.Line : Look.Of(place);
    }

    private static void Set(TextBlock text, string value)
    {
        if (text.Text != value) text.Text = value;
        text.IsVisible = value.Length > 0;
    }
}
