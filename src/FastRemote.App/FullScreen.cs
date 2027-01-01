using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>
/// Full screen for the tab in front. The window and the connection stay as they are: only the frame around the picture
/// goes away, and the remote desktop follows the new size as it does when the window is resized.
/// </summary>
internal sealed partial class MainWindow
{
    private readonly FrameBar _bar;
    private WindowState _before;
    // While this program changes the window itself.
    private bool _changing;
    private ScreenArea _home;
    // Where the window was before it was spread over all monitors.
    private (ScreenArea Place, Size Size)? _place;
    private int _leastMonitors = 2;
    private bool _isMonitorsChanged;
    private readonly Button _enterAll = Look.Button("所有螢幕全螢幕", () => { }, "quiet");

    public FullScreenMode FullScreen { get; private set; }

#if FASTREMOTE_CHECKS
    /// <summary>For the Windows checks: the bar of full screen.</summary>
    public Control FullScreenBar => _bar;
#endif

    /// <summary>What F11 and the button do, in the window that the person is at.</summary>
    public void ToggleFullScreen()
    {
        if (Front is TabWindow apart) apart.ToggleFullScreen();
        else Show(FullScreenRule.Toggle(FullScreen));
    }

    /// <summary>One large remote desktop over all monitors.</summary>
    public void SpreadOverAll() => Show(FullScreenMode.AllMonitors);

#if FASTREMOTE_CHECKS
    /// <summary>For the Windows checks: the same on a computer with one monitor.</summary>
    public void SpreadForChecks()
    {
        _leastMonitors = 1;
        Show(FullScreenMode.AllMonitors);
        _leastMonitors = 2;
    }
#endif

    private static ScreenArea Area(Avalonia.Platform.Screen screen) => new(screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height, screen.Scaling);

    private List<ScreenArea> Monitors() => [.. Screens.All.OrderByDescending(s => s.IsPrimary).Select(Area)];

    private Span Spread(ScreenArea home) => FullScreenRule.Spread(Monitors(), home, _leastMonitors);

