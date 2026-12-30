using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>Finds a host by typing. It is a window of its own, because a remote desktop covers everything inside the main window.</summary>
internal sealed class SearchWindow : Window
{
    private readonly MainWindow _main;
    private readonly TextBox _text = new() { FontSize = 19, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(20, 14), PlaceholderText = "名稱、位址、群組或備註", MaxLength = 100 };
    private readonly ListBox _list = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6), MaxHeight = 356 };
    private readonly TextBlock _nothing = Look.Text("", Look.Quiet);
    // At the foot: the keys, or in their place, with the same height, that a prompt waits under this window.
    private readonly Control _keys = Look.Row(22, Look.Text("Enter 切換或連線", Look.Quiet, 12), Look.Text("↑ ↓ 選擇", Look.Quiet, 12), Look.Text("Esc 關閉", Look.Quiet, 12));
    private readonly Control _waits = Look.Row(22, Look.Text("Windows 有一個提示在等你回答，按 Esc 關閉搜尋", Look.Quiet, 12));

    public SearchWindow(MainWindow main)
    {
        _main = main;
        (Title, Width, SizeToContent, CanResize, ShowInTaskbar, WindowDecorations, WindowStartupLocation) = ("搜尋主機", 660, SizeToContent.Height, false, false, WindowDecorations.None, WindowStartupLocation.Manual);
        _nothing.Margin = new Thickness(20, 14);
        _list.ItemTemplate = new FuncDataTemplate<Host>((host, _) => host is null ? null : Show(host));
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        var foot = new Border { BorderBrush = Look.Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(20, 9), Child = new Panel { Children = { _keys, _waits } } };
        _waits.IsVisible = false;
        var head = new Border { BorderBrush = Look.Line, BorderThickness = new Thickness(0, 0, 0, 1), Child = _text };
        Content = new Border { Background = Look.Card, BorderBrush = Look.Focus, BorderThickness = new Thickness(1), Child = new StackPanel { Children = { head, _list, _nothing, foot } } };

        // The whole window is one box, so the text needs no frame of its own.
        _text.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        _text.Resources["TextControlBackgroundFocused"] = _text.Resources["TextControlBackgroundPointerOver"] = Brushes.Transparent;
        _text.TextChanged += (_, _) => Find();
        AddHandler(KeyDownEvent, Keys, RoutingStrategies.Tunnel);
        _list.Tapped += (_, _) => Go();
        // On Windows, not being active is no reason to close: a prompt can come up at any moment, and what is typed must not
        // go on to a connection. It closes only for a reason that is certain.
        Deactivated += (_, _) =>
        {
            if (OperatingSystem.IsWindows()) Keyboard.SearchLeft();
            // Elsewhere a moment later, when it is known whether it is active again.
            else Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!IsActive) Hide(); });
        };
        Activated += (_, _) => { if (OperatingSystem.IsWindows()) Keyboard.Note("the search was activated"); };
        Closing += (_, e) => { if (e.CloseReason is not (WindowCloseReason.OwnerWindowClosing or WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)) { e.Cancel = true; Hide(); } };
    }

    // From the start of hiding. Windows activates the main window inside of it, while this one still says it is visible.
    private bool _isGoing;

    /// <summary>Whether the search is there to be typed into.</summary>
    public bool IsOpen => IsVisible && !_isGoing;

    public override void Hide()
    {
        _isGoing = true;
        base.Hide();
    }

    /// <summary>Whether the foot says that a prompt of Windows waits, because this window still covers a part of it.</summary>
    public bool SaysPrompt
    {
        get => _waits.IsVisible;
        set => (_waits.IsVisible, _keys.IsVisible) = (value, !value);
    }

    /// <summary>How often it moved off a prompt since it was opened.</summary>
    public int Moved { get; set; }

#if FASTREMOTE_CHECKS
    /// <summary>For the self-test.</summary>
    public string Typed => _text.Text ?? "";
