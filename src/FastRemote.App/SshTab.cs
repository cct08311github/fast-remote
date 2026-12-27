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
using FastRemote.Core;
using FastRemote.Ssh;
using FastRemote.Terminal;

namespace FastRemote.App;

internal sealed class SshTab : Tab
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
    private CancellationTokenSource? _stop;
    private Trial.Connection? _trial;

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
        _view = new TerminalView(Send) { Typed = text => { if (MayType()) Send(text); }, MayPaste = MayPaste };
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
        _tools = [Tool("尋找", "尋找（Ctrl+Shift+F）", OpenFind), Tool("常用指令", "常用指令（Ctrl+Shift+P）", OpenSnippets)];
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
    public bool ShowsTerminal => _screen.IsVisible;
    /// <summary>For the self-test.</summary>
    public FindBar Finder => _find;
    public SnippetList Snippets => _snippets;

    /// <summary>The host as the list has it now.</summary>
    private Host Listed => Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) ?? Host;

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
        if (snippet.RunNow && Book.Now.PlaceOf(Listed) == Place.Production)
        {
            var whole = new ScrollViewer { MaxHeight = 170, Content = new SelectableTextBlock { Text = snippet.Text, FontFamily = Look.Fixed, TextWrapping = Avalonia.Media.TextWrapping.Wrap } };
            if (Window.Current != this || !await Ask.Show(Window.Front, $"在「{Host.Name}」直接執行「{snippet.Name}」？", "這是正式環境。指令送出後會立刻執行。", "執行", danger: true, more: whole)) return;
        }
        else if (Paste.Lines(snippet.Text) > 1)
        {
            bool before;
            using (_view.Enter()) before = _view.Text.BracketedPaste;
            if (!await MayPaste(snippet.Text, before, careful: true)) return;
        }
        // After a question this can be another tab, or another connection, or none.
        if (Window.Current != this || State != TabState.Connected || !ReferenceEquals(link, _link)) return;
        bool bracketed;
        using (_view.Enter()) bracketed = _view.Text.BracketedPaste;
        _view.ScrollTo(0);
        _view.Send(Paste.Prepare(snippet.Text, bracketed) + (snippet.RunNow ? "\r" : ""));
    }

    private bool MayType() => !OperatingSystem.IsWindows() || !Window.SearchBox.IsVisible && !Keyboard.IsHeld;

    protected override Control Screen => _screen;
    public TerminalView View => _view;

    /// <summary>For the self-test: shows output that no server sent.</summary>
    public void Pretend(string output)
    {
        using (_view.Enter()) _parser.Take(Encoding.UTF8.GetBytes(output));
        _find.Stale();
        ShowScreen();
        Set(TabState.Connected, "已連線");
        _view.Redraw();
    }

    protected override async void ConnectNow()
    {
        End();
        var stop = _stop = new CancellationTokenSource();
        try { await SignIn(stop.Token); }
        catch (OperationCanceledException) { /* The tab was closed. */ }
        // A late failure of an attempt that was cancelled or replaced says nothing about the one after it.
        catch (SshFailure failure) { if (!stop.IsCancellationRequested) ShowFailure(failure); }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            if (stop.IsCancellationRequested) return;
            ShowCard("無法連線", problem.Message, Again());
            Set(TabState.Ended, "無法連線");
        }
    }

    private async Task SignIn(CancellationToken stop)
    {
        if (Book.Now.HasTwoServers(Host.Address, Host.RealPort))
        {
            ShowCard("這台主機記下了兩個不同的身分", "清單裡同一個位址和連接埠有兩個不同的指紋，FastRemote 不會替您挑一個，所以沒有連線，也沒有送出帳號或密碼。請向主機管理員確認後清除舊紀錄，下次連線時重新核對指紋。", ForgetButton(), Again());
            Set(TabState.Ended, "身分不明確");
            return;
        }
        bool IsWanted() => !stop.IsCancellationRequested;
        var answer = await Credentials(IsWanted);
        stop.ThrowIfCancellationRequested();
        if (answer is not { } sign)
        {
            if (!IsListed) SayDeleted();
            else NotConnected("沒有送出任何帳號或密碼。");
            return;
        }
        var (account, saved) = sign;
        if (saved && !await MayTry(account!, IsWanted)) return;
        string? passphrase = null;
        byte[]? password = null;
        try
        {
            var user = Another ? Typed : account?.User;
            if (saved && OperatingSystem.IsWindows()) password = Secrets.Open(account!.Secret!, account.Id.ToString());
            else if (Another || Host.KeyFile is null || user is null)
            {
                while (!Window.MayAsk(this))
                    if (!await WaitToAsk("登入這台主機需要帳號或密碼。", account, false, IsWanted)) return;
                if (await PasswordWindow.Ask(Window.Front, Host, user, withPassword: Another || Host.KeyFile is null) is not { } typed) { stop.ThrowIfCancellationRequested(); NotConnected("沒有送出任何帳號或密碼。"); return; }
                (user, password) = (typed.User, typed.Password);
                if (Another) Typed = user;
            }
            stop.ThrowIfCancellationRequested();
            _trial = Trial.Begin("SSH");

            while (true)
            {
                // The turn was given up if a question had to wait. Without one this goes straight on.
                if (saved && !await MayTry(account!, IsWanted)) return;
                ShowCard("連線中", $"{Host.Address}，連接埠 {Host.RealPort}", Look.Button("取消", () => { _stop?.Cancel(); NotConnected("已取消。"); }));
                Set(TabState.Connecting, "連線中");
                int columns, rows;
                using (_view.Enter()) (columns, rows) = (_view.Text.Columns, _view.Text.Rows);
                // Each time round, directly before the password is handed over.
                if (saved && !MayStillSendHere(account!)) return;
                var settings = new SshSettings
                {
                    Host = Host.Address, Port = Host.RealPort, User = user!, Password = password is { Length: > 0 } ? password : null, KeyFile = Another ? null : Host.KeyFile, KeyPassphrase = passphrase,
                    Columns = columns, Rows = rows,
                };
                var keys = new HostKeys(Book.Now.Servers.Where(s => s.Kind != CertificateRule.Kind).Select(s => new HostKey(s.Host, s.Port, s.Kind, s.Fingerprint)));
                HostKey? shown = null;
                try
                {
                    _trial.Asked ??= _trial.Clock.ElapsedMilliseconds;
                    // The first look at a new server ends before anything secret is sent. The person decides in peace.
                    var terminal = await Task.Run(() => SshTerminal.Open(settings, keys, key => { shown = key; return false; }, stop), CancellationToken.None);
                    if (stop.IsCancellationRequested) { terminal.Dispose(); return; }
                    Begin(terminal);
                    return;
                }
                catch (SshFailure failure) when (failure.Problem == SshProblem.ServerNotAccepted && shown is not null)
                {
                    stop.ThrowIfCancellationRequested();
                    var state = await AcceptServer(shown, account, saved, IsWanted);
                    stop.ThrowIfCancellationRequested();
                    if (state is null) return;
                    // Another identity was accepted for this address while the question was open.
                    if (state == ServerState.Changed) throw new SshFailure(SshProblem.ServerChanged, "Another key is known for this address.");
                    if (state == ServerState.New) { NotConnected("沒有接受這台主機的身分，也沒有送出密碼。"); return; }
                    stop.ThrowIfCancellationRequested();
                }
                catch (SshFailure failure) when (failure.Problem == SshProblem.KeyFileLocked)
                {
                    stop.ThrowIfCancellationRequested();
                    while (!Window.MayAsk(this))
                        if (!await WaitToAsk("金鑰檔需要密碼。", account, saved, IsWanted)) return;
                    if (await PasswordWindow.Passphrase(Window.Front, Host, again: passphrase is not null) is not { } typed) { NotConnected("金鑰檔沒有開啟。"); return; }
                    passphrase = typed;
                    stop.ThrowIfCancellationRequested();
                }
                catch (SshFailure failure) when (failure.Problem == SshProblem.WrongSignIn && saved && !stop.IsCancellationRequested)
                {
                    Refuse(account!);
                    throw;
                }
            }
        }
        finally { if (password is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(password); }
    }

    /// <summary>New when the server is not accepted, null when the question is not wanted any more.</summary>
    private async Task<ServerState?> AcceptServer(HostKey key, Account? account, bool saved, Func<bool> isWanted)
    {
        var server = new KnownServer(key.Host, key.Port, key.Kind, key.Fingerprint);
        while (!Window.MayAsk(this))
            if (!await WaitToAsk("第一次連到這台主機，要請您核對主機的身分。", account, saved, isWanted)) return null;
        // Another tab can have accepted this address while this one waited.
        if (Book.Now.StateOf(server) is var known and not ServerState.New) return known;
        var good = await Ask.Show(Window.Front, "第一次連到這台主機", $"請和主機管理員核對指紋，確認沒有連到假的主機。之後指紋不同就會停止連線。", "指紋正確，連線", careful: true,
            more: Look.Column(6, Look.Text($"{key.Host}，連接埠 {key.Port}", Look.Quiet), Fingerprint(key)));
        if (!good) return ServerState.New;
        // Against the list as it is now: another tab can have accepted this address while the question was open.
        await Window.Change(() => Book.Change(i => i.WithServer(server)));
        // One that could not be saved is not accepted: nothing is sent, and the question does not come round again and again.
        return Book.Now.StateOf(server);
    }

    private static SelectableTextBlock Fingerprint(HostKey key) => new() { Text = $"{key.Kind}\nSHA256:{key.Fingerprint}", FontFamily = Look.Fixed, TextWrapping = Avalonia.Media.TextWrapping.Wrap };

    private void NotConnected(string text)
    {
        ShowCard("尚未連線", text, Again("連線"));
        Set(TabState.Ended, "尚未連線");
    }

    private void ShowFailure(SshFailure failure)
    {
        var (title, text) = failure.Problem switch
        {
            SshProblem.WrongSignIn => ("登入被拒絕", "主機不接受這組帳號、密碼或金鑰。密碼只送出一次，不會自動重試。"),
            SshProblem.ServerChanged => ("主機身分和上次不同，已停止連線", "可能是主機重灌過，也可能有人冒充這台主機。沒有送出帳號或密碼。請先向主機管理員確認。"),
            SshProblem.Unreachable => ("主機沒有回應", "可能是主機關機、位址或連接埠不對，或被防火牆擋下。"),
            SshProblem.NoCommonSecurity => ("主機的加密方式太舊", "這台主機只提供已知有弱點的加密方式，所以沒有連線。請管理員更新主機的 SSH。"),
            SshProblem.KeyFile => ("金鑰檔無法使用", "找不到金鑰檔，或格式不支援。"),
            _ => ("無法連線", failure.Message),
        };
        if (failure.Problem == SshProblem.ServerChanged) ShowCard(title, text, ForgetButton(), Again());
        else ShowCard(title, text, Again());
        NothingSent = !failure.SignInBegan;
        if (_trial is not null) _trial.End = failure.Problem.ToString();
        Set(TabState.Ended, title);
    }

    private Button ForgetButton() => Look.Button("主機已重灌，重新確認身分", Forget);

    private async void Forget()
    {
        // Only from the card that the person sees.
        if (Window.Current != this) return;
        if (!await Ask.Show(Window.Front, "忘記這台主機原本的身分？", $"只有在管理員確認 {Host.Address} 已重灌或更換金鑰時才這樣做。下次連線會請您核對新的指紋。", "已向管理員確認", danger: true)) return;
        await Window.Change(() =>
        {
            Book.Change(i => i.WithoutServers(Host.Address, Host.RealPort));
            Connect();
        });
    }

    // The open connection

    private void Begin(SshTerminal terminal)
    {
        var link = _link = new Link(terminal);
        using (_view.Enter()) _parser.Take("\ec"u8);
        _trial!.SignedIn = _trial.Clock.ElapsedMilliseconds;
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

    /// <summary>For the self-test: a server that sends the same thing as fast as it can.</summary>
    public Task Flood(string what, CancellationToken stop)
    {
        var bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(what, 32 * 1024 / what.Length)));
        return Task.Run(() => { while (!stop.IsCancellationRequested) Show(bytes); }, CancellationToken.None);
    }

    private void ReadAll(Link link)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            while (link.Terminal.Read(buffer) is > 0 and var count)
            {
                Show(buffer.AsSpan(0, count));
            }
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { /* However it ended, it is over. */ }
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(link, _link)) return;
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
        var production = Book.Now.PlaceOf(Host) == Place.Production;
        // The clipboard is read a moment after the key, and the person can have gone to another tab since.
        if (Window.Current != this) return Task.FromResult(false);
        if (bracketed && !production) return Task.FromResult(true);
        var lines = Paste.Lines(text);
        var preview = new SelectableTextBlock { Text = string.Join('\n', Paste.Prepare(text, false).Split('\r').Take(8)), FontFamily = Look.Fixed, MaxHeight = 170 };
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

    private void End()
    {
        _stop?.Cancel();
        if (_link is not { } link) return;
        _link = null;
        link.Resize?.Stop();
        link.Out.Writer.TryComplete();
        // Saying goodbye can take a while when the server is gone.
        Task.Run(link.Terminal.Dispose);
    }

    protected override void CancelAttempt()
    {
        End();
        if (_trial is not null) _trial.End = "已取消";
    }

    public override void Close()
    {
        _find.Close();
        End();
    }
}
