using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Fast.Log;
using FastRemote.Core;

namespace FastRemote.App;

internal sealed partial class MainWindow : Window
{
    private readonly StackPanel _heads = new() { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly PanesPanel _contents = new();
    // Which tab of the main window is in which place of the split.
    private readonly Panes<Tab> _panes = new();
    private readonly Button _split;
    private readonly StackPanel _status = new() { Orientation = Orientation.Horizontal, Spacing = 18 };
    private readonly TextBlock _sharing = Look.Text("", Look.Quiet, 12);
    private readonly Border _banner = new() { Background = Look.DangerPaper, Padding = new Thickness(14, 8), IsVisible = false };
    private readonly Control _empty;
    private readonly Sidebar _sidebar;
    private const int SidebarWidth = 252;
    private readonly Grid _grid;
    private readonly DockPanel _top;
    private readonly Border _foot;
    private readonly ScrollViewer _headsView;
    private readonly List<(Border Head, Button Close)> _headButtons = [];
    private readonly Button _enter;
    private readonly StackPanel _tools = new() { Orientation = Orientation.Horizontal };
    private readonly SearchWindow _search;
    private readonly List<Tab> _tabs = [];
    private bool _closing, _closed, _askingToClose, _frameClicked, _picking;
    // Runs only while a removed password may still be in an old file.
    private readonly DispatcherTimer _cleaning = new() { Interval = TimeSpan.FromSeconds(30) };
    // The tab that the person has just opened and done nothing since.
    private Tab? _justOpened;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal RdpStandby<RdpProcess.Start> Standby { get; } = null!;

    public MainWindow(HostBook book)
    {
        Book = book;
        (Title, Width, Height, MinWidth, MinHeight, WindowStartupLocation) = ("FastRemote", 1280, 800, 760, 480, WindowStartupLocation.CenterScreen);
        Background = Look.Frame;
        using (var icon = Avalonia.Platform.AssetLoader.Open(new Uri("avares://FastRemote/Assets/fastremote.ico"))) Icon = new WindowIcon(icon);
        _search = new SearchWindow(this);
        // However the search goes away. The keyboard is given on later, when this window says that it is active.
        _search.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (OperatingSystem.IsWindows()) Keyboard.Note($"the search is {(_search.IsVisible ? "shown" : "hidden")}");
            if (_search.IsVisible) return;
            if (OperatingSystem.IsWindows())
            {
                Keyboard.SearchClosed();
                if (Keyboard.IsHeld) KeepToFrame();
            }
            AllowKeyboard();
        };
        _sidebar = new Sidebar(this);
        _empty = Look.Column(6, Look.Text("選一台主機開始", size: 17, weight: FontWeight.SemiBold), Look.Paragraph("按 Ctrl+K 輸入名稱、位址或群組的一部分，再按 Enter。", Look.Quiet));
        (_empty.HorizontalAlignment, _empty.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
        _contents.Add(_empty);
        _contents.Chosen += ChoosePlace;
        _contents.Headed += Select;
        _contents.CloseAsked += CloseFromPlace;
        _contents.Adjusted += GiveKeyboardBack;
        _contents.SizeChanged += (_, _) => { if (IsTooSmall()) Dispatcher.UIThread.Post(GoBackToOne, DispatcherPriority.Background); };

        var heads = _headsView = new ScrollViewer { Content = _heads, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Height = 40 };
        heads.ScrollChanged += (_, _) =>
        {
            foreach (var (head, close) in _headButtons) ShowHeadClose(head, close);
        };
        heads.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width < e.PreviousSize.Width) ShowChosenHead();
        };
        _enter = Look.Button("全螢幕", ToggleFullScreen, "quiet");
        (_enter.Height, _enter.Focusable, _enter.IsVisible, _enter.VerticalAlignment) = (26, false, false, VerticalAlignment.Center);
        ToolTip.SetTip(_enter, "目前分頁全螢幕（F11）");
        _split = MakeSplitButton();
        (_enterAll.Height, _enterAll.Focusable, _enterAll.IsVisible, _enterAll.VerticalAlignment) = (26, false, false, VerticalAlignment.Center);
        var actions = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Children = { _tools, _split, _enter, _enterAll },
        };
        var top = _top = new DockPanel { Margin = new Thickness(8, 0), Children = { actions, heads } };
        DockPanel.SetDock(actions, Dock.Right);
        // Scrolling cannot reveal both ends of a tab wider than the strip.
        // Leave room for a name (up to 170), its markers and the close button.
        void FitActions(object? sender, SizeChangedEventArgs e)
        {
            var dock = top.Bounds.Width - actions.Bounds.Width < 280 ? Dock.Bottom : Dock.Right;
            if (DockPanel.GetDock(actions) == dock) return;
            DockPanel.SetDock(actions, dock);
            ShowChosenHead();
        }
        top.SizeChanged += FitActions;
        actions.SizeChanged += FitActions;
        var foot = _foot = new Border { Background = Look.Panel, BorderBrush = Look.Line, BorderThickness = new Thickness(0, 1, 0, 0), Height = 27, Padding = new Thickness(14, 0), Child = new DockPanel { Children = { _sharing, _status } } };
        DockPanel.SetDock(_sharing, Dock.Right);
        _bar = MakeBar();
        var middle = new DockPanel { Children = { _bar, _banner, _contents } };
        DockPanel.SetDock(_bar, Dock.Top);
        DockPanel.SetDock(_banner, Dock.Top);
        Place(top, 0, 1);
        Place(_sidebar, 0, 0, rows: 2);
        Place(middle, 1, 1);
        Place(foot, 2, 0, columns: 2);
        Content = _grid = new Grid { ColumnDefinitions = [new ColumnDefinition(SidebarWidth, GridUnitType.Pixel), new ColumnDefinition(1, GridUnitType.Star)], RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(1, GridUnitType.Star), new RowDefinition(GridLength.Auto)], Children = { top, _sidebar, middle, foot } };

        _cleaning.Tick += (_, _) => Book.Clean();
        book.Cleaned += () =>
        {
            ShowBanner();
            _cleaning.IsEnabled = Book.MayCleanAgain;
        };
        // A stop can have come between the file and its backup. A moment after the window is there, so as not to hold it up.
        Opened += (_, _) => DispatcherTimer.RunOnce(Book.Clean, TimeSpan.FromSeconds(1), DispatcherPriority.Background);
        Closed += (_, _) => _cleaning.Stop();
        book.Changed += () =>
        {
            _cleaning.IsEnabled = Book.MayCleanAgain;
            ShowBanner();
            ShowStatus();
            ShowPanes();
            // An attempt with a saved password does not outlive the details that it was started with.
            foreach (var tab in _tabs.ToArray()) tab.ListChanged();
        };
        ShowBanner();
        ShowStatus();
        WatchFullScreen();
        Wire(this);
        if (OperatingSystem.IsWindows())
        {
            Standby = new RdpStandby<RdpProcess.Start>(RdpProcess.Start.Prepare, problem => ErrorLog.Error(Stage.StartRdp, problem));
            Closed += (_, _) => Standby.Dispose();
        }
        Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            Trial.SearchableAfter ??= Trial.SinceStart;
            if (!OperatingSystem.IsWindows()) return;
