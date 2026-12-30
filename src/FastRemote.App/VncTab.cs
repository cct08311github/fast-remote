using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastRemote.Core;
using FastRemote.Ssh;

namespace FastRemote.App;

/// <summary>A viewer asks on each connection. A tab opened in a group cannot send a sign-in on its own.</summary>
internal sealed partial class VncTab : Tab
{
    private sealed class Visit(Host target, bool secure, bool production) : IDisposable
    {
        public Host Target { get; } = target;
        public bool Secure { get; } = secure;
        public bool Production { get; } = production;
        public readonly CancellationTokenSource Stop = new();
        public readonly VncInput Input = new();
        public KnownServer? Trusted;
        public volatile bool CanShare;
        public bool TooSlow;
        public string? Received;
        public void Dispose() => Stop.Dispose();
    }

    private readonly VncView _view;
    private readonly Button _send, _receive;
    private readonly TextBlock _status = Look.Text("", Look.Quiet, 12);
    private readonly TextBlock _transport = Look.Text("", size: 12, weight: FontWeight.SemiBold);
    private readonly bool _listed;
    private Visit? _visit;
    private Task _work = Task.CompletedTask;
    private bool _closed;

    public VncTab(MainWindow window, Host host) : base(window, host)
    {
        _listed = IsListed;
        _view = new VncView(InFront, ReturnHere, Backlog);
        _send = Look.Button("傳送本機文字", SendText);
        _receive = Look.Button("複製遠端文字", ReceiveText);
        ToolTip.SetTip(_send, "把此刻剪貼簿的純文字傳到遠端剪貼簿。");
        ToolTip.SetTip(_receive, "用這台主機最後送來的純文字取代本機剪貼簿。");
        var disconnect = Look.Button("中斷", Stop);
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var button in new[] { _send, _receive, disconnect })
        {
            button.Margin = new Thickness(0, 0, 6, 0);
            button.Height = 28;
            actions.Children.Add(button);
        }
        var header = new DockPanel { Margin = new Thickness(10, 6), Children = { _transport, _status } };
        _transport.Margin = new Thickness(0, 0, 14, 0);
        var line = new Border { Background = Look.Panel, Padding = new Thickness(4), Child = Look.Column(3, header, actions) };
        DockPanel.SetDock(line, Dock.Top);
        Screen = new DockPanel { IsVisible = false, Children = { line, _view } };
        Content.Children.Insert(0, Screen);
    }

    protected override Control Screen { get; }
    public override bool IsProduction => _visit?.Production == true;
    public override void MayHaveKeyboard(bool allowed) => _view.Allow(allowed);
    public override void TakeKeyboard() { if (State == TabState.Connected && InFront()) _view.Focus(); }

    private bool InFront() => !_closed && State == TabState.Connected && _visit is { Stop.IsCancellationRequested: false }
        && Window.MayAsk(this);

    private void ReturnHere()
    {
        if (OperatingSystem.IsWindows() && Keyboard.IsHeld && KeyboardRule.IsPressBack(Window.SearchBox.IsVisible, Window.IsAsking, Window.Current == this))
            Keyboard.Release();
        Window.AllowKeyboard();
    }

    private void Backlog()
    {
        if (_visit is not { } visit) return;
        visit.TooSlow = true;
        Stop();
    }

    protected override void ConnectNow()
    {
        if (_visit is null && !_closed)
            Choices("選擇 VNC 連線方式", "建議透過 SSH。每次連線都會詢問密碼，不會自動登入。");
    }

    private void Choices(string title, string text)
    {
        Sharing = "";
        ShowCard(title, text, Look.Button("透過 SSH", () => Start(true), "primary"), Look.Button("直接連線（未加密）", () => Start(false)));
        Set(TabState.Ended, title);
    }

    private bool StillVnc()
    {
        if (_listed && !IsListed) { SayDeleted(); return false; }
        if (Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) is not { Protocol: not Protocol.Vnc }) return true;
        Window.Close(this);
        return false;
    }

    private void Start(bool secure)
    {
        if (_closed || _visit is not null || !Window.MayAsk(this)) return;
        if (!StillVnc() || !PrepareAttempt()) return;
        var visit = new Visit(Host, secure, Book.Now.PlaceOf(Host) == Place.Production);
        _visit = visit;
        _work = Run(visit);
    }

    private bool Same(Visit visit)
    {
        if (_closed || _visit != visit) return false;
        var target = Book.Now.Hosts.FirstOrDefault(item => item.Id == visit.Target.Id);
        return (target is null ? !_listed : target.Protocol == Protocol.Vnc && target.RealPort == visit.Target.RealPort
            && string.Equals(target.Address, visit.Target.Address, StringComparison.OrdinalIgnoreCase))
            && (visit.Trusted is null || Book.Now.StateOf(visit.Trusted) == ServerState.Known);
    }

    protected override void AfterListChanged()
    {
        if (_visit is not { } visit) return;
        if (!Same(visit)) { Stop(); return; }
        if (visit.CanShare && !Book.Now.SettingsToSend(visit.Target).Clipboard.Value)
        {
            visit.CanShare = false;
            visit.Received = null;
            _send.IsEnabled = _receive.IsEnabled = false;
            Sharing = "";
            _status.Text = "剪貼簿已關閉";
            RaiseChanged();
        }
    }

    private void Stop()
    {
        if (_visit is not { } visit) return;
        visit.CanShare = false;
        visit.Received = null;
        visit.Stop.Cancel();
        _view.Allow(false);
    }

    public override Task Finish()
    {
        Close();
        return _work;
    }

    public override void Close()
    {
        _closed = true;
        Stop();
        _view.Clear();
    }

    private async Task Run(Visit visit)
    {
        var stop = visit.Stop.Token;
        var title = "未連線";
        var detail = "您已取消連線。";
        VncConnection? connection = null;
        try
        {
            Set(TabState.Connecting, "等待輸入");
            using (var answer = await new VncWindow(visit.Target, visit.Secure).AskOnce(Window.Front))
            {
                if (answer is null || !Same(visit)) return;
                stop.ThrowIfCancellationRequested();
                connection = await Open(visit, answer);
                if (connection is null) return;
            }
            if (!Same(visit)) return;
            stop.ThrowIfCancellationRequested();
            Display(visit);
            title = "已中斷連線";
            detail = "可以重新選擇連線方式。";
            await Task.Run(() => Exchange(visit, connection.Session), stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            (title, detail) = Explain(error, connection is not null);
        }
        finally
        {
            Stop();
            _view.Clear();
            if (connection is not null)
            {
                try { await Task.Run(async () => await connection.DisposeAsync()); }
                catch (Exception error) when (error is not OutOfMemoryException) { detail = "遠端已中斷，未能確認連線正常關閉。"; }
            }
            if (visit.TooSlow) (title, detail) = ("已停止操作", "主機來不及接收操作，已停止連線。");
            else if (!Same(visit)) (title, detail) = ("已停止連線", "主機或 SSH 身分資料已變更。請重新確認連線目標。");
            _visit = null;
            visit.Dispose();
            if (!_closed) Choices(title, detail);
        }
    }

    private void Display(Visit visit)
    {
        visit.CanShare = Book.Now.SettingsToSend(visit.Target).Clipboard.Value;
        _send.IsEnabled = visit.CanShare;
        _receive.IsEnabled = false;
        Sharing = visit.CanShare ? "手動交換剪貼簿文字" : "";
        _transport.Text = visit.Secure ? "VNC · SSH 加密" : "VNC · 未加密";
        _transport.Foreground = visit.Secure ? Look.Focus : Look.Danger;
        _status.Text = visit.CanShare ? "按一下桌面即可操作，文字需手動收送" : "按一下桌面即可操作，剪貼簿已關閉";
        _view.Begin(visit.Input);
        ShowScreen();
        Set(TabState.Connected, visit.Secure ? "SSH 加密" : "未加密");
        Window.AllowKeyboard();
    }

    private async Task<VncConnection?> Open(Visit visit, VncSignIn signIn)
    {
        var stop = visit.Stop.Token;
        while (Same(visit))
        {
            stop.ThrowIfCancellationRequested();
            Set(TabState.Connecting, "連線中");
            ShowCard("正在連線", visit.Secure ? "正在驗證 SSH 身分並開啟 VNC 桌面。" : "正在開啟未加密的 VNC 桌面。", Look.Button("取消", Stop));
            var ssh = signIn.Ssh;
            var keys = new HostKeys(Book.Now.Servers.Where(server => server.Kind != CertificateRule.Kind)
                .Select(server => new HostKey(server.Host, server.Port, server.Kind, server.Fingerprint)));
            if (ssh is not null && keys.Find(ssh.Host, ssh.Port) is { } known)
                visit.Trusted = new KnownServer(known.Host, known.Port, known.Kind, known.Fingerprint);
            HostKey? shown = null;
            try
            {
                using var opening = CancellationTokenSource.CreateLinkedTokenSource(stop);
                opening.CancelAfter(TimeSpan.FromSeconds(30));
                NothingSent = false;
                return await Task.Run(() => VncConnection.Open(visit.Target, signIn.Password, ssh, keys,
                    key => shown = key, opening.Token), opening.Token);
            }
            catch (SshFailure failure) when (failure.Problem == SshProblem.ServerNotAccepted && shown is not null && visit.Trusted is null)
            {
                NothingSent = true;
                if (!Same(visit) || stop.IsCancellationRequested) return null;
                if (!Window.MayAsk(this) && !await WaitToAsk("請先核對 SSH 主機身分。", Book.Now.AccountOf(visit.Target), false, () => Same(visit) && !stop.IsCancellationRequested))
                    return null;
                if (!Same(visit) || stop.IsCancellationRequested || !Window.MayAsk(this)) return null;
                var server = new KnownServer(shown.Host, shown.Port, shown.Kind, shown.Fingerprint);
                if (Book.Now.StateOf(server) == ServerState.New)
                {
                    var fingerprint = MarkedCopy.Watch(new SelectableTextBlock
                    {
                        Text = $"{shown.Kind}\nSHA256:{shown.Fingerprint}", FontFamily = Look.Fixed, TextWrapping = TextWrapping.Wrap,
                    });
                    var ok = await Ask.Show(Window.Front, "第一次連到這台 SSH 主機", "請向主機管理員核對指紋。確認後會記住這台主機的身分，身分變更時停止連線。",
                        "指紋正確，連線", careful: true, more: Look.Column(6, Look.Text($"{shown.Host}，SSH 連接埠 {shown.Port}", Look.Quiet), fingerprint));
                    if (!ok || !Same(visit) || stop.IsCancellationRequested) return null;
                    await Window.Change(() => Book.Change(now => now.WithServer(server)));
                }
                if (!Same(visit) || stop.IsCancellationRequested) return null;
                if (Book.Now.StateOf(server) != ServerState.Known) throw new SshFailure(SshProblem.ServerChanged, "SSH identity not confirmed.");
                visit.Trusted = server;
            }
        }
        return null;
    }

    private async Task Exchange(Visit visit, VncSession session)
    {
        var stop = visit.Stop.Token;
        using var active = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var reading = Receive(visit, session, active.Token);
        var sending = visit.Input.Send(session, () => visit.CanShare, active.Token);
        var first = await Task.WhenAny(reading, sending).ConfigureAwait(false);
        active.Cancel();
        await Task.WhenAll(reading, sending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await first.ConfigureAwait(false);
    }

    private async Task Receive(Visit visit, VncSession session, CancellationToken stop)
    {
        for (;;)
        {
            stop.ThrowIfCancellationRequested();
            var update = await session.Read(visit.CanShare, stop).ConfigureAwait(false);
            if (update.Notice == VncNotice.Ignored) continue;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (stop.IsCancellationRequested || !Same(visit)) return;
                switch (update.Notice)
                {
                    case VncNotice.Frame:
                    case VncNotice.Size:
                        _view.Present(session.Frame);
                        break;
                    case VncNotice.Text when visit.CanShare:
                        visit.Received = update.Text;
                        _receive.IsEnabled = !string.IsNullOrEmpty(update.Text);
                        _status.Text = _receive.IsEnabled ? "遠端有新文字，按「複製遠端文字」才會放到本機" : "遠端剪貼簿是空的";
                        break;
                    case VncNotice.Bell:
                        _status.Text = "遠端響鈴";
                        break;
                }
            }, DispatcherPriority.Background);
        }
    }

    private bool CanShare(Visit visit) => visit.CanShare && Same(visit) && InFront()
        && Book.Now.SettingsToSend(visit.Target).Clipboard.Value;

    private async void SendText()
    {
        if (_visit is not { } visit || !CanShare(visit)) return;
        _send.IsEnabled = false;
        try
        {
            if (!await Ask.Show(Window.Front, "傳送剪貼簿文字", $"將按下確認時本機剪貼簿的純文字送到「{visit.Target.Name}」。"
                + (visit.Secure ? "" : "這次連線未加密。"), "傳送", careful: true)) return;
            if (!CanShare(visit)) return;
            var text = TopLevel.GetTopLevel(_view)?.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
            if (!CanShare(visit)) return;
            _status.Text = text is null || !VncSession.CanShare(text) ? "只能傳送 1 至 262144 個 Latin-1 字元"
                : visit.Input.Text(text) ? "已排入傳送" : "前一筆尚未送完，請稍後再試";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (_visit == visit) _status.Text = "無法讀取本機剪貼簿。";
        }
        finally { if (_visit == visit) _send.IsEnabled = visit.CanShare; }
    }

    private async void ReceiveText()
    {
        if (_visit is not { Received: { Length: > 0 } text } visit || !CanShare(visit)) return;
        var copied = false;
        try { copied = await MarkedCopy.Put(_view, text); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        if (_visit == visit && visit.CanShare && ReferenceEquals(visit.Received, text))
            _status.Text = copied ? "已複製遠端文字到本機" : "無法更新本機剪貼簿";
    }

    private static (string Title, string Text) Explain(Exception error, bool opened) => error switch
    {
        SshFailure { Problem: SshProblem.ServerChanged } => ("SSH 主機身分不符", "請先向主機管理員核對這台主機的身分。沒有送出登入資料。"),
        SshFailure { Problem: SshProblem.WrongSignIn } => ("SSH 未能登入", "請確認 SSH 帳號和密碼，或主機是否要求其他登入步驟。沒有送出 VNC 密碼。"),
        SshFailure => ("無法連到 SSH 主機", "請確認 SSH 連接埠和主機支援的加密方式。"),
        VncRefused => ("VNC 未能登入", "請確認 VNC 密碼。程式不會自動重試。"),
        NotSupportedException => ("無法使用這個 VNC 服務", "請確認主機支援標準 VNC 密碼登入及 RFB 3.3、3.7 或 3.8。"),
        InvalidDataException => ("無法顯示 VNC 桌面", "遠端傳來的畫面格式或大小無法使用。"),
        OperationCanceledException => ("等候連線逾時", "請確認主機位址、連接埠與服務是否可用。"),
        _ when opened => ("VNC 連線已結束", "請確認網路或遠端主機的狀態。"),
        _ => ("無法開啟 VNC 桌面", "請確認連接埠與服務。經由 SSH 時，同一台主機必須允許連到本機的 VNC 服務。"),
    };
}
