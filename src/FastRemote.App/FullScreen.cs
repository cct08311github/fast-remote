using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>
/// Full screen for the tab in front. The window and the connection stay as they are: only the frame around the picture
/// goes away, and the remote desktop follows the new size as it does when the window is resized.
/// </summary>
internal sealed partial class MainWindow
{
    private readonly Border _bar = new() { Height = FullScreenRule.BarHeight, Background = Look.Panel, IsVisible = false, Padding = new Thickness(10, 0) };
    private WindowState _before;

    public FullScreenMode FullScreen { get; private set; }

    /// <summary>Only for the main window: a window with one tab can be maximized.</summary>
    public void ToggleFullScreen()
    {
        if (Front == this) Show(FullScreenRule.Toggle(FullScreen));
    }

    private void Show(FullScreenMode asked)
    {
        var mode = FullScreenRule.Wanted(asked, _shown is not null);
        if (mode == FullScreen) return;
        if (FullScreen == FullScreenMode.Off) _before = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        FullScreen = mode;
        ShowFrame();
        WindowState = mode == FullScreenMode.Off ? _before : WindowState.FullScreen;
    }

    private void WatchFullScreen() => PropertyChanged += (_, e) =>
    {
        if (e.Property != WindowStateProperty || !FullScreenRule.IsLeftBySystem(FullScreen, WindowState == WindowState.FullScreen, WindowState == WindowState.Minimized)) return;
        FullScreen = FullScreenMode.Off;
        ShowFrame();
    };

    private void ShowFrame()
    {
        var parts = FullScreenRule.Parts(FullScreen);
        _sidebar.IsVisible = parts.Sidebar;
        _grid.ColumnDefinitions[0].Width = new GridLength(parts.Sidebar ? SidebarWidth : 0);
        _top.IsVisible = parts.Tabs;
        _foot.IsVisible = parts.Status;
        _bar.IsVisible = parts.Bar;
        ShowBar();
    }

    private void ShowBar()
    {
        if (!_bar.IsVisible || _shown is not { } tab) return;
        var place = Book.Now.PlaceOf(tab.Host);
        var name = Look.Row(8, Look.Square(place), Look.Text(tab.Host.Name, weight: FontWeight.SemiBold));
        if (place != Place.None) name.Children.Add(Look.Text(Look.Name(place), Look.Of(place), 12, FontWeight.SemiBold));
        if (tab.Detail.Length > 0) name.Children.Add(Look.Text(tab.Detail, Look.Quiet, 12));
        if (tab.Sharing.Length > 0) name.Children.Add(Look.Text(tab.Sharing, Look.Quiet, 12));
        var buttons = Look.Row(8, Look.Text("F11 或 Ctrl+Alt+Break 離開", Look.Quiet, 12), BarButton("離開全螢幕", ToggleFullScreen), BarButton("關閉分頁", () => Close(tab)));
        DockPanel.SetDock(buttons, Dock.Right);
        name.VerticalAlignment = buttons.VerticalAlignment = VerticalAlignment.Center;
        _bar.BorderBrush = place == Place.None ? Look.Line : Look.Of(place);
        _bar.BorderThickness = new Thickness(0, 0, 0, 3);
        _bar.Child = new DockPanel { Children = { buttons, name } };

        static Button BarButton(string text, Action click)
        {
            var button = Look.Button(text, click, "quiet");
            (button.Height, button.Focusable) = (24, false);
            return button;
        }
    }
}