#if FASTREMOTE_CHECKS
            // Individual synthetic scenarios control the lifetime and integrity of their own processes.
            if (Program.IsSelfTest) return;
#endif
            DispatcherTimer.RunOnce(() =>
            {
                if (!IsVisible) return;
                void Update() => Standby.Want(book.Now.Hosts.Any(h => h.Protocol == Protocol.Rdp));
                book.Changed += Update;
                Closed += (_, _) => book.Changed -= Update;
                Update();
            }, TimeSpan.FromSeconds(1), DispatcherPriority.Background);
        }, DispatcherPriority.Background);

        static void Place(Control control, int row, int column, int rows = 1, int columns = 1)
        {
            Grid.SetRow(control, row);
            Grid.SetColumn(control, column);
            Grid.SetRowSpan(control, rows);
            Grid.SetColumnSpan(control, columns);
        }
    }

    public HostBook Book { get; }
    public Tab? Current { get; private set; }
    public IReadOnlyList<Tab> Tabs => _tabs;
    public SearchWindow SearchBox => _search;
    public FirstSignIns SignIns { get; } = new();
    public event Action? TabsChanged;

    /// <summary>What shows this tab in the strip. Null when there is none.</summary>
    public Control? HeadOf(Tab tab) => _tabs.IndexOf(tab) is >= 0 and var at && at < _heads.Children.Count ? _heads.Children[at] : null;

#if FASTREMOTE_CHECKS
    /// <summary>For the self-tests, which click where a press does nothing.</summary>
    public Control StatusLine => _foot;
    public Control Side => _sidebar;
