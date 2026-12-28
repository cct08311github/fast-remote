namespace FastRemote.Core;

public enum PromptStep { Leave, TakeBack, Escalate }

/// <summary>
/// Who gets the keyboard when Windows shows a prompt for a connection, a certificate warning for example. It is a window of
/// its own that can appear at any moment, while the person types something else. So only the mouse gives it the keyboard.
/// </summary>
public static class PromptRule
{
    /// <summary>
    /// Whether the search has to keep off this prompt: every window over it is of this program or of a connection of it.
    /// Under one of another program it is hidden, wherever the search is.
    /// </summary>
    public static bool KeepsSearchOff(IEnumerable<int> over, int program, Func<int, bool> isConnection) =>
        over.All(process => process == program || isConnection(process));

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

    // Smaller than any prompt, which has a title, a text and a button.
    private const int LeastWidth = 100, LeastHeight = 50;

    /// <summary>A window of another program that lies over less of a prompt than this, in either direction, hides nothing. In pixels.</summary>
    public const int LeastOverlap = 20;

    /// <summary>
    /// Why the person may not see this window as a prompt, or null when it is plainly there. A click can only choose one
    /// that is: over one that cannot be seen the person means what is under it, and would go on typing into that one.
    /// Only what Windows tells about a window is known here, not what it paints.
    /// </summary>
    public static string? Hidden(WindowLook look)
    {
        const nint transparent = 0x20, layered = 0x00080000, ownPicture = 0x00200000;
        const uint colorKey = 1, alpha = 2;
        const int none = 0, simple = 2;
        if (look.Width < LeastWidth || look.Height < LeastHeight) return "too small";
        if (look.IsCloaked) return "cloaked";
        if ((look.ExtendedStyle & transparent) != 0) return "transparent";
        if ((look.ExtendedStyle & ownPicture) != 0) return "without a picture that Windows keeps";
        // Without these attributes it is not shown yet, or each of its pixels has a transparency of its own.
        if ((look.ExtendedStyle & layered) != 0 && look.Layer is not { } layer) return "layered";
        if ((look.ExtendedStyle & layered) != 0 && look.Layer is { } its && ((its.Flags & (colorKey | alpha)) != alpha || its.Alpha < 255)) return "see-through";
        // One that was dragged partly over the edge can still be seen and answered.
        if (look.OnScreenWidth < LeastWidth || look.OnScreenHeight < LeastHeight) return "off the screen";
        return look.Region is none || look.Region is simple && look.IsRegionWhole ? null : "cut out";
    }

    /// <summary>
    /// Whether a window of another program hides what is under it, so that a prompt under it comes up when it goes away.
    /// Another question than <see cref="Hidden"/>: a window with round corners, or one that draws without Windows keeping
    /// its picture, is no prompt but hides one. Not one that is too small to hide a prompt, like a tooltip, nor one that
    /// lets the clicks through or that can be looked through, like the overlays that some programs lay over the whole
    /// screen. In doubt it hides nothing.
    /// <para>
    /// One that only touches the edge does not count either, or a small one that comes and goes there would keep the prompt
    /// from ever being chosen. What such a window hides is a strip along an edge of the prompt, less than
    /// <see cref="LeastOverlap"/> wide: a press meant for that strip as the window goes away can choose the prompt.
    /// </para>
    /// </summary>
    /// <param name="look">The other window.</param>
    /// <param name="width">Of the part of the prompt that it lies over.</param>
    /// <param name="height">Of the same part.</param>
    public static bool Covers(WindowLook look, int width, int height)
    {
        const nint transparent = 0x20, layered = 0x00080000;
        const uint colorKey = 1, alpha = 2;
        const int empty = 1;
        const byte half = 128;
        return width >= LeastOverlap && height >= LeastOverlap && look.Width >= LeastWidth && look.Height >= LeastHeight && !look.IsCloaked && look.Region != empty && (look.ExtendedStyle & transparent) == 0
            && ((look.ExtendedStyle & layered) == 0 || look.Layer is { } its && (its.Flags & (colorKey | alpha)) == alpha && its.Alpha >= half);
    }
}

