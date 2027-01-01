using System.Security.Cryptography;
using System.Text;
using FastRemote.Core;
using FastRemote.Ssh;
using Xunit;

namespace FastRemote.Tests;

public sealed class KnownServerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private sealed class Protection : IProtection
    {
        public byte[] Protect(byte[] data, string purpose) => [.. SHA256.HashData(Encoding.UTF8.GetBytes(purpose)), .. data];
        public byte[] Open(byte[] secret, string purpose) =>
            secret.Length >= 32 && secret.AsSpan(0, 32).SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(purpose))) ? secret[32..] : throw new CryptographicException();
    }

    private static readonly KnownServer First = new("build.example.test", 22, "ssh-ed25519", "aaa");
    private static readonly KnownServer Other = new("files.example.test", 22, "ssh-ed25519", "ccc");

    private static HostKeys Keys(Inventory list) => new(list.Servers.Select(Key));
    private static HostKey Key(KnownServer s) => new(s.Host, s.Port, s.Kind, s.Fingerprint);

    [Fact]
    public void TwoWindowsThatAcceptTheSameServerAddItOnce()
    {
        var list = new Inventory().WithServer(First);
        var second = First with { Host = "BUILD.example.test" };
        Assert.Same(list, list.WithServer(second));
        Assert.Equal(ServerState.Known, list.WithServer(second).StateOf(second));
    }

    [Fact]
    public void TheSecondWindowWithAnotherFingerprintIsNotAcceptedAndOverwritesNothing()
    {
        var list = new Inventory().WithServer(First);
        var other = First with { Fingerprint = "bbb" };
        Assert.Same(list, list.WithServer(other));
        Assert.Equal(ServerState.Changed, list.StateOf(other));
        Assert.Equal(First, Assert.Single(list.Servers));
        Assert.Equal(ServerState.New, list.StateOf(First with { Port = 2222 }));
    }

    [Fact]
    public void AServerThatIsListedTwiceDoesNotStopAnyHost()
    {
        var list = new Inventory { Servers = [First, First with { Host = "Build.Example.Test" }, Other] };
        var keys = Keys(list);
        Assert.Equal(KeyCheck.Known, keys.Check(Key(First)));
        Assert.Equal(KeyCheck.Known, keys.Check(Key(Other)));
        Assert.False(list.HasTwoServers(First.Host, 22));
        Assert.Equal([First, Other], list.WithoutRepeatedServers().Servers);
    }

    [Fact]
    public void TwoIdentitiesForOneAddressRefuseThatAddressOnly()
    {
        var other = First with { Fingerprint = "bbb" };
        var list = new Inventory { Servers = [First, other, First, Other] };
        var keys = Keys(list);
        Assert.Equal(KeyCheck.Changed, keys.Check(Key(First)));
        Assert.Equal(KeyCheck.Changed, keys.Check(Key(other)));
        Assert.Null(keys.Find(First.Host, 22));
        Assert.Throws<InvalidOperationException>(() => keys.Accept(Key(First)));
        Assert.Equal(KeyCheck.Known, keys.Check(Key(Other)));
        Assert.True(list.HasTwoServers("BUILD.example.test", 22));
        // Both stay until the person decides, and forgetting removes all of them.
        Assert.Equal([First, other, Other], list.WithoutRepeatedServers().Servers);
        Assert.Equal([Other], list.WithoutServers(First.Host, 22).Servers);
        keys.Forget(First.Host, 22);
        Assert.Equal(KeyCheck.New, keys.Check(Key(First)));
    }

    [Fact]
    public void AnAffectedListIsReadAsItsOwnAndHealsAtTheNextSave()
    {
        Store New() => new(_folder, new Protection()) { Wait = _ => { } };
        New().Save(new Inventory { Servers = [First, First, Other] });
        var store = New();
        var (list, trust) = store.Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.Equal([First, Other], list.Servers);
        Assert.Equal(KeyCheck.Known, Keys(list).Check(Key(Other)));
        store.Save(list);
        Assert.Equal(1, File.ReadAllText(Path.Combine(_folder, "hosts2.json")).Split("aaa").Length - 1);
    }
}

public sealed class SavedSendTests
{
    private static (Inventory List, Host Host, Account Account) Make()
    {
        var account = new Account { Id = Guid.NewGuid(), Name = "a", User = "u", Protocol = Protocol.Ssh, Secret = [1] };
        var host = new Host { Id = Guid.NewGuid(), Name = "h", Address = "192.0.2.1", Protocol = Protocol.Ssh, Account = account.Id };
        var list = new Inventory { Accounts = [account], Hosts = [host] };
        host = host with { Allowed = list.AllowanceFor(host) };
        return (list with { Hosts = [host] }, host, account);
    }

