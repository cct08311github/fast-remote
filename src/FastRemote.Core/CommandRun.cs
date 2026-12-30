namespace FastRemote.Core;

/// <summary>How a command on one host came to an end.</summary>
public enum CommandEnd
{
    /// <summary>The command ended by itself.</summary>
    Finished,
    /// <summary>The command was never given to the host.</summary>
    NotRun,
    /// <summary>The time that the person chose was up.</summary>
    TimedOut,
    /// <summary>The person, or something that the person did, stopped waiting for it.</summary>
    Stopped,
    /// <summary>More output than is kept.</summary>
    TooLong,
    /// <summary>The connection went while the command ran.</summary>
    Lost,
}

/// <summary>What the host gave back. Output and errors are what arrived, also when the end came early.</summary>
public sealed record CommandOutput(CommandEnd End, int? Exit = null, string? Signal = null, string Output = "", string Error = "", TimeSpan Duration = default);

/// <summary>The result for one host. <paramref name="Why"/> says why it did not run, and is empty when it did.</summary>
public sealed record CommandResult(CommandOutput Data, string Why = "", bool Danger = false)
{
    public CommandEnd End => Data.End;
    public bool Failed => End != CommandEnd.Finished || Data.Exit != 0;

    /// <summary>
    /// One line for the person. A command that the program stopped waiting for is never said to be stopped on the host,
    /// because closing a connection does not promise that.
    /// </summary>
    public string Text => End switch
    {
        CommandEnd.Finished => Data.Signal is { } signal ? $"指令被訊號 {CommandText.Line(signal, 20)} 結束" : Data.Exit is { } code ? $"結束代碼 {code}" : "主機沒有回報結束代碼",
        CommandEnd.NotRun => Why,
        CommandEnd.TimedOut => "超過時間上限。已中斷，指令可能還在主機上執行",
        CommandEnd.TooLong => "輸出太長，只保留前 1 MB。已中斷，指令可能還在主機上執行",
        CommandEnd.Lost => "連線中斷。指令可能還在主機上執行",
        _ => "已中斷，指令可能還在主機上執行",
    };
}

/// <summary>A signed-in connection that runs one command.</summary>
public interface ICommandLink : IDisposable
{
    /// <param name="command">As the person typed it, with "\n" between lines.</param>
    /// <param name="limit">From the start of the command.</param>
    /// <param name="stop">The person stops waiting.</param>
    Task<CommandOutput> Run(string command, TimeSpan limit, CancellationToken stop);
}

public enum CommandProblem { WrongSignIn, AnotherStep, ServerUnknown, ServerChanged, Unreachable, NoCommonSecurity, KeyFile, KeyFileLocked, Other }

/// <summary>No connection was made.</summary>
public sealed class CommandConnectFailure(CommandProblem problem, bool signInBegan, Exception? inner = null) : Exception($"No connection: {problem}.", inner)
{
    public CommandProblem Problem => problem;
    /// <summary>The server's identity was accepted, so the password may have been sent.</summary>
    public bool SignInBegan => signInBegan;
    /// <summary>False only when it is certain that the password did not go to the server.</summary>
    public bool PasswordSent { get; init; } = true;
}

/// <summary>What a run needs from the program around it. Only used on the thread of the main window.</summary>
public interface ICommandWorld
{
    /// <summary>The list as it is now.</summary>
    Inventory Now { get; }
    FirstSignIns SignIns { get; }
    /// <summary>A server has refused the saved password of this attempt: the account is marked, and all others that use it stop.</summary>
    void Refused(Account tried);
    /// <summary>Something that nothing expects went wrong with one host. The run goes on; the person is to hear of it.</summary>
    void Failed(Exception problem);
    /// <summary>
    /// Connects and signs in. It is called on the thread of the main window directly after the last look at the list, and
    /// reads the password there and then. A failure is a <see cref="CommandConnectFailure"/>.
    /// </summary>
    Task<ICommandLink> Connect(CommandTarget target, CancellationToken stop);
}

