using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>A window of its own for one tab. Closing it puts the tab back into the main window; the connection stays.</summary>
internal sealed class TabWindow : Window
{
    private readonly Border _bar = new() { Height = FullScreenRule.BarHeight, Background = Look.Panel, Padding = new Thickness(10, 0) };
    private readonly MainWindow _main;
    private bool _isDone;

    public TabWindow(MainWindow main, Tab tab)
    {
        (_main, Tab) = (main, tab);
        (Width, Height, MinWidth, MinHeight, Background, Icon) = (1024, 700, 480, 320, Look.Frame, main.Icon);
        DockPanel.SetDock(_bar, Dock.Top);
        Content = new DockPanel { Children = { _bar, Pictures } };
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) ShowBar(_place); };
        Closing += (_, e) =>
        {
            // With the whole program it simply goes.
            if (_isDone || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) return;
            e.Cancel = true;
            // After the close that was asked for is over.
            Dispatcher.UIThread.Post(() => _main.Return(Tab));
        };
    }

    public Tab Tab { get; }
    public Panel Pictures { get; } = new() { Background = Look.Panel };

    private Place _place;
    private WindowState _before;

    /// <summary>Full screen on the monitor that this window is on. Its bar stays.</summary>
    public void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen) WindowState = _before;
        else
        {
            _before = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            WindowState = WindowState.FullScreen;
        }
    }

    public void Done()
    {
        _isDone = true;
        Close();
    }

    public void ShowBar(Place place)
    {
        _place = place;
        Title = $"{Tab.Host.Name} - FastRemote";
        var name = Look.Row(8, Look.Square(place), Look.Text(Tab.Host.Name, weight: FontWeight.SemiBold));
        if (place != Place.None) name.Children.Add(Look.Text(Look.Name(place), Look.Of(place), 12, FontWeight.SemiBold));
        if (Tab.Detail.Length > 0) name.Children.Add(Look.Text(Tab.Detail, Look.Quiet, 12));
        if (Tab.Sharing.Length > 0) name.Children.Add(Look.Text(Tab.Sharing, Look.Quiet, 12));
        var back = Look.Button("收回主視窗", () => _main.Return(Tab), "quiet");
        (back.Height, back.Focusable) = (24, false);
        var full = Look.Button(WindowState == WindowState.FullScreen ? "離開全螢幕" : "全螢幕", ToggleFullScreen, "quiet");
        (full.Height, full.Focusable) = (24, false);
        var right = Look.Row(8, Look.Text("F11 全螢幕、Ctrl+Shift+K 搜尋、Ctrl+Tab 切換", Look.Quiet, 12), full, back);
        // The menu of the tab strip is in the main window, and a press there puts another tab in front.
        if (OperatingSystem.IsWindows() && Tab is RdpTab { State: TabState.Connected } remote)
        {
            var send = Look.Button("送出 Ctrl+Alt+Del", () => { if (OperatingSystem.IsWindows()) remote.SendCtrlAltDel(); }, "quiet");
            (send.Height, send.Focusable) = (24, false);
            right.Children.Insert(1, send);
        }
        DockPanel.SetDock(right, Dock.Right);
        name.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Center;
        _bar.BorderBrush = place == Place.None ? Look.Line : Look.Of(place);
        _bar.BorderThickness = new Thickness(0, 0, 0, 3);
        _bar.Child = new DockPanel { Children = { right, name } };
    }
}

/// <summary>
/// Tabs in windows of their own. The content of a tab is moved, with the window of its connection inside, so nothing is
/// connected again. <see cref="Current"/> is the tab of the window that was used last, and <see cref="Front"/> that window.
/// Everything that asks for "the window" of the program asks for one of the two.
/// </summary>
internal sealed partial class MainWindow
{
    private readonly Dictionary<Tab, TabWindow> _apart = [];
    // The tab in the main window itself.
    private Tab? _shown;
    private bool _selecting;

    /// <summary>A window of the program asks something, or a card for a password is in the tab in front.</summary>
    public bool IsAsking => HasOtherWindow || OperatingSystem.IsWindows() && Current is RdpTab { Asking: not null };

    public Window Front => Current is { } tab && _apart.TryGetValue(tab, out var window) ? window : this;
    public bool FrontIsActive => Front.IsActive;
    public IEnumerable<Window> Frames => [this, .. _apart.Values];
    public bool IsApart(Tab tab) => _apart.ContainsKey(tab);

    /// <summary>Whether this is one of the windows of the program that a connection can be inside of.</summary>
    public bool IsFrame(nint handle)
    {
        if (handle == 0) return false;
        if (TryGetPlatformHandle()?.Handle == handle) return true;
        foreach (var window in _apart.Values)
            if (window.TryGetPlatformHandle()?.Handle == handle) return true;
        return false;
    }

