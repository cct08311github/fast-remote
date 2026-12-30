using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using FastRemote.Core;

namespace FastRemote.App;

internal enum TabState { Connecting, Connected, Ended }

/// <summary>One open host: the remote screen or terminal, and a card in its place while there is none.</summary>
internal abstract class Tab : ISigningIn
{
    private readonly Border _card = new() { Background = Look.Panel, IsVisible = false };

    // The saved password that this attempt uses, as it was then. A result says nothing about one typed since.
    private (Guid Account, byte[] Secret)? _sent;
    // Success only shows that the password is right when nothing else can have signed in.
    private bool _proving;
    // What an attempt with a saved password was started with, while it is under way.
    private (Host Host, Account Account)? _attempt;
    // The person said not to wait for another tab. That holds for the whole attempt, also when it takes its turn again.
    private bool _dontWait;

    /// <summary>No server can have seen the password. A tab says so when it ends before that point.</summary>
    public bool NothingSent { get; protected set; } = true;

    protected Tab(MainWindow window, Host host)
    {
        (Window, Host) = (window, host);
        Content.Children.Add(_card);
    }

    protected MainWindow Window { get; }
    protected HostBook Book => Window.Book;
    public Host Host { get; protected set; }
    /// <summary>
    /// Opened to sign in with an account that the person types. No saved account or key file is used, nothing typed is
    /// stored, and every connect asks again.
    /// </summary>
    public bool Another { get; set; }
    /// <summary>In such a tab, the user name that was typed last, for the tab and for the next question. Never a password.</summary>
    public string? Typed { get; protected set; }
    /// <summary>The user of an established session, independent of later edits to the list.</summary>
    public virtual string? SignedInUser => null;
#if FASTREMOTE_CHECKS
    /// <summary>For the self-test: whether the attempt under way is one with a saved password.</summary>
    public bool UsesSavedPassword => _sent is not null;
#endif
    public string HostName => Host.Name;
    public Panel Content { get; } = new() { Background = Look.Desk };
    public TabState State { get; private set; }
    public string Detail { get; private set; } = "";
    /// <summary>What the connection was given of this computer, as it was when the attempt began.</summary>
    public string Sharing { get; protected set; } = "";
#if FASTREMOTE_CHECKS
    /// <summary>Title and text of the last card, for the self-test.</summary>
    public string CardText { get; private set; } = "";
#endif
    private const string Waiting = "需要您回答";
    public virtual bool IsWaitingForAnswer => State == TabState.Connecting && Detail == Waiting;
    /// <summary>A tab for the files of a host, which can be there beside the usual one.</summary>
    public virtual bool IsFiles => false;
    /// <summary>A tab that can tell more than the list of hosts does, see <see cref="MainWindow.PlaceOf"/>.</summary>
    public virtual bool IsProduction => false;
    /// <summary>Something is under way that closing would cut off, so the person is asked first.</summary>
    public virtual bool IsBusy => false;
    /// <summary>For before the program ends: stops what is under way and tidies up after it.</summary>
    public virtual Task Finish() => Task.CompletedTask;
    public event Action? Changed;

    /// <summary>Buttons of this tab for the top of the main window, the same ones each time.</summary>
    public virtual IReadOnlyList<Control> Tools => [];

    protected abstract Control Screen { get; }

    /// <summary>Signs in, also a second time. Uses the host as it is in the list now.</summary>
    public void Connect()
    {
        if (PrepareAttempt()) ConnectNow();
    }

