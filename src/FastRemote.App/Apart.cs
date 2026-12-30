using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>Where a bar is on the screen, whether its window covers the whole of it, and the handle of that window, or 0.</summary>
internal readonly record struct BarPlace(PlaceBox Box, bool IsFullScreen, nint Frame);

/// <summary>A window of its own for one tab. Closing it puts the tab back into the main window; the connection stays.</summary>
internal sealed class TabWindow : Window
{
    private readonly FrameBar _bar;
    private readonly Button _full, _send, _search;
    private readonly MainWindow _main;
    private bool _isDone;

    public TabWindow(MainWindow main, Tab tab)
    {
        (_main, Tab) = (main, tab);
        (Width, Height, MinWidth, MinHeight, Background, Icon) = (1024, 700, 480, 320, Look.Frame, main.Icon);
        _full = FrameBar.Action("全螢幕", ToggleFullScreen);
        _send = FrameBar.Action("送出 Ctrl+Alt+Del", () => { if (OperatingSystem.IsWindows() && Tab is RdpTab remote) remote.SendCtrlAltDel(); });
        _search = FrameBar.Action("搜尋", () => main.SearchFromFrame(this));
        _search.IsVisible = false;
        _bar = new FrameBar(Usual, _send, _search, _full, FrameBar.Action("收回主視窗", () => _main.Return(Tab)));
        DockPanel.SetDock(_bar, Dock.Top);
        Content = new DockPanel { Children = { _bar, Pictures } };
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty) return;
            ShowFull();
            _main.FrameStateChanged(this);
        };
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
    public Control Bar => _bar;
    public Panel Pictures { get; } = new() { Background = Look.Panel };

    private const string Usual = "F11 全螢幕、Ctrl+Shift+K 搜尋、Ctrl+Tab 切換";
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
        var title = $"{Tab.Host.Name} - FastRemote";
        if (Title != title) Title = title;
        _bar.Show(Tab, place);
        ShowFull();
        // The menu of the tab strip is in the main window, and a press there puts another tab in front.
        _send.IsVisible = OperatingSystem.IsWindows() && Tab is RdpTab { State: TabState.Connected };
    }

    /// <summary>What the bar says about full screen: the button, and the hint when its key could not be had.</summary>
    public void ShowFull()
    {
        var isFull = WindowState == WindowState.FullScreen;
        _search.IsVisible = isFull;
        var text = isFull ? "離開全螢幕" : "全螢幕";
        if (_full.Content as string != text) _full.Content = text;
        _bar.Hint(FullScreenRule.Hint(isFull && _main.IsHotKeyRefused, Usual));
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
    // The tab in front in the main window itself.
    private Tab? _shown => _panes.InFront;
    private bool _selecting;
    // What each window was before it was minimised.
    private readonly Dictionary<Window, WindowState> _unminimised = [];

    /// <summary>A window of the program asks something, or a card for a password is in the tab in front.</summary>
    public bool IsAsking => HasOtherWindow || OperatingSystem.IsWindows() && Current is RdpTab { Asking: not null };

    public Window Front => Current is { } tab && _apart.TryGetValue(tab, out var window) ? window : this;
    public bool FrontIsActive => Front.IsActive;
    public IEnumerable<Window> Frames => [this, .. _apart.Values];
    /// <summary>
    /// The places on the screen now that tell the person which host they are at, in pixels of the desktop: the bars over
    /// pictures, and out of full screen the strip of the tabs and the status line, whichever tab is in front. One that cannot
    /// be read does not keep the others from being read, and <c>IsAll</c> then says that some are missing.
    /// </summary>
    public (IReadOnlyList<BarPlace> Read, bool IsAll) ReadBars()
    {
        List<BarPlace> read = [];
        var isAll = true;
        Add(this, () => _bar);
        foreach (var window in _apart.Values) Add(window, () => window.Bar);
        // In full screen neither of the two is shown. Only the part of the strip that shows.
        Add(this, () => _headsView);
        Add(this, () => _foot);
        return (read, isAll);

        void Add(Window window, Func<Control?> bar)
        {
            try
            {
                if (bar() is not { } its || BoxOf(window, its) is not { } box) return;
                var isFull = window.WindowState == WindowState.FullScreen || window == this && FullScreen != FullScreenMode.Off;
                read.Add(new(box, isFull, window.TryGetPlatformHandle()?.Handle ?? 0));
            }
            catch (Exception problem) when (problem is not OutOfMemoryException)
            {
                isAll = false;
                if (OperatingSystem.IsWindows()) Keyboard.Note($"the places of the bars are not known: {problem.GetType().Name}");
            }
        }
    }

    private static PlaceBox? BoxOf(Window window, Control bar)
    {
        if (window.WindowState == WindowState.Minimized || !window.IsVisible || !bar.IsEffectivelyVisible || bar.Bounds.Width <= 0 || bar.Bounds.Height <= 0) return null;
        var from = bar.PointToScreen(default);
        var to = bar.PointToScreen(new Point(bar.Bounds.Width, bar.Bounds.Height));
        return new(from.X, from.Y, to.X, to.Y);
    }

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
        if (_closing || !_tabs.Contains(tab) || _apart.ContainsKey(tab)) return;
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
            _contents.Remove(tab.Content);
            tab.Content.IsVisible = true;
            window.Pictures.Children.Add(tab.Content);
            _apart[tab] = window;
            _panes.Remove(tab, _tabs.FirstOrDefault(t => !_apart.ContainsKey(t)));
            ShowPanes();
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            // The tab stays in the main window, with its connection.
            _apart.Remove(tab);
            window.Pictures.Children.Remove(tab.Content);
            if (!_contents.Has(tab.Content)) _contents.Add(tab.Content);
            _panes.Add(tab);
            window.Done();
            _ = Ask.Tell(this, "無法移到獨立視窗", $"分頁留在主視窗。錯誤類型：{problem.GetType().Name}");
        }
        finally { _selecting = false; }
        Select(tab);
    }

    /// <summary>Puts a tab back into the main window.</summary>
    public void Return(Tab tab)
    {
        if (_closing || !_apart.TryGetValue(tab, out var window) || IsKeptByQuestion(tab)) return;
        // Nor while the main window asks something, which the tab would come in under.
        if (Question(this) is { } asked)
        {
            ShowQuestion(asked);
            return;
        }
        KeepToFrame();
        TakeKeyboardBack();
        // It can belong to the window that goes.
        if (_search.IsVisible) _search.Hide();
        // Nothing is chosen by the activations that the moving causes.
        _selecting = true;
        try
        {
            window.Pictures.Children.Remove(tab.Content);
            tab.Content.IsVisible = false;
            _contents.Add(tab.Content);
            _apart.Remove(tab);
            _panes.Add(tab);
            window.Done();
            // The person asked for it here.
            if (WindowState == WindowState.Minimized) WindowState = _unminimised.GetValueOrDefault(this, WindowState.Normal);
            Activate();
        }
        finally { _selecting = false; }
        Select(tab);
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
            // Also the focus of Windows, which a place inside the window can have.
            if (OperatingSystem.IsWindows()) Keyboard.Here(frame);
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

    private Window? Question(Window frame) => frame.OwnedWindows.FirstOrDefault(IsQuestion);

    private void ShowQuestion() => ShowQuestion(Frames.Select(Question).FirstOrDefault(w => w is not null));

    private void ShowQuestion(Window? question)
    {
        var frame = question?.Owner as Window ?? Front;
        if (frame.WindowState == WindowState.Minimized) frame.WindowState = _unminimised.GetValueOrDefault(frame, WindowState.Normal);
        (question ?? frame).Activate();
    }

    /// <summary>A window of one tab that asks something stays until that is answered: the question would go with it.</summary>
    private bool IsKeptByQuestion(Tab tab)
    {
        if (!_apart.TryGetValue(tab, out var window) || Question(window) is not { } question) return false;
        ShowQuestion(question);
        return true;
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
        frame.AddHandler(PointerPressedEvent, (_, e) =>
        {
            _frameClicked = true;
            _justOpened = null;
            var activation = Came(frame);
            TakeKeyboardBack();
            // A press that is refused shows what is asked. Not one on a button, which has its own to do.
            if (activation == FrameActivation.Refused && (e.Source as Visual)?.FindAncestorOfType<Button>(true) is null)
                Dispatcher.UIThread.Post(ShowQuestion);
        }, RoutingStrategies.Tunnel);
        frame.Activated += (_, _) => Activation(frame);
        WireKeys(frame);
        frame.PropertyChanged += (_, e) =>
        {
            if (e.Property != Window.WindowStateProperty) return;
            if (frame.WindowState != WindowState.Minimized) _unminimised[frame] = frame.WindowState;
            // A search over a window that is gone from the screen is seen by nobody and must not stay open.
            else if (_search.IsVisible && _search.Owner == frame) _search.Hide();
        };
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
            // A question that has just gone closed the pictures to input.
            AllowKeyboard();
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
