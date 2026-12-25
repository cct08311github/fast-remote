using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class PromptTests
{
    private const nint Prompt = 7, Second = 9, Other = 8;

    private static SeenPrompt At(nint window, int left = 200, int width = 400, int under = 0) => new(window, left, 100, left + width, 300, under);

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
    private static readonly WindowLook Plain = new(366, 170, 0x10101, null, 0, false, false);

    [Fact]
    public void WhatThePersonCannotSeeIsNoPrompt()
    {
        const nint layered = 0x80000;
        const uint key = 1, alpha = 2;
        Assert.Null(PromptRule.Hidden(Plain));
        Assert.Null(PromptRule.Hidden(Plain with { ExtendedStyle = layered, Layer = (255, alpha) }));
        Assert.Null(PromptRule.Hidden(Plain with { Region = 2, IsRegionWhole = true }));
        foreach (var hidden in new[]
        {
            Plain with { ExtendedStyle = layered, Layer = (1, alpha) }, Plain with { ExtendedStyle = layered, Layer = (254, alpha) },
            Plain with { ExtendedStyle = layered, Layer = (255, alpha | key) }, Plain with { ExtendedStyle = layered },
            Plain with { ExtendedStyle = 0x20 }, Plain with { ExtendedStyle = 0x200000 }, Plain with { IsCloaked = true },
            Plain with { Region = 1 }, Plain with { Region = 2 }, Plain with { Region = 3, IsRegionWhole = true },
            Plain with { Width = 20 }, Plain with { Height = 5 },
        }) Assert.NotNull(PromptRule.Hidden(hidden));
    }

    [Theory]
    [InlineData(true, false, PromptStep.Leave)]
    [InlineData(true, true, PromptStep.Leave)]
    [InlineData(false, false, PromptStep.TakeBack)]
    [InlineData(false, true, PromptStep.Escalate)]
    public void APromptThatWasNotClickedLosesTheKeyboard(bool wasClicked, bool wasTakenBack, PromptStep step) =>
        Assert.Equal(step, PromptRule.Next(wasClicked, wasTakenBack));
}
