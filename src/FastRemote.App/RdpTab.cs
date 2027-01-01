using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Threading;
using Fast.Log;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.App;

[SupportedOSPlatform("windows")]
internal sealed partial class RdpTab : Tab
{
    /// <summary>The card of a connection that was ended for taking the keyboard, or for keeping it, also because it hangs.</summary>
    public const string GrabbingTitle = "這條連線占用鍵盤，已為您中止";
    public const string CoveringTitle = "這條連線一再遮住識別列，已為您中止";
    private const string UnseenTitle = "無法確認識別列沒有被遮住";
    public const string NoRoomTitle = "連線的視窗放不下";
    private readonly RemoteView _view = new();
    private RdpProcess? _process;
    private CancellationTokenSource? _starting;
    internal enum SizeResult { Sized, TimedOut, Cancelled }
    private TaskCompletionSource<SizeResult>? _firstLayout;
#if FASTREMOTE_CHECKS
    private string _layoutAfter = "pending", _certificateAfter = "pending", _readyAfter = "pending";
    internal string StartPhases => $"from attempt: layout={_layoutAfter}, certificate={_certificateAfter}, ready={_readyAfter}";
    private static string Elapsed(long began) => $"{System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds:0.0} ms";
#endif
    private ConnectionSettings? _next;
    // Keep just the name for the pane. The account in the list can change during this session.
    private string? _sessionUser;
    public override string? SignedInUser => State == TabState.Ended ? null : _sessionUser;
    private Trial.Connection? _trial;
    private Account? _account;
    // _sentCtrlAltDel: one refusal may be reported for what was sent last.
    private bool _savedPassword, _wanted, _wasIn, _mayType, _sentCtrlAltDel;
    private int _turn;
    private string? _failure;
    private CredentialCard? _asking;
    private ConnectLimit _limit = new();
    private readonly DispatcherTimer _limitLook;