/// <summary>What Windows says about how a window is shown.</summary>
/// <param name="Layer">Of a layered window: its alpha, and which of alpha and colour key are used. Null when it has none.</param>
/// <param name="Region">What GetWindowRgn returns: 0 for no region, 1 for an empty one, 2 for a rectangle and 3 for more.</param>
/// <param name="IsRegionWhole">The rectangle leaves nothing of the window out.</param>
/// <param name="OnScreenWidth">Of the part on the one monitor that shows most of it. 0 when none does.</param>
/// <param name="OnScreenHeight">Of the same part.</param>
public readonly record struct WindowLook(int Width, int Height, nint ExtendedStyle, (byte Alpha, uint Flags)? Layer, int Region, bool IsRegionWhole, bool IsCloaked, int OnScreenWidth, int OnScreenHeight);

/// <summary>What a report of a connection process may lead to. It is only believed where it fits what the program knows.</summary>
public static class ReportRule
{
    /// <summary>A shortcut pressed in the remote screen: only from the connection in front that has the keyboard.</summary>
    public static bool Shortcut(bool isInFront, bool hasKeyboard) => isInFront && hasKeyboard;

    /// <summary>A finished sign-in, only for a tab that waits for one.</summary>
    public static bool SignedIn(bool isConnecting) => isConnecting;

    /// <summary>That the recorded certificate is not the checked one is only said before the connection is made.</summary>
    public static bool CertificateDiffers(bool isConnecting) => isConnecting;

    /// <summary>Whether a refusal means that the saved password is wrong, so that it is not sent again.</summary>
    public static bool Refuses(bool isWrongPassword, bool wasConnecting, bool sentSavedPassword) => isWrongPassword && wasConnecting && sentSavedPassword;
}

/// <summary>
/// Which prompt the person has clicked, from what each look at the mouse and the windows says. A click is a press of the
/// main button on a prompt that had stood in its place for <see cref="Stands"/> already, with the pointer on it at the look
/// before. So one that comes up under the pointer, also while a button is held, is not clicked, and neither is one that
/// follows the pointer or jumps under it, nor one that the pointer is moved to after a press somewhere else.
/// </summary>
public sealed class PromptClicks
{
    /// <summary>So long a prompt has to be in one place before a press chooses it, in milliseconds. Time to see it.</summary>
    public const int Stands = 500;

    /// <summary>
    /// So long the clicked prompt can be wholly behind windows of the program, in milliseconds. While the program moves the
    /// keyboard the order of the windows changes for a moment.
    /// </summary>
    public const int Behind = 200;

    // The keyboard can arrive a moment after the press. An older press is about something else.
    private const long Fresh = 1000, Arrival = 500;
    // For so long after a click, at most, a held button keeps it from running out of time.
    private const long LongestHeld = 10_000;
    private long _takenAt;
    private bool _isReleased;
    // Where each prompt is, and since when it could be clicked there, and since when it is there at all. At this look and at
    // the one before.
    private Dictionary<nint, (SeenPrompt Prompt, long Since, long Placed)> _seen = [], _before = [];
    private long? _coveredAt;
    private bool _isDown, _isMainDown, _arrived;
    private nint _on, _under, _early, _toFront;
    private long _pressedAt, _clickedAt, _lookedAt, _lookedBefore;

    /// <summary>The prompt that may have the keyboard because it was clicked, or 0.</summary>
    public nint Answering { get; private set; }

