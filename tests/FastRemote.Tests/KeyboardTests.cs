using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class KeyboardTests
{
    private const nint Search = 1, Main = 2, Prompt = 3, Program = 4, Switcher = 5;

    private static bool Looks(KeyboardRule rule, bool hasPrompt, params (nint Front, InFront Kind)[] looks) =>
        looks.Aggregate(false, (closed, look) => rule.LookAtSearch(look.Front, look.Kind, false, hasPrompt) || closed);

    [Fact]
    public void APromptThatComesUpDoesNotCloseTheSearch()
    {
        var rule = new KeyboardRule();
        // What Windows says while the activation is under way, and the keyboard going back and forth.
        Assert.False(Looks(rule, true, (0, InFront.Nothing), (Main, InFront.Own), (Prompt, InFront.Connection), (Prompt, InFront.Connection), (Search, InFront.Search), (0, InFront.Nothing), (0, InFront.Nothing)));
        Assert.False(rule.IsHeld);
    }

    [Fact]
    public void APromptThatClosesByItselfLeavesTheSearch()
    {
        var rule = new KeyboardRule();
        Assert.False(Looks(rule, true, (Prompt, InFront.Connection)));
        Assert.False(Looks(rule, false, (0, InFront.Nothing), (Main, InFront.Own), (Main, InFront.Own), (Search, InFront.Search)));
        Assert.True(rule.MayGive(false, false));
    }

    [Fact]
    public void WithAPromptOpenNotEvenAnotherProgramClosesTheSearch()
    {
        var rule = new KeyboardRule();
        Assert.False(Looks(rule, true, (Program, InFront.Other), (Program, InFront.Other), (Program, InFront.Other)));
        // It counts from when the prompt is gone.
        Assert.False(Looks(rule, false, (Program, InFront.Other)));
        Assert.True(Looks(rule, false, (Program, InFront.Other)));
    }

    [Fact]
    public void AnotherProgramThatStaysInFrontClosesTheSearchAndHolds()
    {
        var rule = new KeyboardRule();
        Assert.False(Looks(rule, false, (Program, InFront.Other)));
        Assert.True(Looks(rule, false, (Program, InFront.Other)));
        // Back from that program, the keyboard is for the window and not for a connection.
        Assert.False(rule.MayGive(false, false));
        rule.Release();
        Assert.True(rule.MayGive(false, false));
    }

    [Fact]
    public void AnotherProgramSeenOnceDoesNotCount()
    {
        var rule = new KeyboardRule();
        Assert.False(Looks(rule, false, (Program, InFront.Other), (0, InFront.Nothing), (Program, InFront.Other), (Main, InFront.Own), (Program, InFront.Other)));
    }

    [Fact]
    public void SwitchingWithAltAndTabClosesWhenOneWindowStays()
    {
        var rule = new KeyboardRule();
        Assert.False(Looks(rule, false, (Switcher, InFront.Other), (Program, InFront.Other)));
        Assert.True(Looks(rule, false, (Program, InFront.Other)));
    }

    [Fact]
    public void AClickElsewhereInTheProgramClosesAtOnce()
    {
        var rule = new KeyboardRule();
        rule.PromptClicked(true, true);
        Assert.True(rule.LookAtSearch(Main, InFront.Own, true, true));
        Assert.True(rule.MayGive(false, false));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public void AfterAClickedPromptAConnectionGetsOnlyWhatItHad(bool wasSearching, bool wasTheirs, bool may)
    {
        var rule = new KeyboardRule();
        rule.PromptClicked(wasSearching, wasTheirs);
        Assert.Equal(may, rule.MayGive(false, false));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NothingIsGivenWithTheSearchOrAPromptOpen(bool isSearchOpen, bool hasPrompt) => Assert.False(new KeyboardRule().MayGive(isSearchOpen, hasPrompt));

    // The four that follow are what the run on Windows showed, in its order.

    [Fact]
    public void DeactivatedWhileTheSearchIsStillInFrontWithThePromptListedStaysOpen()
    {
        var rule = new KeyboardRule();
        rule.Prompts(true, false, 531);
        // At the decision the search itself was still in front, then the prompt.
        Assert.False(Looks(rule, true, (Search, InFront.Search), (Search, InFront.Search), (Prompt, InFront.Connection)));
        Assert.False(rule.MayGive(true, true));
    }

    [Fact]
    public void HoweverTheSearchGoesWhileAPromptIsOpenTheConnectionStaysClosed()
    {
        var rule = new KeyboardRule();
        rule.SearchClosed(true);
        Assert.False(rule.MayOpen(false, false));
        // The person clicks into the picture or chooses a tab.
        rule.Release();
        Assert.True(rule.MayOpen(false, false));
        // But not from a click on the prompt until its answer.
        Assert.False(rule.MayOpen(false, true));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void AnActivationFromAPromptTakesOnlyWhatTheConnectionHad(bool hadIt, bool may)
    {
        var rule = new KeyboardRule();
        rule.Prompts(true, hadIt, 531);
        Assert.Equal(may, rule.MayTakeOnActivation(578));
        // Taking back has given it to the window since. That does not change what it was before the prompt.
        rule.Prompts(true, !hadIt, 600);
        Assert.Equal(may, rule.MayTakeOnActivation(4343));
        rule.Prompts(false, false, 4375);
        Assert.Equal(may, rule.MayTakeOnActivation(4400));
        Assert.True(rule.MayTakeOnActivation(4375 + KeyboardRule.AfterPrompt));
    }

    [Fact]
    public void TakingBackWhileTheSearchIsOpenGoesToTheSearch()
    {
        Assert.Equal(KeyboardGoes.ToSearch, KeyboardRule.BackTo(true, false));
        Assert.Equal(KeyboardGoes.ToSearch, KeyboardRule.BackTo(true, true));
        Assert.Equal(KeyboardGoes.ToConnection, KeyboardRule.BackTo(false, true));
        Assert.Equal(KeyboardGoes.ToWindow, KeyboardRule.BackTo(false, false));
    }

    /// <summary>A connection that has the keyboard when its window is closed, and takes it again so often.</summary>
    [Theory]
    [InlineData(0, true, "close take open")]
    [InlineData(1, true, "close take take open")]
    [InlineData(2, true, "close take take take open")]
    [InlineData(3, false, "close take take take")]
    public void TheOthersAreClosedBeforeTheKeyboardIsTakenBack(int grabs, bool worked, string order)
    {
        List<string> done = [];
        Assert.Equal(worked, HandOver.Do(() => done.Add("close"), _ => done.Add("take"), () => grabs-- > 0, () => done.Add("open")));
        Assert.Equal(order, string.Join(' ', done));
    }
}
