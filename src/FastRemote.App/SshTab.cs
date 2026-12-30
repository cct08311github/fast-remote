using System.Text;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Avalonia.Layout;
using Avalonia.Threading;
using Fast.Log;
using FastRemote.Core;
using FastRemote.Ssh;
using FastRemote.Terminal;

namespace FastRemote.App;

internal sealed class SshTab : SshSignInTab<SshTerminal>
{
    // A server that asks questions without reading the answers cannot fill the memory.
    private const int MostWaiting = 4 * 1024 * 1024;

    private readonly TerminalView _view;
    private readonly DockPanel _screen;
    private readonly Parser _parser;
    private readonly FindBar _find;
    private readonly SnippetList _snippets;
    private readonly Control[] _tools;
    // The keyboard was last in the search or the list of commands, not in the terminal.
    private bool _inBox;
    private Link? _link;

    /// <summary>One connection and what waits to be sent to it.</summary>
    private sealed class Link(SshTerminal terminal)
    {
        public SshTerminal Terminal => terminal;
        public Channel<byte[]> Out { get; } = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        public int Waiting;
        public DispatcherTimer? Resize { get; set; }
    }

    public SshTab(MainWindow window, Host host) : base(window, host)
    {
        // What a person types is not sent while they search, nor after a search that ended without them.
        _view = new TerminalView(Send) { Typed = text => { if (MayType()) Send(text); }, MayPaste = MayPaste, IsInFront = () => window.Current == this };
        // A press in the terminal is the person going back to it. With the search open the looks see to that.
        _view.AddHandler(InputElement.PointerPressedEvent, (_, _) =>
        {
            if (!OperatingSystem.IsWindows() || !Keyboard.IsHeld || !KeyboardRule.IsPressBack(Window.SearchBox.IsVisible, Window.IsAsking, Window.Current == this)) return;
            Keyboard.Release();
            Window.AllowKeyboard();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        _parser = new Parser(_view.Text);
        var bar = new ScrollBar { Orientation = Orientation.Vertical, AllowAutoHide = false, Focusable = false, SmallChange = 1 };
        var following = false;
        _view.Scrolled += () =>
        {
            following = true;
            int history, rows;
            using (_view.Enter()) (history, rows) = (_view.Text.OtherScreen ? 0 : _view.Text.HistoryCount, _view.Text.Rows);
            (bar.Maximum, bar.ViewportSize, bar.LargeChange, bar.Value) = (history, rows, rows, history - Math.Min(history, _view.ScrolledBack));
            bar.IsVisible = history > 0;
            following = false;
        };
        bar.ValueChanged += (_, e) => { if (!following) _view.ScrollTo((int)Math.Round(bar.Maximum - e.NewValue)); };
        _view.SizeInTextChanged += SizeChanged;
        DockPanel.SetDock(bar, Dock.Right);
        _find = new FindBar(_view, CloseFind);
        _snippets = new SnippetList(() => Book.Now.SnippetsFor(Listed), Use, EditSnippets, CloseSnippets);
        // Both lie over the terminal, so that its size in characters stays while they are open.
        _screen = new DockPanel { Children = { bar, new Panel { ClipToBounds = true, Children = { _view, _find, _snippets } } } };
        Content.Children.Insert(0, _screen);
        _find.GotFocus += (_, _) => _inBox = true;
        _snippets.GotFocus += (_, _) => _inBox = true;
        _view.GotFocus += (_, _) => _inBox = false;
        _screen.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != (KeyModifiers.Control | KeyModifiers.Shift) || e.Key is not (Key.F or Key.P)) return;
            e.Handled = true;
            if (e.Key == Key.F) OpenFind();
            else OpenSnippets();
        }, RoutingStrategies.Tunnel);
        _tools = [Tool("尋找", "尋找（Ctrl+Shift+F）", OpenFind), Tool("常用指令", "常用指令（Ctrl+Shift+P）", OpenSnippets), Tool("檔案", "傳送檔案", OpenFiles)];
        // Only while the terminal is shown, and what lies over it goes with it.
        _screen.PropertyChanged += (_, e) =>
        {
            if (e.Property != Visual.IsVisibleProperty) return;
            foreach (var tool in _tools) tool.IsVisible = _screen.IsVisible;
            if (_screen.IsVisible) return;
            _find.Close();
            _snippets.Close();
            _inBox = false;
        };
        Appearance();
    }

    private static Button Tool(string text, string tip, Action click)
    {
        var button = Look.Button(text, click);
        (button.Height, button.Focusable, button.VerticalAlignment, button.Margin) = (26, false, VerticalAlignment.Center, new Thickness(0, 0, 6, 0));
        ToolTip.SetTip(button, tip);
        return button;
    }

    public override IReadOnlyList<Control> Tools => _tools;
    /// <summary>With another account the file tab is one too, and asks with the same name.</summary>
    public void OpenFiles() => Window.OpenFiles(Listed, Another, Typed);
    public bool ShowsTerminal => _screen.IsVisible;
