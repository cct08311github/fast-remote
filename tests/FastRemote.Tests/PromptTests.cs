using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class PromptTests
{
    private const nint Prompt = 7, Second = 9, Other = 8;

    private static SeenPrompt At(nint window, int left = 200, int width = 400, int under = 0) =>
        new(window, left, 100, left + width, 300, [.. Enumerable.Range(100, under)]);

    /// <summary>One look, as the program does it: where the prompts are, and then the buttons.</summary>
    private static nint Look(PromptClicks clicks, bool isDown, bool wasPressed, nint under, long now, params nint[] visible) =>
        Look(clicks, isDown, wasPressed, under, now, [.. visible.Select(v => At(v))]);

    private static nint Look(PromptClicks clicks, bool isDown, bool wasPressed, nint under, long now, SeenPrompt[] visible)
    {
        clicks.Saw(visible, now);
        clicks.Buttons(isDown, wasPressed, isDown, wasPressed, under, now);
        return clicks.TakeClick(now);
    }

    private static PromptClicks Seeing(params nint[] visible)
    {
        var clicks = new PromptClicks();
        // They have stood there for a while, and the pointer rests on the first of them.
        foreach (var now in new[] { -1000, -500, 0 }) Look(clicks, false, false, visible.FirstOrDefault(), now, visible);
        return clicks;
    }

    [Fact]
    public void APromptThatTheSearchMovedOffHasToStandAgain()
    {
        const nint search = 99;
        var clicks = new PromptClicks();
        SeenPrompt under = new(Prompt, 200, 200, 620, 420, [search]), free = new(Prompt, 200, 200, 620, 420, []);
        nint Press(SeenPrompt prompt, bool down, nint pointer, long now)
        {
            clicks.Saw([prompt], now);
            clicks.Buttons(down, down, down, down, pointer, now);
            return clicks.TakeClick(now);
        }
        foreach (var now in new long[] { 0, 500, 1000 }) Press(under, false, search, now);
        // The search is gone from over it, and the press is there before another look.
        Assert.Equal(0, Press(free, true, Prompt, 1030));
        Press(free, false, Prompt, 1060);
        Assert.Equal(0, Press(free, true, Prompt, 1200));
        Press(free, false, Prompt, 1600);
        Press(free, false, Prompt, 1800);
        Assert.Equal(Prompt, Press(free, true, Prompt, 1830));
    }

    [Fact]
    public void AfterTheSearchMovedThePointerOnAVisiblePartIsNotEnough()
    {
        const nint search = 99;
        var clicks = new PromptClicks();
        SeenPrompt partly = new(Prompt, 200, 200, 620, 420, [search]), free = new(Prompt, 200, 200, 620, 420, []);
        foreach (var at in new long[] { 0, 500, 1000 }) Look(clicks, false, false, Prompt, at, [partly]);
        clicks.Uncovered(1000);
        Assert.Equal(0, Look(clicks, true, true, Prompt, 1030, [free]));
        foreach (var at in new long[] { 1060, 1300, 1600 }) Look(clicks, false, false, Prompt, at, [free]);
        Assert.Equal(Prompt, Look(clicks, true, true, Prompt, 1630, [free]));
    }

    [Fact]
    public void AnAnsweredPromptStaysChosenWhenItIsUncovered()
    {
        var clicks = Seeing(Prompt);
        Look(clicks, true, true, Prompt, 30, Prompt);
        clicks.Uncovered(60);
        Assert.Equal(Prompt, clicks.Answering);
    }

    [Theory]
    [InlineData(new int[0], true)]
    [InlineData(new[] { 1, 2, 3 }, true)]
    [InlineData(new[] { 4 }, false)]
    [InlineData(new[] { 1, 2, 4 }, false)]
    public void TheSearchKeepsOffAPromptUnderThisProgramAndItsConnections(int[] over, bool keeps) =>
        Assert.Equal(keeps, PromptRule.KeepsSearchOff(over, 1, process => process is 2 or 3));

    [Fact]
    public void APromptThatWasThereBeforeIsClickedAtOnce()
    {
        var clicks = Seeing(Prompt);
        Assert.Equal(Prompt, Look(clicks, true, true, Prompt, 30, Prompt));
        Assert.Equal(Prompt, clicks.Answering);
    }

    [Theory]
    [InlineData(false)] // Pressed elsewhere and moved onto the prompt before the look.
    [InlineData(true)] // On it at both looks.
    public void APressCountsOnlyWhereThePointerAlreadyWas(bool counts)
    {
        var clicks = Seeing(Prompt);
        Look(clicks, false, false, counts ? Prompt : Other, 15, Prompt);
        Assert.Equal(counts ? Prompt : 0, Look(clicks, true, true, Prompt, 30, Prompt));
    }

    [Theory]
    // A dialog with every style of a class but the one of input methods, and others that only look like them.
    [InlineData(0xFFFEFFFFu, "#32770", false, true)]
    [InlineData(0u, "#32770", false, true)]
    [InlineData(0u, "ime", false, true)]
    [InlineData(0x00010000u, "#32770", false, false)]
    [InlineData(0u, "IME", false, false)]
    [InlineData(0u, "MSCTFIME UI", false, false)]
    [InlineData(0u, "Default IME", false, false)]
    [InlineData(0x00010000u, "IME", true, true)] // With the keyboard it counts.
    public void OnlyWindowsOfInputMethodsAreNoPrompts(uint style, string name, bool hasKeyboard, bool isPrompt) =>
        Assert.Equal(isPrompt, PromptRule.IsPrompt(style, name, hasKeyboard));

    [Fact]
    public void AReportIsOnlyBelievedWhereItFits()
    {
        Assert.True(ReportRule.Shortcut(true, true));
        Assert.False(ReportRule.Shortcut(false, true));
        Assert.False(ReportRule.Shortcut(true, false));
        Assert.True(ReportRule.SignedIn(true));
        Assert.False(ReportRule.SignedIn(false));
        Assert.True(ReportRule.CertificateDiffers(true));
        Assert.False(ReportRule.CertificateDiffers(false));
        Assert.True(ReportRule.Refuses(true, true, true));
        Assert.False(ReportRule.Refuses(false, true, true));
        Assert.False(ReportRule.Refuses(true, false, true));
        Assert.False(ReportRule.Refuses(true, true, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARefusedPressStaysRefused(bool isStillDown)
    {
        var clicks = Seeing();
        // The prompt came up after the last look, and the press may be older than it.
        Assert.Equal(0, Look(clicks, isStillDown, true, Prompt, 30, Prompt));
        Assert.Equal(0, Look(clicks, isStillDown, false, Prompt, 60, Prompt));
        Assert.Equal(0, Look(clicks, false, false, Prompt, 90, Prompt));
    }

    [Fact]
    public void AButtonHeldFromBeforeThePromptDoesNotCount()
    {
        var clicks = Seeing();
        Assert.Equal(0, Look(clicks, true, true, Other, 30));
        Assert.Equal(0, Look(clicks, true, false, Prompt, 60, Prompt));
        Assert.Equal(0, Look(clicks, true, false, Prompt, 90, Prompt));
    }

    [Fact]
    public void OfTwoPromptsTheClickedOneHasTheKeyboard()
    {
        var clicks = Seeing(Prompt, Second);
        Assert.Equal(Prompt, Look(clicks, true, true, Prompt, 30, Prompt, Second));
        Assert.Equal(0, Look(clicks, false, false, Prompt, 60, Prompt, Second));
        Assert.Equal(0, Look(clicks, false, false, Second, 75, Prompt, Second));
        Assert.Equal(Second, Look(clicks, true, true, Second, 90, Prompt, Second));
        Assert.Equal(Second, clicks.Answering);
    }

    [Fact]
    public void APressElsewhereClearsTheOneBefore()
    {
        var clicks = Seeing(Prompt);
        clicks.Buttons(true, true, true, true, Prompt, 30);
        clicks.Buttons(false, false, false, false, Prompt, 60);
        clicks.Buttons(true, true, true, true, Other, 90);
        Assert.Equal(0, clicks.TakeClick(90));
    }

    [Theory]
    [InlineData(1030, true)]
    [InlineData(1031, false)]
    public void AnOldPressDoesNotCount(long now, bool counts)
    {
        var clicks = Seeing(Prompt);
        clicks.Buttons(true, true, true, true, Prompt, 30);
        Assert.Equal(counts ? Prompt : 0, clicks.TakeClick(now));
    }

    [Fact]
    public void APressIsUsedUp()
    {
        var clicks = Seeing(Prompt);
        Assert.Equal(Prompt, Look(clicks, true, true, Prompt, 30, Prompt));
        clicks.Focus(Prompt, 30);
        clicks.Focus(Other, 60);
        Assert.Equal(0, Look(clicks, true, false, Prompt, 90, Prompt));
        Assert.Equal(0, clicks.Answering);
    }

    [Theory]
    [InlineData(530, true)]
    [InlineData(531, false)]
    public void AClickIsDroppedWhenTheKeyboardDoesNotArrive(long now, bool stays)
    {
        var clicks = Seeing(Prompt);
        Look(clicks, true, true, Prompt, 30, Prompt);
        clicks.Focus(Other, now);
        Assert.Equal(stays ? Prompt : 0, clicks.Answering);
    }

    [Fact]
    public void AClickCountsWhileTheKeyboardStays()
    {
        var clicks = Seeing(Prompt);
        Look(clicks, true, true, Prompt, 30, Prompt);
        clicks.Focus(Prompt, 60);
        // Nowhere is not somewhere else, and a press inside changes nothing.
        clicks.Focus(0, 2000);
        Look(clicks, false, false, Prompt, 2030, Prompt);
        Look(clicks, true, true, Prompt, 2060, Prompt);
        clicks.Focus(Prompt, 2060);
        Assert.Equal(Prompt, clicks.Answering);
    }

    [Fact]
    public void TheClickedPromptIsBroughtForwardOnlyWhenTheButtonIsUp()
    {
        var clicks = Seeing(Prompt);
        Look(clicks, true, true, Prompt, 30, Prompt);
        // Held for long while the keyboard has not come: it stays clicked.
        for (var now = 60; now <= 2000; now += 30)
        {
            Look(clicks, true, false, Prompt, now, Prompt);
            Assert.Equal(0, clicks.TakeToFront(true, false));
            clicks.Focus(Other, now);
        }
        Assert.Equal(Prompt, clicks.Answering);
        Assert.Equal(0, clicks.TakeToFront(false, true));
        Look(clicks, false, false, Prompt, 2010, Prompt);
        Assert.Equal(Prompt, clicks.TakeToFront(false, false));
        Assert.Equal(0, clicks.TakeToFront(false, false));
        // Brought forward and the keyboard still does not come.
        clicks.Focus(Other, 2600);
        Assert.Equal(0, clicks.Answering);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHeldButtonKeepsAClickOnlyForSoLongAndNotAfterItWasUp(bool wasUp)
    {
        var clicks = Seeing(Prompt);
        Look(clicks, true, true, Prompt, 30, Prompt);
        if (wasUp) Look(clicks, false, false, Prompt, 60, Prompt);
        var dropped = 0;
        for (var now = 90; now <= 20_000 && dropped == 0; now += 30)
        {
            Look(clicks, true, false, Prompt, now, Prompt);
            clicks.Focus(Other, now);
            if (clicks.Answering == 0) dropped = now;
        }
        Assert.InRange(dropped, wasUp ? 500 : 10_000, wasUp ? 600 : 10_600);
    }

    [Fact]
    public void APressElsewhereLeavesNothingToBringForward()
    {
        var clicks = Seeing(Prompt);
        Look(clicks, true, true, Prompt, 30, Prompt);
        Look(clicks, true, true, Other, 60, Prompt);
        Look(clicks, false, false, Other, 90, Prompt);
        Assert.Equal(0, clicks.TakeToFront(false, false));
    }

    private const int Down = -32768;

    [Fact]
    public void APressAfterTheButtonsWereReadIsLeftForTheNextLookOnce()
    {
        var late = new LatePress();
        late.Start(0, 0);
        Assert.True(late.Wait(Down | 1, 0, true));
        // The next look knows of the press, and does not wait again.
        var (left, right) = late.Start(Down, 0);
        Assert.Equal((Down | 1, 0), (left, right));
        Assert.False(late.Wait(Down, 0, true));
        // Nor the one after it, while the button is held.
        Assert.Equal((Down, 0), late.Start(Down, 0));
        Assert.False(late.Wait(Down, 0, true));
    }

    [Fact]
    public void NeverAtTwoLooksInARow()
    {
        var late = new LatePress();
        late.Start(0, 0);
        Assert.True(late.Wait(0, 1, true));
        Assert.Equal((0, 1), late.Start(0, 0));
        Assert.False(late.Wait(1, 0, true));
        Assert.Equal((1, 0), late.Start(0, 0));
    }

    [Theory]
    [InlineData(Down)]
    [InlineData(1)]
    public void APressThatTheLookKnowsOfMakesNothingWait(int atStart)
    {
        var late = new LatePress();
        late.Start(atStart, 0);
        Assert.False(late.Wait(1, 0, true));
    }

    [Fact]
    public void APressElsewhereIsKeptAndNotWaitedFor()
    {
        var late = new LatePress();
        late.Start(0, 0);
        Assert.False(late.Wait(1, 0, false));
        Assert.Equal((1, 0), late.Start(0, 0));
        late.Start(0, 0);
        late.Wait(1, 0, false);
        late.Drop();
        Assert.Equal((0, 0), late.Start(0, 0));
    }

    [Fact]
    public void APressOnAnotherWindowEndsTheClick()
    {
        var clicks = Seeing(Prompt);
        Look(clicks, true, true, Prompt, 30, Prompt);
        Look(clicks, false, false, Prompt, 60, Prompt);
        Look(clicks, true, true, Other, 90, Prompt);
        Assert.Equal(0, clicks.Answering);
    }

    // A look every 30 ms at a prompt that is where the function says, with the pointer on it. Then a press at that time.
    private static (nint Clicked, nint Early) PressedAt(long at, Func<long, SeenPrompt?> where, bool isMain = true)
    {
        var clicks = new PromptClicks();
        for (long now = 0; ; now += 30)
        {
            var prompt = where(now);
            clicks.Saw(prompt is { } seen ? [seen] : [], now);
            var isPress = now >= at;
            clicks.Buttons(isPress, isPress, isPress && isMain, isPress && isMain, prompt is null ? Other : Prompt, now);
            if (isPress) return (clicks.TakeClick(now), clicks.TakeEarly());
        }
    }

    [Theory]
    [InlineData(510, false)]
    [InlineData(540, true)] // The look before is then 510 ms after the first, and the press is not older than that.
    public void APromptHasToStandForHalfASecond(long at, bool counts) =>
        Assert.Equal(counts ? (Prompt, 0) : (0, Prompt), PressedAt(at, _ => At(Prompt)));

    [Fact]
    public void OneThatFollowsThePointerIsNeverClicked() => Assert.Equal((0, Prompt), PressedAt(3000, now => At(Prompt, left: (int)now)));

    [Fact]
    public void OneThatJumpsUnderThePointerIsNotClicked() => Assert.Equal((0, Prompt), PressedAt(3000, now => At(Prompt, left: now < 2950 ? 900 : 200)));

    [Fact]
    public void OneThatGrowsOverThePlaceIsNotClicked() => Assert.Equal((0, Prompt), PressedAt(3000, now => At(Prompt, width: now < 2700 ? 100 : 400)));

    [Fact]
    public void OneThatWasGoneInBetweenStartsAgain() => Assert.Equal((0, Prompt), PressedAt(3000, now => now is > 2600 and < 2680 ? null : At(Prompt)));

    [Fact]
    public void OneThatComesUpFromUnderTheMainWindowStartsAgain()
    {
        Assert.Equal((0, Prompt), PressedAt(3000, now => At(Prompt, under: now < 2700 ? 1 : 0)));
        // The part of it that shows can be clicked, also when another window comes over the rest.
        Assert.Equal((Prompt, 0), PressedAt(3000, now => At(Prompt, under: now < 2700 ? 1 : 2)));
    }

    [Fact]
    public void OneThatTheClickItselfBringsUpCounts() => Assert.Equal((Prompt, 0), PressedAt(3000, now => At(Prompt, under: now < 3000 ? 1 : 0)));

    [Fact]
    public void OneThatMovesAtThePressIsNotClicked() => Assert.Equal((0, Prompt), PressedAt(3000, now => At(Prompt, left: now < 3000 ? 200 : 201)));

    [Theory]
    [InlineData(150, true)]
    [InlineData(210, false)]
    public void AClickedOneBehindTheProgramIsNotAnsweredForLong(int behind, bool stays)
    {
        var clicks = Seeing(Prompt);
        Assert.Equal(Prompt, Look(clicks, true, true, Prompt, 30, Prompt));
        // Partly covered is nothing.
        for (var now = 60; now < 1000; now += 30) Look(clicks, false, false, Other, now, [At(Prompt, under: 2)]);
        Assert.Equal(Prompt, clicks.Answering);
        for (var now = 1000; now <= 1000 + behind; now += 30) Look(clicks, false, false, Other, now, [At(Prompt, under: 2) with { IsCovered = true }]);
        Look(clicks, false, false, Other, 1250, Prompt);
        Assert.Equal(stays ? Prompt : 0, clicks.Answering);
    }

    [Fact]
    public void AClickedOneThatIsMovedStaysChosen()
    {
        var clicks = Seeing(Prompt);
        Look(clicks, true, true, Prompt, 30, Prompt);
        for (var now = 60; now < 1000; now += 30) Look(clicks, true, false, Prompt, now, [At(Prompt, left: 200 - now)]);
        Assert.Equal(Prompt, clicks.Answering);
    }

    [Fact]
    public void OneThatStandsThereCanBeRead()
    {
        var clicks = new PromptClicks();
        clicks.Saw([At(Prompt, under: 1)], 0);
        Assert.False(clicks.IsRead(Prompt, 0));
        // Put above the main window meanwhile.
        clicks.Saw([At(Prompt)], 500);
        Assert.True(clicks.IsRead(Prompt, 500));
        Assert.False(clicks.IsRead(Other, 500));
        clicks.Saw([At(Prompt) with { IsCovered = true }], 530);
        Assert.False(clicks.IsRead(Prompt, 530));
        clicks.Saw([At(Prompt, left: 201)], 560);
        Assert.False(clicks.IsRead(Prompt, 560));
    }

    [Fact]
    public void OnlyInputThatIsNotTheMouseIsAKey()
    {
        var keys = new Typing();
        keys.Look(10, (1, 1), false, 0);
        // The pointer moved, then a button went down and up.
        keys.Look(20, (2, 1), false, 30);
        keys.Look(30, (2, 1), true, 60);
        keys.Look(40, (2, 1), false, 90);
        keys.Look(40, (2, 1), false, 120);
        Assert.False(keys.IsRecent(120));
        keys.Look(50, (2, 1), false, 150);
        Assert.True(keys.IsRecent(1150));
        Assert.False(keys.IsRecent(1151));
    }

    [Fact]
    public void OnlyTheMainButtonChooses() => Assert.Equal((0, Prompt), PressedAt(3000, _ => At(Prompt), isMain: false));

    [Fact]
    public void AfterAPressThatCameTooSoonTheNextOneCounts()
    {
        var clicks = new PromptClicks();
        Look(clicks, false, false, Prompt, 0, Prompt);
        Assert.Equal(0, Look(clicks, true, true, Prompt, 30, Prompt));
        Assert.Equal(Prompt, clicks.TakeEarly());
        Assert.Equal(0, clicks.TakeEarly());
        Look(clicks, false, false, Prompt, 510, Prompt);
        Assert.Equal(Prompt, Look(clicks, true, true, Prompt, 540, Prompt));
        Assert.Equal(0, clicks.TakeEarly());
    }

    // The dialogs of the control: a frame, a title and no more. WS_EX_DLGMODALFRAME, WS_EX_WINDOWEDGE, WS_EX_CONTROLPARENT.
    private static readonly WindowLook Plain = new(366, 170, 0x10101, null, 0, false, false, 366, 170);

    [Fact]
    public void WhatThePersonCannotSeeIsNoPrompt()
    {
        const nint layered = 0x80000;
        const uint key = 1, alpha = 2;
        Assert.Null(PromptRule.Hidden(Plain));
        Assert.Null(PromptRule.Hidden(Plain with { ExtendedStyle = layered, Layer = (255, alpha) }));
        Assert.Null(PromptRule.Hidden(Plain with { Region = 2, IsRegionWhole = true }));
        // Dragged over the edge of the screen until only this is left.
        Assert.Null(PromptRule.Hidden(Plain with { OnScreenWidth = 100, OnScreenHeight = 50 }));
        foreach (var hidden in new[]
        {
            Plain with { ExtendedStyle = layered, Layer = (1, alpha) }, Plain with { ExtendedStyle = layered, Layer = (254, alpha) },
            Plain with { ExtendedStyle = layered, Layer = (255, alpha | key) }, Plain with { ExtendedStyle = layered },
            Plain with { ExtendedStyle = layered, Layer = (255, 0) }, Plain with { ExtendedStyle = layered, Layer = (0, 0) },
            Plain with { OnScreenWidth = 99 }, Plain with { OnScreenHeight = 49 }, Plain with { OnScreenWidth = 0, OnScreenHeight = 0 },
            Plain with { ExtendedStyle = 0x20 }, Plain with { ExtendedStyle = 0x200000 }, Plain with { IsCloaked = true },
            Plain with { Region = 1 }, Plain with { Region = 2 }, Plain with { Region = 3, IsRegionWhole = true },
            Plain with { Width = 20 }, Plain with { Height = 5 },
        }) Assert.NotNull(PromptRule.Hidden(hidden));
    }

    [Fact]
    public void AWindowOfAnotherProgramHidesAPromptUnlessItCanBeSeenThrough()
    {
        const nint layered = 0x80000, topmost = 0x8;
        const uint key = 1, alpha = 2;
        foreach (var hiding in new[]
        {
            Plain, Plain with { ExtendedStyle = topmost }, Plain with { ExtendedStyle = layered, Layer = (255, alpha) }, Plain with { ExtendedStyle = layered, Layer = (128, alpha) },
            // Round corners, and a program that draws by itself.
            Plain with { Region = 3 }, Plain with { ExtendedStyle = 0x200000 },
        }) Assert.True(PromptRule.Covers(hiding, 20, 20));
        foreach (var other in new[]
        {
            Plain with { IsCloaked = true }, Plain with { ExtendedStyle = 0x20 }, Plain with { ExtendedStyle = 0x20 | layered, Layer = (255, alpha) },
            Plain with { ExtendedStyle = layered }, Plain with { ExtendedStyle = layered, Layer = (127, alpha) }, Plain with { ExtendedStyle = layered, Layer = (255, alpha | key) },
            Plain with { Region = 1 }, Plain with { Width = 99 }, Plain with { Height = 49 },
        }) Assert.False(PromptRule.Covers(other, 300, 150));
        // Only at the edge of the prompt.
        Assert.False(PromptRule.Covers(Plain, 19, 150));
        Assert.False(PromptRule.Covers(Plain, 300, 19));
    }

    // As many windows as before, but not the same ones. Their order means nothing, nor does one that only came.
    [Theory]
    [InlineData(new[] { 1 }, new[] { 2 }, false)]
    [InlineData(new[] { 1, 2 }, new[] { 3, 1 }, false)]
    [InlineData(new[] { 1 }, new[] { 2, 3 }, false)]
    [InlineData(new[] { 1, 2 }, new[] { 2, 1 }, true)]
    [InlineData(new[] { 1, 2 }, new[] { 3, 2, 1 }, true)]
    public void OneCoverInThePlaceOfAnotherStartsAgain(int[] before, int[] after, bool counts) =>
        Assert.Equal(counts ? (Prompt, 0) : (0, Prompt), PressedAt(3000, now => At(Prompt) with { Over = [.. (now < 2700 ? before : after).Select(w => (nint)w)] }));

    // A window of another program goes away and the prompt comes up: it has to stand there anew. A tool that is always on top
    // of a part of it, or one that comes over it, takes nothing from it.
    [Theory]
    [InlineData(1, 0, 2700, false)]
    [InlineData(1, 0, 2400, true)]
    [InlineData(1, 1, 2700, true)]
    [InlineData(2, 1, 2700, false)]
    [InlineData(0, 1, 2700, true)]
    public void WhatWasOverItCountsWhenItGoes(int before, int after, int when, bool counts) =>
        Assert.Equal(counts ? (Prompt, 0) : (0, Prompt), PressedAt(3000, now => At(Prompt, under: now < when ? before : after)));

    [Theory]
    [InlineData(true, false, PromptStep.Leave)]
    [InlineData(true, true, PromptStep.Leave)]
    [InlineData(false, false, PromptStep.TakeBack)]
    [InlineData(false, true, PromptStep.Escalate)]
    public void APromptThatWasNotClickedLosesTheKeyboard(bool wasClicked, bool wasTakenBack, PromptStep step) =>
        Assert.Equal(step, PromptRule.Next(wasClicked, wasTakenBack));
}
