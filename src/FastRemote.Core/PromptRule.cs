namespace FastRemote.Core;

public enum PromptStep { Leave, TakeBack, Escalate }

/// <summary>
/// Who gets the keyboard when Windows shows a prompt for a connection, a certificate warning for example. It is a window of
/// its own that can appear at any moment, while the person types something else. So only the mouse gives it the keyboard.
/// </summary>
public static class PromptRule
{
    /// <summary>What to do while a prompt has the keyboard. Escalate is for when taking it back did not work.</summary>
    public static PromptStep Next(bool wasClicked, bool wasTakenBack) => wasClicked ? PromptStep.Leave : wasTakenBack ? PromptStep.Escalate : PromptStep.TakeBack;

    /// <summary>The style of the classes of input method windows, CS_IME.</summary>
    public const nuint ImeStyle = 0x00010000;

    /// <summary>
    /// Whether a visible window of a connection counts as a prompt. The windows of an input method, such as the list of
    /// Chinese characters to choose from, do not, or typing Chinese would lose the keyboard. One that has the keyboard
    /// counts whatever it is. Nothing else is left out, so that no question of Windows is missed.
    /// </summary>
    public static bool IsPrompt(nuint classStyle, string className, bool hasKeyboard) =>
        hasKeyboard || (classStyle & ImeStyle) == 0 && className is not ("IME" or "MSCTFIME UI" or "Default IME");
}

/// <summary>What a report of a connection process may lead to. It is only believed where it fits what the program knows.</summary>
public static class ReportRule
{
    /// <summary>A shortcut pressed in the remote screen: only from the connection in front that has the keyboard.</summary>
    public static bool Shortcut(bool isInFront, bool hasKeyboard) => isInFront && hasKeyboard;

    /// <summary>A finished sign-in, only for a tab that waits for one.</summary>
    public static bool SignedIn(bool isConnecting) => isConnecting;

    /// <summary>Whether a refusal means that the saved password is wrong, so that it is not sent again.</summary>
    public static bool Refuses(bool isWrongPassword, bool wasConnecting, bool sentSavedPassword) => isWrongPassword && wasConnecting && sentSavedPassword;
}

/// <summary>
/// Which prompt the person has clicked, from what each look at the mouse and the windows says. A click is a press on a
/// prompt that was there to be seen at the look before, with the pointer already on it then. So one that comes up under
/// the pointer, also while a button is held, is not clicked, and neither is one that the pointer is moved to after a press
/// somewhere else.
/// </summary>
public sealed class PromptClicks
{
    // The keyboard can arrive a moment after the press. An older press is about something else.
    private const long Fresh = 1000, Arrival = 500;
    private readonly List<nint> _seen = [];
    private bool _isDown, _arrived;
    private nint _on, _under;
    private long _pressedAt, _clickedAt;

    /// <summary>The prompt that may have the keyboard because it was clicked, or 0.</summary>
    public nint Answering { get; private set; }

    /// <summary>
    /// What the buttons say, and the window under the pointer. That is read at the look and not at the press, so it is
    /// needed at every look while a prompt is visible. Returns the window that a new press is on, or 0.
    /// </summary>
    public nint Buttons(bool isDown, bool wasPressed, nint underPointer, long now)
    {
        var isNew = wasPressed || isDown && !_isDown;
        if (isNew)
        {
            (_on, _pressedAt) = (_seen.Contains(underPointer) && underPointer == _under ? underPointer : 0, now);
            if (underPointer != Answering) Answering = 0;
        }
        (_isDown, _under) = (isDown, underPointer);
        return isNew ? underPointer : 0;
    }

    /// <summary>The prompts that are visible now, for the next look.</summary>
    public void Saw(List<nint> visible)
    {
        _seen.Clear();
        _seen.AddRange(visible);
    }

    /// <summary>The prompt that was just clicked, or 0. Each press says it once.</summary>
    public nint TakeClick(long now)
    {
        var on = _on;
        _on = 0;
        if (on == 0 || on == Answering || now - _pressedAt > Fresh) return 0;
        (Answering, _arrived, _clickedAt) = (on, false, now);
        return on;
    }

    /// <summary>
    /// Where the keyboard is at this look, 0 when nowhere. A click counts for as long as it stays in the prompt. Another
    /// prompt that takes it does not count: the person is still answering the one they clicked.
    /// </summary>
    public void Focus(nint window, long now, bool isOtherPrompt = false)
    {
        if (Answering == 0) return;
        if (!_arrived && now - _clickedAt > Arrival) Answering = 0;
        else if (window == Answering) _arrived = true;
        else if (_arrived && window != 0 && !isOtherPrompt) Answering = 0;
    }

    public void Closed(nint window)
    {
        if (_on == window) _on = 0;
        if (Answering == window) Answering = 0;
    }

    /// <summary>The keyboard goes somewhere else on purpose, so a prompt needs a new click.</summary>
    public void Discard() => (_on, Answering) = (0, 0);

    /// <summary>Nothing is known while nobody looks.</summary>
    public void Forget()
    {
        Discard();
        (_isDown, _under) = (false, 0);
        _seen.Clear();
    }
}