#if FASTREMOTE_CHECKS
    /// <summary>For the self-test.</summary>
    public FindBar Finder => _find;
    public SnippetList Snippets => _snippets;
#endif

    private void Appearance()
    {
        var settings = Book.Now.SettingsOf(Listed);
        var scheme = ColorScheme.Named(settings.ColorScheme.Value);
        _view.Appearance(TerminalLooks.Family(settings.FontFamily.Value), settings.FontSize.Value, scheme);
        _screen.Background = Look.Rgb(scheme.Back);
    }

    protected override void AfterListChanged()
    {
        Appearance();
        _snippets.Refresh();
    }

    public void OpenFind()
    {
        if (!_screen.IsVisible) return;
        _snippets.Close();
        var selected = _view.SelectedText();
        Window.TakeKeyboardBack();
        _find.Open(selected.Length > 0 && !selected.Contains('\n') ? selected : null);
    }

    private void CloseFind()
    {
        _find.Close();
        _inBox = false;
        TakeKeyboard();
    }

    public void OpenSnippets()
    {
        if (!_screen.IsVisible) return;
        if (_find.IsVisible) _find.Close();
        Window.TakeKeyboardBack();
        _snippets.Open();
    }

    private void CloseSnippets()
    {
        _snippets.Close();
        _inBox = false;
        TakeKeyboard();
    }

    private async void EditSnippets()
    {
        CloseSnippets();
        await Window.ShowSnippets();
    }

    /// <summary>A saved command goes the way of a paste. Only one that says so runs by itself, and in production after a question.</summary>
    private async void Use(Snippet snippet)
    {
        var link = _link;
        if (State != TabState.Connected)
        {
            _snippets.Say("目前沒有連線，指令不會送出。");
            return;
        }
        CloseSnippets();
        // Looked at once: what was asked about is what is sent, whatever the program there does meanwhile.
        bool bracketed;
        using (_view.Enter()) bracketed = _view.Text.BracketedPaste;
        if (snippet.RunNow && IsProduction)
        {
            var whole = new ScrollViewer { MaxHeight = 170, Content = MarkedCopy.Watch(new SelectableTextBlock { Text = snippet.Text, FontFamily = Look.Fixed, TextWrapping = Avalonia.Media.TextWrapping.Wrap }) };
            if (Window.Current != this || !await Ask.Show(Window.Front, $"在「{Host.Name}」直接執行「{snippet.Name}」？", "這是正式環境。指令送出後會立刻執行。", "執行", danger: true, more: whole)) return;
        }
        else if (Paste.Lines(snippet.Text) > 1)
        {
            if (!await MayPaste(snippet.Text, bracketed, careful: true)) return;
        }
        // After a question this can be another tab, or another connection, or none.
        if (Window.Current != this || State != TabState.Connected || !ReferenceEquals(link, _link)) return;
        _view.ScrollTo(0);
        _view.Send(Paste.Prepare(snippet.Text, bracketed) + (snippet.RunNow ? "\r" : ""));
    }

    // Also a paste whose clipboard was read after the person had gone on to another tab.
    private bool MayType() => Window.Current == this && (!OperatingSystem.IsWindows() || !Window.SearchBox.IsVisible && !Keyboard.IsHeld);

    protected override Control Screen => _screen;
    public TerminalView View => _view;

#if FASTREMOTE_CHECKS
    /// <summary>For the self-test: shows output that no server sent.</summary>
    public void Pretend(string output)
    {
        using (_view.Enter()) _parser.Take(Encoding.UTF8.GetBytes(output));
        _find.Stale();
        ShowScreen();
        Set(TabState.Connected, "已連線");
        _view.Redraw();
    }
#endif

    // The open connection

    protected override Task<SshTerminal> Open(SshSettings settings, HostKeys keys, Func<HostKey, bool> accept, CancellationToken stop)
    {
        int columns, rows;
        using (_view.Enter()) (columns, rows) = (_view.Text.Columns, _view.Text.Rows);
        var sized = settings with { Columns = columns, Rows = rows };
        return Task.Run(() => SshTerminal.Open(sized, keys, accept, stop), CancellationToken.None);
    }

    protected override void Begin(SshTerminal terminal)
    {
        var link = _link = new Link(terminal);
        using (_view.Enter()) _parser.Take("\ec"u8);
        ShowScreen();
        Set(TabState.Connected, "已連線");
        // Not while a search or a question is in front. The main window gives the keyboard on when it comes back.
        if (Window.Current == this && Window.FrontIsActive) TakeKeyboard();
        new Thread(() => ReadAll(link)) { IsBackground = true, Name = "SSH output" }.Start();
        _ = Task.Run(() => WriteAll(link));
        // The window can have changed its size while the sign-in was going on.
        SizeChanged();
    }

    private void Show(ReadOnlySpan<byte> output)
    {
        while (output.Length > 0)
        {
            output = output[_view.Take(_parser, output)..];
            _find.Stale();
            _view.Redraw();
        }
    }