/// <summary>A host as the person confirmed it. This is what runs; a host that has changed since does not.</summary>
public sealed record CommandTarget(Host Host, Account Account, Place Place, bool WithPassword);

/// <summary>What is known about a key file before anything is connected.</summary>
public enum KeyFileState { Fine, NeedsPassphrase, Unreadable, Unknown }

/// <summary>
/// For looking at many hosts at once: the accounts and server keys are indexed one time, and each host gets a list that has
/// only its own. The rules stay those of <see cref="Inventory"/>, which then has next to nothing to walk through.
/// </summary>
public sealed class HostLookup(Inventory all)
{
    private readonly ILookup<Guid, Account> _accounts = all.Accounts.ToLookup(a => a.Id);
    private readonly ILookup<string, KnownServer> _servers = all.Servers.ToLookup(s => At(s.Host, s.Port), StringComparer.OrdinalIgnoreCase);

    private static string At(string host, int port) => $"{port} {host}";

    public Inventory For(Host host) => all with
    {
        Accounts = all.AccountIdOf(host) is { } id ? [.. _accounts[id]] : [],
        Servers = [.. _servers[At(host.Address, host.RealPort)]],
    };
}

public enum CommandState { Waiting, Connecting, Running, Done }

/// <summary>One host of a run.</summary>
public sealed class CommandHost(CommandTarget target) : ISigningIn
{
    public CommandTarget Target => target;
    public string HostName => target.Host.Name;
    public CommandState State { get; internal set; }
    public CommandResult? Result { get; internal set; }
    internal Task<bool>? Turn { get; set; }
    internal CancellationTokenSource? Cancel { get; set; }
    // Why it was cancelled, when that was not the person.
    internal string? StopWhy { get; set; }
}

/// <summary>
/// One command on several hosts: who waits, who runs and who is done. It follows the same rules for saved passwords as the
/// tabs, and no attempt is ever repeated. Everything happens on the thread of the main window; <see cref="Pump"/> is called
/// often, and starts what may start.
/// </summary>
public sealed class CommandRun
{
    public const int Together = 8, PerSecond = 2;
    public const string Changed = "沒有執行：主機設定在確認後改過";
    private const string StoppedByPerson = "已中斷，沒有執行";

    private readonly ICommandWorld _world;
    private readonly Func<long> _clock;
    private readonly Queue<long> _starts;
    private bool _stopped, _pumping, _again;

    /// <param name="command">The command that was confirmed.</param>
    /// <param name="limit">The time limit for each host.</param>
    /// <param name="targets">The hosts that were confirmed, in their order.</param>
    /// <param name="world">The program around the run.</param>
    /// <param name="clock">In milliseconds. The tests bring one of their own.</param>
    /// <param name="starts">When connections began lately, shared by the runs of one window so that a new run keeps the pace.</param>
    public CommandRun(string command, TimeSpan limit, IReadOnlyList<CommandTarget> targets, ICommandWorld world, Func<long>? clock = null, Queue<long>? starts = null)
    {
        (Command, Limit, _world, _clock, _starts) = (command, limit, world, clock ?? (() => Environment.TickCount64), starts ?? new());
        Hosts = [.. targets.Select(t => new CommandHost(t))];
    }

    public string Command { get; }
    public TimeSpan Limit { get; }
    public IReadOnlyList<CommandHost> Hosts { get; }
    /// <summary>After a host has changed its state.</summary>
    public event Action? Updated;

    public bool IsOver => Hosts.All(h => h.State == CommandState.Done);
    public int Active => Hosts.Count(h => h.State is CommandState.Connecting or CommandState.Running);