#endif

    public Tab? TabOf(Host host) => _tabs.FirstOrDefault(t => t.Host.Id == host.Id && !t.IsFiles);
    /// <summary>The tab for the files of this host, which can be there beside the other one.</summary>
    public FilesTab? FilesOf(Host host) => _tabs.OfType<FilesTab>().FirstOrDefault(t => t.Host.Id == host.Id);

    /// <summary>Goes to the file tab of this host that is signed in the same way, or opens one.</summary>
    /// <param name="host">An SSH host.</param>
    /// <param name="another">It signs in with what the person types, as the terminal that it was opened from does.</param>
    /// <param name="typed">The user name that was typed there, offered again. Never a password.</param>
    public void OpenFiles(Host host, bool another, string? typed = null)
    {
        if (host.Protocol != Protocol.Ssh) return;
        // Only a tab that is signed in the same way: with another account the rights on the host are others.
        if (_tabs.OfType<FilesTab>().FirstOrDefault(t => t.Matches(host, another, typed)) is { } open) { Select(open); return; }
        var tab = new FilesTab(this, host, typed) { Another = another };
        Add(tab);
        _justOpened = tab;
        tab.Connect();
        Dispatcher.UIThread.Post(() => Remember(host.Id), DispatcherPriority.Background);
    }

    /// <summary>Goes to the open connection of this host, or opens one.</summary>
    /// <param name="host">The host to go to.</param>
    /// <param name="byPerson">False when the program opens it again by itself.</param>
    public void Open(Host host, bool byPerson = true)
    {
        if (TabOf(host) is { } open) { Select(open); return; }
        var tab = Make(host);
        Add(tab);
        // Opening a host is a deliberate act: what it asks right away may have the keyboard.
        if (byPerson) _justOpened = tab;
        tab.Connect();
        if (byPerson) Dispatcher.UIThread.Post(() => Remember(host.Id), DispatcherPriority.Background);
    }

    /// <summary>
    /// A tab that signs in with what the person types, for this tab only. A connection that is open is not ended for it.
    /// </summary>
    public async Task OpenAs(Host host)
    {
        if (TabOf(host) is { } open)
        {
            if (open.State != TabState.Ended) { Select(open); await Ask.Tell(this, "這台主機已經有開著的分頁", "請先關閉那個分頁，再用其他帳號連線。"); return; }
            Close(open);
            // It stays where it asks something, and a host gets no second tab.
            if (TabOf(host) is not null) return;
        }
        var tab = Make(host);
        tab.Another = true;
        Add(tab);
        _justOpened = tab;
        tab.Connect();
        Dispatcher.UIThread.Post(() => Remember(host.Id), DispatcherPriority.Background);
    }

    /// <summary>For 「最近使用」. It is no more than a convenience: a list that cannot be written says so elsewhere.</summary>
    private void Remember(Guid host)
    {
        try { Book.Change(i => i.Visited(host, DateTimeOffset.UtcNow)); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { ErrorLog.Error(Stage.SaveHosts, problem); }
    }

    /// <summary>
    /// Whether a question inside a tab may take the keyboard: only that of the tab in front, when the person has just opened
    /// it and has pressed nothing since, here or elsewhere.
    /// </summary>
    public bool MayAskForKeyboard(Tab tab) => _justOpened == tab && Current == tab && FrontIsActive && !_search.IsVisible;

    /// <summary>Whether a window of this program other than the search is open, like a question or the choice of a file.</summary>
    public bool HasOtherWindow => _picking || Frames.Any(f => f.OwnedWindows.Any(IsQuestion));

    /// <summary>Whether this tab may open a question in a window of its own now.</summary>
    public bool MayAsk(Tab tab) => QuestionRule.MayAsk(Current == tab, FrontIsActive, _search.IsOpen, HasOtherWindow,
        OperatingSystem.IsWindows() && Keyboard.HasPrompt());

    private Tab Make(Host host) => host.Protocol switch
    {
        Protocol.Ssh => new SshTab(this, host),
        Protocol.Vnc => new VncTab(this, host),
        Protocol.Rdp when OperatingSystem.IsWindows() => new RdpTab(this, host),
        _ => new LaterTab(this, host),
    };

    public void Add(Tab tab)
    {
        _tabs.Add(tab);
        _contents.Add(tab.Content);
        tab.Changed += ShowTabs;
        _panes.Add(tab);
        Select(tab);
    }

    public void Select(Tab tab)
    {
        // A menu can outlive its tab.
        if (!_tabs.Contains(tab)) return;
        var clock = Stopwatch.StartNew();
        var isSwitch = Current is not null && Current != tab && tab.State == TabState.Connected;
        var isActive = Frames.Any(f => f.IsActive) || _search.IsVisible;
        Current = tab;
        _justOpened = null;
        // Until the end of this, a window that Windows brings up by itself does not change what was chosen.
        var wasSelecting = _selecting;
        _selecting = true;
        try
        {
            // Away from a text box of another tab, which would get what is typed though it cannot be seen.
            KeepToFrame();
            // Choosing a tab ends a search, and asks for that connection.
            if (_search.IsVisible) _search.Hide();
            if (OperatingSystem.IsWindows())
            {
                Keyboard.Release();
                if (tab is RdpTab chosen) Keyboard.PersonChose(chosen.ProcessId);
            }
            if (!_apart.ContainsKey(tab))
            {
                _panes.Select(tab);
                ShowPanes();
            }
            ShowTabs();
            // Its window comes up, but never over another program.
            if (isActive && !Front.IsActive)
            {
                if (Front.WindowState == WindowState.Minimized) Front.WindowState = _unminimised.GetValueOrDefault(Front, WindowState.Normal);
                Front.Activate();
            }
        }
        finally { _selecting = wasSelecting; }
        // Away from the last connection in any case, so that nothing typed now still goes there.
        TakeKeyboardBack();
        AllowKeyboard();
        // A connection only with the program in front, which it may not be after a window has just gone.
        if (tab.State == TabState.Connected && Front.WindowState != WindowState.Minimized && (tab is not RdpTab || FrontIsActive))
        {
            if (OperatingSystem.IsWindows()) Keyboard.Note("TakeKeyboard, called for a chosen tab");
            tab.TakeKeyboard();
        }
        if (isSwitch) Dispatcher.UIThread.Post(() => Trial.Note(Trial.Switches, clock.Elapsed.TotalMilliseconds), DispatcherPriority.Background);
    }

    public void Close(Tab tab)
    {
        if (!_tabs.Contains(tab) || IsKeptByQuestion(tab)) return;
        if (tab.IsBusy) AskToClose(tab);
        else CloseNow(tab);
    }

    private Tab? _asked;

    private async void AskToClose(Tab tab)
    {
        if (_asked is not null) return;
        _asked = tab;
        try
        {
            // The question comes over the tab that it is about.
            Select(tab);
            if (await Ask.Show(Front, "傳輸或刪除還沒完成", $"關閉「{tab.Host.Name}」的檔案分頁{FileStopNotice}", "停止並關閉", danger: true) && _tabs.Contains(tab)) CloseNow(tab);
        }
        finally { _asked = null; }
    }

    private void CloseNow(Tab tab)
    {
        var at = _tabs.IndexOf(tab);
        tab.Changed -= ShowTabs;
        tab.Close();
        SignIns.Over(tab, tab.NothingSent);
        _tabs.RemoveAt(at);
        // The next one in the main window. The tab of another window keeps its own.
        if (!_apart.ContainsKey(tab)) _panes.Remove(tab, _tabs.Skip(at).Concat(_tabs.Take(at).Reverse()).FirstOrDefault(t => !_apart.ContainsKey(t)));
        var wasCurrent = Current == tab;
        if (wasCurrent) Current = null;
        if (_apart.Remove(tab, out var window))
        {
            // The search can belong to the window that goes.
            if (_search.IsVisible) _search.Hide();
            window.Pictures.Children.Remove(tab.Content);
            window.Done();
        }
        else _contents.Remove(tab.Content);
        ShowPanes();
        if (wasCurrent)
        {
            TakeKeyboardBack();
            if (_shown is { } next) { Select(next); return; }
            if (_tabs.Count > 0) { Select(_tabs[Math.Min(at, _tabs.Count - 1)]); return; }
        }
        ShowTabs();
    }

    /// <summary>The place that a tab is shown with: the list as it is now, and production whenever the tab says so.</summary>
    public Place PlaceOf(Tab tab) => tab.IsProduction ? Place.Production : Book.Now.PlaceOf(Book.Now.Hosts.FirstOrDefault(h => h.Id == tab.Host.Id) ?? tab.Host);

    private void ShowTabs()
    {
        ShowPanes();
        _split.IsVisible = _shown is not null;
        _split.IsEnabled = _panes.MaySplit;
        _empty.IsVisible = _shown is null;
        _enter.IsVisible = _shown is not null;
        ShowAllButton();
        // Left as they are while they are the same, so that a click on one can be under way.
        var tools = _shown?.Tools ?? [];
        if (!_tools.Children.SequenceEqual(tools))
        {
            _tools.Children.Clear();
            _tools.Children.AddRange(tools);
        }
        // Nothing is left to be full screen.
        if (_shown is null) Show(FullScreenMode.Off);
        ShowBar();
        ShowHeads();
        ShowStatus();
        foreach (var (tab, window) in _apart) window.ShowBar(PlaceOf(tab));
        TabsChanged?.Invoke();
    }

    // What the heads show and what their menus offer. Without the detail, which a connection can change at any moment.
    private string _headsShow = "";
    private Tab? _chosenHead;
    private bool _showHeadPending;

    // Wait for the new heads and tools to be laid out. A status update must not
    // scroll away from a different head whose menu the user is opening.
    private void ShowChosenHead()
    {
        if (_showHeadPending) return;
        _showHeadPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _showHeadPending = false;
            if (Current is { } tab && _headsView.IsEffectivelyVisible && _headsView.Bounds.Width > 0
                && HeadOf(tab) is { Bounds.Width: > 0 } head) head.BringIntoView();
        }, DispatcherPriority.Background);
    }

    private void ShowHeads()
    {
        var show = string.Join('\n', _tabs.Select(t => string.Join('\t', t.Host.Id, t.Host.Name, PlaceOf(t), t.State, t == Current, IsApart(t), t.IsWaitingForAnswer, t.Another, t.Typed, t.IsFiles)))
            + $"\n{Screens.All.Count} {Spread(Home()).Refusal}";
        if (show != _headsShow || _heads.Children.Count != _tabs.Count)
        {
            _headsShow = show;
            _headButtons.Clear();
            _heads.Children.Clear();
            foreach (var tab in _tabs) _heads.Children.Add(Head(tab));
        }
        if (_chosenHead != Current)
        {
            _chosenHead = Current;
            if (Current is not null) ShowChosenHead();
        }
        for (var i = 0; i < _tabs.Count; i++)
        {
            var tip = $"{Book.Now.PathOf(_tabs[i].Host)}\n{_tabs[i].Host.Address}　{_tabs[i].Detail}".Trim();
            if (ToolTip.GetTip(_heads.Children[i]) as string != tip) ToolTip.SetTip(_heads.Children[i], tip);
        }
    }

    // Keep the space for the button, so hiding it cannot change the scroll offset.
    // The button at the trailing edge can otherwise be the only visible part of a tab.
    private bool HeadStartsInView(Border head) => head.Bounds.Width > 0 && head.Bounds.Left >= _headsView.Offset.X;

    private void ShowHeadClose(Border head, Button close)
    {
        var show = HeadStartsInView(head);
        close.Opacity = show ? 0.7 : 0;
        close.IsHitTestVisible = close.IsEnabled = show;
    }

    private Control Head(Tab tab)
    {
        var place = PlaceOf(tab);
        var current = tab == Current;
        var name = Look.Text(tab.Host.Name, current ? Look.Ink : Look.Quiet, weight: current ? FontWeight.SemiBold : FontWeight.Normal);
        name.MaxWidth = 170;
        var head = new Border
        {
            Background = current ? Look.Panel : Brushes.Transparent, BorderBrush = current ? Look.Of(place) : Brushes.Transparent, BorderThickness = new Thickness(0, 3, 0, 0),
            CornerRadius = new CornerRadius(5, 5, 0, 0), Height = 35, Padding = new Thickness(12, 0, 5, 0),
        };
        void CloseHere()
        {
            if (HeadOf(tab) == head && HeadStartsInView(head)) Close(tab);
        }
        var close = Look.IconButton(Look.CloseIcon, $"關閉 {tab.Host.Name}", CloseHere);
        (close.Height, close.Padding, close.Opacity) = (22, new Thickness(3, 0), 0.7);
        var square = Look.Square(place);
        square.Opacity = tab.State == TabState.Connected ? 1 : 0.45;
        head.Child = Look.Row(8, square, name, close);
        _headButtons.Add((head, close));
        head.SizeChanged += (_, _) => ShowHeadClose(head, close);
        if (tab.Another) ((StackPanel)head.Child).Children.Insert(2, Look.Text(tab.Typed is { } who ? $"帳號 {who}" : "其他帳號", Look.Quiet, 11));
        if (tab.IsFiles) ((StackPanel)head.Child).Children.Insert(2, Look.Text("檔案", Look.Quiet, 11));
        // A question waits until the person comes here.
        if (IsApart(tab)) ((StackPanel)head.Child).Children.Insert(2, Look.Text("獨立視窗", Look.Quiet, 11));
        if (tab.IsWaitingForAnswer) ((StackPanel)head.Child).Children.Insert(2, Look.Text("需要回答", Look.Danger, 11, FontWeight.SemiBold));
        var full = new MenuItem { Header = "全螢幕（F11）" };
        full.Click += (_, _) =>
        {
            Select(tab);
            ToggleFullScreen();
        };
        var apart = new MenuItem { Header = IsApart(tab) ? "收回主視窗" : "移到獨立視窗" };
        apart.Click += (_, _) => { if (IsApart(tab)) Return(tab); else Detach(tab); };
        var menu = new MenuFlyout { Items = { full, apart } };
        if (!IsApart(tab))
        {
            foreach (var (header, side) in new[] { ("放到右邊", PaneSide.Right), ("放到下面", PaneSide.Below) })
            {
                var put = new MenuItem { Header = header };
                // After the menu has gone, which gives the keyboard back to where it was.
                put.Click += (_, _) => Dispatcher.UIThread.Post(() => PutBeside(tab, side), DispatcherPriority.Background);
                menu.Opening += (_, _) => put.IsEnabled = _panes.MaySplit && Fits(_panes.LayoutFor(side));
                menu.Items.Add(put);
            }
        }
        if (AllMonitorsItem(tab) is { } all) menu.Items.Insert(1, all);
        head.ContextFlyout = menu;
        if (tab is SshTab terminal)
        {
            MenuItem Item(string header, Action open)
            {
                var item = new MenuItem { Header = header };
                // After the menu has gone, which gives the keyboard back to where it was.
                item.Click += (_, _) =>
                {
                    Select(tab);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_closing && _tabs.Contains(terminal) && Current == terminal && terminal.ShowsTerminal) open();
                    }, DispatcherPriority.Background);
                };
                menu.Opening += (_, _) => item.IsEnabled = terminal.ShowsTerminal;
                return item;
            }
            menu.Items.Add(Item("尋找（Ctrl+Shift+F）", terminal.OpenFind));
            menu.Items.Add(Item("常用指令（Ctrl+Shift+P）", terminal.OpenSnippets));
            var files = new MenuItem { Header = "傳送檔案" };
            files.Click += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (!_closing && _tabs.Contains(terminal)) terminal.OpenFiles();
            }, DispatcherPriority.Background);
            menu.Items.Add(files);
        }
        if (OperatingSystem.IsWindows() && tab is RdpTab { State: TabState.Connected } remote)
        {
            var send = new MenuItem { Header = "送出 Ctrl+Alt+Del（鍵盤可按 Ctrl+Alt+End）", IsEnabled = current };
            send.Click += (_, _) => { if (OperatingSystem.IsWindows()) remote.SendCtrlAltDel(); };
            menu.Items.Add(send);
        }
        head.PointerPressed += (_, e) =>
        {
            var button = e.GetCurrentPoint(head).Properties;
            if (button.IsMiddleButtonPressed) CloseHere();
            else if (button.IsLeftButtonPressed) Select(tab);
        };
        return head;
    }

    private TextBlock? _returned;
    internal bool CanReconnect(RdpTab tab) => !_closing && !_closed && _tabs.Contains(tab);

    // A background tab never activates a window to tell the person it has returned.
    internal void Returned(RdpTab tab)
    {
        if (!CanReconnect(tab)) return;
        var notice = _returned = Look.Text($"已重新連線　{tab.HostName}", Look.Ink, 12, FontWeight.SemiBold);
        notice.MaxWidth = 220;
        notice.TextTrimming = TextTrimming.CharacterEllipsis;
        ShowStatus();
        DispatcherTimer.RunOnce(() =>
        {
            if (_returned != notice) return;
            _returned = null;
            if (!_closing) ShowStatus();
        }, TimeSpan.FromSeconds(8));
    }

    private void ShowStatus()
    {
        _status.Children.Clear();
        if (_returned is not null) _status.Children.Add(_returned);
        _status.Children.Add(Look.Text($"已連線 {_tabs.Count(t => t.State == TabState.Connected)} 台", Look.Quiet, 12));
        _sharing.Text = Current is { State: not TabState.Ended } shown ? shown.Sharing : "";
        if (Current is not { } tab) return;
        var place = PlaceOf(tab);
        if (place != Place.None) _status.Children.Add(Look.Text(Look.Name(place), Look.Of(place), 12, FontWeight.SemiBold));
        _status.Children.Add(Look.Text($"{tab.Host.Name}　{tab.Host.Address}", Look.Quiet, 12));
        _status.Children.Add(Look.Text(tab.Detail, Look.Quiet, 12));
    }

    private void ShowBanner()
    {
        if (_closing) return;
        var doubted = Book.Now.Doubted ? "主機清單被其他程式改過。為了安全，已清除儲存的密碼、金鑰檔設定、SSH 主機身分、位址的許可與常用指令。請先確認主機位址再重新輸入。" : null;
        var text = BannerRule.Text(Book.Problem, doubted, Book.Notice, Book.Exposed);
        _banner.IsVisible = text is not null;
        if (text is null) return;
        var line = new DockPanel();
        if (Book.CanGoOnWithoutKey)
        {
            var goOn = Look.Button("沒有金鑰檔也繼續…", async () =>
            {
                if (await Ask.Show(this, "沒有金鑰檔也繼續使用？", "原來的清單檔會先另存一份（檔名以 hosts2.nokey 開頭）。儲存的密碼、金鑰檔設定、SSH 主機身分、位址的許可與常用指令會清除，需要重新確認與輸入。如果有自己備份的 file.key，請按取消，放回原處後重新啟動，密碼就能保住。另存的副本仍含舊的加密密碼，不需要時可手動刪除。", "繼續", careful: true))
                    await Change(Book.GoOnWithoutKey);
            });
            DockPanel.SetDock(goOn, Dock.Right);
            goOn.Margin = new Thickness(12, 0, 0, 0);
            line.Children.Add(goOn);
        }
        if (Book.Problem is null && Book.Now.Doubted)
        {
            var seen = Look.Button("位址都確認過了", async () => await Change(() => Book.Change(i => i with { Doubted = false })));
            DockPanel.SetDock(seen, Dock.Right);
            seen.Margin = new Thickness(12, 0, 0, 0);
            line.Children.Add(seen);
        }
        line.Children.Add(Look.Paragraph(text, Look.Danger));
        _banner.Child = line;
    }

    // Keyboard

    public void Find(string start = "") => _search.Open(start);

    /// <summary>A shortcut that somebody pressed in a remote desktop.</summary>
    public void Shortcut(int key, bool shift)
    {
        const int tab = 0x09, k = 0x4B;
        if (key == k) Find();
        else if (key == tab) Next(shift ? -1 : 1);
    }

    private void Next(int step)
    {
        if (_tabs.Count > 1 && Current is { } current) Select(_tabs[(_tabs.IndexOf(current) + step + _tabs.Count) % _tabs.Count]);
    }

    private void Keys(object? sender, KeyEventArgs e)
    {
        if (_closing) { e.Handled = true; return; }
        var (control, shift) = (e.KeyModifiers.HasFlag(KeyModifiers.Control), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        // Also out of a terminal, as F11 is in a terminal of Windows. Ctrl+Alt+Break is what Remote Desktop itself uses.
        if (e.Key == Key.F11 && e.KeyModifiers == KeyModifiers.None
            || e.Key is Key.Pause or Key.Cancel && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt))
        {
            e.Handled = true;
            // Once for one press, however long the key is held.
            if (_held == e.Key) return;
            _held = e.Key;
            ToggleFullScreen();
            return;
        }
        // Only the frame itself. Ctrl+Alt is also AltGr in a terminal or a field. No added key registration.
        if (e.Key == Key.Space && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt)
            && sender is Window frame && e.Source == frame && IsFull(frame))
        {
            e.Handled = true;
            SearchFromFrame(frame);
            return;
        }
        if (!control || e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
        // Only in a split; else these keys are the terminal's, as before.
        if (shift && e.Key is Key.Left or Key.Right or Key.Up or Key.Down && IsAmongPlaces(sender))
        {
            e.Handled = true;
            var step = e.Key switch { Key.Left => PaneStep.Left, Key.Right => PaneStep.Right, Key.Up => PaneStep.Up, _ => PaneStep.Down };
            if (_panes.Beside(step) is { } beside) Select(beside);
            return;
        }
        e.Handled = true;
        switch (e.Key)
        {
            // Ctrl+K alone means something in a shell.
            case Key.K when shift || Front.FocusManager?.GetFocusedElement() is not TerminalView:
                if (OperatingSystem.IsWindows()) Keyboard.ShortcutUsed(0x4B);
                Find();
                break;
            case Key.Tab:
                if (OperatingSystem.IsWindows()) Keyboard.ShortcutUsed(0x09);
                Next(shift ? -1 : 1);
                break;
            case Key.W when shift && Current is { } tab: Close(tab); break;
            default: e.Handled = false; break;
        }
    }

    /// <summary>
    /// Only the window of the tab in front is open to input, and not while the search or a prompt is open, nor after a
    /// search that ended without the person going back. A connection that takes the keyboard by itself while it signs in
    /// would otherwise get the rest of what is typed.
    /// </summary>
    public void AllowKeyboard()
    {
        if (!OperatingSystem.IsWindows())
        {
            foreach (var tab in _tabs) tab.MayHaveKeyboard(tab == Current && !_search.IsVisible);
            return;
        }
        var open = Keyboard.MayOpen() ? Current : null;
        Keyboard.Allow(_tabs, open);
#if FASTREMOTE_CHECKS
        if (Keyboard.Trace is not null)
            Keyboard.Note($"AllowKeyboard: {string.Join(", ", _tabs.Select((tab, i) => $"tab {i} {(tab == open ? "open" : "closed")}"))}");
#endif
    }

    /// <summary>What is typed goes to this window itself, not to a terminal in it.</summary>
    public void KeepToFrame()
    {
        var front = Front;
        front.Focusable = true;
        front.Focus();
        front.Focusable = false;
    }

    public void TakeKeyboardBack()
    {
        if (OperatingSystem.IsWindows()) Keyboard.Here(Front);
    }

    public void ComeForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = FullScreen == FullScreenMode.OneMonitor ? WindowState.FullScreen : WindowState.Normal;
        Activate();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        var open = _tabs.Count(t => t.State == TabState.Connected);
        var busy = _tabs.Any(t => t.IsBusy);
        var unfinished = _commands?.Unfinished ?? 0;
        var step = CloseRule.On(_closing, _closed, e.CloseReason == WindowCloseReason.OSShutdown, open > 0 || busy || unfinished > 0, _askingToClose);
        if (step != CloseStep.Close)
        {
            e.Cancel = true;
            if (step == CloseStep.Stay) return;
            var (title, text) = CloseQuestion(open, unfinished, busy);
            _askingToClose = true;
            try { if (!await Ask.Show(this, title, text, "關閉", danger: busy)) return; }
            finally { _askingToClose = false; }
            _closing = true;
            ShowEnding(_tabs.Any(t => t.IsBusy));
            // Give cleanup a chance while connected. A lost connection or timeout can leave an upload on the server.
            await Task.WhenAny(Task.WhenAll(_tabs.Select(t => t.Finish())), Task.Delay(TimeSpan.FromSeconds(8)));
            _closed = true;
            Close();
            return;
        }
        foreach (var tab in _tabs) tab.Close();
        foreach (var window in _apart.Values.ToArray()) window.Done();
    }

    /// <summary>Nothing more can be done here while the window closes, and it says why it is still there.</summary>
    private void ShowEnding(bool isBusy)
    {
        foreach (var part in _grid.Children) part.IsEnabled = false;
        foreach (var window in _apart.Values.ToArray()) window.IsEnabled = false;
        if (_commands is not null) _commands.IsEnabled = false;
        // In the line above the tabs, which no window of a remote desktop covers.
        _banner.Child = Look.Paragraph(isBusy ? "正在停止傳輸或刪除，並嘗試清除暫存檔…" : "正在關閉…", Look.Danger);
        _banner.IsVisible = true;
    }

    // Commands of the list

    /// <summary>A server has refused the saved password. It stays unused, also after a restart.</summary>
    public void Refuse(Guid account)
    {
        SignIns.Refused(account);
        try { Book.Change(i => i with { Accounts = [.. i.Accounts.Select(a => a.Id == account ? a with { Refused = true } : a)] }); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { ErrorLog.Error(Stage.SaveHosts, problem); /* It is remembered until the program ends. */ }
    }

    public async Task<bool> EditAccount(Account account, string reason)
    {
        var window = new AccountWindow(this, account, account.Protocol, reason);
        await window.ShowDialog(Front);
        return window.Saved is not null;
    }

    public Task Edit(Host? host, Guid? inGroup = null) => new HostWindow(this, host, inGroup).ShowDialog(this);
    public Task Edit(Group? group, Guid? parent = null) => new GroupWindow(this, group, parent).ShowDialog(this);
    public Task EditOptions(Host host) => new OptionsWindow(this, host).ShowDialog(this);
    public Task EditOptions(Group group) => new OptionsWindow(this, group).ShowDialog(this);
    public Task EditRule(SmartGroup? rule) => new RuleWindow(this, rule).ShowDialog(this);
    public Task ShowAccounts() => new AccountsWindow(this).ShowDialog(this);
    public Task ShowSnippets() => new SnippetsWindow(this).ShowDialog(Front);
    public Task ShowTrial() => new TrialWindow().ShowDialog(this);

    public async Task Remove(Host host)
    {
        if (await Ask.Show(this, $"刪除「{host.Name}」？", ListCommands.DeleteWarning(this, [host.Id]), "刪除", danger: true)) await Change(() => Book.Step($"刪除「{host.Name}」", i => i.WithoutHosts([host.Id])));
    }

    public async Task Remove(Group group)
    {
        if (await Ask.Show(this, $"刪除群組「{group.Name}」？", "底下的主機與群組會移到上一層，不會刪除。", "刪除", danger: true)) await Change(() => Book.Step($"刪除群組「{group.Name}」", i => i.WithoutGroup(group.Id)));
    }

    /// <returns>False when the list could not be saved; the person has been told why.</returns>
    public async Task<bool> Change(Action change)
    {
        try { change(); return true; }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ErrorLog.Error(Stage.SaveHosts, problem);
            await Ask.Tell(this, "無法儲存主機清單", problem.Message);
            return false;
        }
    }

    public Task AddMany(Guid? inGroup = null, ManyWindow.From from = ManyWindow.From.Paste) => new ManyWindow(this, inGroup, from).ShowDialog(this);

    public async Task ExportHosts()
    {
        if (!await Ask.Show(this, "匯出清單", "匯出的 CSV 檔沒有密碼，但有主機名稱和位址，也有帳號名稱和備註。請存在只有您能看到的地方。", "匯出…")) return;
        IStorageFile? file;
        _picking = true;
        try { file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "匯出清單", SuggestedFileName = "FastRemote 主機清單.csv", DefaultExtension = "csv", FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }] }); }
        finally { _picking = false; }
        if (file is null) return;
        try
        {
            await using var stream = await file.OpenWriteAsync();
            await stream.WriteAsync(Export.Csv(Book.Now));
        }
        // The message of the system can have the path in it, so it is not shown.
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            ErrorLog.Error(Stage.ExportHosts, problem);
            await Ask.Tell(this, "沒有匯出", "無法寫入這個檔案。");
        }
    }
}
