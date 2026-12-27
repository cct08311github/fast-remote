using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using FastRemote.Core;
using Path = Avalonia.Controls.Shapes.Path;

namespace FastRemote.App;

/// <summary>
/// Colors, icons and control styles. The remote screen is the subject, so the frame around it is quiet. The strong colors
/// belong to the places: red for production, amber for test, green for development.
/// </summary>
internal static class Look
{
    public static readonly IBrush Ink = Rgb(0x1C2329), Quiet = Rgb(0x5A656F), Frame = Rgb(0xE3E7EB), Panel = Rgb(0xF6F7F8), Card = Rgb(0xFFFFFF),
        Line = Rgb(0xD5DADE), Selected = Rgb(0xDDE5EC), Hover = Rgb(0xEAEEF1), Focus = Rgb(0x14537D), FocusHover = Rgb(0x1B6798), Danger = Rgb(0xB3261E), DangerPaper = Rgb(0xFBE9E7), Desk = Rgb(0x12181E);

    public static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI, Microsoft JhengHei UI, Microsoft JhengHei, WenQuanYi Zen Hei");
    public const string FixedNames = "Cascadia Mono, Consolas, DejaVu Sans Mono, Courier New, monospace";
    public static readonly FontFamily Fixed = new(FixedNames);

    public const string PlusIcon = "M4.5,10 H15.5 M10,4.5 V15.5", CloseIcon = "M6,6 L14,14 M14,6 L6,14", MoreIcon = "M4.5,10 H4.6 M10,10 H10.1 M15.5,10 H15.6",
        SearchIcon = "M13.5,8.5 A5,5 0 1 1 3.5,8.5 A5,5 0 1 1 13.5,8.5 M12,12 L17,17", DownIcon = "M6,8 L10,12.5 L14,8", RightIcon = "M8,6 L12.5,10 L8,14";

    public static IBrush Of(Place place) => place switch { Place.Production => Production, Place.Test => Test, Place.Development => Development, _ => NoPlace };
    private static readonly IBrush Production = Rgb(0xC4362B), Test = Rgb(0xB87400), Development = Rgb(0x2C7A57), NoPlace = Rgb(0x8E98A1);

    public static string Name(Place place) => place switch { Place.Production => "正式環境", Place.Test => "測試環境", Place.Development => "開發環境", _ => "未指定" };
    public static string Name(Protocol protocol) => protocol switch { Protocol.Rdp => "RDP", Protocol.Ssh => "SSH", _ => "VNC" };

    public static ImmutableSolidColorBrush Rgb(uint value) => new(0xFF000000 | value);

    public static Control Icon(string data, double size = 16, IBrush? brush = null) => new Viewbox
    {
        Width = size, Height = size,
        Child = new Canvas
        {
            Width = 20, Height = 20,
            Children = { new Path { Data = Geometry.Parse(data), Stroke = brush ?? Ink, StrokeThickness = data == MoreIcon ? 2.6 : 1.6, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round } },
        },
    };

    public static Border Square(Place place) => new() { Width = 9, Height = 9, CornerRadius = new CornerRadius(2), Background = Of(place), VerticalAlignment = VerticalAlignment.Center };

    public static TextBlock Text(string text, IBrush? brush = null, double size = 13, FontWeight weight = FontWeight.Normal) => new()
    {
        Text = text, Foreground = brush ?? Ink, FontSize = size, FontWeight = weight, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
    };

    /// <summary>Text that can take more than one line.</summary>
    public static TextBlock Paragraph(string text, IBrush? brush = null) => new() { Text = text, Foreground = brush ?? Ink, TextWrapping = TextWrapping.Wrap, LineHeight = 20 };

    public static Button Button(string text, Action click, string kind = "quiet")
    {
        var button = new Button { Content = text, Classes = { kind } };
        button.Click += (_, _) => click();
        return button;
    }

    public static Button IconButton(string icon, string name, Action click)
    {
        var button = new Button { Content = Icon(icon), Classes = { "bar" } };
        ToolTip.SetTip(button, name);
        Avalonia.Automation.AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    public static StackPanel Row(double spacing, params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        row.Children.AddRange(children);
        return row;
    }

    public static StackPanel Column(double spacing, params Control[] children)
    {
        var column = new StackPanel { Spacing = spacing };
        column.Children.AddRange(children);
        return column;
    }

    public static IEnumerable<IStyle> Styles()
    {
        yield return new Style(x => x.OfType<Window>())
        {
            Setters =
            {
                new Setter(TemplatedControl.FontFamilyProperty, Font), new Setter(TemplatedControl.FontSizeProperty, 13.0),
                new Setter(TemplatedControl.ForegroundProperty, Ink), new Setter(TemplatedControl.BackgroundProperty, Panel),
            },
        };
        yield return new Style(x => x.OfType<Button>().Class("bar"))
        {
            Setters =
            {
                new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent), new Setter(TemplatedControl.PaddingProperty, new Thickness(7, 0)),
                new Setter(Layoutable.HeightProperty, 30.0), new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(5)),
            },
        };
        foreach (var kind in new[] { "quiet", "primary", "danger" })
            yield return new Style(x => x.OfType<Button>().Class(kind))
            {
                Setters =
                {
                    new Setter(TemplatedControl.PaddingProperty, new Thickness(14, 0)), new Setter(Layoutable.HeightProperty, 32.0), new Setter(Layoutable.MinWidthProperty, 76.0),
                    new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center), new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Center),
                    new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(5)),
                },
            };
        yield return Face(x => x.OfType<Button>().Class("bar").Class(":pointerover"), Hover, Ink);
        yield return Face(x => x.OfType<Button>().Class("quiet"), Frame, Ink);
        yield return Face(x => x.OfType<Button>().Class("quiet").Class(":pointerover"), Selected, Ink);
        yield return Face(x => x.OfType<Button>().Class("primary"), Focus, Card);
        yield return Face(x => x.OfType<Button>().Class("primary").Class(":pointerover"), FocusHover, Card);
        yield return Face(x => x.OfType<Button>().Class("primary").Class(":disabled"), Frame, Quiet);
        yield return Face(x => x.OfType<Button>().Class("danger"), Danger, Card);
        yield return Face(x => x.OfType<Button>().Class("danger").Class(":pointerover"), Production, Card);
        yield return Face(x => x.OfType<ListBoxItem>().Class(":pointerover"), Hover, Ink);
        // Else the theme greys a row that is pressed, or was when a drag took the pointer from it.
        yield return Face(x => x.OfType<ListBoxItem>().Class(":pressed"), Hover, Ink);
        yield return Face(x => x.OfType<ListBoxItem>().Class(":selected"), Selected, Ink);
        // A chosen row has one colour, whatever else is true of it.
        foreach (var also in new[] { ":pointerover", ":pressed", ":focus" })
            yield return Face(x => x.OfType<ListBoxItem>().Class(":selected").Class(also), Selected, Ink);
        yield return new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(TemplatedControl.PaddingProperty, new Thickness(0)), new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(5)), new Setter(Layoutable.MinHeightProperty, 0.0) },
        };
    }

    private static Style Face(Func<Selector?, Selector> control, IBrush back, IBrush front) => new(x => control(x).Template().OfType<ContentPresenter>())
    {
        Setters = { new Setter(ContentPresenter.BackgroundProperty, back), new Setter(ContentPresenter.ForegroundProperty, front), new Setter(ContentPresenter.BorderBrushProperty, Brushes.Transparent) },
    };
}