    /// <summary>Why a host cannot take part, or null when it can. Said before anything is connected.</summary>
    public static string? WhyNot(Inventory now, Host host, Func<Guid, bool> isRefused, KeyFileState key)
    {
        var account = now.AccountOf(host);
        if (account is null || account.User.Length == 0) return "沒有指定帳號或使用者名稱";
        if (now.HasTwoServers(host.Address, host.RealPort)) return "清單裡記了兩個不同的主機身分，請先連線一次確認";
        if (!now.Servers.Any(s => s.Kind != CertificateRule.Kind && s.IsAt(host.Address, host.RealPort))) return "主機身分還沒確認，請先連線一次";
        var sends = account.Secret is not null && now.MaySendPassword(host);
        if (sends && (account.Refused || isRefused(account.Id))) return "帳號的密碼被主機拒絕過，請先更新密碼";
        if (host.KeyFile is null) return account.Secret is null ? "沒有儲存的密碼" : sends ? null : "儲存的密碼還沒有同意送到這個位址，請先連線一次";
        return key switch
        {
            KeyFileState.NeedsPassphrase => "金鑰檔需要密碼，無法批次執行",
            KeyFileState.Unreadable => "金鑰檔無法使用",
            KeyFileState.Unknown => "正在檢查金鑰檔…",
            _ => null,
        };
    }

    /// <summary>For a host that <see cref="WhyNot"/> has nothing against.</summary>
    public static CommandTarget TargetOf(Inventory now, Host host)
    {
        var account = now.AccountOf(host)!;
        return new(host, account, now.PlaceOf(host), account.Secret is not null && now.MaySendPassword(host));
    }

    public void Pump()
    {
        // A connection that fails at once comes back here from inside the loop.
        if (_pumping) { _again = true; return; }
        _pumping = true;
        try
        {
            do
            {
                _again = false;
                Start();
                Subscribe();
            } while (_again);
        }
        finally { _pumping = false; }
    }

    private void Start()
    {
        foreach (var host in Hosts)
        {
            if (_stopped) return;
            if (host.State != CommandState.Waiting || host.Turn is { IsCompleted: false }) continue;
            while (_starts.Count > 0 && _clock() - _starts.Peek() >= 1000) _starts.Dequeue();
            // Nothing more can begin now, so nobody further on needs a look yet.
            if (_starts.Count >= PerSecond || Active >= Together) return;
            if (Look(host.Target) is { } why) { NotRun(host, why); continue; }
            if (host.Turn is { } turn)
            {
                host.Turn = null;
                if (!turn.Result) { NotRun(host, Unclear(host.Target.Account)); continue; }
            }
            // Asked last, because the one that gets the turn has to use it at once.
            if (host.Target.WithPassword && _world.SignIns.Before(host.Target.Account.Id, host) is { } other) { host.Turn = other; continue; }
            _starts.Enqueue(_clock());
            _ = Go(host);
        }
    }

    // Those that will have to wait hear how the first one ends, also while the pace holds them back.
    private void Subscribe()
    {
        foreach (var host in Hosts)
            if (host.State == CommandState.Waiting && host.Turn is null && host.Target.WithPassword && _world.SignIns.NameOfFirst(host.Target.Account.Id) is not null)
                host.Turn = _world.SignIns.Before(host.Target.Account.Id, host);
    }

    /// <summary>The last look before a connection: the list can have changed since the person confirmed.</summary>
    private string? Look(CommandTarget target)
    {
        var now = _world.Now;
        var account = target.Account;
        if (!IsAsConfirmed(target, out var host)) return Changed;
        if (!target.WithPassword) return null;
        if (!now.MaySendPassword(host!)) return Changed;
        if (now.Accounts.First(a => a.Id == account.Id).Refused || _world.SignIns.IsRefused(account.Id)) return RefusedElsewhere(account);
        return now.IsStillSaved(account.Id, account.Secret) ? null : $"沒有執行：帳號「{account.Name}」儲存的密碼改過或移除了";
    }

    private bool IsAsConfirmed(CommandTarget target, out Host? host)
    {
        var (now, then) = (_world.Now, target.Host);
        host = now.Hosts.FirstOrDefault(h => h.Id == then.Id);
        return host is not null && now.IsAsItWas(then, target.Account) && host.KeyFile == then.KeyFile && now.PlaceOf(host) == target.Place;
    }

