namespace FastRemote.Core;

/// <summary>What to do with the window that actually receives the next key.</summary>
public enum FocusAction { Ignore, KeepRequest, KeepPicture, KeepPrompt, RestorePrompt, TakePrompt, EscalatePrompt, TakePicture }

/// <summary>
/// The destination of keyboard input, on the UI thread. A request names a connection, a click only the picture
/// currently in front. A Windows prompt is a separate destination even when it belongs to that same connection.
/// </summary>
public sealed class KeyboardTarget<T> where T : class
{
    public KeyboardRule Rule { get; } = new();
    public PromptClicks Clicks { get; } = new();
    public HeldRequest<T> Held { get; } = new();

    public nint Window { get; private set; }
    public T? Connection { get; private set; }
    public bool WithPicture => Connection is not null || _inPicture;
    public nint Prompt { get; private set; }
    public int PromptOwner { get; private set; }
    public nint PromptFocus { get; private set; }
    public int Attempts { get; private set; }

    private T? _back;
    private bool _inPicture, _failed, _elsewhere;

    public void Hold()
    {
        Rule.Hold();
        Here(Window);
    }

    public void Here(nint window)
    {
        (Window, Connection, _inPicture, _back) = (window, null, false, null);
        Held.Drop();
    }

    // A closed local window changes the fallback, not the connection that should get the keyboard.
    public void Fallback(nint shell) => Window = shell;

    public void There(T connection)
    {
        (Connection, _back, _inPicture) = (connection, null, false);
        (Attempts, _failed, _elsewhere) = (0, false, false);
    }

    public void Forget(T connection)
    {
        if (Connection == connection) Connection = null;
        if (_back == connection) _back = null;
        Held.Forget(connection);
        _inPicture = false;
    }

    public bool Failed(T connection)
    {
        if (connection != Connection) return false;
        _failed = true;
        return true;
    }

    public bool TakeFailure()
    {
        var failed = _failed;
        _failed = false;
        return failed;
    }

    public void PressedElsewhere() => _elsewhere = true;

    public bool TryAgain(bool isOpen, bool isMainInFront, bool isSearching, bool hasPrompt)
    {
        if (!KeyboardRule.MayAskAgain(Attempts, Connection is not null, isOpen, isMainInFront, isSearching, hasPrompt, Rule.IsHeld, _elsewhere)) return false;
        Attempts++;
        return true;
    }

    public void SawPrompt(nint prompt, int owner) => (Prompt, PromptOwner) = (prompt, owner);

    public void PromptClicked(nint prompt, int owner, bool searching, bool isRdp)
    {
        SawPrompt(prompt, owner);
        Rule.PromptClicked(searching, !isRdp || WithPicture || _back is not null);
        (Connection, _back, PromptFocus) = (null, Connection ?? _back, 0);
    }

    // Keep the return here while Windows reopens the frame. A new destination or a closed tab can cancel it.
    public void PromptClosed()
    {
        Clicks.Closed(Prompt);
        (Prompt, PromptOwner, PromptFocus) = (0, 0, 0);
    }

    public void CancelReturn() => _back = null;

    public void AfterAnswer(bool others)
    {
        if (KeyboardRule.AfterAnswer(others, Rule.IsHeld, _back is not null || Connection is not null) == KeyboardGoes.ToConnection)
            Connection ??= _back;
        else if (others) Connection = null;
        _back = null;
    }

    public KeyboardGoes BackTo(bool searching) => KeyboardRule.BackTo(searching, Connection is not null);

    // A frame can be active for a moment with no focus. That alone does not end an answer.
    public void SawFocus(nint root, nint focus, bool isPrompt, nint answered, long now)
    {
        Clicks.Focus(focus != 0 || isPrompt ? root : 0, now, isPrompt && answered != 0 && root != answered);
        if (answered != 0 && root == answered && focus != 0) PromptFocus = focus;
    }

    /// <summary>Compare the actual holder with the destination after processing this look's clicks and changes of focus.</summary>
    public FocusAction Compare(T? holder, bool mayKeepPicture, nint prompt = 0, nint answered = 0, bool refused = false)
    {
        if (prompt != 0)
        {
            if (answered != 0 && prompt != answered && Clicks.Answering == answered) return FocusAction.RestorePrompt;
            return PromptRule.Next(Clicks.Answering == prompt, refused) switch
            {
                PromptStep.Leave => FocusAction.KeepPrompt,
                PromptStep.TakeBack => FocusAction.TakePrompt,
                _ => FocusAction.EscalatePrompt,
            };
        }
        if (holder is null) return FocusAction.Ignore;
        if (holder == Connection) return FocusAction.KeepRequest;
        if (!mayKeepPicture) return FocusAction.TakePicture;
        (Connection, _back, _inPicture) = (null, null, true);
        return FocusAction.KeepPicture;
    }
}
