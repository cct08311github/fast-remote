using Avalonia.Controls;
using Fast.Log;
using FastRemote.Core;
using FastRemote.Ssh;

namespace FastRemote.App;

/// <summary>Signing in over SSH, which is exactly the same for a terminal and for files: the same questions and the same checks.</summary>
internal abstract class SshSignInTab<T>(MainWindow window, Host host) : Tab(window, host) where T : class, IDisposable
{
    private CancellationTokenSource? _stop;
    private Trial.Connection? _trial;
    // A group's place can itself change, so keep the value, not a reference back into the list.
    private readonly Place _made = window.Book.Now.PlaceOf(host);
    private Place _signedIn;
    private (Guid? Id, string? User) _requested = DefaultAccount(window.Book.Now, host);

    private static (Guid? Id, string? User) DefaultAccount(Inventory inventory, Host host) =>
        inventory.AccountOf(host) is { } account ? (account.Id, account.User) : default;

    // Keep Destination for interrupted transfers, but never show it as the identity of a new request.
    private bool _requesting;
    public override string? SignedInUser => _requesting ? null : Destination?.User;

    public bool Matches(Host requested, bool another, string? typed)
    {
        if (Host.Id != requested.Id || !TabRule.IsSameSignIn(Another, Typed, another, typed)) return false;
        var account = DefaultAccount(Book.Now, requested);
        if (!_requesting && Destination is { } at) return at.Matches(requested, another ? null : account.Id, another ? typed : account.User);
        // When the question is still open there is no session yet. Reuse only the same request.
        return Host.Address == requested.Address && Host.RealPort == requested.RealPort && (another || account == _requested);
    }

    /// <summary>Of the connection that was made last.</summary>
    protected SshDestination? Destination
    {
        get;
        set
        {
            field = value;
            _requesting = false;
            _signedIn = Book.Now.PlaceOf(Listed);
        }
    }

