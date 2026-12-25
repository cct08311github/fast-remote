using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class GrabRuleTests
{
    private const int Most = GrabRule<string>.Most, Span = GrabRule<string>.Span;
    private readonly GrabRule<string> _rule = new();

    // Takes the keyboard and has it taken back, so many times, a look apart.
    private bool Grab(string who, int times, long from = 0)
    {
        var ends = false;
        for (var i = 0; i < times; i++)
        {
            ends |= _rule.Took(who, from + i * 60);
            _rule.NowWith(null);
        }
        return ends;
    }

    [Fact]
    public void OneMoreThanIsPutUpWithEndsIt()
    {
        Assert.False(Grab("a", Most));
        Assert.True(_rule.Took("a", 1000));
        Assert.Equal(Most + 1, _rule.Highest);
    }

    // It has the keyboard at every look, and nothing that the program does changes that.
    private int? HoldsOn(int between, int until)
    {
        for (var now = 0; now < until; now += between)
        {
            if (_rule.Took("a", now)) return now;
            _rule.NowWith("a");
        }
        return null;
    }

    [Theory]
    [InlineData(30)]
    [InlineData(100)]
    public void HoldingOnCountsOnceInASecond(int between)
    {
        Assert.InRange(HoldsOn(between, Span)!.Value, Most * GrabRule<string>.ApartOfAPrompt, Most * (GrabRule<string>.ApartOfAPrompt + between));
        Assert.Equal(Most + 1, _rule.Highest);
    }

    [Fact]
    public void ItIsEndedAlsoWhenTheProgramCannotLookOften() => Assert.InRange(HoldsOn(250, Span)!.Value, 1, Span);

    [Fact]
    public void APromptThatIsLeftOpenIsNoGrabUntilSomebodyTypes()
    {
        var now = 0;
        for (; now < 10 * 60_000; now += 30) Assert.False(_rule.Took("a", now, isRead: true));
        Assert.Equal(1, _rule.Highest);
        var from = now;
        for (; !_rule.Took("a", now); now += 30) Assert.True(now - from < Span);
        Assert.InRange(now - from, Most * GrabRule<string>.ApartOfAPrompt, Span);
    }

    [Fact]
    public void APromptThatTakesItAgainIsCountedAlsoWhenItCanBeRead()
    {
        // The program takes it each time, and it is back at once.
        var now = 0;
        for (; !_rule.Took("a", now, isRead: true); now += 30)
        {
            if (_rule.Move("a", () => true, () => "a", now, GrabRule<string>.ApartOfAPrompt)) break;
            Assert.True(now < Span);
        }
        Assert.Equal(Most + 1, _rule.Highest);
    }

    [Fact]
    public void AComputerThatStoodStillEndsNobody()
    {
        // Two looks with a minute in between, a few times.
        for (var i = 0; i < 9; i++)
        {
            Assert.False(_rule.Took("a", i * 60_000));
            _rule.NowWith("a");
        }
        Assert.Equal(1, _rule.Highest);
    }

    [Fact]
    public void TimeInWhichItHadItRightlyIsNotHeldAgainstIt()
    {
        for (var now = 0; now < 20_000; now += 30)
        {
            Assert.False(_rule.Took("a", now));
            if (now % 900 == 0) _rule.Given("a");
        }
        Assert.Equal(1, _rule.Highest);
    }

    [Fact]
    public void APressThatCameTooSoonIsNoGrabOnceInTheSpan()
    {
        _rule.Pressed("a", 0);
        Assert.False(_rule.Took("a", 20));
        Assert.Equal(0, _rule.Highest);
        _rule.NowWith(null);
        // Another one right after it excuses no more.
        _rule.Pressed("a", 900);
        Assert.False(_rule.Took("a", 1100));
        Assert.Equal(1, _rule.Highest);
        _rule.NowWith(null);
        _rule.Pressed("a", Span);
        Assert.False(_rule.Took("a", Span + 20));
        Assert.Equal(1, _rule.Highest);
    }

    // A look every 30 ms, in the order of the program, at a keyboard that is in a window like "a1", the first of "a". Each
    // time the program takes it, it is where the first function says, and at the next look where the second one says. Says
    // who was ended and when.
    private (string? Who, int At) Looks(int apart, Func<string, string> atOnce, Func<string, string>? later = null, bool works = true, int until = Span)
    {
        var window = "a1";
        string? Holder() => window == "" ? null : window[0] == 'a' ? "a" : "b";
        for (var now = 0; now < until; now += 30)
        {
            if (Holder() is { } again && _rule.Again(again, now, apart)) return (again, now);
            _rule.NowWith(Holder());
            if (Holder() is { } who)
            {
                if (_rule.Took(who, now)) return (who, now);
                bool Take()
                {
                    window = atOnce(window);
                    return works;
                }
                if (_rule.Move(who, Take, Holder, now, apart)) return (who, now);
            }
            if (later is not null) window = later(window);
        }
        return (null, -1);
    }

    private void IsEndedInTime((string? Who, int At) ended, int apart)
    {
        Assert.Equal("a", ended.Who);
        Assert.InRange(ended.At, Most * apart, Most * (apart + 30));
    }

    [Theory]
    [InlineData(GrabRule<string>.ApartOfAWindow)]
    [InlineData(GrabRule<string>.ApartOfAPrompt)]
    public void OneThatWillNotGiveItUpIsEndedAfterSoManyTimesApart(int apart) => IsEndedInTime(Looks(apart, window => window), apart);

    [Fact]
    public void OnlyAPromptThatIsPlainlySeenHasTheLongTime()
    {
        IsEndedInTime(Looks(GrabRule<string>.Apart(isInMain: false, isPlain: true), window => window), 1000);
        foreach (var isPlain in new[] { false, true })
            Assert.Equal(GrabRule<string>.ApartOfAWindow, GrabRule<string>.Apart(isInMain: true, isPlain));
    }

    [Fact]
    public void OneThatCannotBePlainlySeenIsEndedMuchSooner() =>
        IsEndedInTime(Looks(GrabRule<string>.Apart(isInMain: false, isPlain: false), window => window), 250);

    // A prompt that is being made and fades in, the window of an input method, a tooltip, a hidden window of Windows: for a
    // while it has the keyboard again after each time it was taken from it. Then the prompt stands there and can be seen.
    [Theory]
    [InlineData(300)]
    [InlineData(2000)]
    public void OneThatIsHiddenOnlyForAMomentIsNotEnded(int hidden)
    {
        for (var now = 0; now < Span; now += 30)
        {
            var apart = GrabRule<string>.Apart(false, now >= hidden);
            var has = now < hidden;
            if (has) Assert.False(_rule.Again("a", now, apart));
            _rule.NowWith(has ? "a" : null);
            if (!has) continue;
            Assert.False(_rule.Took("a", now));
            Assert.False(_rule.Move("a", () => true, () => "a", now, apart));
        }
        Assert.InRange(_rule.Highest, 1, Most - 1);
    }

    // A look every 30 ms while the person types in the program. At each, whether "a" has the keyboard, and whether it has it
    // again at once after it was taken from it. Says when it was ended.
    private int? TypesHere(Func<int, bool> has, Func<int, bool> atOnce, int until = Span, bool isTyping = true, int apart = GrabRule<string>.ApartOfAPrompt)
    {
        var isWithIt = false;
        for (var now = 0; now < until; now += 30)
        {
            isWithIt |= has(now);
            if (isWithIt && _rule.Again("a", now, apart, isTyping)) return now;
            _rule.NowWith(isWithIt ? "a" : null);
            if (!isWithIt) continue;
            if (_rule.Took("a", now)) return now;
            if (_rule.Move("a", () => true, () => atOnce(now) ? "a" : null, now, apart, isTyping)) return now;
            isWithIt = atOnce(now);
        }
        return null;
    }

    [Fact]
    public void WhileThePersonTypesHereTheSecondTimeThatItIsUndoneEndsIt()
    {
        Assert.InRange(TypesHere(_ => true, _ => true)!.Value, 250, 300);
        // One that waits for the next look is no better off.
        Assert.InRange(new GrabRuleTests().TypesHere(_ => true, _ => false)!.Value, 250, 330);
        // And when nobody types here it has the time that it had.
        Assert.InRange(new GrabRuleTests().TypesHere(_ => true, _ => true, isTyping: false)!.Value, Most * 1000, Most * 1030);
    }

    // It takes the keyboard when it comes up, then with its button, and stands there without it from then on.
    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(240)]
    public void APromptThatComesUpWhileThePersonTypesHereIsNotEnded(int made)
    {
        Assert.Null(TypesHere(now => now <= made, now => now < made, 5000));
        Assert.Equal(made > 0, _rule.HasUndone("a", 5000));
        Assert.False(_rule.HasUndone("a", Span + 5000));
        Assert.InRange(_rule.Highest, 1, Most - 1);
    }

    [Fact]
    public void OnesThatComeUpOneAfterAnotherWhileThePersonTypesHereAreNotEnded() =>
        Assert.Null(TypesHere(now => now % 5000 < 30, _ => false));

    [Fact]
    public void TheAnswerToAPromptStartsTheTimesAgain()
    {
        for (var prompt = 0; prompt < 5; prompt++)
        {
            var now = prompt * 1000;
            Assert.False(_rule.Took("a", now));
            Assert.False(_rule.Move("a", () => true, () => "a", now, 1000, isTyping: true));
            _rule.NowWith(null);
            // Clicked, typed into, and gone.
            _rule.Chosen("a");
            _rule.Given("a");
        }
        Assert.Null(TypesHere(now => now is 6000, _ => false, 9000));
    }

    [Fact]
    public void APressThatCameTooSoonIsNotUndoingIt()
    {
        _rule.Pressed("a", 0);
        Assert.Null(TypesHere(now => now < 600, now => now < 600, 5000));
    }

    [Theory]
    [InlineData(GrabRule<string>.ApartOfAWindow)]
    [InlineData(GrabRule<string>.ApartOfAPrompt)]
    public void TwoWindowsThatHandItToEachOtherAreOneProcess(int apart) =>
        IsEndedInTime(Looks(apart, window => window == "a1" ? "a2" : "a1"), apart);

    [Fact]
    public void ANewWindowEachTimeIsStillTheSameProcess()
    {
        var made = 1;
        IsEndedInTime(Looks(GrabRule<string>.ApartOfAPrompt, _ => $"a{++made}"), GrabRule<string>.ApartOfAPrompt);
    }

    [Fact]
    public void OneThatWaitsAMomentAndHasItAtTheNextLookIsEndedToo() =>
        IsEndedInTime(Looks(GrabRule<string>.ApartOfAPrompt, _ => "", _ => "a1"), GrabRule<string>.ApartOfAPrompt);

    [Fact]
    public void HandingItToAnotherConnectionBetweenTheLooksDoesNotHelp() =>
        IsEndedInTime(Looks(GrabRule<string>.ApartOfAPrompt, _ => "b1", _ => "a1"), GrabRule<string>.ApartOfAPrompt);

    [Fact]
    public void OfTwoConnectionsThatTakeTurnsAtTheLooksEachIsCounted()
    {
        var ended = Looks(GrabRule<string>.ApartOfAPrompt, window => window == "a1" ? "b1" : "a1");
        Assert.NotNull(ended.Who);
        Assert.InRange(ended.At, 0, Most * 1000);
    }

    [Fact]
    public void OneThatTheProgramCannotTakeItFromIsEndedToo() =>
        IsEndedInTime(Looks(GrabRule<string>.ApartOfAWindow, window => window, works: false), GrabRule<string>.ApartOfAPrompt);

    [Fact]
    public void ASlowConnectionThatGetsItLaterEndsNobody()
    {
        _rule.Took("a", 0);
        Assert.False(_rule.Move("a", () => true, () => null, 0, GrabRule<string>.ApartOfAWindow));
        _rule.Given("b");
        for (var now = 30; now < 20_000; now += 30)
        {
            _rule.NowWith(now > 5000 ? "b" : null);
            if (now > 5000) Assert.False(_rule.Again("b", now, GrabRule<string>.ApartOfAWindow));
        }
        Assert.Equal(1, _rule.Highest);
    }

    [Fact]
    public void ItCountsAgainOnlyAfterTheTimeInBetween()
    {
        const int apart = GrabRule<string>.ApartOfAWindow;
        _rule.Took("a", 1000);
        _rule.Moved("a", 1000);
        Assert.False(_rule.Again("a", 1000 + apart - 1, apart));
        Assert.Equal(1, _rule.Highest);
        _rule.Again("a", 1000 + apart, apart);
        Assert.Equal(2, _rule.Highest);
        // And only once for each time that it was taken.
        _rule.Again("a", 1000 + 2 * apart, apart);
        Assert.Equal(2, _rule.Highest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneThatWasGivenItOrClickedHasItRightly(bool isClicked)
    {
        _rule.Moved("a", 0);
        if (isClicked)
        {
            _rule.Took("a", 0);
            _rule.Moved("a", 0);
            _rule.Chosen("a");
        }
        else _rule.Given("a");
        Assert.False(_rule.Again("a", 5000, GrabRule<string>.ApartOfAWindow));
        Assert.Equal(isClicked ? 1 : 0, _rule.Highest);
    }

    [Fact]
    public void WhatIsOlderThanTheSpanCountsNoMore()
    {
        Assert.False(Grab("a", Most));
        Assert.False(Grab("a", Most, from: Span + 1000));
        Assert.Equal(Most, _rule.Highest);
    }

    [Fact]
    public void StillWithinTheSpanItCounts()
    {
        Assert.False(Grab("a", Most));
        Assert.True(_rule.Took("a", Span - 1));
    }

    [Fact]
    public void WhatThePersonChoosesStartsAgain()
    {
        Assert.False(Grab("a", Most));
        _rule.Chosen("a");
        Assert.False(Grab("a", Most, from: 1000));
        Assert.True(_rule.Took("a", 2000));
    }

    [Fact]
    public void EachConnectionHasItsOwnCount()
    {
        Assert.False(Grab("a", Most));
        Assert.False(Grab("b", Most));
        _rule.Chosen("b");
        Assert.True(_rule.Took("a", 1000));
    }

    [Fact]
    public void TheKeyboardAtAnotherEndsTheHoldOfThisOne()
    {
        _rule.Took("a", 0);
        _rule.NowWith("b");
        _rule.Took("a", 30);
        Assert.Equal(2, _rule.Highest);
    }

    [Fact]
    public void OneThatHasEndedIsForgotten()
    {
        Assert.False(Grab("a", Most));
        _rule.Forget("a");
        Assert.False(_rule.Took("a", 1000));
    }
}
