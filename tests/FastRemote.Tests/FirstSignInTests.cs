using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class FirstSignInTests
{
    private sealed record Tab(string HostName) : ISigningIn;

    private static readonly Tab One = new("one.test"), Two = new("two.test"), Three = new("three.test");
    private readonly Guid _account = Guid.NewGuid();
    private long _now = 1000;
    private FirstSignIns New() => new(() => _now);

    [Fact]
    public void APasswordThatHasWorkedIsGoodForAQuarterOfAnHour()
    {
        var signIns = New();
        Assert.Null(signIns.Before(_account, One));
        var waits = signIns.Before(_account, Two);
        Assert.NotNull(waits);
        signIns.Worked(_account);
        Assert.True(waits.IsCompletedSuccessfully);
        _now += 15 * 60 * 1000 - 1;
        Assert.Null(signIns.Before(_account, Two));
        Assert.Null(signIns.Before(_account, Three));
        _now += 1;
        Assert.Null(signIns.Before(_account, Two));
        Assert.NotNull(signIns.Before(_account, Three));
    }

    [Fact]
    public void ARefusalWithinThatTimeEndsItAtOnce()
    {
        var signIns = New();
        signIns.Before(_account, One);
        signIns.Worked(_account);
        _now += 60_000;
        signIns.Refused(_account);
        Assert.True(signIns.IsRefused(_account));
        // Not good any more: one is first again, and the next waits.
        Assert.Null(signIns.Before(_account, Two));
        Assert.Equal("two.test", signIns.NameOfFirst(_account));
        Assert.NotNull(signIns.Before(_account, Three));
    }

    [Fact]
    public void ANewPasswordAfterARefusalStartsFromTheBeginning()
    {
        var signIns = New();
        signIns.Refused(_account);
        signIns.NewPassword(_account);
        Assert.False(signIns.IsRefused(_account));
        Assert.Null(signIns.Before(_account, One));
        Assert.NotNull(signIns.Before(_account, Two));
    }

    [Theory]
    [InlineData(true, new byte[] { 1, 2 }, true)]
    [InlineData(true, new byte[] { 3 }, false)]
    [InlineData(false, new byte[] { 1, 2 }, false)]
    [InlineData(true, null, false)]
    public void ARefusalStopsOnlyWhatUsesTheSamePasswordOfTheSameAccount(bool sameAccount, byte[]? refused, bool stops) =>
        Assert.Equal(stops, FirstSignIns.IsStoppedBy(_account, [1, 2], sameAccount ? _account : Guid.NewGuid(), refused));
}