#endif

    public void Open(string start)
    {
        if (!IsOpen) Moved = 0;
        // Over the window that the person is at.
        var front = _main.Front;
        // Over all monitors the middle of the window can be where no monitor is.
        var corner = front == _main && _main.FullScreen == FullScreenMode.AllMonitors ? _main.OverHome(Width, 90)
            : front.PointToScreen(new Point(Math.Max(0, (front.Bounds.Width - Width) / 2), 90));
        _text.Text = start;
        _text.CaretIndex = start.Length;
        Find();
        SaysPrompt = false;
        Position = corner;
        // A window keeps the owner that it was shown with.
        if (IsVisible && Owner != front) Hide();
        _isGoing = false;
        if (!IsVisible) Show(front);
        Activate();
        if (OperatingSystem.IsWindows())
        {
            Keyboard.SearchOpened();
            Keyboard.Here(this);
        }
        _main.AllowKeyboard();
        _text.Focus();
    }

    private void Find()
    {
        var clock = Stopwatch.StartNew();
        var found = _main.Book.Search.Find(_text.Text ?? "", 50);
        Trial.Note(Trial.Searches, clock.Elapsed.TotalMilliseconds);
        _list.ItemsSource = found;
        _list.SelectedIndex = found.Count > 0 ? 0 : -1;
        _list.IsVisible = found.Count > 0;
        _nothing.IsVisible = found.Count == 0;
        _nothing.Text = _main.Book.Now.Hosts.Count == 0 ? "還沒有主機。請先在左下角新增或匯入。" : "沒有符合的主機。";
    }

    private Control Show(Host host)
    {
        var now = _main.Book.Now;
        var place = now.PlaceOf(host);
        var grid = new Grid { Height = 40, Margin = new Thickness(12, 0), ColumnSpacing = 12, ColumnDefinitions = new ColumnDefinitions("10,*,190,130,34") };
        var path = Look.Text(now.PathOf(host), place == Place.None ? Look.Quiet : Look.Of(place), 12);
        var address = Look.Text(host.Address, Look.Quiet, 12);
        address.FontFamily = Look.Fixed;
        var name = Look.Text(host.Name, weight: FontWeight.SemiBold);
        if (_main.Tabs.Any(t => t.Host.Id == host.Id && t.State == TabState.Connected)) name.Text += "　已連線";
        Control[] parts = [Look.Square(place), name, path, address, Look.Text(Look.Name(host.Protocol), Look.Quiet, 12)];
        for (var i = 0; i < parts.Length; i++) { Grid.SetColumn(parts[i], i); grid.Children.Add(parts[i]); }
        return grid;
    }

    private void Keys(object? sender, KeyEventArgs e)
    {
        e.Handled = true;
        // Keys that still arrive while it goes away are for nothing, above all not Enter.
        if (!IsOpen) return;
        switch (e.Key)
        {
            case Key.Escape:
                if (OperatingSystem.IsWindows())
                {
                    Keyboard.Note("Hide of the search, called for Escape");
                    Keyboard.Release();
                }
                var frame = Owner as Window;
                Hide();
                // Return to the window that opened this search, including a detached full-screen tab.
                if (frame is { IsVisible: true } && frame == _main.Front && !_main.HasOtherWindow
                    && !(OperatingSystem.IsWindows() && Keyboard.HasPrompt())) frame.Activate();
                break;
            case Key.Enter: Go(); break;
            case Key.Down: Move(1); break;
            case Key.Up: Move(-1); break;
            case Key.PageDown: Move(8); break;
            case Key.PageUp: Move(-8); break;
            default: e.Handled = false; break;
        }
    }

    private void Move(int by)
    {
        if (_list.ItemCount == 0) return;
        _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + by, 0, _list.ItemCount - 1);
        _list.ScrollIntoView(_list.SelectedIndex);
    }

    private void Go()
    {
        if (!IsOpen || _list.SelectedItem is not Host host) return;
        if (OperatingSystem.IsWindows()) Keyboard.Note("Hide of the search, called for a chosen host");
        Hide();
        _main.Activate();
        _main.Open(host);
    }
}
