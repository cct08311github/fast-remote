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
    public void OftenForAMinuteEndsTheConnection()
    {
        // Every 500 ms is never more than the most of the short time.
        var guard = new BarGuard<string>();
        for (var i = 0; i < BarGuard<string>.MostInLong; i++) Assert.False(guard.Act(One, 1, i * 500).End);
        Assert.True(guard.Act(One, 1, BarGuard<string>.MostInLong * 500).End);
    }

    [Fact]
    public void OldMovesDoNotCount()
    {
        var guard = new BarGuard<string>();
        for (var i = 0; i < 500; i++) Assert.False(guard.Act(One, 1, i * 5000).End);
    }

    [Fact]
    public void AfterAMoveItIsRememberedForAWhile()
    {
        var guard = new BarGuard<string>();
        Assert.False(guard.HasMovedRecently(1000));
        guard.Act(One, 1, 1000);
        Assert.True(guard.HasMovedRecently(1000 + BarGuard<string>.Span - 1));
        Assert.False(guard.HasMovedRecently(1000 + BarGuard<string>.Span));
        guard.Act(Two, 2, 2000);
        guard.Forget(Two);
        guard.Forget(One);
        Assert.False(guard.HasMovedRecently(2000));
    }

    [Fact]
    public void AnyNumbersGiveAPlace()
    {
        var random = new Random(1);
        int Number() => random.Next(6) switch
        {
            0 => int.MinValue,
            1 => int.MaxValue,
            2 => 0,
            3 => random.Next(int.MinValue, int.MaxValue),
            _ => random.Next(-2000, 2000),
        };
        PlaceBox Box() => new(Number(), Number(), Number(), Number());
        for (var i = 0; i < 20_000; i++)
        {
            var (window, area) = (Box(), Box());
            var bars = Enumerable.Range(0, random.Next(4)).Select(_ => Box()).ToArray();
            var (x, y) = BarRule.Off(window, bars, area);
            Assert.Equal(window.Left, x);
            BarRule.Covers(window, area, false);
            // Where the moved window can be named at all, it lies on no bar.
            var bottom = y + ((long)window.Bottom - window.Top);
            if (bars.Length > 0 && window.Bottom > window.Top && bottom <= int.MaxValue)
                Assert.DoesNotContain(bars, bar => BarRule.Covers(new(x, y, window.Right, (int)bottom), bar, false));
        }
    }

    [Theory]
    [InlineData(7, 7, false, true)]
    [InlineData(7, 8, false, false)]
    [InlineData(7, 8, true, true)]
    [InlineData(7, 0, false, false)]
    [InlineData(7, 0, true, false)]
    public void WhileAWindowOfTheProgramIsHeldNoneIsMoved(int window, int held, bool isHeldOwn, bool waits) =>
        Assert.Equal(waits, BarRule.Waits(window, held, isHeldOwn));

    [Fact]
    public void TheWindowThatWasUnderThePointerAtThePressIsHeldUntilTheButtonIsUp()
    {
        var held = new HeldWindow();
        Assert.Equal(0, held.Look(false, false, 0, false, 1000).Window);
        Assert.Equal(7, held.Look(true, true, 7, false, 1030).Window);
        Assert.Equal(7, held.Look(true, false, 0, false, 1500).Window);
        Assert.Equal(0, held.Look(false, false, 0, false, 1530).Window);
        Assert.Equal(0, held.Look(true, false, 0, false, 1560).Window);
    }

    [Fact]
    public void AnotherPressHoldsOnlyWhatItWasOn()
    {
        var held = new HeldWindow();
        held.Look(false, false, 0, false, 1000);
        held.Look(true, true, 7, false, 1030);
        // Up and down again between two looks, on nothing.
        Assert.Equal(0, held.Look(true, true, 0, false, 1060).Window);
        // A click that was over before the look.
        Assert.Equal(0, held.Look(false, true, 9, false, 1090).Window);
    }

    [Fact]
    public void APressOnAWindowOfTheProgramHoldsAlsoAfterASlowLook()
    {
        var held = new HeldWindow();
        held.Look(false, false, 0, false, 1000);
        Assert.Equal((7, true), held.Look(true, true, 7, true, 1250));
    }

    [Fact]
    public void PressingAgainAndAgainKeepsTheBarHiddenForASmallPartOfTheTime()
    {
        var (held, guard) = (new HeldWindow(), new BarGuard<string>());
        var (covered, wasDown) = (0, false);
        for (var now = 0; now < 600_000; now += 30)
        {
            var isDown = now % 3000 >= 30;
            var its = held.Look(isDown, isDown && !wasDown, isDown && !wasDown ? 7 : 0, true, now);
            if (BarRule.Waits(7, its.Window, its.IsOwn) && guard.Stays(One, now, 30)) covered += 30;
            wasDown = isDown;
        }
        Assert.InRange(covered, 1, 600_000 / 5);
    }

    [Fact]
    public void ADragOfAFewSecondsMovesAndCountsNothing()
    {
        var guard = new BarGuard<string>();
        for (var now = 0; now <= 2000; now += 30) Assert.True(guard.Stays(One, now, 30));
        Assert.False(guard.HasMovedRecently(2000));
    }

    [Fact]
    public void EachConnectionHasItsOwnTimeAndItComesBack()
    {
        var guard = new BarGuard<string>();
        var looks = BarGuard<string>.MostHeld / BarGuard<string>.Step;
        for (var i = 0; i < looks; i++)
        {
            Assert.True(guard.Stays(One, i * 250, 60_000));
            // Another window of the same connection at the same look takes no more of it.
            Assert.True(guard.Stays(One, i * 250, 60_000));
        }
        Assert.False(guard.Stays(One, looks * 250, 250));
        Assert.True(guard.Stays(Two, looks * 250, 250));
        Assert.True(guard.Stays(One, BarGuard<string>.Long, 250));
        Assert.False(guard.Stays(One, BarGuard<string>.Long + 1, 250));
        guard.Forget(One);
        Assert.True(guard.Stays(One, BarGuard<string>.Long + 2, 250));
    }

    [Fact]
    public void APressThatWasNotSeenInTimeHoldsNothing()
    {
        var held = new HeldWindow();
        Assert.Equal(0, held.Look(true, true, 7, false, 1000).Window);
        held.Look(false, false, 0, false, 2000);
        Assert.Equal(0, held.Look(true, true, 7, false, 2000 + HeldWindow.Seen + 1).Window);
        Assert.Equal(0, held.Look(true, false, 0, false, 2000 + HeldWindow.Seen + 30).Window);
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
