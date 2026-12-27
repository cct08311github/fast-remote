using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class BarRuleTests
{
    private static readonly PlaceBox Bar = new(0, 0, 1000, 32);
    private const string One = "one", Two = "two";

    [Theory]
    [InlineData(999, 31, 1100, 100, true)]
    [InlineData(-50, -50, 1, 1, true)]
    [InlineData(100, 32, 300, 100, false)]
    [InlineData(1000, 0, 1100, 32, false)]
    [InlineData(100, -20, 300, 0, false)]
    // A window without a width covers nothing.
    [InlineData(100, 0, 100, 32, false)]
    // Very small ones cover it as well.
    [InlineData(10, 4, 40, 12, true)]
    public void AWindowCoversTheBarFromOnePixelOn(int left, int top, int right, int bottom, bool covers) =>
        Assert.Equal(covers, BarRule.Covers(new(left, top, right, bottom), Bar, false));

    [Fact]
    public void ACloakedWindowCoversNothing() => Assert.False(BarRule.Covers(new(10, 4, 200, 40), Bar, true));

    private static readonly PlaceBox Screen = new(0, 0, 1000, 800);

    private static int Off(int top, int height, params PlaceBox[] bars)
    {
        var (x, y) = BarRule.Off(new(70, top, 230, top + height), bars, Screen);
        Assert.Equal(70, x);
        return y;
    }

    [Fact]
    public void OffTheBarAWindowGoesBelowIt()
    {
        Assert.Equal(32, Off(4, 24, Bar));
        // Also when above is as near, but outside the screen.
        Assert.Equal(332, Off(304, 24, new PlaceBox(0, 300, 1000, 332)));
    }

    [Fact]
    public void FromABarAtTheBottomItGoesAbove() => Assert.Equal(744, Off(770, 24, new PlaceBox(0, 768, 1000, 800)));

    [Fact]
    public void TheNearerSideIsTakenAndTheLowerOfTwoAsNear()
    {
        var middle = new PlaceBox(0, 400, 1000, 432);
        Assert.Equal(376, Off(390, 24, middle));
        Assert.Equal(432, Off(420, 24, middle));
        Assert.Equal(432, Off(404, 24, middle));
    }

    [Fact]
    public void WithTwoBarsItLandsOnNeither()
    {
        // Right below the first is on the second, and right above the second is on the first.
        PlaceBox[] bars = [new(0, 100, 1000, 132), new(0, 140, 1000, 172)];
        Assert.Equal(76, Off(120, 24, bars));
        Assert.Equal(172, Off(140, 24, bars));
    }

    [Fact]
    public void ATooHighWindowGoesWhereMostOfItIsSeen()
    {
        Assert.Equal(32, Off(0, 900, Bar));
        Assert.Equal(-132, Off(700, 900, new PlaceBox(0, 768, 1000, 800)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [InlineData(300)]
    [InlineData(2000)]
    public void WhereverItWasItCoversNoBarAfterwards(int height)
    {
        PlaceBox[][] sets = [[Bar], [new(0, 768, 1000, 800)], [Bar, new(0, 40, 500, 72)], [new(0, 0, 1000, 32), new(0, 768, 1000, 800), new(100, 390, 900, 422)]];
        foreach (var bars in sets)
            for (var top = -height; top < 850; top += 7)
            {
                var y = Off(top, height, bars);
                Assert.DoesNotContain(bars, bar => BarRule.Covers(new(70, y, 230, y + height), bar, false));
            }
    }

    [Fact]
    public void OneWindowIsNotMovedAgainAtOnce()
    {
        var guard = new BarGuard<string>();
        Assert.Equal((true, false), guard.Act(One, 1, 1000));
        Assert.Equal((false, false), guard.Act(One, 1, 1000 + BarGuard<string>.Apart - 1));
        Assert.Equal((true, false), guard.Act(One, 1, 1000 + BarGuard<string>.Apart));
    }

    [Fact]
    public void EachOtherWindowIsMovedAtOnce()
    {
        var guard = new BarGuard<string>();
        for (var window = 1; window <= 3; window++) Assert.True(guard.Act(One, window, 1000).Move);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheMoveAfterTheMostEndsTheConnection(bool newWindows)
    {
        var guard = new BarGuard<string>();
        for (var i = 0; i < BarGuard<string>.Most; i++) Assert.Equal((true, false), guard.Act(One, newWindows ? i : 1, 1000 + i * 200));
        Assert.True(guard.Act(One, newWindows ? 99 : 1, 1000 + BarGuard<string>.Most * 200).End);
    }

    [Fact]
    public void OldMovesDoNotCount()
    {
        var guard = new BarGuard<string>();
        for (var i = 0; i < 100; i++) Assert.False(guard.Act(One, 1, i * (BarGuard<string>.Span / BarGuard<string>.Most)).End);
    }

    [Fact]
    public void ForgottenStartsAgain()
    {
        var guard = new BarGuard<string>();
        for (var i = 0; i < BarGuard<string>.Most; i++) guard.Act(One, i, 1000);
        guard.Forget(One);
        Assert.Equal((true, false), guard.Act(One, 0, 1000));
        Assert.False(guard.Act(One, 50, 1000).End);
    }

    [Fact]
    public void EachConnectionIsCountedByItself()
    {
        var guard = new BarGuard<string>();
        for (var i = 0; i < BarGuard<string>.Most; i++) guard.Act(One, i, 1000);
        Assert.Equal((true, false), guard.Act(Two, 0, 1000));
        Assert.True(guard.Act(One, 50, 1000).End);
        Assert.False(guard.Act(Two, 51, 1000).End);
    }
}
