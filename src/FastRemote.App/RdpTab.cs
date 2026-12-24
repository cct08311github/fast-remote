using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Threading;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.App;

[SupportedOSPlatform("windows")]
internal sealed class RdpTab : Tab
{
    private readonly RemoteView _view = new();
    private RdpProcess? _process;
    private ConnectionSettings? _next;
    private Trial.Connection? _trial;
    private Account? _account;
    private bool _savedPassword, _wanted, _wasIn, _mayType;
    private int _turn;
    private CredentialCard? _asking;

    public RdpTab(MainWindow window, Host host) : base(window, host)
    {
        Content.Children.Insert(0, _view);
        _view.Made += () => { _view.AllowInput(_mayType); Start(); };
        _view.Sized += Place;
        _view.GotKeyboard += () =>
        {
            if (Window.Current != this) return;
            Keyboard.Note("TakeKeyboard, called for the focus on the place of the picture");
            TakeKeyboard();
        };
    }

    protected override Control Screen => _view;

    protected override async void ConnectNow()
    {
        try
        {
            EndProcess();
            (_wanted, _next) = (false, null);
            var turn = ++_turn;
            // A question that is still open belongs to the try before this one.
            _asking?.Drop();
            // The remote desktop gets the size of its place, which the layout gives a moment after the tab is made. A tab
            // behind another one or in a minimized window may get none, so this does not wait for long.
            for (var i = 0; i < 40 && LaidOut() is null; i++) await Task.Delay(50);
            if (turn != _turn) return;
            var answer = await Credentials();
            // The tab was closed or connected again while the question was open.
            if (turn != _turn) return;
            if (answer is not { } sign)
            {
                ShowCard("尚未連線", "沒有送出任何帳號或密碼。", Again("連線"));
                Set(TabState.Ended, "尚未連線");
                return;
            }
            var (account, saved) = sign;
            // The control never connects without a user name and a password: Windows would ask for them itself. Without a
            // saved one that may be sent, the program asks.
            TypedSignIn? typed = null;
            if (!saved || account!.User.Length == 0)
            {
                saved = false;
                typed = await AskHere(account);
                if (turn != _turn) return;
                if (typed is null)
                {
                    ShowCard("尚未連線", "沒有送出任何帳號或密碼。", Again("連線"));
                    Set(TabState.Ended, "尚未連線");
                    return;
                }
                // The password was typed for the address that was shown, not for one that has been written since.
                if (Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) is not { } listed)
                {
                    ShowCard("沒有送出密碼", "這台主機已經從清單刪除。");
                    Set(TabState.Ended, "已刪除");
                    return;
                }
                if (listed.Protocol != Host.Protocol || listed.Address != Host.Address || listed.RealPort != Host.RealPort) { Connect(); return; }
                if (typed.Keep && Keep(typed) is { } kept) (account, saved, typed) = (kept, true, null);
            }
            if (saved && !await MayTry(account!, () => turn == _turn)) return;
            (_account, _savedPassword, _wasIn) = (account, saved, false);
            _next = new ConnectionSettings
            {
                Host = Host.Address, Port = Host.RealPort, User = typed?.User ?? account!.User, Domain = typed?.Domain ?? account!.Domain,
                AccountId = (typed?.Id ?? account!.Id).ToString(), ProtectedPassword = typed?.Secret ?? account!.Secret,
            };
            if (typed is not null) NothingSent = false;
            _trial = Trial.Begin("RDP");
            _wanted = true;
            Set(TabState.Connecting, "連線中");
            ShowScreen();
            Start();
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Fail(problem.Message); }
    }

    /// <summary>
    /// Asks inside this tab. A tab behind takes no keyboard with that. The tab in front only takes it when the person has
    /// just opened this host and has done nothing since; else it gets it from a click.
    /// </summary>
    private async Task<TypedSignIn?> AskHere(Account? account)
    {
        var asking = _asking = new CredentialCard(account);
        var domain = account?.Domain is { Length: > 0 } given ? $"，網域 {given}" : "";
        ShowCard($"登入 {Host.Address}", $"連接埠 {Host.RealPort}{domain}。密碼只送出一次；沒有勾選儲存就只用在這次連線。", asking.View);
        Set(TabState.Ended, "等待帳號密碼");
        Dispatcher.UIThread.Post(() => { if (_asking == asking && Window.MayAskForKeyboard(this)) asking.Focus(); }, DispatcherPriority.Background);
        var typed = await asking.Answer;
        if (_asking == asking) _asking = null;
        return typed;
    }

    /// <summary>
    /// Stores the typed password encrypted, with the account of this host or a new one, and approves this address, which
    /// the person saw when typing.
    /// </summary>
    private Account? Keep(TypedSignIn typed)
    {
        if (Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) is not { } host) return null;
        var account = Book.Now.AccountOf(host);
        var isSame = account is { Protocol: Protocol.Rdp } && string.Equals(account.User, typed.User, StringComparison.OrdinalIgnoreCase) && string.Equals(account.Domain, typed.Domain, StringComparison.OrdinalIgnoreCase);
        var id = isSame ? account!.Id : typed.Id;
        // Encrypted anew, because an encrypted password belongs to the account that it was made for.
        var plain = Secrets.Open(typed.Secret, typed.Id.ToString());
        var text = new char[System.Text.Encoding.UTF8.GetCharCount(plain)];
        byte[] secret;
        try
        {
            System.Text.Encoding.UTF8.GetChars(plain, text);
            secret = Secrets.Protect(text, id.ToString());
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain);
            Array.Clear(text);
        }
        var next = isSame ? account! with { Secret = secret, Refused = false } : new Account { Id = id, Name = typed.User, User = typed.User, Domain = typed.Domain, Protocol = Protocol.Rdp, Secret = secret };
        // In one step, so that the new password is never saved while another host may still get it without a question.
        Book.Change(i => i.WithTypedPassword(next, host.Id));
        Window.SignIns.NewPassword(id);
        Host = Book.Now.Hosts.First(h => h.Id == Host.Id);
        return next;
    }

    private void Fail(string text)
    {
        ShowCard("無法連線", text, Again());
        Set(TabState.Ended, "無法連線");
    }

    /// <summary>Starts when there is both a place for the picture and something to connect to, whichever comes last.</summary>
    private void Start()
    {
        if (!_wanted || _view.Window == 0 || _process is not null || _next is not { } settings) return;
        _wanted = false;
        try
        {
            var (width, height) = LaidOut() ?? WorkingArea();
            RdpProcess? mine = null;
            mine = new RdpProcess(new SessionCommand("open") { Parent = _view.Window, Width = width, Height = height, Scale = Scale },
                report => { if (ReferenceEquals(mine, _process)) Happened(report); });
            _process = mine;
            Keyboard.Expect();
            _trial!.ProcessId = mine.Id;
            mine.Send(new SessionCommand("connect") { Settings = settings });
            // The encrypted password is not needed here any more.
            _next = null;
        }
        catch (Exception problem) when (problem is System.ComponentModel.Win32Exception or InvalidOperationException) { Fail(problem.Message); }
    }

    /// <summary>In pixels, the size of the place for the picture. Null until the layout has given it one.</summary>
    private (int Width, int Height)? LaidOut()
    {
        var (width, height) = ((int)Math.Round(Content.Bounds.Width * Window.RenderScaling), (int)Math.Round(Content.Bounds.Height * Window.RenderScaling));
        return width >= 200 && height >= 200 ? (width, height) : null;
    }

    private (int Width, int Height) WorkingArea() =>
        (Window.Screens.ScreenFromWindow(Window) ?? Window.Screens.Primary)?.WorkingArea is { } area ? (area.Width, area.Height) : (1280, 800);

    private int Scale => (int)Math.Round(Window.RenderScaling * 100);

    private void Place()
    {
        var (width, height) = _view.Size;
        // A window that is made small, or hidden, does not change the size of the remote desktop. Nor does a place that
        // the layout has not reached yet.
        if (width >= 50 && height >= 50 && (width, height) != (RemoteView.FirstSize, RemoteView.FirstSize))
            _process?.Send(new SessionCommand("move") { Width = width, Height = height, Scale = Scale });
    }

    private void Happened(SessionEvent report)
    {
        switch (report.Kind)
        {
            case "ready": Trial.RdpVersion = report.Text ?? ""; Place(); break;
            case "asked": _trial!.Asked = _trial.Clock.ElapsedMilliseconds; break;
            case "signed in" when ReportRule.SignedIn(State == TabState.Connecting):
                _wasIn = true;
                _trial!.SignedIn = _trial.Clock.ElapsedMilliseconds;
                Set(TabState.Connected, "已連線");
                // Not while a search or a question is in front. The main window gives the keyboard on when it comes back.
                if (Window.Current == this && Window.IsActive)
                {
                    Keyboard.Note("TakeKeyboard, called for a finished sign-in");
                    TakeKeyboard();
                }
                break;
            case "dialog shown":
                IsAsking = true;
                Keyboard.Expect();
                Set(State, "請用滑鼠點一下 Windows 的提示");
                break;
            case "dialog closed":
                IsAsking = false;
                Set(State, State == TabState.Connected ? "已連線" : "連線中");
                break;
            case "prompt shown" or "prompt answered" or "prompt closed" or "ime window": TestPrompt = report; break;
            case "focus":
                if (OperatingSystem.IsWindows() && _process is { } asked) Keyboard.FocusReported(asked, report.Code != 0, report.Text);
                break;
            case "shortcut":
                if (OperatingSystem.IsWindows() && ReportRule.Shortcut(Window.Current == this, Keyboard.Owner() == ProcessId)) Window.Shortcut(report.Code, report.Extended != 0);
                break;
            case "disconnected":
                var wasConnecting = State == TabState.Connecting;
                EndProcess();
                // These codes mean that there was no connection at all. A timeout is not one: it can come after the password.
                NothingSent = !_wasIn && report.Code is (260 or 520 or 516);
                var (title, text, wrongPassword) = RdpReasons.Explain(report.Code, report.Extended, _wasIn, _savedPassword);
                if (ReportRule.Refuses(wrongPassword, wasConnecting, _savedPassword) && _account is { } tried) Refuse(tried);
                _account = null;
                _trial!.End = $"{report.Code}/{report.Extended}";
                ShowCard(title, text, Again());
                Set(TabState.Ended, title);
                break;
            case "problem" or "fatal":
                EndProcess();
                _trial!.End = report.Kind;
                Fail($"Windows 的遠端桌面元件回報錯誤（{report.Code}）。{report.Text}");
                break;
            case "ended":
                EndProcess();
                _trial!.End = "程序中止";
                ShowCard("這條連線停止運作", "其他連線不受影響。遠端主機上的工作通常還在，重新連線就會看到。", Again());
                Set(TabState.Ended, "停止運作");
                break;
        }
    }

    public override void TakeKeyboard()
    {
        if (_process is { } process) Keyboard.There(process);
    }

    public override void MayHaveKeyboard(bool allowed) => _view.AllowInput(_mayType = allowed);

    public int ProcessId => _process?.Id ?? 0;

    /// <summary>The window inside the main window that the picture is in. It can have the keyboard itself.</summary>
    public nint Holder => _view.Window;

    /// <summary>Whether Windows is asking something for this connection.</summary>
    public bool IsAsking { get; private set; }

    /// <summary>The open question for a user name and a password, for the self-test.</summary>
    public CredentialCard? Asking => _asking;

    /// <summary>For the self-test: what the made-up prompt of the connection said last.</summary>
    public SessionEvent? TestPrompt { get; private set; }

    /// <summary>For the self-test, in pixels.</summary>
    public (int Width, int Height) HolderSize => _view.Size;

    /// <summary>For the self-test.</summary>
    public void Send(SessionCommand command) => _process?.Send(command);

    private void EndProcess()
    {
        if (_process is null) return;
        Keyboard.Forget(_process);
        _process.Dispose();
        (_process, IsAsking) = (null, false);
        if (Window.Current == this && Window.IsActive) Window.TakeKeyboardBack();
    }

    public override void Close()
    {
        _turn++;
        _asking?.Drop();
        (_wanted, _next) = (false, null);
        EndProcess();
    }
}

