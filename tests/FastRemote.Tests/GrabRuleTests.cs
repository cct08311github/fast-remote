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

    [Fact]
    public void HoldingOnCountsOnceAtHoweverManyLooks()
    {
        for (var i = 0; i < 1000; i++)
        {
            Assert.False(_rule.Took("a", i * 30));
            _rule.NowWith("a");
        }
        Assert.Equal(1, _rule.Highest);
    }

    [Theory]
    [InlineData(GrabRule<string>.ApartOfAWindow)]
    [InlineData(GrabRule<string>.ApartOfAPrompt)]
    public void OneThatWillNotGiveItUpIsEndedAfterSoManyTimesApart(int apart)
    {
        var ended = -1;
        // A look every 30 ms, and at each one it is back at once.
        for (var now = 0; now < Span && ended < 0; now += 30)
        {
            var ends = _rule.Took("a", now);
            ends |= _rule.Kept("a", now, apart);
            _rule.NowWith("a");
            if (ends) ended = now;
        }
        Assert.InRange(ended, Most * apart, Most * (apart + 30));
    }

    [Fact]
    public void ItCountsAgainOnlyAfterTheTimeInBetween()
    {
        _rule.Took("a", 1000);
        Assert.False(_rule.Kept("a", 1000 + GrabRule<string>.ApartOfAWindow - 1, GrabRule<string>.ApartOfAWindow));
        Assert.Equal(1, _rule.Highest);
        _rule.Kept("a", 1000 + GrabRule<string>.ApartOfAWindow, GrabRule<string>.ApartOfAWindow);
        Assert.Equal(2, _rule.Highest);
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