#if FASTREMOTE_CHECKS
    /// <summary>For the self-test: a server that sends the same thing as fast as it can.</summary>
    public Task Flood(string what, CancellationToken stop)
    {
        var bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(what, 32 * 1024 / what.Length)));
        return Task.Run(() => { while (!stop.IsCancellationRequested) Show(bytes); }, CancellationToken.None);
    }
#endif

    private void ReadAll(Link link)
    {
        var buffer = new byte[32 * 1024];
        Exception? why = null;
        try
        {
            while (link.Terminal.Read(buffer) is > 0 and var count)
            {
                Show(buffer.AsSpan(0, count));
            }
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { why = problem; }
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(link, _link)) return;
            // Else the person has closed it.
            if (why is not null) ErrorLog.Error(Stage.SshTerminal, why);
            End();
            // What the terminal showed last stays readable until the person signs in again.
            using (_view.Enter()) _parser.Take("\r\n\e[0;7m 連線已結束，按 Enter 重新連線 \e[0m"u8);
            _view.Redraw();
            Set(TabState.Ended, "連線已結束");
        });
    }

    private static async Task WriteAll(Link link)
    {
        try
        {
            await foreach (var bytes in link.Out.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                Interlocked.Add(ref link.Waiting, -bytes.Length);
                link.Terminal.Write(bytes);
            }
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { /* The reader says that the connection is gone. */ }
    }

    private void Send(string text)
    {
        if (_link is not { } link)
        {
            if (text == "\r" && State == TabState.Ended) Connect();
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(text);
        if (Interlocked.Add(ref link.Waiting, bytes.Length) > MostWaiting) { Interlocked.Add(ref link.Waiting, -bytes.Length); return; }
        link.Out.Writer.TryWrite(bytes);
    }

    private Task<bool> MayPaste(string text, bool bracketed) => MayPaste(text, bracketed, careful: false);

    /// <param name="careful">After an Enter that chose something: the same Enter held a moment must not say yes.</param>
    private Task<bool> MayPaste(string text, bool bracketed, bool careful)
    {
        var (production, lines) = (IsProduction, Paste.Lines(text));
        // One line that ends itself runs at once, which is asked about in production.
        if (lines == 1 && !production) return Task.FromResult(true);
        // The clipboard is read a moment after the key, and the person can have gone to another tab since.
        if (Window.Current != this) return Task.FromResult(false);
        if (bracketed && !production) return Task.FromResult(true);
        var preview = MarkedCopy.Watch(new SelectableTextBlock { Text = string.Join('\n', Paste.Prepare(text, false).Split('\r').Take(8)), FontFamily = Look.Fixed, MaxHeight = 170 });
        return Ask.Show(Window.Front, $"貼上 {lines} 行到「{Host.Name}」？", production ? "這是正式環境。每一行都可能立刻執行。" : "每一行都可能立刻執行。", "貼上", danger: production, careful: careful, more: preview);
    }

    /// <summary>While a window edge is dragged the server hears only about the last size.</summary>
    private void SizeChanged()
    {
        if (_link is not { } link) return;
        link.Resize ??= new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Normal, (timer, _) =>
        {
            ((DispatcherTimer)timer!).Stop();
            int columns, rows;
            using (_view.Enter()) (columns, rows) = (_view.Text.Columns, _view.Text.Rows);
            Task.Run(() =>
            {
                try { link.Terminal.Resize(columns, rows); }
                catch (Exception problem) when (problem is not OutOfMemoryException) { /* The connection has just ended. */ }
            });
        });
        link.Resize.Stop();
        link.Resize.Start();
    }

    public override void TakeKeyboard()
    {
        Window.TakeKeyboardBack();
        // Not by itself after a search that ended without the person going back.
        if (OperatingSystem.IsWindows() && Keyboard.IsHeld) Window.KeepToFrame();
        // What was being typed into a box over the terminal must not go to the server after a look at another window.
        else if (_inBox && _find.IsVisible) _find.FocusBox();
        else if (_inBox && _snippets.IsVisible) _snippets.FocusBox();
        else _view.Focus();
    }

    protected override void End()
    {
        base.End();
        if (_link is not { } link) return;
        _link = null;
        link.Resize?.Stop();
        link.Out.Writer.TryComplete();
        // Saying goodbye can take a while when the server is gone.
        Task.Run(link.Terminal.Dispose);
    }

    public override void Close()
    {
        _find.Close();
        End();
    }
}