    [Fact]
    public void ACaseOnlySshUserChangeRequiresASeparateConfirmation()
    {
        var (list, host, account) = Make();
        Assert.True(list.MaySendPassword(host));
        var changed = list with { Accounts = [account with { User = "U" }] };
        Assert.False(changed.MaySendPassword(host));
        Assert.Null(changed.WithoutStaleApprovals().Hosts.Single().Allowed);
        var confirmed = host with { Allowed = changed.AllowanceFor(host) };
        Assert.True(changed.MaySendPassword(confirmed));
        Assert.False(list.MaySendPassword(confirmed));
    }

    [Fact]
    public void AnOlderSshConfirmationDoesNotSayWhichCaseWasSeen()
    {
        var (list, host, account) = Make();
        var old = host with { Allowed = $"Ssh 9:192.0.2.1 22 1:u 0: {account.Id}" };
        Assert.False(list.MaySendPassword(old));
        Assert.Null((list with { Hosts = [old] }).WithoutStaleApprovals().Hosts.Single().Allowed);
        var rdp = host with { Protocol = Protocol.Rdp, Allowed = $"Rdp 9:192.0.2.1 3389 1:u 0: {account.Id}" };
        var windows = list with { Hosts = [rdp], Accounts = [account with { Protocol = Protocol.Rdp, User = "U" }] };
        Assert.True(windows.MaySendPassword(rdp));
    }

    [Fact]
    public void AHostThatIsAsItWasGetsThePassword()
    {
        var (list, host, account) = Make();
        Assert.Equal(SavedSend.Go, list.StillSend(host, account));
        Assert.Equal(SavedSend.Gone, (list with { Hosts = [] }).StillSend(host, account));
    }

    [Theory]
    [InlineData("address")]
    [InlineData("port")]
    [InlineData("protocol")]
    [InlineData("account")]
    [InlineData("allowed")]
    public void AChangedHostStartsAgain(string what)
    {
        var (list, host, account) = Make();
        var other = account with { Id = Guid.NewGuid() };
        var next = what switch
        {
            "address" => host with { Address = "192.0.2.2" },
            "port" => host with { Port = 2222 },
            "protocol" => host with { Protocol = Protocol.Rdp },
            "account" => host with { Account = other.Id },
            _ => host with { Allowed = null },
        };
        list = list with { Accounts = [account, other] };
        // Also when the person has allowed the new one in the meantime.
        if (what != "allowed") next = next with { Allowed = list.AllowanceFor(next) };
        Assert.Equal(SavedSend.StartAgain, (list with { Hosts = [next] }).StillSend(host, account));
    }
}

public sealed class ApprovalTests
{
    private static readonly Account Account = new() { Id = Guid.NewGuid(), Name = "維運", User = "ops", Domain = "EXAMPLE", Secret = [1] };
    private static readonly Host Host = new() { Id = Guid.NewGuid(), Name = "h", Address = "192.0.2.1", Account = Account.Id };
    private static readonly Inventory List = new() { Accounts = [Account], Hosts = [Host] };

    private static Inventory With(Account account) => List with { Accounts = [account] };

    [Fact]
    public void AnotherUserOrDomainVoidsTheApprovalAndAnotherPasswordDoesNot()
    {
        var approved = Host with { Allowed = List.AllowanceFor(Host) };
        Assert.True(List.MaySendPassword(approved));
        Assert.True(With(Account with { Secret = [2] }).MaySendPassword(approved));
        Assert.True(With(Account with { User = "OPS" }).MaySendPassword(approved));
        Assert.False(With(Account with { User = "other" }).MaySendPassword(approved));
        Assert.False(With(Account with { Domain = "OTHER" }).MaySendPassword(approved));
        Assert.False(List.MaySendPassword(approved with { Address = "192.0.2.2" }));
        Assert.False(List.MaySendPassword(approved with { Port = 3390 }));
    }

    [Fact]
    public void ValuesCannotRunIntoEachOther() =>
        Assert.NotEqual(With(Account with { User = "a 1:b", Domain = "c" }).AllowanceFor(Host), With(Account with { User = "a", Domain = "b 1:c" }).AllowanceFor(Host));

    [Fact]
    public void AnApprovalFromBeforeIsAskedAgain() =>
        Assert.False(List.MaySendPassword(Host with { Allowed = $"Rdp 192.0.2.1 3389 {Account.Id}" }));

    [Fact]
    public void ATypedPasswordStillTakesTheApprovalFromTheOtherHosts()
    {
        var other = Host with { Id = Guid.NewGuid() };
        var list = List with { Hosts = [Host, other with { Allowed = List.AllowanceFor(other) }] };
        var after = list.WithTypedPassword(Account with { Secret = [2] }, Host.Id);
        Assert.True(after.MaySendPassword(after.Hosts[0]));
        Assert.Null(after.Hosts[1].Allowed);
    }