    /// <summary>Moves a tab into a window of its own.</summary>
    public void Detach(Tab tab)
    {
        if (!_tabs.Contains(tab) || _apart.ContainsKey(tab)) return;
        var window = new TabWindow(this, tab);
        Wire(window);
        // Nothing is chosen by the activation of a window that has nothing in it yet.
        _selecting = true;
        try
        {
            // Shown first, so that the content goes from one window to the other in one step and nothing in it is made anew.
            window.Show();
            // No connection has the keyboard while its window is moved.
            KeepToFrame();
            TakeKeyboardBack();
            _contents.Children.Remove(tab.Content);
            tab.Content.IsVisible = true;
            window.Pictures.Children.Add(tab.Content);
            _apart[tab] = window;
            if (_shown == tab) ShowInMain(_tabs.FirstOrDefault(t => !_apart.ContainsKey(t)));
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            // The tab stays in the main window, with its connection.
            _apart.Remove(tab);
            window.Pictures.Children.Remove(tab.Content);
            if (!_contents.Children.Contains(tab.Content)) _contents.Children.Add(tab.Content);
            window.Done();
            _ = Ask.Tell(this, "無法移到獨立視窗", $"分頁留在主視窗。錯誤類型：{problem.GetType().Name}");
        }
        finally { _selecting = false; }
        Select(tab);
    }

    /// <summary>Puts a tab back into the main window.</summary>
    public void Return(Tab tab)
    {
        if (!_apart.TryGetValue(tab, out var window)) return;
        KeepToFrame();
        TakeKeyboardBack();
        // It can belong to the window that goes.
        if (_search.IsVisible) _search.Hide();
        window.Pictures.Children.Remove(tab.Content);
        _contents.Children.Add(tab.Content);
        _apart.Remove(tab);
        Select(tab);
        window.Done();
        // The person asked for it here.
        Activate();
    }

    private void ShowInMain(Tab? tab)
    {
        _shown = tab;
        foreach (var other in _tabs)
            if (!_apart.ContainsKey(other)) other.Content.IsVisible = other == tab;
    }

    private Tab? ItsTab(Window frame) => frame is TabWindow apart ? apart.Tab : _shown;

    /// <summary>
    /// The window that was activated or pressed has the tab in front, unless something is asked. The keyboard is held with
    /// that: what was seen is no choice of a connection.
    /// </summary>
    private FrameActivation Came(Window frame)
    {
        var its = ItsTab(frame);
        var activation = FrameRule.OnActivation(!_selecting && its != Current, IsAsking);
        if (activation == FrameActivation.AsBefore) return activation;
        if (OperatingSystem.IsWindows()) Keyboard.Hold();
        if (activation == FrameActivation.Refused)
        {
            // The window is in front and takes no keys until the question is answered.
            Focus(frame);
            return activation;
        }
        Current = its;
        _justOpened = null;
        KeepToFrame();
        TakeKeyboardBack();
        AllowKeyboard();
        ShowTabs();
        return activation;
    }

    // What is typed goes to that window itself, not to a terminal in it.
    private static void Focus(Window window)
    {
        window.Focusable = true;
        window.Focus();
        window.Focusable = false;
    }

    /// <summary>What every window with tabs does with keys, presses and activations.</summary>
    private void Wire(Window frame)
    {
        frame.AddHandler(KeyDownEvent, Keys, RoutingStrategies.Tunnel);
        frame.AddHandler(KeyDownEvent, (_, _) => _justOpened = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        frame.Deactivated += (_, _) =>
        {
            _justOpened = null;
            if (OperatingSystem.IsWindows()) Keyboard.Note("a window with tabs was deactivated");
        };
        // A click on the frame takes the keyboard away from the remote screen, which is a window of another process.
        frame.AddHandler(PointerPressedEvent, (_, _) =>
        {
            _frameClicked = true;
            _justOpened = null;
            Came(frame);
            TakeKeyboardBack();
        }, RoutingStrategies.Tunnel);
        frame.Activated += (_, _) => Activation(frame);
    }

    private void Activation(Window frame)
    {
        _frameClicked = false;
        var activation = Came(frame);
        if (OperatingSystem.IsWindows())
        {
            Keyboard.Note($"a window with tabs was activated: {activation}");
            // At once, not later: a terminal in this window has the keys as soon as the window is active.
            if (_search.IsOpen)
            {
                KeepToFrame();
                // Not for a click in this window, which closes the search or is a press on the picture: the looks see
                // to it, and give the search the keyboard back if it was neither.
                if (!Keyboard.IsPointerOn(frame)) _search.Activate();
            }
            else if (Keyboard.IsHeld && activation != FrameActivation.Refused) KeepToFrame();
        }
        if (activation != FrameActivation.AsBefore) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_frameClicked || !FrontIsActive || Front != frame || _search.IsVisible || Current is not { State: TabState.Connected } tab) return;
            if (OperatingSystem.IsWindows())
            {
                if (!Keyboard.MayTakeOnActivation())
                {
                    if (Keyboard.IsHeld) KeepToFrame();
                    return;
                }
                Keyboard.Note("TakeKeyboard, called for the activation of a window with tabs");
            }
            tab.TakeKeyboard();
        }, DispatcherPriority.Background);
    }
}
