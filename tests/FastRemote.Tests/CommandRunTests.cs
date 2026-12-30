using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class CommandRunTests
{
    private sealed class Link(World world, string name) : ICommandLink
    {
        public TaskCompletionSource<CommandOutput> Ran { get; } = new();
        public bool Started, Disposed, FailsToClose;
        public string? Command;

        public Task<CommandOutput> Run(string command, TimeSpan limit, CancellationToken stop)
        {
            (Started, Command) = (true, command);
            world.Log.Add($"run {name}");
            stop.Register(() => Ran.TrySetResult(new(CommandEnd.Stopped, Output: "part")));
            return Ran.Task;
        }

        public void Dispose()
        {
            Disposed = true;
            if (FailsToClose) throw new IOException("closing");
        }
    }

    private sealed class Attempt
    {
        public required CommandTarget Target;
        public required Link Link;
        public required CancellationToken Stop;
        public long At;
        public TaskCompletionSource<ICommandLink> Connected { get; } = new();
    }

    private sealed class World : ICommandWorld
    {
        public long Time = 1000;
        public Inventory Now { get; set; } = new();
        public FirstSignIns SignIns { get; }
        public List<Attempt> Attempts { get; } = [];
        public List<Account> RefusedOnes { get; } = [];
        public List<string> Log { get; } = [];
        public List<Exception> Failures { get; } = [];
        public bool FailsToMark, FailsToReport;
        public CommandRun? Run;
        private readonly Queue<long> _starts = new();

        public World() => SignIns = new(() => Time);

        public void Refused(Account tried)
        {
            if (FailsToMark) throw new IOException("marking");
            RefusedOnes.Add(tried);
            SignIns.Refused(tried.Id);
            Now = Now with { Accounts = [.. Now.Accounts.Select(a => a.Id == tried.Id ? a with { Refused = true } : a)] };
        }

        public void Failed(Exception problem)
        {
            Failures.Add(problem);
            if (FailsToReport) throw new IOException("reporting");
        }

        public Task<ICommandLink> Connect(CommandTarget target, CancellationToken stop)
        {
            var attempt = new Attempt { Target = target, Link = new Link(this, target.Host.Name), Stop = stop, At = Time };
            stop.Register(() => attempt.Connected.TrySetCanceled(stop));
            Attempts.Add(attempt);
            Log.Add($"connect {target.Host.Name}");
            return attempt.Connected.Task;
        }

        /// <summary>An SSH account with <paramref name="hosts"/> hosts that may all take its saved password.</summary>
        public Account Add(string name, int hosts, Place place = Place.None, string? keyFile = null, bool secret = true)
        {
            var account = new Account { Id = Guid.NewGuid(), Name = name, User = "ops", Protocol = Protocol.Ssh, Secret = secret ? [1, (byte)Now.Accounts.Count] : null };
            var group = new Group { Id = Guid.NewGuid(), Name = name, Place = place };
            var added = Enumerable.Range(0, hosts).Select(i => new Host { Id = Guid.NewGuid(), Name = $"{name}{i}", Address = $"{name}{i}.test", Protocol = Protocol.Ssh, Account = account.Id, Group = group.Id, KeyFile = keyFile }).ToArray();
            Now = Now with { Accounts = [.. Now.Accounts, account], Groups = [.. Now.Groups, group], Hosts = [.. Now.Hosts, .. added] };
            if (secret) Now = Now with { Hosts = [.. Now.Hosts.Select(h => added.Any(a => a.Id == h.Id) ? h with { Allowed = Now.AllowanceFor(h) } : h)] };
            return account;
        }

        public CommandRun Start(string command = "uptime", Action? updated = null)
        {
            Run = new CommandRun(command, TimeSpan.FromMinutes(2), [.. Now.Hosts.Select(h => CommandRun.TargetOf(Now, h))], this, () => Time, _starts);
            Run.Updated += updated;
            Run.Pump();
            return Run;
        }

        public Attempt Of(string host) => Attempts.Single(a => a.Target.Host.Name == host);
        public void Later(long milliseconds = 1000) { Time += milliseconds; Run!.Pump(); }
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 2000 && !done(); i++) await Task.Delay(1);
        Assert.True(done());
    }

    private static CommandHost Host(CommandRun run, string name) => run.Hosts.Single(h => h.HostName == name);
    private static async Task SignIn(World world, string host)
    {
        var attempt = world.Of(host);
        attempt.Connected.SetResult(attempt.Link);
        await Until(() => attempt.Link.Started);
    }

    private static async Task Finish(World world, string host, int exit = 0)
    {
        if (!world.Of(host).Link.Started) await SignIn(world, host);
        world.Of(host).Link.Ran.SetResult(new(CommandEnd.Finished, exit, Output: "ok"));
        await Until(() => Host(world.Run!, host).State == CommandState.Done);
    }

    [Theory]
    [InlineData(null, "主機不接受這種登入方式，沒有送出密碼")]
    [InlineData("key.test", "主機不接受這把金鑰，沒有送出密碼")]
    public async Task ARefusalBeforeAnyPasswordWasSentMarksNothingAndTheOthersGoOn(string? keyFile, string why)
    {
        var world = new World();
        var account = world.Add("a", 2, keyFile: keyFile);
        var run = world.Start();
        world.Of("a0").Connected.SetException(new CommandConnectFailure(CommandProblem.WrongSignIn, signInBegan: true) { PasswordSent = false });
        await Until(() => Host(run, "a0").State == CommandState.Done);
        world.Later();
        Assert.Empty(world.RefusedOnes);
        Assert.False(world.SignIns.IsRefused(account.Id));
        Assert.Equal(why, Host(run, "a0").Result!.Why);
        await Finish(world, "a1");
    }

    [Fact]
    public async Task AnotherSignInStepDoesNotMarkTheAccountOrLetOthersThrough()
    {
        var world = new World();
        var account = world.Add("a", 3);
        var run = world.Start();
        world.Of("a0").Connected.SetException(new CommandConnectFailure(CommandProblem.AnotherStep, signInBegan: true));
        await Until(() => run.IsOver);
        world.Later();
        Assert.Empty(world.RefusedOnes);
        Assert.False(world.SignIns.IsRefused(account.Id));
        Assert.Single(world.Attempts);
        Assert.Contains("額外", Host(run, "a0").Result!.Why);
    }

    [Fact]
    public async Task ARefusedPasswordThatWasSentStopsTheOthers()
    {
        var world = new World();
        world.Add("a", 2);
        var run = world.Start();
        world.Of("a0").Connected.SetException(new CommandConnectFailure(CommandProblem.WrongSignIn, signInBegan: true));
        await Until(() => run.IsOver);
        Assert.Single(world.RefusedOnes);
        Assert.Single(world.Attempts);
    }

    [Fact]
    public async Task AConnectionThatFailsToCloseDoesNotHoldUpTheOthers()
    {
        var world = new World();
        world.Add("k", 4, keyFile: "key.test", secret: false);
        var run = world.Start();
        Assert.Equal(2, world.Attempts.Count);
        world.Of("k0").Link.FailsToClose = true;
        // Time passes without anything looking at the queue: the end of a host has to.
        world.Time += 10_000;
        await Finish(world, "k0");
        await Until(() => world.Attempts.Count > 2);
    }

    [Fact]
    public async Task AnUnexpectedErrorBeforeTheConnectionEndsThatHostAndTheOthersGoOn()
    {
        var world = new World();
        world.Add("a", 3);
        var thrown = false;
        var run = world.Start(updated: () =>
        {
            if (thrown) return;
            thrown = true;
            throw new InvalidOperationException("showing");
        });
        Assert.Equal("沒有執行：未預期的錯誤", Host(run, "a0").Result?.Why);
        Assert.IsType<InvalidOperationException>(Assert.Single(world.Failures));
        world.Later();
        // Nothing was sent, so the next one finds out about the password.
        await Finish(world, "a1");
        world.Later();
        await Finish(world, "a2");
        Assert.True(run.IsOver);
    }

    [Fact]
    public async Task AnUnexpectedErrorAfterTheConnectionBeganCountsThePasswordAsSent()
    {
        var world = new World { FailsToMark = true };
        world.Add("a", 3);
        var run = world.Start();
        world.Of("a0").Connected.SetException(new CommandConnectFailure(CommandProblem.WrongSignIn, signInBegan: true));
        await Until(() => Host(run, "a0").State == CommandState.Done);
        world.Later();
        Assert.True(run.IsOver);
        Assert.Single(world.Attempts);
        Assert.Single(world.Failures);
        Assert.Equal("沒有執行：未預期的錯誤", Host(run, "a0").Result!.Why);
    }

    [Fact]
    public async Task AFailureToMarkAfterAnEarlierSuccessStillStopsOnlyTheRefusedVersion()
    {
        var world = new World { FailsToMark = true };
        var account = world.Add("a", 4);
        world.SignIns.Worked(account.Id);
        var run = world.Start();
        Assert.Equal(2, world.Attempts.Count);
        run.StopRefused(account with { Secret = [7] });
        Assert.All(world.Attempts, a => Assert.False(a.Stop.IsCancellationRequested));
        world.Of("a0").Connected.SetException(new CommandConnectFailure(CommandProblem.WrongSignIn, signInBegan: true));
        await Until(() => run.IsOver);
        world.Later();
        Assert.True(world.Of("a1").Stop.IsCancellationRequested);
        Assert.Equal(2, world.Attempts.Count);
        Assert.Single(world.Failures);
        Assert.All(run.Hosts, h => Assert.Equal(CommandEnd.NotRun, h.Result!.End));
    }

    [Fact]
    public async Task ResultsAndCancellationSurviveDisplayAndReportingFailures()
    {
        var world = new World { FailsToReport = true };
        world.Add("a", 4, keyFile: "key.test", secret: false);
        var fail = false;
        var run = world.Start(updated: () => { if (fail) throw new IOException("display"); });
        fail = true;
        run.StopAll();
        await Until(() => run.IsOver);
        Assert.All(world.Attempts, a => Assert.True(a.Stop.IsCancellationRequested));
        Assert.Equal(4, world.Failures.Count);
        Assert.Equal(2, world.Attempts.Count);
    }

    [Fact]
    public async Task OneHostOfAnAccountGoesFirstAndTheOthersWaitUntilItsPasswordHasWorked()
    {
        var world = new World();
        world.Add("a", 3);
        world.Add("b", 2);
        var run = world.Start();
        Assert.Equal(["connect a0", "connect b0"], world.Log);
        world.Later();
        world.Later();
        Assert.Equal(2, world.Attempts.Count);
        await SignIn(world, "a0");
        world.Later(1);
        Assert.Equal(["connect a1", "connect a2"], world.Log.Skip(3));
        Assert.Equal(CommandState.Waiting, Host(run, "b1").State);
    }

    [Fact]
    public async Task AtMostTwoConnectionsBeginInAnySecondAndEightRunTogether()
    {
        var world = new World();
        // Key files only, so that no password makes them wait for each other.
        world.Add("k", 12, keyFile: "key.test", secret: false);
        var run = world.Start();
        Assert.Equal(2, world.Attempts.Count);
        world.Later(999);
        Assert.Equal(2, world.Attempts.Count);
        for (var i = 0; i < 10; i++) world.Later(i == 0 ? 1 : 1000);
        Assert.Equal(CommandRun.Together, world.Attempts.Count);
        Assert.Equal(CommandRun.Together, run.Active);
        for (var i = 2; i < world.Attempts.Count; i++) Assert.True(world.Attempts[i].At - world.Attempts[i - 2].At >= 1000);
        await Finish(world, "k0");
        world.Later();
        Assert.Equal(9, world.Attempts.Count);
        Assert.Equal(8, run.Active);
    }

    [Fact]
    public void TheNextRunOfAWindowKeepsThePace()
    {
        var world = new World();
        world.Add("k", 4, keyFile: "key.test", secret: false);
        world.Start().StopAll();
        var next = world.Start();
        Assert.Equal(2, world.Attempts.Count);
        Assert.Equal(0, next.Active);
    }

    [Fact]
    public async Task ARefusalIsOneAttemptAndStopsAllOthersWithThatPassword()
    {
        var world = new World();
        var account = world.Add("a", 3);
        world.Add("b", 1);
        var run = world.Start();
        world.Of("a0").Connected.SetException(new CommandConnectFailure(CommandProblem.WrongSignIn, signInBegan: true));
        await Until(() => Host(run, "a0").State == CommandState.Done);
        for (var i = 0; i < 5; i++) world.Later();
        Assert.Equal(account.Id, Assert.Single(world.RefusedOnes).Id);
        Assert.Single(world.Attempts, a => a.Target.Account.Id == account.Id);
        Assert.All(run.Hosts.Where(h => h.HostName.StartsWith('a')), h => Assert.Equal(CommandEnd.NotRun, h.Result!.End));
        Assert.Contains("拒絕", Host(run, "a2").Result!.Why);
        // The other account is not touched.
        Assert.Equal(CommandState.Connecting, Host(run, "b0").State);
    }

    [Fact]
    public async Task ARefusalInATabStopsThoseThatWaitAndThoseThatAreSigningIn()
    {
        var world = new World();
        var account = world.Add("a", 4);
        world.SignIns.Worked(account.Id);
        var run = world.Start();
        await SignIn(world, "a0");
        Assert.Equal(CommandState.Connecting, Host(run, "a1").State);
        world.Refused(account);
        run.StopRefused(account);
        await Until(() => Host(run, "a1").State == CommandState.Done);
        world.Later();
        Assert.Equal(2, world.Attempts.Count);
        Assert.True(world.Of("a1").Stop.IsCancellationRequested);
        Assert.Contains("可能已經送出", Host(run, "a1").Result!.Why);
        Assert.Equal(CommandState.Done, Host(run, "a3").State);
        // One that was signed in already goes on.
        Assert.Equal(CommandState.Running, Host(run, "a0").State);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AnUnclearEndOfTheFirstStopsTheOthersOfTheAccountAndOneWithoutAPasswordSentDoesNot(bool signInBegan, bool othersTry)
    {
        var world = new World();
        world.Add("a", 3);
        var run = world.Start();
        world.Of("a0").Connected.SetException(new CommandConnectFailure(CommandProblem.Unreachable, signInBegan));
        await Until(() => Host(run, "a0").State == CommandState.Done);
        world.Later();
        world.Later();
        Assert.Equal(othersTry ? 2 : 1, world.Attempts.Count);
        if (!othersTry) Assert.All(run.Hosts.Skip(1), h => Assert.Contains("沒有明確結果", h.Result!.Why));
        Assert.Empty(world.RefusedOnes);
    }

    [Fact]
    public async Task AnUnclearEndOfATabThatGoesFirstAlsoStopsThoseThatWaitForIt()
    {
        var world = new World();
        var account = world.Add("a", 2);
        var tab = new Tab();
        Assert.Null(world.SignIns.Before(account.Id, tab));
        var run = world.Start();
        Assert.Empty(world.Attempts);
        world.SignIns.Over(tab, nothingSent: false);
        world.Later();
        await Until(() => run.IsOver);
        Assert.Empty(world.Attempts);
    }

    private sealed class Tab : ISigningIn { public string HostName => "tab.test"; }

    [Theory]
    [InlineData("address")]
    [InlineData("port")]
    [InlineData("user")]
    [InlineData("account")]
    [InlineData("keyFile")]
    [InlineData("production")]
    [InlineData("gone")]
    [InlineData("allowed")]
    public void AHostThatChangedAfterItWasConfirmedIsNotRun(string what)
    {
        var world = new World();
        world.Add("a", 1);
        var targets = world.Now.Hosts.Select(h => CommandRun.TargetOf(world.Now, h)).ToArray();
        var host = world.Now.Hosts[0];
        world.Now = what switch
        {
            "address" => world.Now with { Hosts = [host with { Address = "other.test" }] },
            "port" => world.Now with { Hosts = [host with { Port = 2222 }] },
            "user" => world.Now with { Accounts = [world.Now.Accounts[0] with { User = "root" }] },
            "account" => world.Now with { Hosts = [host with { Account = null }] },
            "keyFile" => world.Now with { Hosts = [host with { KeyFile = "key.test" }] },
            "production" => world.Now with { Groups = [world.Now.Groups[0] with { Place = Place.Production }] },
            "gone" => world.Now with { Hosts = [] },
            _ => world.Now with { Hosts = [host with { Allowed = null }] },
        };
        var run = new CommandRun("uptime", TimeSpan.FromMinutes(1), targets, world, () => world.Time);
        run.Pump();
        Assert.Empty(world.Attempts);
        Assert.Equal(CommandRun.Changed, run.Hosts[0].Result!.Why);
    }

    [Fact]
    public void ARefusedOrChangedPasswordIsNotSent()
    {
        var world = new World();
        var (a, b) = (world.Add("a", 1), world.Add("b", 1));
        var targets = world.Now.Hosts.Select(h => CommandRun.TargetOf(world.Now, h)).ToArray();
        world.SignIns.Refused(a.Id);
        world.Now = world.Now with { Accounts = [.. world.Now.Accounts.Select(x => x.Id == b.Id ? x with { Secret = [9] } : x)] };
        var run = new CommandRun("uptime", TimeSpan.FromMinutes(1), targets, world, () => world.Time);
        run.Pump();
        Assert.Empty(world.Attempts);
        Assert.True(run.IsOver);
    }

    [Fact]
    public async Task AHostThatBecomesProductionWhileItSignsInGetsNoCommand()
    {
        var world = new World();
        world.Add("a", 1);
        var run = world.Start();
        world.Now = world.Now with { Groups = [world.Now.Groups[0] with { Place = Place.Production }] };
        var attempt = world.Of("a0");
        attempt.Connected.SetResult(attempt.Link);
        await Until(() => run.IsOver);
        Assert.False(attempt.Link.Started);
        Assert.True(attempt.Link.Disposed);
        Assert.Equal(CommandRun.Changed, run.Hosts[0].Result!.Why);
    }

    [Fact]
    public async Task AChangeOfTheListCancelsASignInWithASavedPassword()
    {
        var world = new World();
        world.Add("a", 1);
        var run = world.Start();
        world.Now = world.Now with { Hosts = [world.Now.Hosts[0] with { Address = "other.test" }] };
        run.ListChanged();
        await Until(() => run.IsOver);
        Assert.True(world.Of("a0").Stop.IsCancellationRequested);
        Assert.Equal(CommandRun.Changed, run.Hosts[0].Result!.Why);
    }

    [Fact]
    public async Task StoppingAllEndsWhatRunsAndStartsNoMore()
    {
        var world = new World();
        world.Add("k", 5, keyFile: "key.test", secret: false);
        var run = world.Start("sleep 60");
        await SignIn(world, "k0");
        run.StopAll();
        await Until(() => run.IsOver);
        world.Later();
        world.Later();
        Assert.Equal(2, world.Attempts.Count);
        Assert.Equal((CommandEnd.Stopped, "part"), (Host(run, "k0").Result!.End, Host(run, "k0").Result!.Data.Output));
        Assert.Contains("可能還在主機上執行", Host(run, "k0").Result!.Text);
        Assert.Equal(CommandEnd.NotRun, Host(run, "k1").Result!.End);
        Assert.Equal(CommandEnd.NotRun, Host(run, "k4").Result!.End);
        Assert.Equal("sleep 60", world.Of("k0").Link.Command);
    }

    [Theory]
    [InlineData(CommandProblem.ServerUnknown, false, "請先連線一次")]
    [InlineData(CommandProblem.ServerChanged, true, "和之前不同")]
    [InlineData(CommandProblem.KeyFileLocked, false, "無法批次執行")]
    public async Task AFailureToConnectIsSaidAndNeverTriedAgain(CommandProblem problem, bool danger, string says)
    {
        var world = new World();
        world.Add("a", 1);
        var run = world.Start();
        world.Of("a0").Connected.SetException(new CommandConnectFailure(problem, signInBegan: false));
        await Until(() => run.IsOver);
        world.Later();
        Assert.Single(world.Attempts);
        Assert.Contains(says, run.Hosts[0].Result!.Text);
        Assert.Equal(danger, run.Hosts[0].Result!.Danger);
    }

    [Fact]
    public async Task ASignInWithAKeyFileDoesNotShowThatThePasswordIsRight()
    {
        var world = new World();
        var account = world.Add("a", 2, keyFile: "key.test");
        var run = world.Start();
        await SignIn(world, "a0");
        world.Later();
        // The next one finds out by itself: it goes first now.
        Assert.True(world.SignIns.IsFirst(account.Id, Host(run, "a1")));
    }

    [Fact]
    public void WhyAHostCannotTakePartIsSaidBeforeAnythingIsConnected()
    {
        var world = new World();
        world.Add("a", 1);
        var host = world.Now.Hosts[0];
        string? Why(Inventory now, Host of, KeyFileState key = KeyFileState.Fine, bool refused = false)
        {
            var reason = CommandRun.WhyNot(now, of, _ => refused, key);
            var indexed = new HostLookup(now).For(of);
            Assert.Equal(reason, CommandRun.WhyNot(indexed, of, _ => refused, key));
            if (reason is null) Assert.Equal(CommandRun.TargetOf(now, of), CommandRun.TargetOf(indexed, of));
            return reason;
        }
        Assert.Contains("身分還沒確認", Why(world.Now, host));
        var known = world.Now with { Servers = [new("a0.test", 22, "ssh-ed25519", "f")] };
        Assert.Null(Why(known, host));
        var group = known.Groups[0] with { Account = host.Account };
        var other = known.Accounts[0] with { Id = Guid.NewGuid() };
        Assert.Null(Why(known with
        {
            Groups = [group], Accounts = [other, .. known.Accounts],
            Servers = [new("A0.TEST", 22, "ssh-ed25519", "f"), new("a0.test", 2222, "ssh-ed25519", "g")],
        }, host with { Account = null }));
        Assert.Contains("兩個不同", Why(known with { Servers = [.. known.Servers, new("a0.test", 22, "ssh-ed25519", "g")] }, host));
        Assert.Contains("拒絕", Why(known, host, refused: true));
        Assert.Contains("沒有同意", Why(known with { Hosts = [host with { Allowed = null }] }, host with { Allowed = null })?.Replace("還沒有", "沒有"));
        Assert.Contains("沒有儲存", Why(known with { Accounts = [known.Accounts[0] with { Secret = null }] }, host));
        Assert.Contains("帳號", Why(known, host with { Account = null }));
        var keyed = host with { KeyFile = "key.test", Allowed = null };
        Assert.Null(Why(known, keyed));
        Assert.Null(Why(known, keyed, refused: true));
        Assert.Contains("金鑰檔需要密碼", Why(known, keyed, KeyFileState.NeedsPassphrase));
        Assert.Contains("無法使用", Why(known, keyed, KeyFileState.Unreadable));
        Assert.False(CommandRun.TargetOf(known, keyed).WithPassword);
        Assert.True(CommandRun.TargetOf(known, host).WithPassword);
    }
}