    /// <summary>
    /// What the buttons say, and the window under the pointer. That is read at the look and not at the press, so it is
    /// needed at every look while a prompt is visible. After <see cref="Saw"/>. Returns the window that a new press is on,
    /// or 0.
    /// </summary>
    /// <param name="isDown">Any of the two buttons.</param>
    /// <param name="wasPressed">Since the look before.</param>
    /// <param name="isMainDown">The button that a person clicks with.</param>
    /// <param name="wasMainPressed">Since the look before.</param>
    public nint Buttons(bool isDown, bool wasPressed, bool isMainDown, bool wasMainPressed, nint underPointer, long now)
    {
        var isNew = wasPressed || isDown && !_isDown;
        if (isNew)
        {
            var isMain = wasMainPressed || isMainDown && !_isMainDown;
            var isPrompt = _seen.TryGetValue(underPointer, out var on);
            // The press can be as old as the look before, so the time ends there. And it can itself have brought the prompt
            // up from under another window, of which a part could be seen and was clicked.
            var counts = isPrompt && isMain && underPointer == _under && _before.TryGetValue(underPointer, out var was)
                && was.Prompt.IsWhere(on.Prompt) && _lookedBefore - was.Since >= Stands;
            (_on, _early, _pressedAt) = (counts ? underPointer : 0, isPrompt && !counts && underPointer != Answering ? underPointer : 0, now);
            if (underPointer != Answering) Answering = 0;
        }
        // While the press of a click is held, one that the program has not yet seen to does not run out of time. Not for long,
        // and not again once the button was up.
        if (_toFront != 0)
        {
            if (isNew || !isDown) _isReleased = true;
            else if (!_isReleased && now - _takenAt <= LongestHeld) _clickedAt = now;
        }
        (_isDown, _isMainDown, _under) = (isDown, isMainDown, underPointer);
        return isNew ? underPointer : 0;
    }

    /// <summary>
    /// The prompts that can be seen at this look. The time of one starts again when it moves, changes its size, was gone,
    /// or comes up from under a window that was above it, also one of another program that closes or goes behind, and also when another came in its place. One that
    /// always stays on top starts nothing again. The clicked one that is behind the program for longer than a moment is not chosen any more: the person sees something else.
    /// </summary>
    public void Saw(IReadOnlyList<SeenPrompt> visible, long now)
    {
        var seen = new Dictionary<nint, (SeenPrompt Prompt, long, long)>();
        foreach (var prompt in visible)
        {
            var isThere = _seen.TryGetValue(prompt.Window, out var was) && was.Prompt.IsWhere(prompt);
            seen[prompt.Window] = (prompt, isThere && was.Prompt.Over.All(prompt.Over.Contains) ? was.Since : now, isThere ? was.Placed : now);
        }
        if (Answering == 0 || !seen.TryGetValue(Answering, out var chosen) || !chosen.Prompt.IsCovered) _coveredAt = null;
        else if (now - (_coveredAt ??= now) >= Behind) (Answering, _coveredAt) = (0, null);
        (_before, _seen) = (_seen, seen);
        (_lookedBefore, _lookedAt) = (_lookedAt, now);
    }

    /// <summary>
    /// The program has just moved a window of its own off a prompt. Each one has to stand its time again, also for the next
    /// look, before a press chooses it. An answered one stays chosen.
    /// </summary>
    public void Uncovered(long now)
    {
        foreach (var seen in (ReadOnlySpan<Dictionary<nint, (SeenPrompt Prompt, long Since, long Placed)>>)[_seen, _before])
            foreach (var (window, its) in seen.ToArray()) seen[window] = (its.Prompt, now, its.Placed);
    }

    /// <summary>
    /// Whether this is a prompt that the person sees and can be reading: plainly visible, not behind the program, and in
    /// one place for a while. That the program put it above its own window does not start this again.
    /// </summary>
    public bool IsRead(nint window, long now) => _seen.TryGetValue(window, out var its) && !its.Prompt.IsCovered && now - its.Placed >= Stands;

    /// <summary>
    /// The prompt that was just pressed on and not chosen by it, or 0: too soon, or with the other button. Each press says
    /// it once. Windows gives it the keyboard for that press, and the person did nothing wrong.
    /// </summary>
    public nint TakeEarly()
    {
        var early = _early;
        _early = 0;
        return early;
    }

    /// <summary>The prompt that was just clicked, or 0. Each press says it once.</summary>
    public nint TakeClick(long now)
    {
        var on = _on;
        _on = 0;
        if (on == 0 || on == Answering || now - _pressedAt > Fresh) return 0;
        (Answering, _arrived, _clickedAt, _toFront) = (on, false, now, on);
        (_takenAt, _isReleased) = (now, !_isDown);
        return on;
    }

    /// <summary>
    /// The clicked prompt, once, at the first look without a button down or pressed since the look before; else 0. Only then
    /// may the program bring it to the front: a button that loses the keyboard while it is pressed does not take the click.
    /// Asked before <see cref="TakeClick"/>, so that it is a later look than that of the click.
    /// </summary>
    public nint TakeToFront(bool isDown, bool wasPressed)
    {
        if (isDown || wasPressed) return 0;
        var window = _toFront;
        _toFront = 0;
        return window == Answering ? window : 0;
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
        if (_early == window) _early = 0;
        if (Answering == window) Answering = 0;
    }