    /// <summary>The host as the list has it now.</summary>
    protected Host Listed => Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) ?? Host;

    /// <summary>
    /// Whether this is production by the list as it is now, by the host that the tab was made for, or by what it was at
    /// sign-in: a session does not move when a host is moved in the list.
    /// </summary>
    public override bool IsProduction =>
        _signedIn == Place.Production || Book.Now.PlaceOf(Listed) == Place.Production || _made == Place.Production;

    private static string Fingerprints(Inventory now, string host, int port) => string.Join(' ', now.Servers
        .Where(s => s.Kind != CertificateRule.Kind && s.Port == port && string.Equals(s.Host, host, StringComparison.OrdinalIgnoreCase)).Select(s => s.Fingerprint).Order(StringComparer.Ordinal));

    /// <summary>Connects and signs in with these settings, away from the thread of the window.</summary>
    protected abstract Task<T> Open(SshSettings settings, HostKeys keys, Func<HostKey, bool> accept, CancellationToken stop);

    /// <summary>Takes over a signed-in connection.</summary>
    protected abstract void Begin(T connection);

    /// <summary>Ends the attempt under way, and in a tab the connection too.</summary>
    protected virtual void End() => _stop?.Cancel();

    protected override void CancelAttempt()
    {
        End();
        if (_trial is not null) _trial.End = "已取消";
    }

    protected override async void ConnectNow()
    {
        End();
        _requesting = true;
        _requested = DefaultAccount(Book.Now, Host);
        var stop = _stop = new CancellationTokenSource();
        try { await SignIn(stop.Token); }
        catch (OperationCanceledException) { /* The tab was closed. */ }
        // A late failure of an attempt that was cancelled or replaced says nothing about the one after it.
        catch (SshFailure failure) { if (!stop.IsCancellationRequested) ShowFailure(failure); }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            if (stop.IsCancellationRequested) return;
            ErrorLog.Error(Stage.StartSsh, problem);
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
                // Each time round, directly before the password is handed over.
                if (saved && !MayStillSendHere(account!)) return;
                // One look at the list for what is trusted and for what is remembered of it.
                var now = Book.Now;
                var settings = new SshSettings
                {
                    Host = Host.Address, Port = Host.RealPort, User = user!, Password = password is { Length: > 0 } ? password : null, KeyFile = Another ? null : Host.KeyFile, KeyPassphrase = passphrase,
                };
                var trusted = Fingerprints(now, settings.Host, settings.Port);
                var keys = new HostKeys(now.Servers.Where(s => s.Kind != CertificateRule.Kind).Select(s => new HostKey(s.Host, s.Port, s.Kind, s.Fingerprint)));
                HostKey? shown = null;
                try
                {
                    _trial.Asked ??= _trial.Clock.ElapsedMilliseconds;
                    // The first look at a new server ends before anything secret is sent. The person decides in peace.
                    var connection = await Open(settings, keys, key => { shown = key; return false; }, stop);
                    // Saying goodbye can wait for the server, so not on the thread of the window.
                    if (stop.IsCancellationRequested) { _ = Task.Run(connection.Dispose, CancellationToken.None); return; }
                    _trial.SignedIn = _trial.Clock.ElapsedMilliseconds;
                    Destination = new(settings.Host, settings.Port, settings.User, trusted, Another ? null : account?.Id);
                    Begin(connection);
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
                    var typed = await PasswordWindow.Passphrase(Window.Front, Host, again: passphrase is not null);
                    // A tab that was closed or cancelled while the question was open has nothing to say.
                    stop.ThrowIfCancellationRequested();
                    if (typed is null) { NotConnected("金鑰檔沒有開啟。"); return; }
                    passphrase = typed;
                }
                catch (SshFailure failure) when (failure.Problem == SshProblem.WrongSignIn && saved && failure.PasswordSent && !stop.IsCancellationRequested)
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

    private static SelectableTextBlock Fingerprint(HostKey key) =>
        MarkedCopy.Watch(new SelectableTextBlock { Text = $"{key.Kind}\nSHA256:{key.Fingerprint}", FontFamily = Look.Fixed, TextWrapping = Avalonia.Media.TextWrapping.Wrap });

    private void NotConnected(string text)
    {
        ShowCard("尚未連線", text, Again("連線"));
        Set(TabState.Ended, "尚未連線");
    }

    private void ShowFailure(SshFailure failure)
    {
        if (failure.Problem is not (SshProblem.WrongSignIn or SshProblem.AnotherStep or SshProblem.ServerNotAccepted or SshProblem.KeyFileLocked))
            ErrorLog.Error(Stage.StartSsh, failure);
        var (title, text) = failure.Problem switch
        {
            SshProblem.AnotherStep => ("需要其他登入步驟", "主機還要求另一項驗證，FastRemote 目前不支援。已停止登入，不會重試。"),
            SshProblem.WrongSignIn when !failure.PasswordSent => ("登入被拒絕", Host.KeyFile is null || Another ? "主機不接受這種登入方式，沒有送出密碼。" : "主機不接受這把金鑰，沒有送出密碼。"),
            SshProblem.WrongSignIn => ("登入被拒絕", "主機不接受這組帳號、密碼或金鑰。密碼只送出一次，不會自動重試。"),
            SshProblem.ServerChanged => ("主機身分和上次不同，已停止連線", "可能是主機重灌過，也可能有人冒充這台主機。沒有送出帳號或密碼。請先向主機管理員確認。"),
            SshProblem.Unreachable => ("主機沒有回應", "可能是主機關機、位址或連接埠不對，或被防火牆擋下。"),
            SshProblem.NoCommonSecurity => ("主機的加密方式太舊", "這台主機只提供已知有弱點的加密方式，所以沒有連線。請管理員更新主機的 SSH。"),
            SshProblem.KeyFile => ("金鑰檔無法使用", "找不到金鑰檔，或格式不支援。"),
            _ => ("無法連線", failure.Message),
        };
        if (failure.Problem == SshProblem.ServerChanged) ShowCard(title, text, ForgetButton(), Again());
        else ShowCard(title, text, Again());
        NothingSent = !failure.SignInBegan || !failure.PasswordSent;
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
}
