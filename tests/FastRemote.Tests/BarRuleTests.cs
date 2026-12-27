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

    [Theory]
    [InlineData(0, -10, 1000, 100, true)]
    // The same edges hold it.
    [InlineData(0, 0, 1000, 32, true)]
    [InlineData(1, 0, 1000, 32, false)]
    [InlineData(0, 1, 1000, 32, false)]
    [InlineData(0, 0, 999, 32, false)]
    [InlineData(0, 0, 1000, 31, false)]
    public void ABarIsHiddenOnlyWhenOneWindowHoldsAllOfIt(int left, int top, int right, int bottom, bool hidden) =>
        Assert.Equal(hidden, BarRule.IsHidden(Bar, [new(left, top, right, bottom)]));

    [Fact]
    public void SeveralWindowsOrEmptyBoxesHideNothing()
    {
        Assert.False(BarRule.IsHidden(Bar, [new(0, 0, 500, 32), new(500, 0, 1000, 32)]));
        Assert.False(BarRule.IsHidden(Bar, []));
        Assert.False(BarRule.IsHidden(new(10, 10, 10, 20), [Bar]));
        Assert.False(BarRule.IsHidden(new(10, 20, 100, 10), [Bar]));
        Assert.False(BarRule.IsHidden(Bar, [new(1000, 32, 0, 0)]));
    }

    [Fact]
    public void WithoutAHiddenBarThereCanBeAPlace()
    {
        var area = new PlaceBox(0, 0, 1000, 1040);
        PlaceBox[] bars = [new(0, 0, 1000, 60), new(0, 1010, 1000, 1040), new(100, 500, 900, 530)];
        Assert.Null(Place(10, 481, area, bars));
        var seen = bars.Where(bar => !BarRule.IsHidden(bar, [new(50, 400, 950, 600)])).ToArray();
        Assert.Equal(2, seen.Length);
        Assert.Equal(60, Place(10, 481, area, seen));
    }

    private static readonly PlaceBox Screen = new(0, 0, 1000, 800);

    private static int Off(int top, int height, params PlaceBox[] bars)
    {
        var place = Place(top, height, Screen, bars);
        Assert.NotNull(place);
        return place.Value;
    }

    private static int? Place(int top, int height, PlaceBox area, params PlaceBox[] bars)
    {
        if (BarRule.Off(new(70, top, 230, top + height), bars, area) is not var (x, y)) return null;
        Assert.Equal(70, x);
        return y;
    }

    // Wholly inside the area, and on no bar.
    private static bool IsFree(int y, int height, PlaceBox area, PlaceBox[] bars) =>
        y >= area.Top && (long)y + height <= area.Bottom && !bars.Any(bar => BarRule.Covers(new(70, y, 230, y + height), bar, false));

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
    public void AWindowThatFitsNowhereGetsNoPlace()
    {
        Assert.Null(Place(0, 900, Screen, Bar));
        var low = new PlaceBox(0, 0, 1000, 768);
        PlaceBox[] ends = [new(0, 0, 1000, 40), new(0, 744, 1000, 768)];
        Assert.Equal(40, Place(10, 704, low, ends));
        Assert.Null(Place(10, 705, low, ends));
        Assert.Null(Place(10, 710, low, ends));
        Assert.Null(Place(10, 680, low, new PlaceBox(0, 0, 1000, 40), new PlaceBox(0, 700, 1000, 724)));
        // Not between the two, but below them.
        Assert.Equal(124, Place(10, 200, low, new PlaceBox(0, 0, 1000, 40), new PlaceBox(0, 100, 1000, 124)));
    }

    [Fact]
    public void ABarPartlyOutsideTheAreaStillLeavesTheRestOfIt()
    {
        var area = new PlaceBox(0, 0, 1000, 700);
        // Under the taskbar.
        Assert.Equal(590, Place(680, 100, area, new PlaceBox(0, 690, 1000, 740)));
        Assert.Equal(600, Place(650, 100, area, new PlaceBox(0, 710, 1000, 740)));
    }

    [Fact]
    public void WithNoBarItStaysWhereItIs() => Assert.Equal((70, 5), BarRule.Off(new(70, 5, 230, 2000), [], Screen));

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [InlineData(300)]
    [InlineData(700)]
    [InlineData(2000)]
    public void WhereverItWasItIsPutInsideAndOnNoBarOrThereIsNoPlace(int height)
    {
        PlaceBox[][] sets = [[Bar], [new(0, 768, 1000, 800)], [Bar, new(0, 40, 500, 72)], [new(0, 0, 1000, 32), new(0, 768, 1000, 800), new(100, 390, 900, 422)]];
        foreach (var bars in sets)
            for (var top = -height; top < 850; top += 7)
            {
                if (Place(top, height, Screen, bars) is { } y) Assert.True(IsFree(y, height, Screen, bars));
                else for (var other = Screen.Top; other <= Screen.Bottom - height; other++) Assert.False(IsFree(other, height, Screen, bars));
            }
    }

    [Fact]
    public void WhenNoPlaceIsGivenThereIsNone()
    {
        var random = new Random(2);
        var area = new PlaceBox(0, 0, 300, 60);
        var (none, some) = (0, 0);
        for (var i = 0; i < 20_000; i++)
        {
            // Also over a part of the window's width or none of it, and partly or wholly above or below the area.
            var bars = Enumerable.Range(0, random.Next(1, 4)).Select(_ =>
            {
                var (left, top) = (random.Next(0, 280), random.Next(-40, 90));
                return new PlaceBox(left, top, left + random.Next(1, 300), top + random.Next(1, 40));
            }).ToArray();
            var height = random.Next(1, 70);
            if (Place(random.Next(-70, 70), height, area, bars) is { } y)
            {
                some++;
                Assert.True(IsFree(y, height, area, bars));
                continue;
            }
            none++;
            for (var other = area.Top; other <= area.Bottom - height; other++) Assert.False(IsFree(other, height, area, bars));
        }
        Assert.True(none > 0 && some > 0);
    }

    // Looks every 30 ms that all see it, from the first at this time on. The time of the first one that says to end.
    private static long? Seen(BarGuard<string> guard, string who, long from, long length)
    {
        for (var now = from; now <= from + length; now += 30)
            if (guard.HasNoRoom(who, now, 30)) return now;
        return null;
    }

    [Fact]
    public void NoRoomHasToLastAndIsOfTheConnection()
    {
        var guard = new BarGuard<string>();
        var looks = (BarGuard<string>.NoRoomFor + 29) / 30;
        for (var i = 0; i < looks; i++)
        {
            Assert.False(guard.HasNoRoom(One, 1000 + i * 30, 30));
            // Another window of the same connection at the same look counts no more, and is told the same.
            Assert.False(guard.HasNoRoom(One, 1000 + i * 30, 30));
            // Whichever window it is now: the time is that of the connection.
            guard.Act(One, i, 1000 + i * 30);
        }
        var last = 1000 + looks * 30;
        Assert.True(guard.HasNoRoom(One, last, 30));
        Assert.True(guard.HasNoRoom(One, last, 30));
        guard.Forget(One);
        Assert.False(guard.HasNoRoom(One, last + 30, 30));
    }

    [Fact]
    public void TwoSingleLooksDoNotEndAConnection()
    {
        var guard = new BarGuard<string>();
        Assert.False(guard.HasNoRoom(One, 1000, 30));
        Assert.False(guard.HasNoRoom(One, 1400, 30));
    }

    [Fact]
    public void WhatIsSeenAgainAndAgainAddsUp()
    {
        var guard = new BarGuard<string>();
        Assert.Null(Seen(guard, One, 1000, 210));
        // Out of sight for a second; then 90 ms more are enough.
        Assert.Equal(2300, Seen(guard, One, 2210, 210));
    }

    [Fact]
    public void WhatWasSeenLongAgoDoesNotCount()
    {
        var guard = new BarGuard<string>();
        Assert.Null(Seen(guard, One, 1000, 210));
        var later = 1210 + BarGuard<string>.Span;
        Assert.Null(Seen(guard, One, later, 210));
    }

    [Fact]
    public void ALongLookBeforeTheFirstSightDoesNotCount()
    {
        var guard = new BarGuard<string>();
        Assert.False(guard.HasNoRoom(One, 1000, 250));
        Assert.False(guard.HasNoRoom(One, 1030, 30));
    }

    [Fact]
    public void NoRoomIsCountedForEachConnectionByItself()
    {
        var guard = new BarGuard<string>();
        Assert.Null(Seen(guard, One, 1000, 270));
        Assert.False(guard.HasNoRoom(Two, 1300, 30));
        Assert.True(guard.HasNoRoom(One, 1300, 30));
        Assert.False(guard.HasNoRoom(Two, 1330, 30));
    }

    [Fact]
    public void MovesWhileAButtonIsHeldDoNotCountForAsLongAsThereIsTimeForThat()
    {
        var guard = new BarGuard<string>();
        long now = 1000;
        for (var i = 0; i < 30; i++, now += BarGuard<string>.Apart)
        {
            Assert.True(guard.Stays(One, now, BarGuard<string>.Apart));
            Assert.Equal((true, false), guard.Act(One, 1, now, isCounted: false));
        }
        // Each is still a move: the window is not moved again at once.
        Assert.False(guard.Act(One, 1, now - 1, isCounted: false).Move);
        Assert.True(guard.HasMovedRecently(now));
        while (guard.Stays(One, now, BarGuard<string>.Step)) now++;
        for (var i = 0; i < BarGuard<string>.Most; i++, now += BarGuard<string>.Apart) Assert.Equal((true, false), guard.Act(One, 1, now));
        Assert.True(guard.Act(One, 1, now).End);
    }

    [Fact]
    public void BarsThatAreNotReadForASecondAreTooLong()
    {
        var unread = new UnreadBars();
        Assert.False(unread.Look(false, true, 1000));
        Assert.False(unread.Look(false, true, 1000 + UnreadBars.Most - 1));
        Assert.True(unread.Look(false, true, 1000 + UnreadBars.Most));
        Assert.False(unread.Look(true, true, 2001));
        Assert.False(unread.Look(false, true, 2002));
        Assert.True(unread.Look(false, true, 2002 + UnreadBars.Most));
        Assert.False(unread.Look(false, false, 4000));
        Assert.False(unread.Look(false, true, 4001));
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
            if (BarRule.Off(window, bars, area) is not var (x, y)) continue;
            Assert.Equal(window.Left, x);
            BarRule.Covers(window, area, false);
            var bottom = y + ((long)window.Bottom - window.Top);
            if (bars.Length > 0 && window.Bottom > window.Top)
            {
                Assert.True(y >= area.Top && bottom <= area.Bottom);
                Assert.DoesNotContain(bars, bar => BarRule.Covers(new(x, y, window.Right, (int)bottom), bar, false));
            }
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
