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
        Assert.Equal(1, File.ReadAllText(Path.Combine(_folder, "hosts.json")).Split("aaa").Length - 1);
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
    [InlineData("prompt answered", true)]
    [InlineData("ended", false)]
    [InlineData("misbehaved", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyTheKindsThatTheProgramSendsAreKnown(string? kind, bool known) => Assert.Equal(known, ReportLimit.IsKnown(kind));
}