    [Fact]
    public void AnAttemptIsNoLongerAsItWasWhenSomethingThatMattersChanges()
    {
        Assert.True(List.IsAsItWas(Host, Account));
        Assert.True(With(Account with { Name = "改名", Secret = [2] }).IsAsItWas(Host, Account));
        Assert.False((List with { Hosts = [] }).IsAsItWas(Host, Account));
        foreach (var changed in new[] { Host with { Address = "192.0.2.2" }, Host with { Port = 3390 }, Host with { Protocol = Protocol.Ssh }, Host with { Account = null } })
            Assert.False((List with { Hosts = [changed] }).IsAsItWas(Host, Account));
        Assert.False(With(Account with { User = "other" }).IsAsItWas(Host, Account));
        Assert.False(With(Account with { Domain = "OTHER" }).IsAsItWas(Host, Account));
        // Also an account that comes from the group.
        var group = new Group { Id = Guid.NewGuid(), Name = "g", Account = Account.Id };
        var grouped = Host with { Account = null, Group = group.Id };
        Assert.False((List with { Hosts = [grouped], Groups = [group with { Account = null }] }).IsAsItWas(grouped, Account));
    }

    [Theory]
    [InlineData(Protocol.Ssh, false)]
    [InlineData(Protocol.Rdp, true)]
    public void OnlyTheCaseOfTheUserNameChanged(Protocol protocol, bool same)
    {
        var account = new Account { Id = Guid.NewGuid(), Protocol = protocol, Name = "sample", User = "demo" };
        var host = new Host { Id = Guid.NewGuid(), Protocol = protocol, Name = "one", Address = "192.0.2.21", Account = account.Id };
        var list = new Inventory { Hosts = [host], Accounts = [account] };
        Assert.True(list.IsAsItWas(host, account));
        var changed = list with { Accounts = [account with { User = "Demo" }] };
        Assert.Equal(same, changed.IsAsItWas(host, account));
    }

    [Fact]
    public void TheQuestionShowsWhereAndAsWhomThePasswordGoes()
    {
        var text = List.PasswordQuestion(Host with { Port = 3390 });
        foreach (var part in new[] { "RDP", "192.0.2.1", "3390", "維運", "ops", "EXAMPLE" }) Assert.Contains(part, text);
        Assert.Equal("192.0.2.1", Inventory.PlaceText(Host));
        Assert.Equal("192.0.2.1，連接埠 3390", Inventory.PlaceText(Host with { Port = 3390 }));
    }
}

public sealed class ShortcutPressesTests
{
    private const int Tab = 9;
    private readonly ShortcutPresses _presses = new();

    [Fact]
    public void AReportWithoutThePressIsRefused()
    {
        Assert.False(_presses.Take(Tab, false, isDown: false, control: false, isShiftDown: false, 0));
        // Ctrl alone, as for a copy in the remote screen.
        Assert.False(_presses.Take(Tab, false, isDown: false, control: true, isShiftDown: false, 0));
        Assert.False(_presses.Take(Tab, false, isDown: true, control: false, isShiftDown: false, 0));
        Assert.False(_presses.Take(Tab, true, isDown: true, control: true, isShiftDown: false, 0));
    }

    [Fact]
    public void OnePressSwitchesOnce()
    {
        Assert.True(_presses.Take(Tab, false, true, true, false, 0));
        Assert.False(_presses.Take(Tab, false, true, true, false, 10));
        _presses.Look(Tab, true, true, false, 40);
        Assert.False(_presses.Take(Tab, false, true, true, false, 50));
        _presses.Look(Tab, false, true, false, 80);
        Assert.True(_presses.Take(Tab, false, true, true, false, 120));
    }

    [Fact]
    public void ATapThatALookSawCountsForAMomentAndOnce()
    {
        _presses.Look(Tab, true, true, true, 0);
        Assert.True(_presses.Take(Tab, true, false, false, false, 200));
        Assert.False(_presses.Take(Tab, true, false, false, false, 210));
        _presses.Look(Tab, true, true, false, 1000);
        Assert.False(_presses.Take(Tab, false, false, false, false, 1000 + ShortcutPresses.Remembered + 1));
    }

    [Fact]
    public void APressThatTheMainWindowGotIsNotReportedAgain()
    {
        _presses.Used(Tab);
        Assert.False(_presses.Take(Tab, false, true, true, false, 0));
    }
}

public sealed class ConnectLimitTests
{
    private bool _prompt;

    private bool IsOver(ConnectLimit limit, long from, long to)
    {
        for (var now = from; now <= to; now += 1000)
            if (limit.IsOver(now, () => _prompt)) return true;
        return false;
    }