    /// <summary>The keyboard goes somewhere else on purpose, so a prompt needs a new click.</summary>
    public void Discard() => (_on, Answering, _toFront) = (0, 0, 0);

    /// <summary>Nothing is known while nobody looks.</summary>
    public void Forget()
    {
        Discard();
        (_isDown, _isMainDown, _under, _early, _coveredAt) = (false, false, 0, 0, null);
        _seen.Clear();
        _before.Clear();
    }
}

/// <summary>
/// A press can come after the buttons were read at the start of a look, and give a prompt the keyboard before the look has
/// ended. That prompt is then left for the next look, which knows of the press: once, never at two looks in a row, and not
/// for a button that was down or pressed at the start already.
/// </summary>
public sealed class LatePress
{
    private bool _wasLeft, _wasRight, _mayWait, _isWaiting;
    private int _left, _right;

    /// <summary>
    /// At the start of a look, with what GetAsyncKeyState says for the two buttons. Returns that, with the presses that a
    /// reading in the middle of the look before has used up.
    /// </summary>
    public (int Left, int Right) Start(int left, int right)
    {
        (left, right) = (left | _left, right | _right);
        (_left, _right) = (0, 0);
        (_wasLeft, _wasRight) = (left < 0, right < 0);
        (_mayWait, _isWaiting) = (!_isWaiting && (left | right) >= 0 && ((left | right) & 1) == 0, false);
        return (left, right);
    }

    /// <summary>With the buttons read again. Whether the prompt that has the keyboard is left for the next look.</summary>
    /// <param name="isOnPrompt">The pointer is on that prompt, which can be plainly seen.</param>
    public bool Wait(int left, int right, bool isOnPrompt)
    {
        // Reading uses the presses up, so they are kept for the next look. A button that was down already is no new press.
        bool isLeft = (left & 1) != 0 || left < 0 && !_wasLeft, isRight = (right & 1) != 0 || right < 0 && !_wasRight;
        if (isLeft) _left = 1;
        if (isRight) _right = 1;
        if (!(isLeft || isRight) || !_mayWait || !isOnPrompt) return false;
        return _isWaiting = true;
    }

    /// <summary>What was pressed until now does not count any more.</summary>
    public void Drop() => (_left, _right) = (0, 0);
}

/// <summary>
/// When a key was last pressed, whichever window got it. Windows says when the last input came, and what moved the pointer
/// or a button was no key. Which key it was is not asked.
/// </summary>
public sealed class Typing
{
    private const long Lasts = 1000;
    private uint? _input;
    private (int, int) _pointer;
    private bool _wasDown;
    private long? _at;

    /// <param name="input">When the last input came, as Windows says it.</param>
    /// <param name="pointer">Where the pointer is.</param>
    /// <param name="isButton">A button of the mouse is down, or was pressed since the look before.</param>
    /// <param name="now">In milliseconds.</param>
    public void Look(uint input, (int, int) pointer, bool isButton, long now)
    {
        if (_input is { } before && input != before && pointer == _pointer && !isButton && !_wasDown) _at = now;
        (_input, _pointer, _wasDown) = (input, pointer, isButton);
    }

    /// <summary>Whether a key was pressed in the last second.</summary>
    public bool IsRecent(long now) => now - _at <= Lasts;
}

/// <summary>A prompt that can be seen, where it is, and which windows lie over a part of it.</summary>
/// <param name="Over">In any order. The windows of the program itself, and those of others that hide it, see <see cref="PromptRule.Covers"/>.</param>
/// <param name="IsCovered">Those of the program itself leave nothing of it to be seen.</param>
public readonly record struct SeenPrompt(nint Window, int Left, int Top, int Right, int Bottom, IReadOnlyList<nint> Over, bool IsCovered = false)
{
    public bool IsWhere(SeenPrompt other) => (Left, Top, Right, Bottom) == (other.Left, other.Top, other.Right, other.Bottom);
}