/// <summary>Says in words why a connection ended. The numbers are from Microsoft's page about ExtendedDisconnectReasonCode and OnDisconnected.</summary>
internal static class RdpReasons
{
    public static (string Title, string Text, bool WrongPassword) Explain(int code, int extended, bool wasIn, bool saved) => (code, extended) switch
    {
        (2055, _) => ("登入被拒絕", saved ? "主機不接受這組帳號或密碼。密碼只送出一次，不會自動重試。" : "主機不接受這組帳號或密碼。", true),
        (2567, _) => ("登入被拒絕", "主機上沒有這個帳號。", true),
        (2823, _) => ("登入被拒絕", "這個帳號已停用。", false),
        (3335, _) => ("登入被拒絕", "這個帳號目前被鎖定。請等鎖定時間過後，或請管理員解鎖。", true),
        (3591 or 3079, _) => ("登入被拒絕", "這個帳號已過期，或不能在這個時間登入。", false),
        (3847 or 4615, _) => ("密碼已過期", "主機要求先更改密碼。", true),
        (260 or 520, _) => ("找不到主機", "這個名稱查不到位址。請確認主機位址。", false),
        (264 or 516 or 1796, _) => ("主機沒有回應", "可能是主機關機、位址或連接埠不對，或被防火牆擋下。", false),
        (_, 5) => ("連線被其他人接手", "同一個帳號從別的電腦連上了這台主機。", false),
        (_, 6) => ("主機資源不足", "遠端主機的記憶體不足。", false),
        (_, 7 or 2) => ("已由管理員中斷", "遠端主機的管理工具中斷了這條連線。", false),
        (_, 3) => ("閒置太久", "遠端主機因為閒置而中斷。", false),
        (_, 4) => ("登入時間超過限制", "遠端主機中斷了這條連線。", false),
        (_, 11 or 12) => ("已登出", "遠端主機上的工作階段已結束。", false),
        (1 or 2 or 3, _) when wasIn => ("連線已結束", "連線正常結束。", false),
        (2308 or 2822 or 3080, _) => ("連線中斷", "網路中斷，或主機正在重新開機。", false),
        _ => (wasIn ? "連線中斷" : "無法連線", $"Windows 回報的代碼是 {code}／{extended}。{(saved && !wasIn ? "儲存的密碼只會送給支援網路層級驗證（NLA）的主機。如果這台不支援，請為它選一個不儲存密碼的帳號。" : "")}", false),
    };
}
