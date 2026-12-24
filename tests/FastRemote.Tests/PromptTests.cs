using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class PromptTests
{
    private const nint Prompt = 7, Second = 9, Other = 8;

    /// <summary>One look, as the program does it: the buttons against the prompts of the look before.</summary>
    private static nint Look(PromptClicks clicks, bool isDown, bool wasPressed, nint under, long now, params nint[] visible)
    {
        clicks.Buttons(isDown, wasPressed, under, now);
        clicks.Saw([.. visible]);
        return clicks.TakeClick(now);
    }

    private static PromptClicks Seeing(params nint[] visible)
    {
        var clicks = new PromptClicks();
        // The pointer rests on the first of them already.
        Look(clicks, false, false, visible.FirstOrDefault(), 0, visible);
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
        var clicks = new PromptClicks();
        Look(clicks, false, false, counts ? Prompt : Other, 0, Prompt);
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
        clicks.Buttons(true, true, Prompt, 30);
        clicks.Buttons(false, false, Prompt, 60);
        clicks.Buttons(true, true, Other, 90);
        Assert.Equal(0, clicks.TakeClick(90));
    }

    [Theory]
    [InlineData(1030, true)]
    [InlineData(1031, false)]
    public void AnOldPressDoesNotCount(long now, bool counts)
    {
        var clicks = Seeing(Prompt);
        clicks.Buttons(true, true, Prompt, 30);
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

    [Theory]
    [InlineData(true, false, PromptStep.Leave)]
    [InlineData(true, true, PromptStep.Leave)]
    [InlineData(false, false, PromptStep.TakeBack)]
    [InlineData(false, true, PromptStep.Escalate)]
    public void APromptThatWasNotClickedLosesTheKeyboard(bool wasClicked, bool wasTakenBack, PromptStep step) =>
        Assert.Equal(step, PromptRule.Next(wasClicked, wasTakenBack));
}
