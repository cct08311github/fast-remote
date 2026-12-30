using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class RdpReturnTests
{
    private readonly Account _account = new() { Id = Guid.NewGuid(), Name = "A", User = "u", Secret = [17, 8] };
    private readonly Inventory _book;
    private readonly Host _host;

    public RdpReturnTests()
    {
        var group = new Group { Id = Guid.NewGuid(), Name = "G", Account = _account.Id };
        var host = Sample.Host("one", "one.test", group.Id);
        var list = new Inventory { Groups = [group], Accounts = [_account] };
        _host = host with { Allowed = list.AllowanceFor(host) };
        _book = list with { Hosts = [_host] };
    }

    [Theory]
    [InlineData(2308, 0)]
    [InlineData(1028, 0)]
    [InlineData(772, 0)]
    [InlineData(264, 0)]
    [InlineData(1796, 0)]
    [InlineData(3, 25)]
    [InlineData(3, 26)]
    [InlineData(2308, 26)]
    public void OnlyAfterASuccessfulSignInWithTheSameSavedAccount(int code, int more)
    {
        Assert.True(RdpReturn.CanResume(code, more, signedIn: true, saved: true, another: false));
        Assert.False(RdpReturn.CanResume(code, more, signedIn: false, saved: true, another: false));
        Assert.False(RdpReturn.CanResume(code, more, signedIn: true, saved: false, another: false));
        Assert.False(RdpReturn.CanResume(code, more, signedIn: true, saved: true, another: true));
        Assert.True(RdpReturn.MayOfferWait(code, more));
    }

    [Fact]
    public void ARefusalALogoffAndAnUnknownReasonNeverRestart()
    {
        foreach (var code in new[] { 1, 2, 2055, 2567, 2823, 3335, 3591, 3079, 3847, 4615, 2310, 2822, 3080, 3078, 99999 })
            foreach (var more in new[] { 0, 1, 7, 25, 26 })
            {
                Assert.False(RdpReturn.CanResume(code, more, true, true, false));
                Assert.False(RdpReturn.MayOfferWait(code, more));
            }
        foreach (var more in Enumerable.Range(1, 24).Append(27).Append(-1).Append(0x1000))
            Assert.False(RdpReturn.MayOfferWait(2308, more));
        Assert.False(RdpReturn.MayOfferWait(3, 0));
        Assert.Contains("加密", RdpReasons.Explain(2822, 0, true, true).Text);
        Assert.Contains("解壓縮", RdpReasons.Explain(3080, 0, true, true).Text);
    }

    [Fact]
    public void WaitingAgainIsOnlyForAnUnreachableHostBeforeSignIn()
    {
        foreach (var end in Enum.GetValues<ProbeEnd>())
            Assert.Equal(end is ProbeEnd.Unreachable or ProbeEnd.TimedOut, RdpReturn.MayWait(end));
        foreach (var code in new[] { 260, 520, 516 })
        {
            Assert.True(RdpReturn.MayOfferWait(code, 0));
            Assert.False(RdpReturn.CanResume(code, 0, true, true, false));
            Assert.False(RdpReturn.MayOfferWait(code, 7));
        }
    }

    [Fact]
    public void BacksOffAndEndsEvenIfTheHostNeverReturns()
    {
        var next = new RdpReturn(_host, _account, automatic: true);
        TimeSpan elapsed = TimeSpan.Zero;
        var delays = new List<int>();
        while (next.Delay(elapsed) is { } pause)
        {
            Assert.InRange(pause.TotalSeconds, 3, 30);
            delays.Add((int)pause.TotalSeconds);
            elapsed += pause;
            Assert.True(delays.Count <= 25);
        }
        Assert.Equal([3, 5, 10, 20, 30, 30], delays.Take(6));
        Assert.InRange(elapsed.TotalSeconds, 570, 600);
        Assert.Null(next.Delay(TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void LastCertificateCheckGetsOnlyTheTimeLeft()
    {
        Assert.Equal(CertificateProbe.Limit, RdpReturn.CheckLimit(TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromSeconds(2), RdpReturn.CheckLimit(RdpReturn.Limit - TimeSpan.FromSeconds(2)));
        Assert.Equal(TimeSpan.Zero, RdpReturn.CheckLimit(RdpReturn.Limit));
        Assert.Equal(TimeSpan.Zero, RdpReturn.CheckLimit(RdpReturn.Limit + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void AnExplicitWaitForAnotherUserDoesNotUseTheListedAccount()
    {
        var refused = _book with { Accounts = [_account with { Refused = true }] };
        var request = new RdpReturn(_host, null, automatic: false, another: true);
        Assert.True(request.Current(refused, _ => throw new InvalidOperationException()));
        Assert.False(request.Current(refused with { Hosts = [_host with { Port = 3391 }] }, _ => false));
        Assert.False(new RdpReturn(_host, _account, false, another: true).Current(_book, _ => false));
        Assert.False(new RdpReturn(_host, null, true, another: true).Current(_book, _ => false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMissingPasswordCanBeSavedOnceOnThisManualWait(bool inherited)
    {
        var empty = _account with { Secret = null };
        var before = _book with { Accounts = inherited ? [empty] : [] };
        var request = new RdpReturn(_host, inherited ? empty : null, automatic: false);
        var typed = inherited ? _account : _account with { Id = Guid.NewGuid() };
        var after = before.WithTypedPassword(typed, _host.Id);
        Assert.True(request.Current(before, _ => false));
        Assert.False(request.Current(after, _ => false));
        Assert.True(request.ExpectKept(before, typed, _ => false));
        Assert.False(request.Current(before, _ => false));
        Assert.True(request.Current(after, _ => false));
        Assert.False(request.ExpectKept(after, typed, _ => false));
        Assert.False(request.Current(after, id => id == typed.Id));
        Assert.False(request.Current(after with { Accounts = [typed with { Secret = [92] }] }, _ => false));
        Assert.False(request.Current(after with { Hosts = [after.Hosts[0] with { Allowed = null }] }, _ => false));
        Assert.False(request.Current(after with { Hosts = [after.Hosts[0] with { Address = "new.test" }] }, _ => false));
    }

    [Fact]
    public void SavingCannotTakeOverAnotherAccountOrACancelledRequest()
    {
        var other = _account with { Id = Guid.NewGuid() };
        var before = _book with { Accounts = [_account with { Secret = null }, other] };
        var request = new RdpReturn(_host, before.Accounts[0], automatic: false);
        Assert.False(new RdpReturn(_host, _account, true).ExpectKept(_book, other, _ => false));
        Assert.False(new RdpReturn(_host, null, false, another: true).ExpectKept(before, _account, _ => false));
        Assert.False(request.ExpectKept(before with { Hosts = [_host with { Port = 3390 }] }, _account, _ => false));
        Assert.False(request.ExpectKept(before, _account, _ => true));
        foreach (var invalid in new[] { other, _account with { User = "changed" }, _account with { Domain = "TEST" },
            _account with { Protocol = Protocol.Ssh }, _account with { Secret = null }, _account with { Refused = true } })
            Assert.False(request.ExpectKept(before, invalid, _ => false));
        var fresh = other with { Id = Guid.NewGuid(), User = "typed" };
        Assert.True(request.ExpectKept(before, fresh, _ => false));
        Assert.True(request.Current(before.WithTypedPassword(fresh, _host.Id), _ => false));
    }

    [Fact]
    public void RevalidatesWhileWaitingEvenIfTheFirstSignInWasSuccessful()
    {
        var next = new RdpReturn(_host, _account, automatic: true);
        bool Current(Inventory book) => next.Current(book, _ => false);
        Assert.True(Current(_book));
        Assert.True(Current(_book with { Hosts = [_host with { Note = "a" }] }));
        Assert.False(next.Current(_book, id => id == _account.Id));
        Assert.False(Current(_book with { Hosts = [] }));
        Assert.False(Current(_book with { Doubted = true }));
        Assert.False(Current(_book with { Accounts = [] }));
        foreach (var host in new[] { _host with { Address = "other.test" }, _host with { Port = 3390 }, _host with { Protocol = Protocol.Ssh },
            _host with { Allowed = null }, _host with { Account = Guid.NewGuid() }, _host with { Options = new() { Reconnect = false } } })
            Assert.False(Current(_book with { Hosts = [host] }));
        foreach (var account in new[] { _account with { Refused = true }, _account with { User = "next" }, _account with { Domain = "d" },
            _account with { Secret = [1] }, _account with { Secret = null } })
            Assert.False(Current(_book with { Accounts = [account] }));
    }

    [Fact]
    public void AnExplicitWaitFollowsOnlyOneHostAndDoesNotRequireAutomaticReconnect()
    {
        var group = _book.Groups[0];
        var off = _book with { Groups = [group with { Options = new() { Reconnect = false } }] };
        Assert.False(new RdpReturn(_host, _account, true).Current(off, _ => false));
        var request = new RdpReturn(_host, _account, false);
        Assert.True(request.Current(off, _ => false));
        Assert.False(request.Current(off, _ => true));
        Assert.False(request.Current(off with { Hosts = [_host with { Id = Guid.NewGuid() }] }, _ => false));
        var noAccount = new RdpReturn(_host, null, false);
        Assert.True(noAccount.Current(off with { Accounts = [] }, _ => false));
        Assert.False(noAccount.Current(off, _ => false));
        Assert.False(new RdpReturn(_host, null, true).Current(off with { Accounts = [] }, _ => false));
    }
}