    private static ConnectLimit Sent()
    {
        var limit = new ConnectLimit();
        limit.Report("asked");
        limit.Report("connecting");
        return limit;
    }

    [Fact]
    public void ASilentHostReachesTheLimit()
    {
        var limit = Sent();
        Assert.False(IsOver(limit, 0, ConnectLimit.Milliseconds - 1000));
        Assert.True(limit.IsOver(ConnectLimit.Milliseconds, () => false));
    }

    [Fact]
    public void NothingIsCountedBeforeTheConnectionIsSent()
    {
        var limit = new ConnectLimit();
        limit.Report("ready");
        Assert.False(IsOver(limit, 0, 600_000));
    }

    [Fact]
    public void AVisiblePromptOrCredentialsBeingTypedAreNeverCut()
    {
        var limit = Sent();
        limit.Report("dialog shown");
        _prompt = true;
        Assert.False(IsOver(limit, 0, 600_000));
    }

    [Fact]
    public void ADialogThatNobodyCanSeeDoesNotStopTheCount()
    {
        var limit = Sent();
        limit.Report("dialog shown");
        Assert.True(IsOver(limit, 0, ConnectLimit.Milliseconds));
    }

    [Theory]
    [InlineData("connected")]
    [InlineData("signed in")]
    [InlineData("sign-in error")]
    public void ASlowSignInThatGotPastTheNegotiationIsNotCut(string kind)
    {
        var limit = Sent();
        Assert.False(IsOver(limit, 0, 5000));
        limit.Report(kind);
        Assert.False(IsOver(limit, 6000, 600_000));
    }

    [Fact]
    public void TheCountStartsAgainAfterAPrompt()
    {
        var limit = Sent();
        Assert.False(IsOver(limit, 0, 50_000));
        _prompt = true;
        Assert.False(IsOver(limit, 51_000, 200_000));
        _prompt = false;
        Assert.False(IsOver(limit, 201_000, 201_000 + ConnectLimit.Milliseconds - 1000));
        Assert.True(limit.IsOver(201_000 + ConnectLimit.Milliseconds, () => false));
    }
}

public sealed class ReportLimitTests
{
    [Fact]
    public void TooManyLinesInASecondAreTooMany()
    {
        var limit = new ReportLimit();
        for (var i = 0; i < ReportLimit.MostPerSecond; i++) Assert.True(limit.Came(5000));
        Assert.False(limit.Came(5999));
        Assert.True(limit.Came(6000));
    }

    [Fact]
    public void ASteadyConnectionIsNeverCut()
    {
        var limit = new ReportLimit();
        for (var i = 0; i < 100_000; i++) Assert.True(limit.Came(i * 10));
    }

    [Fact]
    public void OnlySoManyWaitForTheMainWindow()
    {
        var limit = new ReportLimit();
        for (var i = 0; i < ReportLimit.MostWaiting; i++) Assert.True(limit.MayWait());
        Assert.False(limit.MayWait());
        limit.Taken();
        limit.Taken();
        Assert.True(limit.MayWait());
    }

    [Theory]
    [InlineData("pong", true)]
    [InlineData("signed in", true)]
    [InlineData("ctrl-alt-del failed", true)]
    [InlineData("prompt answered", true)]
    [InlineData("certificate differs", true)]
    [InlineData("ended", false)]
    [InlineData("misbehaved", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyTheKindsThatTheProgramSendsAreKnown(string? kind, bool known) => Assert.Equal(known, ReportLimit.IsKnown(kind));
}

public sealed class LoopbackRuleTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.0.0.2", true)]
    [InlineData("127.255.255.254", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("[::ffff:127.1.2.3]", true)]
    [InlineData("localhost", true)]
    [InlineData("LocalHost", true)]
    [InlineData("localhost.", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("::", false)]
    [InlineData("[2001:db8::1]", false)]
    [InlineData("::ffff:192.0.2.1", false)]
    [InlineData("localhost.example", false)]
    [InlineData("host.example", false)]
    [InlineData("", false)]
    public void AWrittenAddressOfThisComputerOnly(string address, bool expected) => Assert.Equal(expected, LoopbackRule.IsWritten(address));

    [Theory]
    [InlineData(false)]
    [InlineData(true, "127.0.0.1")]
    [InlineData(true, "127.0.0.1", "::1")]
    [InlineData(false, "192.0.2.1")]
    [InlineData(false, "127.0.0.1", "192.0.2.1")]
    [InlineData(false, "0.0.0.0")]
    public void ANameCountsWhenAllItsAddressesAreOfThisComputer(bool expected, params string[] addresses) =>
        Assert.Equal(expected, LoopbackRule.IsAll([.. addresses.Select(System.Net.IPAddress.Parse)]));
}