    private ScreenArea Home() => (Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen ? Area(screen) : default;

    private void Show(FullScreenMode asked)
    {
        var mode = FullScreenRule.Wanted(asked, _shown is not null);
        if (mode == FullScreen) return;
        // While spread, the window is on no one monitor.
        var home = FullScreen == FullScreenMode.AllMonitors ? _home : Home();
        if (mode == FullScreenMode.AllMonitors && Spread(home).Refusal != SpanRefusal.None) return;
        if (FullScreen == FullScreenMode.Off) _before = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        _changing = true;
        try
        {
            if (FullScreen == FullScreenMode.AllMonitors) Gather();
            FullScreen = mode;
            if (mode == FullScreenMode.AllMonitors)
            {
                _home = home;
                // First the plain window, so that its own place is the one that is kept.
                WindowState = WindowState.Normal;
                _place = (new ScreenArea(Position.X, Position.Y, (int)(ClientSize.Width * DesktopScaling), (int)(ClientSize.Height * DesktopScaling)), ClientSize);
                (WindowDecorations, CanResize) = (WindowDecorations.None, false);
                Cover();
            }
            else WindowState = mode == FullScreenMode.Off ? _before : WindowState.FullScreen;
            ShowFrame();
        }
        finally { _changing = false; }
    }

    // DesktopScaling and not RenderScaling: it is the measure of the places that Windows and macOS name for monitors.
    /// <summary>A place in the middle of the monitor that the window was on, this far down.</summary>
    public PixelPoint OverHome(double width, int down) =>
        new(_home.Left + Math.Max(0, (int)(_home.Width - width * DesktopScaling) / 2), _home.Top + (int)(down * DesktopScaling));

    private void Cover()
    {
        // Applied when the window is there again.
        if (WindowState == WindowState.Minimized)
        {
            _isMonitorsChanged = true;
            return;
        }
        var span = Spread(_home);
        if (FullScreen != FullScreenMode.AllMonitors || span.Refusal != SpanRefusal.None) return;
        Position = new PixelPoint(span.Area.Left, span.Area.Top);
        (Width, Height) = (span.Area.Width / DesktopScaling, span.Area.Height / DesktopScaling);
        DockPanel.SetDock(_bar, span.IsBarAtBottom ? Dock.Bottom : Dock.Top);
        (_bar.Width, _bar.HorizontalAlignment, _bar.Margin) = (span.Bar.Width / DesktopScaling, HorizontalAlignment.Left, new Thickness(span.Bar.Left / DesktopScaling, 0, 0, 0));
    }

    /// <summary>Back from all monitors into a window of its own size, at a place that can be reached.</summary>
    private void Gather()
    {
        (WindowDecorations, CanResize) = (WindowDecorations.Full, true);
        DockPanel.SetDock(_bar, Dock.Top);
        (_bar.Width, _bar.HorizontalAlignment, _bar.Margin) = (double.NaN, HorizontalAlignment.Stretch, default);
        WindowState = WindowState.Normal;
        if (_place is not { } was) return;
        (Width, Height) = (was.Size.Width, was.Size.Height);
        // Now, before the window is moved: until then the system reports the size from before, which would replace this one.
        UpdateLayout();
        var (left, top) = FullScreenRule.Reachable(was.Place, Monitors());
        Position = new PixelPoint(left, top);
        _place = null;
    }

    public void FrameStateChanged(Window frame) => UpdateHotKeys();

    private void WatchFullScreen()
    {
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) FrameStateChanged(this);
            if (e.Property != WindowStateProperty || _changing
                || !FullScreenRule.IsLeftBySystem(FullScreen, WindowState == WindowState.FullScreen, WindowState == WindowState.Minimized, WindowState == WindowState.Normal)) return;
            _changing = true;
            try
            {
                var state = WindowState;
                if (FullScreen == FullScreenMode.AllMonitors)
                {
                    Gather();
                    WindowState = state;
                }
                FullScreen = FullScreenMode.Off;
                ShowFrame();
            }
            finally { _changing = false; }
        };
        _enterAll.Click += (_, _) => SpreadOverAll();
        // Another scaling can come with the place over all monitors.
        ScalingChanged += (_, _) => Dispatcher.UIThread.Post(Cover);
        Opened += (_, _) => Screens.Changed += (_, _) => Dispatcher.UIThread.Post(MonitorsChanged);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState != WindowState.Minimized && _isMonitorsChanged) Dispatcher.UIThread.Post(MonitorsChanged);
        };
    }

    /// <summary>A minimised window is left as it is: it must not come up by itself.</summary>
    private void MonitorsChanged()
    {
        _isMonitorsChanged = WindowState == WindowState.Minimized;
        if (_isMonitorsChanged) return;
        // Also where the search opens over: it must not stay on a monitor that is gone.
        _home = FullScreenRule.HomeOf(Monitors(), _home);
        var mode = FullScreenRule.AfterChange(FullScreen, Spread(_home).Refusal);
        if (mode != FullScreen) Show(mode);
        else Cover();
        ShowTabs();
    }

    /// <summary>The menu entry, only with two or more monitors. Where it cannot be done it says why.</summary>
    private MenuItem? AllMonitorsItem(Tab tab)
    {
        var refusal = Spread(Home()).Refusal;
        if (refusal == SpanRefusal.OneMonitor) return null;
        var item = new MenuItem { Header = $"全螢幕（所有螢幕）：{Why(refusal)}", IsEnabled = refusal == SpanRefusal.None && !IsApart(tab) };
        item.Click += (_, _) =>
        {
            Select(tab);
            SpreadOverAll();
        };
        return item;
    }

    private static string Why(SpanRefusal refusal) => refusal switch
    {
        SpanRefusal.TooLarge => $"螢幕合起來超過遠端桌面上限 {DesktopSize.Largest} 像素",
        SpanRefusal.BarInTheMiddle => "請先把視窗移到最上或最下方的螢幕",
        _ => "遠端電腦會看到一個大螢幕",
    };

    private void ShowAllButton()
    {
        var refusal = FullScreen == FullScreenMode.AllMonitors ? SpanRefusal.None : Spread(Home()).Refusal;
        _enterAll.IsVisible = _shown is not null && refusal != SpanRefusal.OneMonitor;
        _enterAll.IsEnabled = refusal == SpanRefusal.None;
        ToolTip.SetTip(_enterAll, Why(refusal));
    }

    private void ShowFrame()
    {
        var parts = FullScreenRule.Parts(FullScreen);
        _sidebar.IsVisible = parts.Sidebar;
        _grid.ColumnDefinitions[0].Width = new GridLength(parts.Sidebar ? SidebarWidth : 0);
        if (parts.Tabs && !_top.IsVisible) ShowChosenHead();
        _top.IsVisible = parts.Tabs;
        _foot.IsVisible = parts.Status;
        _bar.IsVisible = parts.Bar;
        ShowPanes();
        UpdateHotKeys();
        ShowBar();
    }

    // A button can be released after another window was activated. Never open over a different
    // tab, a Windows prompt or an answer already being typed.
    internal void SearchFromFrame(Window frame)
    {
        if (_closing || !FullScreenRule.CanSearch(IsFull(frame), frame == Front && frame.IsActive,
            IsAsking || OperatingSystem.IsWindows() && Keyboard.HasPrompt(), _search.IsOpen)) return;
        Find();
    }

    private FrameBar MakeBar() => new("F11 或 Ctrl+Alt+Break 離開", FrameBar.Action("搜尋", () => SearchFromFrame(this)),
        FrameBar.Action("離開全螢幕", ToggleFullScreen),
        // The tab that the bar names when it is pressed.
        FrameBar.Action("關閉分頁", () => { if (_shown is { } tab) Close(tab); })) { IsVisible = false };

    private void ShowBar()
    {
        if (!_bar.IsVisible || _shown is not { } tab) return;
        _bar.Hint(FullScreenRule.Hint(_isHotKeyRefused, "F11 或 Ctrl+Alt+Break 離開"));
        _bar.Show(tab, PlaceOf(tab));
    }
}