    private static string RefusedElsewhere(Account account) => $"沒有執行：另一台主機拒絕了帳號「{account.Name}」的密碼，所以這台沒有嘗試";
    private static string Unclear(Account account) => $"沒有執行：另一台的登入沒有明確結果，不能確定帳號「{account.Name}」的密碼是否正確。為了避免帳號被鎖，這台沒有嘗試";

    private async Task Go(CommandHost host)
    {
        var target = host.Target;
        var stop = host.Cancel = new CancellationTokenSource();
        var isFirst = target.WithPassword && _world.SignIns.IsFirst(target.Account.Id, host);
        ICommandLink? link = null;
        // Until a connection has been begun, no server can have seen the password.
        var mayBeSent = false;
        try
        {
            host.State = CommandState.Connecting;
            Updated?.Invoke();
            mayBeSent = target.WithPassword;
            try { link = await _world.Connect(target, stop.Token); }
            catch (Exception problem) when (problem is not OutOfMemoryException) { NotConnected(host, problem, isFirst); return; }
            if (target.WithPassword)
            {
                // A sign-in with a key file says nothing about the password.
                if (target.Host.KeyFile is null && _world.Now.IsStillSaved(target.Account.Id, target.Account.Secret)) _world.SignIns.Worked(target.Account.Id);
                else _world.SignIns.Over(host, true);
            }
            if (stop.IsCancellationRequested) { NotRun(host, host.StopWhy ?? StoppedByPerson); return; }
            // Signing in takes a moment. A host that has become another one, or production, gets no command.
            if (!IsAsConfirmed(target, out _)) { NotRun(host, Changed); return; }
            host.State = CommandState.Running;
            Updated?.Invoke();
            CommandOutput output;
            try { output = await link.Run(Command, Limit, stop.Token); }
            catch (Exception problem) when (problem is not OutOfMemoryException) { output = new(CommandEnd.Lost); }
            Finish(host, new CommandResult(output, output.End == CommandEnd.NotRun ? host.StopWhy ?? StoppedByPerson : ""));
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Broke(host, mayBeSent, problem); }
        finally
        {
            // Nothing that fails here may leave the others waiting.
            try { link?.Dispose(); }
            catch (Exception problem) when (problem is not OutOfMemoryException) { Report(problem); }
            stop.Dispose();
            host.Cancel = null;
            Pump();
        }
    }

    /// <summary>Something unexpected ended the work on a host. Neither it nor those that wait for its sign-in stay as they are.</summary>
    private void Broke(CommandHost host, bool mayBeSent, Exception problem)
    {
        // Nothing to say when the result of the sign-in has been told already.
        _world.SignIns.Over(host, !mayBeSent);
        Report(problem);
        if (host.State == CommandState.Done) return;
        NotRun(host, "沒有執行：未預期的錯誤");
    }

    private void Report(Exception problem)
    {
        try { _world.Failed(problem); }
        catch (Exception again) when (again is not OutOfMemoryException) { /* A notification must not prevent cleanup. */ }
    }