    public RdpTab(MainWindow window, Host host) : base(window, host)
    {
        Content.Children.Insert(0, _view);
        Content.SizeChanged += (_, _) =>
        {
            if (_firstLayout is { } waiting && LaidOut() is not null) waiting.TrySetResult(SizeResult.Sized);
        };
        _limitLook = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => CheckLimit());
        _limitLook.Stop();
        _view.Made += () => { _view.AllowInput(_mayType); Start(); };
        _view.Sized += Place;
        _view.Pressed += () => Window.ChoosePlace(this);
        _view.GotKeyboard += () =>
        {
            if (Window.Current != this) return;
            Keyboard.Note("TakeKeyboard, called for the focus on the place of the picture");
            TakeKeyboard();
        };
    }

    protected override Control Screen => _view;

    private static string DisplayUser(string user, string domain) => domain.Length > 0 ? $"{domain}\\{user}" : user;

    protected override void ConnectNow() => StartAttempt(null);

    private async void StartAttempt(RdpReturn? request)
    {
        var handedToStart = false;
        try
        {
            var began = System.Diagnostics.Stopwatch.GetTimestamp();
            EndWait();
            EndProcess();
            (_wanted, _next) = (false, null);
            _cameBack = request is not null;
            if (request is not null)
            {
                _trial = null;
                _waiting = request;
                _waitTime.Restart();
                Sharing = "";
            }
            var turn = ++_turn;
            // A question that is still open belongs to the try before this one.
            _asking?.Drop();
            _looking?.Cancel();
            // An address that says by itself where it leads is refused before anything is looked at or asked.
            if (IsContained && LoopbackRule.IsWritten(Host.Address))
            {
                SayLoopback();
                return;
            }
#if FASTREMOTE_CHECKS
            _layoutAfter = _certificateAfter = _readyAfter = "pending";
#endif
            var layout = await WaitForSize();
            if (turn != _turn || layout == SizeResult.Cancelled) return;
#if FASTREMOTE_CHECKS
            _layoutAfter = layout == SizeResult.Sized ? Elapsed(began) : $"timeout after {Elapsed(began)}";
#endif
            if (!await CheckCertificate(turn) || !Wanted(turn)) return;
#if FASTREMOTE_CHECKS
            _certificateAfter = Elapsed(began);
#endif
            // Stop counting network time but keep the target bound through dialogs, the sign-in queue and Start.
            _waitTime.Stop();
            var answer = await Credentials(() => Wanted(turn));
            // The tab was closed or connected again while the question was open.
            if (!Wanted(turn)) return;
            if (answer is not { } sign)
            {
                if (!IsListed) { SayDeleted(); return; }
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
                if (!Wanted(turn)) return;
                if (typed is null)
                {
                    ShowCard("尚未連線", "沒有送出任何帳號或密碼。", Again("連線"));
                    Set(TabState.Ended, "尚未連線");
                    return;
                }
                if (Another) Typed = DisplayUser(typed.User, typed.Domain);
                // The password was typed for the address that was shown, not for one that has been written since.
                if (Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) is not { } listed)
                {
                    ShowCard("沒有送出密碼", "這台主機已經從清單刪除。");
                    Set(TabState.Ended, "已刪除");
                    return;
                }
                if (listed.Protocol != Host.Protocol || listed.Address != Host.Address || listed.RealPort != Host.RealPort) { RestartAfterChange(); return; }
                if (typed.Keep && Keep(typed) is { } kept) (account, saved, typed) = (kept, true, null);
            }
            if (!Wanted(turn)) return;
            if (saved && !await MayTry(account!, () => Wanted(turn), waitingForProcess: true)) return;
            if (!Wanted(turn)) return;
            (_account, _savedPassword, _wasIn) = (account, saved, false);
            _next = new ConnectionSettings
            {
                Host = Host.Address, Port = Host.RealPort, User = typed?.User ?? account!.User, Domain = typed?.Domain ?? account!.Domain,
                AccountId = (typed?.Id ?? account!.Id).ToString(), ProtectedPassword = typed?.Secret ?? account!.Secret,
            };
            _trial = Trial.Begin("RDP");
            _trial.Attempt = began;
            _wanted = true;
            Set(TabState.Connecting, "連線中");
            if (!Wanted(turn)) return;
            ShowScreen();
            handedToStart = true;
            Start();
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            ErrorLog.Error(Stage.StartRdp, problem);
            Fail(problem.Message);
        }
        finally { if (!handedToStart && request is not null && request == _waiting) EndWait(); }
    }

    /// <summary>
    /// Asks inside this tab. A tab behind takes no keyboard with that. The tab in front only takes it when the person has
    /// just opened this host and has done nothing since; else it gets it from a click.
    /// </summary>
    private async Task<TypedSignIn?> AskHere(Account? account)
    {
        var asking = _asking = new CredentialCard(account, mayKeep: !Another);
        if (Another) asking.User.Text = Typed ?? "";
        var domain = account?.Domain is { Length: > 0 } given ? $"，網域 {given}" : "";
        // With another account for once nothing can be saved, and the card shows no box for it.
        var use = Another ? "密碼只送出一次，只用在這次連線。" : "密碼只送出一次；沒有勾選儲存就只用在這次連線。";
        ShowCard($"登入 {Host.Address}", $"連接埠 {Host.RealPort}{domain}。{use}", asking.View);
        Set(TabState.Ended, "等待帳號密碼");
        Dispatcher.UIThread.Post(() => { if (_asking == asking && Window.MayAskForKeyboard(this)) asking.Focus(); }, DispatcherPriority.Background);
        var typed = await asking.Answer;
        if (_asking == asking) _asking = null;
        // The card closed the picture to input.
        Window.AllowKeyboard();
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
        if (_waiting is { } request && (!typed.Keep || !request.ExpectKept(Book.Now, next, Window.SignIns.IsRefused)))
        {
            StopWait("連線資料已變更，請重新確認。");
            return null;
        }
        // In one step, so that the new password is never saved while another host may still get it without a question.
        Book.Change(i => i.WithTypedPassword(next, host.Id));
        Window.SignIns.NewPassword(id);
        Host = Book.Now.Hosts.First(h => h.Id == Host.Id);
        return next;
    }

    protected override void CancelAttempt()
    {
        _turn++;
        EndWait();
        _looking?.Cancel();
        (_wanted, _next, _account) = (false, null, null);
        EndProcess();
        if (_trial is not null) _trial.End = "已取消";
    }

    private void Fail(string text)
    {
        ShowCard("無法連線", text, Again());
        Set(TabState.Ended, "無法連線");
    }

    /// <summary>Starts when there is both a place for the picture and something to connect to, whichever comes last.</summary>
    private async void Start()
    {
        if (!_wanted || _view.Window == 0 || _process is not null || _next is not { } settings) return;
        (_wanted, _next) = (false, null);
        var turn = _turn;
        using var starting = _starting = new CancellationTokenSource();
        try
        {
            using var next = await RdpProcess.Start.ForTab(Window.Standby, starting.Token);
#if FASTREMOTE_CHECKS
            if (_windowOnly) await Task.Yield();
#endif
            // The tab may have closed, started over or moved to another window while the process was starting.
            if (turn != _turn || starting.IsCancellationRequested) return;
            if (_view.Window == 0)
            {
                (_wanted, _next) = (true, settings);
                return;
            }
            if (!Wanted(turn)) return;
            if (_savedPassword && !MayStillSendHere(_account!)) return;
            if (!IsStillAt(settings.Host, settings.Port)) return;
            if (!IsChecked(settings.Host, settings.Port)) { RestartAfterChange(); return; }
            // Here and not when the sign-in was decided on: what is shared is what the list says as it goes out.
            settings = settings.With(Book.Now.SettingsToSend(Host));
            _sessionUser = DisplayUser(settings.User, settings.Domain);
            Sharing = SettingText.Sharing(settings.Clipboard, settings.Printers, settings.SerialPorts, settings.SmartCards, settings.Drives);
            // For the status line.
            Set(State, Detail);
            if (turn != _turn || starting.IsCancellationRequested) return;
            string? recordedHost = null;
            if (_checked?.Accepted is { } accepted)
            {
                ControlRecord.Write(settings.Host, accepted);
                // The connection process reads it back before it connects.
                settings = settings with { Certificate = accepted };
                recordedHost = settings.Host;
            }
            var (width, height) = LaidOut() ?? WorkingArea();
            RdpProcess? mine = null;
            mine = next.Open(new SessionCommand("open") { Parent = _view.Window, Width = width, Height = height, Scale = Scale },
                recordedHost, report => { if (ReferenceEquals(mine, _process)) Happened(report); });
            _process = mine;
            _limit = new ConnectLimit();
            _limitLook.Start();
            Keyboard.Expect();
            _trial!.ProcessId = mine.Id;
            _trial.PreparedAfter = next.PreparedAfter;
#if FASTREMOTE_CHECKS
            if (_windowOnly) return;
#endif
            if (!Wanted(turn) || starting.IsCancellationRequested) return;
            EndWait();
            NothingSent = false;
            mine.Send(new SessionCommand("connect") { Settings = settings });
        }
        catch (Exception problem) when (problem is not OutOfMemoryException && (turn != _turn || starting.IsCancellationRequested))
        {
            // This attempt is over and no longer owns the tab or its message.
        }
        catch (ContainerException problem)
        {
            ErrorLog.Error(Stage.StartRdp, problem);
            Fail(problem.Message + "FastRemote 不會用較少的保護連線。請重新啟動 FastRemote；如果一直出現，請確認這個 Windows 帳號的「應用程式容器」沒有被管理原則停用。");
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            EndProcess();
            ErrorLog.Error(Stage.StartRdp, problem);
            Fail(problem.Message);
        }
        finally
        {
            if (_starting == starting) _starting = null;
            if (turn == _turn && !_wanted && _waiting is not null) EndWait();
        }
    }

    // Resume outside the layout pass. A hidden or minimized tab may not get a size: Start reads the current
    // size again and uses the working area if necessary. A close or reconnect also wakes the old attempt.
    internal async Task<SizeResult> WaitForSize()
    {
        if (LaidOut() is not null) return SizeResult.Sized;
        var waiting = _firstLayout = new TaskCompletionSource<SizeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        try { return await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { return SizeResult.TimedOut; }
        finally { if (_firstLayout == waiting) _firstLayout = null; }
    }

    /// <summary>In pixels, the size of the place for the picture. Null until the layout has given it one.</summary>
    private (int Width, int Height)? LaidOut()
    {
        var (width, height) = ((int)Math.Round(Content.Bounds.Width * Home.RenderScaling), (int)Math.Round(Content.Bounds.Height * Home.RenderScaling));
        return width >= 200 && height >= 200 ? (width, height) : null;
    }

    private (int Width, int Height) WorkingArea() =>
        (Home.Screens.ScreenFromWindow(Home) ?? Home.Screens.Primary)?.WorkingArea is { } area ? (area.Width, area.Height) : (1280, 800);

    private int Scale => (int)Math.Round(Home.RenderScaling * 100);

    // The window that the tab is in, the main window or one of its own.
    private Avalonia.Controls.Window Home => TopLevel.GetTopLevel(Content) as Avalonia.Controls.Window ?? Window;

    private void Place()
    {
        var (width, height) = _view.Size;
        // A window that is made small, or hidden, does not change the size of the remote desktop. Nor does a place that
        // the layout has not reached yet.
        if (width >= 50 && height >= 50 && (width, height) != (RemoteView.FirstSize, RemoteView.FirstSize))
            _process?.Send(new SessionCommand("move") { Width = width, Height = height, Scale = Scale });
    }

    /// <summary>A connection that stays silent is ended by the program, because the control never does.</summary>
    private void CheckLimit()
    {
        if (_process is not { } process || State == TabState.Connected) return;
        if (!_limit.IsOver(Environment.TickCount64, () => Keyboard.ShowsPrompt(process.Id))) return;
        EndProcess();
        _account = null;
        _trial!.End = "沒有回應";
        ErrorLog.Error(Stage.RdpNoAnswer, 0);
        ShowCard(ConnectLimit.Title, ConnectLimit.Text, Again());
        Set(TabState.Ended, ConnectLimit.Title);
    }

#if FASTREMOTE_CHECKS
    private bool _windowOnly;

    /// <summary>Exercise the real tab and the control, without giving the child a destination or a connect command.</summary>
    public Trial.Connection CheckWindowOnly(string user = "", string domain = "")
    {
        if (!Program.IsSelfTest) throw new InvalidOperationException();
        CancelAttempt();
        _windowOnly = true;
        _checked = (Host.Address, Host.RealPort, null);
        _trial = Trial.Begin("RDP");
        _next = new ConnectionSettings { Host = Host.Address, Port = Host.RealPort, User = user, Domain = domain };
        _wanted = true;
        ShowScreen();
        Start();
        return _trial;
    }

    /// <summary>For the self-test: how the attempt ended, as the trial says it.</summary>
    public string? TrialEnd => _trial?.End;

    /// <summary>For the self-test: sees each report before the tab acts on it.</summary>
    public Action<SessionEvent>? Reported { get; set; }
#endif

    private void Happened(SessionEvent report)
    {
#if FASTREMOTE_CHECKS
        Reported?.Invoke(report);
#endif
        _limit.Report(report.Kind);
        switch (report.Kind)
        {
            case "ready":
#if FASTREMOTE_CHECKS
                if (_trial is { Attempt: > 0 } trial) _readyAfter = Elapsed(trial.Attempt);
#endif
                Trial.RdpVersion = report.Text ?? "";
                Place();
                break;
            case "asked":
                _trial!.Asked = _trial.Clock.ElapsedMilliseconds;
                _trial.FromAttempt = (long)System.Diagnostics.Stopwatch.GetElapsedTime(_trial.Attempt).TotalMilliseconds;
#if FASTREMOTE_CHECKS
                if (Program.IsSelfTest)
                {
                    Console.WriteLine($"fact RDP start: spare={_trial.PreparedAfter.HasValue}, prepared={_trial.PreparedAfter} ms, asked={_trial.Asked} ms, from attempt={_trial.FromAttempt} ms");
                    Console.WriteLine($"fact RDP phases {StartPhases}");
                }
#endif
                break;
            case "signed in" when ReportRule.SignedIn(State == TabState.Connecting):
                _wasIn = true;
                _trial!.SignedIn = _trial.Clock.ElapsedMilliseconds;
                Set(TabState.Connected, _cameBack ? "已重新連線" : "已連線");
                if (_cameBack) Window.Returned(this);
                // Not while a search or a question is in front. The main window gives the keyboard on when it comes back.
                if (Window.Current == this && Window.FrontIsActive)
                {
                    Keyboard.Note("TakeKeyboard, called for a finished sign-in");
                    TakeKeyboard();
                }
                break;
            case "certificate differs" when ReportRule.CertificateDiffers(State == TabState.Connecting):
                EndProcess();
                _account = null;
                // NothingSent stays false: the password was handed to that process, and its report is not trusted.
                _trial!.End = "憑證紀錄不符";
                ShowCard("沒有連線", "連線部分讀不到剛才核對過的憑證紀錄，或紀錄已經改變，所以停止連線。請再連線一次；如果一直出現，請確認沒有其他程式同時連到同一台主機。", Again());
                Set(TabState.Ended, "沒有連線");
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
#if FASTREMOTE_CHECKS
            // Only a connection of a self-test sends these; from another one they are not kept.
            case "prompt shown" or "prompt answered" or "prompt closed" or "prompt keys" or "ime window" or "fronted" or "bar window":
                if (RdpProcess.ForTests) TestPrompt = report;
                break;
#endif
            case "focus":
                if (OperatingSystem.IsWindows() && _process is { } asked) Keyboard.FocusReported(asked, report.Code != 0, report.Text);
                break;
            case "shortcut":
                if (OperatingSystem.IsWindows() && ReportRule.Shortcut(Window.Current == this, Keyboard.FocusOwner() == ProcessId)
                    && Keyboard.TakeShortcut(report.Code, report.Extended != 0)) Window.Shortcut(report.Code, report.Extended != 0);
                break;
            case "ctrl-alt-del failed" when State == TabState.Connected && _sentCtrlAltDel:
                _sentCtrlAltDel = false;
                _failure = $"沒有送出 Ctrl+Alt+Del（{report.Code}），連線沒有中斷";
                Set(State, _failure);
                break;
            case "disconnected":
                var endedTurn = _turn;
                var wasConnecting = State == TabState.Connecting;
                EndProcess();
                // These codes mean that there was no connection at all. A timeout is not one: it can come after the password.
                // Unlike with a record that differs, this goes by what the process says, so that a host that cannot be reached
                // does not stop the other tabs of its account. It decides only whether those go on to their own hosts.
                NothingSent = !_wasIn && report.Code is (260 or 520 or 516);
                var (title, text, wrongPassword) = RdpReasons.Explain(report.Code, report.Extended, _wasIn, _savedPassword,
                    // Asked only for the one code that it can explain.
#if FASTREMOTE_CHECKS
                    !RdpProcess.SignsInHere &&
#endif
                    report is { Code: 2308, Extended: 7 } && ThisComputer.Is(Host.Address));
                if (RdpReasons.ShouldLog(report.Code, report.Extended, wrongPassword))
                {
                    ErrorLog.Error(Stage.RdpDisconnected, report.Code);
                    if (report.Extended != 0) ErrorLog.Error(Stage.RdpDisconnectedMore, report.Extended);
                }
                if (ReportRule.Refuses(wrongPassword, wasConnecting, _savedPassword) && _account is { } tried) Refuse(tried);
                var resume = RdpReturn.CanResume(report.Code, report.Extended, _wasIn && State == TabState.Connected, _savedPassword, Another)
                    ? new RdpReturn(Host, _account, automatic: true) : null;
                _account = null;
                _trial!.End = $"{report.Code}/{report.Extended}";
                // An own address that is not a loopback one is not refused beforehand: not measured.
                if (LoopbackRule.IsOwnUnreached(report.Code, _wasIn, IsContained, () => ThisComputer.Is(Host.Address))) SayLoopback();
                else
                {
                    Offer(title, text, RdpReturn.MayOfferWait(report.Code, report.Extended));
                    Set(TabState.Ended, title);
                    if (endedTurn == _turn && resume is not null && Current(resume) && PrepareAttempt()) StartAttempt(resume);
                }
                break;
            case "problem" or "fatal":
                EndProcess();
                _trial!.End = report.Kind;
                // Only the number: the text comes from the connection process.
                ErrorLog.Error(Stage.RdpComponent, report.Code);
                Fail($"Windows 的遠端桌面元件回報錯誤（{report.Code}）。{report.Text}");
                break;
            case RdpProcess.Misbehaved:
                EndProcess();
                var end = report.Text switch
                {
                    RdpProcess.NoRoom => BadEnd.NoRoom,
                    RdpProcess.Unseen => BadEnd.Unseen,
                    _ => BadEnd.Misbehaved,
                };
                _trial!.End = end;
                ErrorLog.Error(report.Text == RdpProcess.Grabbing ? Stage.RdpGrabbedKeyboard : Stage.RdpMisbehaved, 0);
                if (report.Text == RdpProcess.Grabbing)
                    ShowCard(GrabbingTitle, "您沒有點它，鍵盤卻一再或一直在它那裡，也可能是它停止回應、沒有把鍵盤交還。其他連線不受影響。重新連線之前，請確認連到的主機是正確的。", Again());
                else if (report.Text == RdpProcess.Covering)
                    ShowCard(CoveringTitle, "它的視窗一再蓋住顯示主機名稱與環境的那一列。其他連線不受影響。如果您剛才一直把它的視窗拖到那一列上，可以直接重新連線；如果沒有，請先確認連到的主機是正確的。", Again());
                else if (report.Text == RdpProcess.Unseen)
                    ShowCard(UnseenTitle, "FastRemote 沒辦法確認顯示主機名稱與環境的那一列看得到，已先結束這條連線。其他開著視窗的連線可能也會一起結束。可以重新連線。", Again());
                else if (report.Text == RdpProcess.NoRoom)
                    ShowCard(NoRoomTitle, "這條連線開了一個視窗（例如登入或憑證警告），畫面上沒有地方放得下它，又不蓋住顯示主機名稱與環境的那一列，所以已先結束這條連線。其他連線不受影響。可以改用全螢幕、較大的螢幕或較小的顯示比例，再重新連線。", Again());
                else ShowCard("這條連線的行為不正常", "連線程序送出了不合規定或過多的訊息，FastRemote 已把它結束。其他連線不受影響。如果一再發生，請確認連到的主機是正確的。", Again());
                Set(TabState.Ended, end);
                break;
            case "ended":
                EndProcess();
                _trial!.End = "程序中止";
                ErrorLog.Error(Stage.RdpEnded, report.Code);
                var number = report.Text is { } hex ? $"\n（結束代碼 {hex}）" : "";
                ShowCard("這條連線停止運作", "其他連線不受影響。遠端主機上的工作通常還在，重新連線就會看到。" + number, Again());
                Set(TabState.Ended, BadEnd.Stopped);
                break;
        }
    }

    /// <summary>Only on the person's click, and only into the connection that is in front.</summary>
    public void SendCtrlAltDel()
    {
        if (Window.Current != this || State != TabState.Connected || _process is null) return;
        _sentCtrlAltDel = true;
        // The old failure is not about this one.
        if (Detail == _failure) Set(State, "已連線");
        _process.Send(new SessionCommand("ctrl-alt-del"));
    }

    public override void TakeKeyboard()
    {
        if (_process is { } process) Keyboard.There(process);
    }

    public override void MayHaveKeyboard(bool allowed) => _view.AllowInput(_mayType = allowed);

    public override void HoldSize(bool held) => _view.KeepsSize = held;

    public int ProcessId => _process?.Id ?? 0;

    /// <summary>The window inside the main window that the picture is in. It can have the keyboard itself.</summary>
    public nint Holder => _view.Window;

    /// <summary>Whether Windows is asking something for this connection.</summary>
    public bool IsAsking { get; private set; }

    /// <summary>The open question for a user name and a password, for the self-test.</summary>
    public CredentialCard? Asking => _asking;

#if FASTREMOTE_CHECKS
    /// <summary>For the self-test: what the made-up prompt of the connection said last.</summary>
    public SessionEvent? TestPrompt { get; private set; }

    /// <summary>For the self-test, in pixels.</summary>
    public (int Width, int Height) HolderSize => _view.Size;

    /// <summary>For the self-test.</summary>
    public void Send(SessionCommand command) => _process?.Send(command);
#endif

    private void EndProcess()
    {
        _sessionUser = null;
        _firstLayout?.TrySetResult(SizeResult.Cancelled);
        _starting?.Cancel();
        _limitLook.Stop();
        if (_process is null) return;
        Keyboard.Forget(_process);
        _process.Dispose();
        (_process, IsAsking) = (null, false);
        if (Window.Current == this && Window.FrontIsActive) Window.TakeKeyboardBack();
    }

    public override void Close()
    {
        _turn++;
        EndWait();
        _asking?.Drop();
        _looking?.Cancel();
        (_wanted, _next) = (false, null);
        EndProcess();
    }
}