    protected bool PrepareAttempt()
    {
        var now = Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) ?? Host;
        // A tab speaks one protocol, and so does an account.
        if (now.Protocol != Host.Protocol)
        {
            Window.Close(this);
            // An old VNC transport choice never authorizes a saved sign-in using another protocol.
            if (Host.Protocol != Protocol.Vnc && !Another && !IsFiles) Window.Open(now, byPerson: false);
            return false;
        }
        Host = now;
        NothingSent = true;
        (_sent, _proving, _attempt, _dontWait) = (null, false, null, false);
        return true;
    }

    /// <summary>After each change of the list. A tab that is signed in already stays as it is.</summary>
    public void ListChanged()
    {
        AfterListChanged();
        if (_attempt is not { } attempt || State != TabState.Connecting || Book.Now.IsAsItWas(attempt.Host, attempt.Account)) return;
        _attempt = null;
        CancelAttempt();
        ShowCard("已取消連線", "清單裡這台主機的位址、連接埠、連線方式或登入帳號改過了，或主機已刪除，所以取消了這次使用儲存密碼的連線。", Again("連線"));
        Set(TabState.Ended, "已取消");
    }

    /// <summary>For what a head or a bar shows that is not the state.</summary>
    protected void RaiseChanged() => Changed?.Invoke();

    protected virtual void AfterListChanged() { }
    protected virtual void RestartAfterChange() => Connect();
    /// <summary>Stops what is under way. Nothing is shown here.</summary>
    protected virtual void CancelAttempt() { }
    protected abstract void ConnectNow();
    public abstract void TakeKeyboard();
    public abstract void Close();
    /// <summary>False while this tab is not the one that the person types into.</summary>
    public virtual void MayHaveKeyboard(bool allowed) { }
    /// <summary>While a line of the split is dragged, so that a remote desktop is resized once.</summary>
    public virtual void HoldSize(bool held) { }

    protected void Set(TabState state, string detail = "")
    {
        (State, Detail) = (state, detail);
        if (state == TabState.Connected)
        {
            if (_proving && _sent is { } sent && IsStillSaved(sent.Account, sent.Secret)) Window.SignIns.Worked(sent.Account);
            // Signed in without showing that the saved password is right, with a key file for example. The next tab may try.
            else Window.SignIns.Over(this, true);
        }
        if (state == TabState.Ended) Window.SignIns.Over(this, NothingSent);
        if (state != TabState.Connecting) (_sent, _proving, _attempt) = (null, false, null);
        Changed?.Invoke();
    }

    /// <summary>A server has refused the password of this attempt. One that was typed since is not the refused one.</summary>
    protected void Refuse(Account tried) => Window.RefuseEverywhere(tried, this);

    /// <summary>Another host has refused <paramref name="refused"/>. An attempt that is under way with it is cancelled.</summary>
    internal void StopRefused(Account refused)
    {
        if (State != TabState.Connecting || _sent is not { } sent || !FirstSignIns.IsStoppedBy(sent.Account, sent.Secret, refused.Id, refused.Secret)) return;
        _attempt = null;
        CancelAttempt();
        var whether = NothingSent ? "沒有送出密碼。" : "這台的密碼可能已經送出，無法確定。";
        ShowCard("已停止連線", $"另一台主機拒絕了帳號「{refused.Name}」的密碼，為了避免連續失敗而鎖住帳號，停止了這台的連線。{whether}", Again("更新密碼並連線"));
        Set(TabState.Ended, NothingSent ? "沒有送出密碼" : "已停止連線");
    }

    private bool IsStillSaved(Guid account, byte[]? secret) => Book.Now.IsStillSaved(account, secret);

    /// <summary>
    /// False, with a card that says why, when the saved password of this account must not be sent any more: a wait or a
    /// question can have been open for a long time. Only for before an attempt signs in, so nothing has been sent.
    /// </summary>
    protected bool MayStillSend(Account account)
    {
        var now = Book.Now.Accounts.FirstOrDefault(a => a.Id == account.Id);
        if (now?.Refused == true || Window.SignIns.IsRefused(account.Id)) SayRefused(account);
        else if (!IsStillSaved(account.Id, account.Secret)) NotSent($"帳號「{account.Name}」儲存的密碼在這段時間改過或移除了，所以沒有送出原本的密碼。", Again("連線"));
        else return true;
        return false;
    }

    /// <summary>
    /// As <see cref="MayStillSend"/>, and the host is looked up again: it can have been changed while the person was asked
    /// about the server or a key file. Only while nothing has been sent.
    /// </summary>
    protected bool MayStillSendHere(Account account)
    {
        switch (Book.Now.StillSend(Host, account))
        {
            case SavedSend.Gone:
                SayDeleted();
                return false;
            case SavedSend.StartAgain:
                // Other tabs must not wait for a turn that this attempt gives up.
                Window.SignIns.Over(this, true);
                RestartAfterChange();
                return false;
            default:
                return MayStillSend(account);
        }
    }

    protected bool IsListed => Book.Now.Hosts.Any(h => h.Id == Host.Id);

    protected void SayDeleted()
    {
        NothingSent = true;
        ShowCard("沒有送出密碼", "這台主機已經從清單刪除。");
        Set(TabState.Ended, "已刪除");
    }

    private void SayRefused(Account account) => NotSent($"另一台主機剛拒絕了帳號「{account.Name}」的密碼，所以這台沒有嘗試。", Again("更新密碼並連線"));

    private void NotSent(string text, Button again)
    {
        NothingSent = true;
        ShowCard("沒有送出密碼", text, again);
        Set(TabState.Ended, "沒有送出密碼");
    }

    protected void ShowScreen()
    {
        _card.IsVisible = false;
        Screen.IsVisible = true;
    }

    /// <summary>The remote screen is a window of its own that covers everything, so it goes away while there is a card.</summary>
    protected void ShowCard(string title, string text, params Control[] buttons)
    {
#if FASTREMOTE_CHECKS
        CardText = $"{title}\n{text}";
#endif
        Screen.IsVisible = false;
        var row = Look.Row(8, buttons);
        row.Margin = new Thickness(0, 10, 0, 0);
        _card.Child = new Border
        {
            Background = Look.Card, BorderBrush = Look.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(24, 20), Width = 460,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = Look.Column(8, Look.Row(9, Look.Square(Window.PlaceOf(this)), Look.Text(Host.Name, Look.Quiet)), Look.Text(title, size: 16, weight: Avalonia.Media.FontWeight.SemiBold), Look.Paragraph(text, Look.Quiet), row),
        };
        _card.IsVisible = true;
    }

    protected Button Again(string text = "重新連線") => Look.Button(text, Connect, "primary");

    /// <summary>
    /// The account to sign in with, and whether its saved password may be used. Null when the person said no. Asks when this
    /// address and this account have not been seen together, and when the password was refused before.
    /// </summary>
    protected async Task<(Account? Account, bool SavedPassword)?> Credentials(Func<bool> isWanted)
    {
        // The host as it is now: it can have been changed since the attempt began. The caller says that it was deleted.
        if (Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) is not { } listed) return null;
        // A tab speaks one protocol, so another one takes its place.
        if (listed.Protocol != Host.Protocol) { RestartAfterChange(); return null; }
        Host = listed;
        if (Another) return (null, false);
        var account = Book.Now.AccountOf(Host);
        // A remote desktop takes no password without a user name, so there is nothing to ask about then.
        if (account?.Secret is null || Host.Protocol == Protocol.Rdp && account.User.Length == 0) return (account, false);
        if (account.Refused || Window.SignIns.IsRefused(account.Id))
        {
            // After a wait everything is looked up again, and it may not need a question any more.
            if (!Window.MayAsk(this)) return await WaitToAsk($"帳號「{account.Name}」需要新的密碼。", account, false, isWanted) ? await Credentials(isWanted) : null;
            if (!await Window.EditAccount(account, "主機上次拒絕了這組密碼。為了避免帳號被鎖，請輸入新的密碼。")) return null;
            return isWanted() ? await Credentials(isWanted) : null;
        }
        if (Book.Now.MaySendPassword(Host)) return (account, true);
        if (!Window.MayAsk(this)) return await WaitToAsk($"是否把帳號「{account.Name}」儲存的密碼送到這台主機。", account, false, isWanted) ? await Credentials(isWanted) : null;

        // What the person sees now is all that a yes is for, even when the list changes while the question is open.
        var shown = Book.Now.AllowanceFor(Host);
        var others = Book.Now.Hosts.Where(h => h.Id != Host.Id && h.Group == Host.Group && h.Group is not null && Book.Now.AccountOf(h)?.Id == account.Id && !Book.Now.MaySendPassword(h)).Select(h => (h.Id, h.Name, Address: Inventory.PlaceText(h), Allowance: Book.Now.AllowanceFor(h))).ToArray();
        var all = new CheckBox { Content = $"同一群組的另外 {others.Length} 台也可以：" };
        // Every address that the yes is for can be read.
        var list = new ScrollViewer { MaxHeight = 150, Content = new SelectableTextBlock { Text = string.Join('\n', others.Select(h => $"{h.Address}　{h.Name}")), Foreground = Look.Quiet, Margin = new Thickness(28, 0, 0, 0) } };
        var more = Look.Column(6, all, list);
        more.IsVisible = others.Length > 0;
        if (!await Ask.Show(Window.Front, "把儲存的密碼送到這台主機？", Book.Now.PasswordQuestion(Host), "送出並連線", careful: true, more: more)) return null;
        var yes = others.Where(_ => all.IsChecked == true).Select(h => (h.Id, h.Allowance)).Append((Host.Id, shown)).ToDictionary(p => p.Item1, p => p.Item2);
        // When it cannot be saved the list stays as it was, so the check below says that the saved password is not sent.
        await Window.Change(() => Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => yes.TryGetValue(h.Id, out var allowed) && allowed == i.AllowanceFor(h) ? h with { Allowed = allowed } : h)] }));
        Host = Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) ?? Host;
        account = Book.Now.AccountOf(Host);
        return (account, account?.Secret is not null && Book.Now.MaySendPassword(Host));
    }

    /// <summary>
    /// For before every question in a window of its own, as <c>while (!Window.MayAsk(this))</c>, so that nothing comes between
    /// the last look and the question. Waits with a card, and takes no keyboard. False when the question is not wanted any
    /// more; then there is a card that says why, or the tab has something newer to do. Only while nothing has been sent.
    /// </summary>
    /// <param name="about">What the question is about, for the card.</param>
    /// <param name="account">The account of the attempt, as it is now.</param>
    /// <param name="saved">Whether the attempt is going to send the saved password of the account.</param>
    /// <param name="isWanted">False when the attempt was cancelled or replaced, or the tab closed.</param>
    protected async Task<bool> WaitToAsk(string about, Account? account, bool saved, Func<bool> isWanted)
    {
        // Other tabs must not wait for a question that nobody sees. The turn is asked for again before the password goes out.
        Window.SignIns.Over(this, true);
        NothingSent = true;
        ShowCard(Waiting, $"{about}\n回到 FastRemote、切換到這個分頁，並關閉搜尋和其他視窗後，就會出現問題。");
        Set(TabState.Connecting, Waiting);
        while (!Window.MayAsk(this))
        {
            await Task.Delay(100);
            if (!isWanted()) return false;
            if (saved && !MayStillSendHere(account!)) return false;
            if (Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) is not { } now)
            {
                SayDeleted();
                return false;
            }
            // What would be asked is about the host and the account as they were.
            if (now.Protocol != Host.Protocol || now.Address != Host.Address || now.RealPort != Host.RealPort || now.KeyFile != Host.KeyFile || !Another && !ReferenceEquals(Book.Now.AccountOf(now), account))
            {
                RestartAfterChange();
                return false;
            }
            Host = now;
        }
        Set(TabState.Connecting, "連線中");
        return true;
    }

    /// <summary>
    /// Waits while another tab finds out whether the saved password is right. False when this tab should not go on; then
    /// there is a card that says why, or the tab has something newer to do.
    /// </summary>
    protected async Task<bool> MayTry(Account account, Func<bool> isWanted, bool waitingForProcess = false)
    {
        var skip = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (!_dontWait && Window.SignIns.Before(account.Id, this) is { } other)
        {
            ShowCard("等另一台先登入", $"「{Window.SignIns.NameOfFirst(account.Id)}」正在用同一組帳號登入。確認密碼正確後，這台會自動接著連線，避免密碼過期時連續失敗而鎖住帳號。", Look.Button("不等了，直接連線", () => { _dontWait = true; skip.TrySetResult(); }));
            Set(TabState.Connecting, "等待中");
            var isSure = await Task.WhenAny(other, skip.Task) != other || await other;
            if (!isWanted()) return false;
            // The list can have changed in the meantime. A corrected address must not get the password at the old one.
            if (Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) is not { } host)
            {
                SayDeleted();
                return false;
            }
            // Nobody knows about this password. Neither the account dialog saved again nor an edited host sends it by itself.
            if (!isSure && Book.Now.AccountOf(host) is { } same && same.Id == account.Id && same.Secret.AsSpan().SequenceEqual(account.Secret))
            {
                if (same.Refused || Window.SignIns.IsRefused(account.Id)) SayRefused(account);
                else NotSent($"另一台主機的登入沒有明確結果，不能確定帳號「{account.Name}」的密碼是否正確。為了避免連續失敗而鎖住帳號，這台沒有自動連線。", Again("連線"));
                return false;
            }
            if (Book.Now.AllowanceFor(host) != Book.Now.AllowanceFor(Host) || !Book.Now.MaySendPassword(host)) { RestartAfterChange(); return false; }
            var now = Book.Now.AccountOf(Host);
            if (now?.Refused == true || Window.SignIns.IsRefused(account.Id))
            {
                SayRefused(account);
                return false;
            }
            // The account was edited in the meantime.
            if (!ReferenceEquals(now, account)) { RestartAfterChange(); return false; }
        }
        // The list can have changed, and another tab can have heard a refusal, since the question about the password.
        if (!MayStillSendHere(account)) return false;
        // A sign-in with a key file says nothing about the password.
        (_sent, _proving) = ((account.Id, account.Secret!), Host.KeyFile is null);
        // RDP still has to acquire a process. Until the connect command is queued, cancelling releases the turn.
        NothingSent = waitingForProcess;
        _attempt = (Host, account);
        return true;
    }
}

/// <summary>The desktop control is only available on Windows.</summary>
internal sealed class LaterTab : Tab
{
    public LaterTab(MainWindow window, Host host) : base(window, host) => Content.Children.Insert(0, Screen);
    protected override Control Screen { get; } = new Panel();
    protected override void ConnectNow()
    {
        ShowCard("需要 Windows", "請在 Windows 上使用遠端桌面。");
        Set(TabState.Ended, "需要 Windows");
    }
    public override void TakeKeyboard() { }
    public override void Close() { }
}