    private void NotConnected(CommandHost host, Exception problem, bool isFirst)
    {
        var target = host.Target;
        var failure = problem as CommandConnectFailure;
        var passwordSent = failure?.PasswordSent ?? true;
        if (failure?.Problem == CommandProblem.WrongSignIn && target.WithPassword && passwordSent)
        {
            // Marked first, so that nothing starts with it in between.
            try
            {
                _world.Refused(target.Account);
                _world.SignIns.Over(host, false);
                NotRun(host, $"登入被拒絕：主機不接受帳號「{target.Account.Name}」的密碼。密碼只送出一次，沒有重試");
            }
            finally { StopRefused(target.Account); }
            return;
        }
        // When nobody knows, for example after a cancel, the password counts as sent.
        var mayBeSent = target.WithPassword && passwordSent && (failure?.SignInBegan ?? true);
        _world.SignIns.Over(host, !mayBeSent);
        var why = host.StopWhy ?? (failure is null && problem is OperationCanceledException ? StoppedByPerson : failure?.Problem switch
        {
            CommandProblem.WrongSignIn when !passwordSent => target.Host.KeyFile is null ? "主機不接受這種登入方式，沒有送出密碼" : "主機不接受這把金鑰，沒有送出密碼",
            CommandProblem.WrongSignIn => "登入被拒絕，沒有重試",
            CommandProblem.ServerUnknown => "沒有執行：主機身分還沒確認，請先連線一次",
            CommandProblem.ServerChanged => "沒有執行：主機身分和之前不同",
            CommandProblem.AnotherStep => "主機要求額外的登入步驟，沒有執行",
            CommandProblem.Unreachable => "主機沒有回應，沒有執行",
            CommandProblem.NoCommonSecurity => "主機的加密方式太舊，沒有連線",
            CommandProblem.KeyFile => "金鑰檔無法使用",
            CommandProblem.KeyFileLocked => "金鑰檔需要密碼，無法批次執行",
            _ => "無法連線，沒有執行",
        });
        NotRun(host, why, danger: host.StopWhy is null && failure?.Problem == CommandProblem.ServerChanged);
        if (mayBeSent && isFirst) StopUnclear(target.Account);
    }

    private IEnumerable<CommandHost> WaitingWith(Account account) => Hosts.Where(h => h.State == CommandState.Waiting && h.Target.WithPassword
        && FirstSignIns.IsStoppedBy(h.Target.Account.Id, h.Target.Account.Secret!, account.Id, account.Secret)).ToArray();

    private void StopUnclear(Account account)
    {
        foreach (var host in WaitingWith(account)) NotRun(host, Unclear(account));
    }

    /// <summary>A server has refused this password, here or in a tab. Those that are signed in already go on.</summary>
    public void StopRefused(Account refused)
    {
        foreach (var host in WaitingWith(refused)) NotRun(host, RefusedElsewhere(refused));
        foreach (var host in Hosts.Where(h => h.State == CommandState.Connecting && h.Target.WithPassword
            && FirstSignIns.IsStoppedBy(h.Target.Account.Id, h.Target.Account.Secret!, refused.Id, refused.Secret)).ToArray())
            Stop(host, $"已停止：另一台主機拒絕了帳號「{refused.Name}」的密碼。沒有執行，這台的密碼可能已經送出");
    }

    /// <summary>After a change of the list. An attempt with a saved password does not outlive the details that it was confirmed with.</summary>
    public void ListChanged()
    {
        foreach (var host in Hosts.Where(h => h.State == CommandState.Connecting && h.Target.WithPassword).ToArray())
            if (!_world.Now.IsAsItWas(host.Target.Host, host.Target.Account)) Stop(host, Changed);
        Pump();
    }

    /// <summary>Ends what runs and starts nothing more.</summary>
    public void StopAll()
    {
        _stopped = true;
        foreach (var host in Hosts.Where(h => h.State == CommandState.Waiting).ToArray()) NotRun(host, StoppedByPerson);
        foreach (var host in Hosts.Where(h => h.State != CommandState.Done).ToArray()) Stop(host, null);
    }

    private static void Stop(CommandHost host, string? why)
    {
        if (host.Cancel is not { IsCancellationRequested: false } cancel) return;
        host.StopWhy = why;
        cancel.Cancel();
    }

    private void NotRun(CommandHost host, string why, bool danger = false) => Finish(host, new CommandResult(new(CommandEnd.NotRun), why, danger));

    private void Finish(CommandHost host, CommandResult result)
    {
        (host.State, host.Result, host.Turn) = (CommandState.Done, result, null);
        try { Updated?.Invoke(); }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Report(problem); }
    }
}
