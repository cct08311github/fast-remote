using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class KeyboardTests
{
    [Theory]
    // The focus is in a child of a connection, the main window is the active one: the input of both is joined.
    [InlineData(3, 1, 1, 3)]
    // No focus: the active window gets the keys, whoever it belongs to.
    [InlineData(0, 2, 1, 2)]
    [InlineData(0, 1, 1, 1)]
    // Nothing is known of the thread in front.
    [InlineData(0, 0, 2, 2)]
    [InlineData(0, 0, 0, 0)]
    public void KeysGoToTheFocusThenToTheActiveWindowThenToTheOneInFront(int focus, int active, int front, int to) =>
        Assert.Equal((nint)to, KeysGo.To(focus, active, front));

    [Theory]
    [InlineData(true, false, 0, true, true)]
    [InlineData(true, false, 0, false, true)]
    // It had no focus to lose, or made itself active again during the call.
    [InlineData(false, true, 0, true, true)]
    // The call failed, or could not reach it: that says nothing about who holds on.
    [InlineData(false, true, 87, true, false)]
    [InlineData(false, true, 0, false, false)]
    // A window of this program had the focus before.
    [InlineData(false, false, 0, true, false)]
    public void OnlyACallThatCouldMoveTheKeyboardSaysThatItWasTakenAgain(bool wasWithIt, bool wasWithNone, int error, bool couldMove, bool isTaken) =>
        Assert.Equal(isTaken, KeysGo.IsTakenAgain(wasWithIt, wasWithNone, error, couldMove));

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
        Assert.False(rule.MayTakeOnActivation(5000));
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
    public void AClickElsewhereInTheProgramClosesAtOnceAndTheWindowKeepsTheKeyboard()
    {
        var rule = new KeyboardRule();
        Assert.True(rule.LookAtSearch(Main, InFront.Own, true, true));
        Assert.False(rule.MayGive(false, false));
        Assert.False(rule.MayTakeOnActivation(5000));
        // A press on the picture or a chosen tab.
        rule.Release();
        Assert.True(rule.MayGive(false, false));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AfterEscapeTheConnectionGetsTheKeyboardOnlyWithoutAPrompt(bool hasPrompt, bool may)
    {
        var rule = new KeyboardRule();
        rule.Release();
        rule.SearchClosed(hasPrompt);
        Assert.Equal(may, rule.MayOpen(false, false));
        Assert.Equal(may, rule.MayTakeOnActivation(5000));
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

    // Places of connections that are open or closed, and moves over them as KeyboardMove makes them. A newer move is asked
    // for at a chosen step of the first, as a message that Windows hands over during a call does.
    private sealed class Places
    {
        public readonly Moves Moves = new();
        public readonly HashSet<string> Open = ["right"];
        public readonly List<string> Steps = [];
        public readonly List<string> Done = [];

        public bool Move(string name, string? open, Action<string>? during = null) => Moves.Run(isOvertaken =>
        {
            void Step(string step)
            {
                Steps.Add($"{name}: {step}");
                during?.Invoke(step);
            }
            var moved = HandOver.Do(isOvertaken, () =>
                {
                    foreach (var place in new[] { "left", "right" })
                    {
                        if (place == open) continue;
                        // Windows hands over messages both before the window is closed and after.
                        Step($"closing {place}");
                        Open.Remove(place);
                        Step($"closed {place}");
                        if (isOvertaken()) return;
                    }
                },
                // The keyboard stays with a connection at the first look, so that it is taken back again.
                _ => Step("take"), () => !Steps.Contains($"{name}: again") && AddAgain(name),
                () =>
                {
                    Step("opening");
                    if (open is not null) Open.Add(open);
                    Step("opened");
                });
            if (moved != Moved.Overtaken) Done.Add(name);
        });

        private bool AddAgain(string name)
        {
            Steps.Add($"{name}: again");
            return true;
        }
    }

    [Theory]
    [InlineData("closing right", null)]
    [InlineData("closed right", null)]
    [InlineData("take", null)]
    [InlineData("opening", null)]
    [InlineData("opened", null)]
    // Two newer ones: the later of them takes the place of the earlier one.
    [InlineData("closing right", "closing right")]
    [InlineData("closing right", "closed right")]
    [InlineData("take", "take")]
    [InlineData("opening", "opened")]
    public void ANewerMoveRunsAfterTheOneItFindsRunningAndNothingOfThatOneFollows(string during, string? alsoDuring)
    {
        var places = new Places();
        // The first closes the right one and opens nothing, like taking the keyboard back. Newer ones open one.
        var asked = false;
        places.Move("first", null, step =>
        {
            if (step == during && !asked)
            {
                asked = true;
                Assert.False(places.Move("second", alsoDuring is null ? "left" : "right"));
                if (alsoDuring == during) Assert.False(places.Move("third", "left"));
            }
            else if (asked && step == alsoDuring && alsoDuring != during) Assert.False(places.Move("third", "left"));
        });
        // A step that comes before the point of the first request cannot ask for the third one.
        var newest = places.Steps.Any(s => s.StartsWith("third:", StringComparison.Ordinal)) ? "third" : "second";
        Assert.Equal(["left"], places.Open);
        Assert.Equal([newest], places.Done);
        var from = places.Steps.FindIndex(s => s.StartsWith($"{newest}:", StringComparison.Ordinal));
        Assert.All(places.Steps.Skip(from), step => Assert.StartsWith($"{newest}:", step));
        // The newest one from the start.
        Assert.Equal($"{newest}: closing right", places.Steps[from]);
    }

    [Fact]
    public void WhatNeedsTheMoveWaitsUntilTheNewestIsDone()
    {
        var places = new Places();
        var order = new List<string>();
        places.Move("first", null, step =>
        {
            if (step != "take" || order.Count > 0) return;
            order.Add("asked");
            places.Move("second", "left");
            places.Moves.Then(() => order.Add($"then, after {string.Join(' ', places.Done)}"));
        });
        places.Moves.Then(() => order.Add("at once"));
        Assert.Equal(["asked", "then, after second", "at once"], order);
    }

    [Fact]
    public void AConnectionIsOnlyAskedAgainWhileTheKeyboardIsStillForIt()
    {
        static bool May(int asked = 0, bool wanted = true, bool open = true, bool front = true, bool search = false, bool prompt = false, bool held = false, bool elsewhere = false) =>
            KeyboardRule.MayAskAgain(asked, wanted, open, front, search, prompt, held, elsewhere);
        Assert.True(May());
        Assert.True(May(asked: 2));
        Assert.False(May(asked: 3));
        // The permission is withdrawn between two tries: no further one.
        Assert.False(May(asked: 1, wanted: false));
        Assert.False(May(asked: 1, open: false));
        Assert.False(May(asked: 1, front: false));
        Assert.False(May(asked: 1, search: true));
        Assert.False(May(asked: 1, prompt: true));
        Assert.False(May(asked: 1, held: true));
        Assert.False(May(asked: 1, elsewhere: true));
    }

    [Theory]
    // The pointer is on the place or a window in it, else on a window around the place (the one between it and the main
    // window, or the main window), else on something over it; in the area of the place; the place open.
    [InlineData(false, true, false, false, false)] // The sidebar, a tab head or a button.
    [InlineData(false, true, true, false, true)] // The place while it is closed to input: the window between is named.
    [InlineData(false, true, true, true, false)]
    [InlineData(true, false, true, true, true)]
    [InlineData(false, false, true, false, false)] // Something over the picture.
    public void OnlyThePictureCountsAsThePicture(bool isInside, bool isAround, bool isInArea, bool isOpen, bool counts) =>
        Assert.Equal(counts, KeyboardRule.IsOnPicture(isInside, isAround, isInArea, isOpen));

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, true, false)] // Pressed elsewhere and moved onto the picture.
    [InlineData(true, true, false, false)] // The search or another program is in front.
    [InlineData(false, true, true, false)]
    public void APressAsksForTheConnectionOnlyWhenThatIsCertain(bool isOn, bool wasOn, bool isMainInFront, bool asks) =>
        Assert.Equal(asks, KeyboardRule.IsPressForPicture(isOn, wasOn, isMainInFront));

    [Theory]
    [InlineData(false, false, true, KeyboardGoes.ToConnection)]
    [InlineData(true, false, true, KeyboardGoes.ToWindow)]
    [InlineData(false, true, true, KeyboardGoes.ToWindow)]
    [InlineData(false, false, false, KeyboardGoes.ToWindow)]
    public void AfterAnAnswerAConnectionGetsTheKeyboardOnlyWithNothingElseOpen(bool hasOther, bool isHeld, bool had, KeyboardGoes goes) =>
        Assert.Equal(goes, KeyboardRule.AfterAnswer(hasOther, isHeld, had));

    [Fact]
    public void AnotherProgramSeenBeforeTheSearchWasOpenedCountsNoMore()
    {
        var rule = new KeyboardRule();
        Assert.False(Looks(rule, false, (Program, InFront.Other)));
        rule.SearchOpened();
        Assert.False(Looks(rule, false, (Program, InFront.Other)));
        Assert.True(Looks(rule, false, (Program, InFront.Other)));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ASecondPromptDoesNotEndTheAnswerToTheFirst(bool isPrompt, bool stays)
    {
        var clicks = new PromptClicks();
        // It stands there for long enough, and the pointer is on it already.
        foreach (var now in new[] { -PromptClicks.Stands, 0, 0 }) clicks.Saw([new(Prompt, 0, 0, 400, 200, [])], now);
        clicks.Buttons(false, false, false, false, Prompt, 0);
        clicks.Buttons(true, true, true, true, Prompt, 0);
        Assert.Equal(Prompt, clicks.TakeClick(0));
        clicks.Focus(Prompt, 10);
        clicks.Focus(Program, 20, isPrompt);
        Assert.Equal(stays ? Prompt : 0, clicks.Answering);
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
        Assert.Equal(worked ? Moved.Opened : Moved.Kept, HandOver.Do(() => false, () => done.Add("close"), _ => done.Add("take"), () => grabs-- > 0, () => done.Add("open")));
        Assert.Equal(order, string.Join(' ', done));
    }
}
