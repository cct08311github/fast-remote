using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class KeyboardTargetTests
{
    private readonly KeyboardTarget<object> _target = new();
    private readonly object _first = new(), _other = new();
    private const int Shell = 10, Search = 20, Prompt = 30, Second = 40;

    [Fact]
    public void TheRequestIsForOneConnectionAndNeverForItsOwnPrompt()
    {
        _target.There(_first);
        Assert.Equal(FocusAction.KeepRequest, _target.Compare(_first, false));
        Assert.Equal(FocusAction.TakePicture, _target.Compare(_other, false));
        Assert.Equal(FocusAction.TakePrompt, _target.Compare(_first, true, Prompt));
        Assert.Equal(FocusAction.EscalatePrompt, _target.Compare(_first, true, Second, refused: true));
        Assert.Equal(FocusAction.Ignore, _target.Compare(null, false));
    }

    [Fact]
    public void ClickingAPictureDoesNotMakeItAPermanentRequest()
    {
        _target.There(_first);
        Assert.Equal(FocusAction.KeepPicture, _target.Compare(_other, true));
        Assert.Null(_target.Connection);
        Assert.True(_target.WithPicture);
        Assert.Equal(FocusAction.TakePicture, _target.Compare(_other, false));
        _target.Here(Search);
        Assert.False(_target.WithPicture);
        Assert.Equal(Search, _target.Window);
    }

    [Fact]
    public void SearchAndHoldCancelEvenADelayedRequest()
    {
        _target.There(_first);
        _target.Held.Keep(_first);
        _target.Here(Search);
        Assert.Null(_target.Held.Take(_ => true));
        Assert.Null(_target.Connection);
        _target.There(_other);
        _target.Held.Keep(_other);
        _target.Hold();
        Assert.True(_target.Rule.IsHeld);
        Assert.Null(_target.Held.Take(_ => true));
        Assert.Equal(FocusAction.TakePicture, _target.Compare(_other, false));
        Assert.Equal(KeyboardGoes.ToSearch, _target.BackTo(true));
    }

    private void ClickPrompt(bool searching = false)
    {
        var clicks = _target.Clicks;
        foreach (var now in new[] { -PromptClicks.Stands, 0, 0 })
            clicks.Saw([new(Prompt, 0, 0, 400, 200, [])], now);
        clicks.Buttons(false, false, false, false, Prompt, 0);
        clicks.Buttons(true, true, true, true, Prompt, 0);
        Assert.Equal(Prompt, clicks.TakeClick(0));
        _target.PromptClicked(Prompt, 42, searching, isRdp: true);
    }

    [Fact]
    public void AnswerStaysWithTheClickedPromptEvenWhenAnotherOneAppears()
    {
        _target.There(_first);
        ClickPrompt();
        Assert.Null(_target.Connection);
        _target.SawFocus(Prompt, 33, true, Prompt, 50);
        Assert.Equal(FocusAction.KeepPrompt, _target.Compare(_first, false, Prompt, Prompt));
        Assert.Equal(33, _target.PromptFocus);
        _target.SawFocus(Second, 44, true, Prompt, 100);
        Assert.Equal(FocusAction.RestorePrompt, _target.Compare(_first, false, Second, Prompt));
        Assert.Equal(33, _target.PromptFocus);
        _target.PromptClosed();
        Assert.Equal(0, _target.Clicks.Answering);
        Assert.Equal(0, _target.Prompt);
        _target.AfterAnswer(others: false);
        Assert.Same(_first, _target.Connection);
        Assert.Equal(KeyboardGoes.ToConnection, _target.BackTo(false));
        Assert.Equal(KeyboardGoes.ToSearch, _target.BackTo(true));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void NoReturnWhileSearchingWithAnotherPromptOrAfterClosingATab(bool search, bool others, bool close)
    {
        _target.Here(Shell);
        _target.There(_first);
        ClickPrompt(search);
        if (close) _target.Forget(_first);
        _target.PromptClosed();
        _target.AfterAnswer(others);
        Assert.Null(_target.Connection);
        Assert.Equal(KeyboardGoes.ToWindow, _target.BackTo(false));
    }

    [Fact]
    public void AClickThatExpiredDoesNotProtectEitherPrompt()
    {
        ClickPrompt();
        _target.SawFocus(Second, 44, true, Prompt, 2000);
        Assert.Equal(FocusAction.TakePrompt, _target.Compare(_other, false, Second, Prompt));
        Assert.Equal(FocusAction.TakePrompt, _target.Compare(_first, false, Prompt));
    }

    [Fact]
    public void ANewerRequestWhileTheWindowReopensWins()
    {
        _target.There(_first);
        ClickPrompt();
        _target.PromptClosed();
        _target.There(_other);
        _target.AfterAnswer(others: false);
        Assert.Same(_other, _target.Connection);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheReturnCanBeCancelledWhileWindowsReopensTheFrame(bool search)
    {
        _target.There(_first);
        ClickPrompt();
        _target.PromptClosed();
        if (search) _target.Here(Search);
        else _target.Forget(_first);
        _target.AfterAnswer(others: false);
        Assert.Null(_target.Connection);
        Assert.Equal(search ? KeyboardGoes.ToSearch : KeyboardGoes.ToWindow, _target.BackTo(search));
    }

    [Fact]
    public void SwitchingToAnotherProgramCancelsTheReturn()
    {
        _target.There(_first);
        ClickPrompt();
        _target.PromptClosed();
        _target.CancelReturn();
        _target.AfterAnswer(others: false);
        Assert.Null(_target.Connection);
    }

    [Fact]
    public void ALostLocalWindowChangesOnlyTheFallback()
    {
        _target.Here(Search);
        _target.There(_first);
        _target.Fallback(Shell);
        Assert.Equal(Shell, _target.Window);
        Assert.Same(_first, _target.Connection);
        Assert.Equal(KeyboardGoes.ToConnection, _target.BackTo(false));
    }

    [Fact]
    public void OnlyTheCurrentRequestCanBeRetried()
    {
        _target.There(_first);
        Assert.False(_target.Failed(_other));
        Assert.True(_target.Failed(_first));
        _target.There(_other);
        Assert.False(_target.TakeFailure());
        Assert.True(_target.Failed(_other));
        Assert.True(_target.TakeFailure());
        Assert.False(_target.TakeFailure());
        _target.PressedElsewhere();
        Assert.False(_target.TryAgain(true, true, false, false));
        _target.There(_first);
        for (var i = 0; i < KeyboardRule.FocusTries; i++)
            Assert.True(_target.TryAgain(true, true, false, false));
        Assert.False(_target.TryAgain(true, true, false, false));
    }
}
