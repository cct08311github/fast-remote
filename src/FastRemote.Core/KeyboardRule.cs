namespace FastRemote.Core;

/// <summary>Which kind of window is in front of everything.</summary>
public enum InFront { Nothing, Search, Own, Connection, Other }

/// <summary>
/// When the search closes without being told to, and whether a connection may be given the keyboard by itself. What a
/// person types into the search must never go on to a computer because the search went away. So in doubt it stays.
/// </summary>
public sealed class KeyboardRule
{
    /// <summary>So long after a prompt is gone, an activation of the main window can still come from it.</summary>
    public const int AfterPrompt = 1000;

    private nint _other;
    private bool _isPromptOpen, _wasWithAConnection = true;
    private long? _promptWentAt;

    /// <summary>
    /// The search, or something else that was typed into, went away without the person going back to a connection. Until
    /// they do, no connection gets the keyboard by itself.
    /// </summary>
    public bool IsHeld { get; private set; }

    /// <summary>
    /// One look while the search is open. True when it must close: the person clicked somewhere else in this program, or
    /// another program is in front, the same window at two looks, and no prompt is open. Windows names no window, or the
    /// wrong one, while the front changes. Either way no connection gets the keyboard by itself afterwards; a press on a
    /// picture or a chosen tab releases it.
    /// </summary>
    public bool LookAtSearch(nint front, InFront kind, bool isClickedElsewhere, bool hasPrompt)
    {
        var isOther = kind == InFront.Other && front != 0 && !hasPrompt;
        var isStable = isOther && front == _other;
        _other = isOther ? front : 0;
        if (!isClickedElsewhere && !isStable) return false;
        IsHeld = true;
        _other = 0;
        return true;
    }

    /// <summary>
    /// A prompt was clicked, and the search closes if it is open. After the prompt the keyboard goes back to a connection
    /// only when it was there before.
    /// </summary>
    public void PromptClicked(bool wasSearching, bool wasTheirs)
    {
        if (wasSearching || !wasTheirs) IsHeld = true;
    }

    /// <summary>The person chose a tab or a host, pressed on a picture, or closed the search with Escape.</summary>
    public void Release() => IsHeld = false;

    /// <summary>Another tab came to the front without the person choosing it. It stays until <see cref="Release"/>.</summary>
    public void Hold() => IsHeld = true;

    /// <summary>The search was closed, for whatever reason. With a prompt open the person has not gone back to a connection.</summary>
    public void SearchClosed(bool hasPrompt)
    {
        if (hasPrompt) IsHeld = true;
    }

    /// <summary>
    /// Whether prompts are open now. When the first one comes, it is remembered whether a connection had the keyboard.
    /// </summary>
    public void Prompts(bool any, bool isWithAConnection, long now)
    {
        if (any && !_isPromptOpen) _wasWithAConnection = isWithAConnection;
        if (!any && _isPromptOpen) _promptWentAt = now;
        _isPromptOpen = any;
    }

    /// <summary>
    /// Whether an activation of the main window may give the keyboard to the connection in front. Taking the keyboard back
    /// from a prompt activates the window, and so does a prompt that goes away: then only a connection that had it before.
    /// </summary>
    public bool MayTakeOnActivation(long now) => !IsHeld && (_wasWithAConnection || !_isPromptOpen && !(now - _promptWentAt < AfterPrompt));

    /// <summary>Whether the window of a connection may be open to input. Not from the click on a prompt until its answer.</summary>
    public bool MayOpen(bool isSearchOpen, bool isAnswering, bool isAsking = false) => !IsHeld && !isSearchOpen && !isAnswering && !isAsking;

    /// <summary>The search has been opened: what was seen in front before counts no more.</summary>
    public void SearchOpened() => _other = 0;

    /// <summary>
    /// Whether the pointer on a window is on the picture of the connection in front, and not merely somewhere in the main
    /// window. A place that is closed to input is not named as the window under the pointer: the window around it is, which
    /// can be one between it and the main window, or the main window.
    /// </summary>
    public static bool IsOnPicture(bool isPlaceOrInside, bool isAround, bool isInPlacesArea, bool isPlaceOpen) =>
        isPlaceOrInside || !isPlaceOpen && isInPlacesArea && isAround;

    /// <summary>
    /// Whether a press asks for the connection whose picture it looks to be on. The pointer is read at the look and not at
    /// the press, so it has to have been there at the look before as well, and the main window has to be in front: a press
    /// in the search or in another program leaves those there. In doubt it does not.
    /// </summary>
    public static bool IsPressForPicture(bool isOnPicture, bool wasOnPicture, bool isMainInFront) => isOnPicture && wasOnPicture && isMainInFront;

    /// <summary>How often a connection that did not get the keyboard is asked again to take it.</summary>
    public const int FocusTries = 3;

    /// <summary>
    /// Whether to ask a connection again that says it did not get the keyboard. It never tries by itself, and it is only
    /// asked while everything still says that the keyboard is for it.
    /// </summary>
    public static bool MayAskAgain(int asked, bool isStillWanted, bool isOpen, bool isMainInFront, bool isSearchOpen, bool hasPrompt, bool isHeld, bool isClickedElsewhere) =>
        asked < FocusTries && isStillWanted && isOpen && isMainInFront && !isSearchOpen && !hasPrompt && !isHeld && !isClickedElsewhere;

    /// <summary>Where the keyboard goes after a prompt is gone. With another one open, not to a connection.</summary>
    public static KeyboardGoes AfterAnswer(bool hasOtherPrompt, bool isHeld, bool hadConnection) =>
        hasOtherPrompt || isHeld || !hadConnection ? KeyboardGoes.ToWindow : KeyboardGoes.ToConnection;

    /// <summary>Where the keyboard goes when it is taken back.</summary>
    public static KeyboardGoes BackTo(bool isSearchOpen, bool hasConnection) =>
        isSearchOpen ? KeyboardGoes.ToSearch : hasConnection ? KeyboardGoes.ToConnection : KeyboardGoes.ToWindow;

    /// <summary>
    /// Whether a press that a terminal saw ends the hold. Not with the search open, where the looks see to it, not while
    /// something is asked, and not for a tab that did not come to the front with its window.
    /// </summary>
    public static bool IsPressBack(bool isSearchOpen, bool isAsking, bool isInFront) => !isSearchOpen && !isAsking && isInFront;

    /// <summary>Whether a connection may be given the keyboard now.</summary>
    /// <param name="isSearchOpen">The search is open.</param>
    /// <param name="hasPrompt">A prompt of Windows waits.</param>
    /// <param name="isAsking">A window of the program asks something, or a card for a password has the typing.</param>
    public bool MayGive(bool isSearchOpen, bool hasPrompt, bool isAsking = false) => !IsHeld && !isSearchOpen && !hasPrompt && !isAsking;
}

/// <summary>Who gets the keys, from what Windows says about the thread in front.</summary>
public static class KeysGo
{
    /// <summary>
    /// The window that gets what is typed, or 0. Without a focus that is the active window, which gets the keys as system
    /// keys (WM_SYSKEYDOWN). When Windows names neither, nothing is known of that thread, and it is the window in front.
    /// </summary>
    public static nint To(nint focus, nint active, nint front) => focus != 0 ? focus : active != 0 ? active : front;

    /// <summary>
    /// The program called SetFocus for a window of its own, and the connection still has the keyboard. Whether that means
    /// that it was taken from it, and that it has taken it again.
    /// </summary>
    /// <param name="wasWithIt">The call names a window of the connection as the one that had the focus.</param>
    /// <param name="wasWithNone">
    /// The call names none: it failed, or no window had the focus, or the connection made itself active again during it.
    /// </param>
    /// <param name="error">What the call says went wrong, 0 for nothing.</param>
    /// <param name="couldMove">Both have the same input, and the window can take the keyboard: not disabled, hidden or minimized.</param>
    public static bool IsTakenAgain(bool wasWithIt, bool wasWithNone, int error, bool couldMove) =>
        wasWithIt || wasWithNone && error == 0 && couldMove;
}

public enum KeyboardGoes { ToSearch, ToConnection, ToWindow }

/// <summary>How a move of the keyboard ended.</summary>
public enum Moved { Opened, Kept, Overtaken }

/// <summary>
/// Runs the moves of the keyboard one after another, never one inside another. A move can be asked for while one is running,
/// by a message that Windows hands over during a call: then it is only remembered, a newer one in the place of an older one.
/// The running one ends at its next check, and the newest then runs from the start, so that nothing of an older one comes
/// after it. All on one thread.
/// </summary>
public sealed class Moves
{
    private Action<Func<bool>>? _next;
    private readonly Queue<Action> _after = new();
    private bool _isRunning;

    /// <summary>
    /// Runs this move, which is told whether a newer one waits. False when a move is running: then this one is carried out
    /// after it, and not yet when this returns.
    /// </summary>
    /// <param name="move">The move.</param>
    /// <param name="lastFailed">
    /// Called when the last move that was made failed, or the ones after it were given up: nobody has seen to the keyboard
    /// then. It comes before what waits for the moves.
    /// </param>
    public bool Run(Action<Func<bool>> move, Action? lastFailed = null)
    {
        _next = move;
        if (_isRunning) return false;
        _isRunning = true;
        // A move that fails takes neither the newer one nor what waits with it. Its error goes on when those are done.
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failed = null;
        var inARow = 0;
        try
        {
            while (_next is { } now)
            {
                _next = null;
                try
                {
                    now(() => _next is not null);
                    inARow = 0;
                }
                catch (Exception problem) when (problem is not OutOfMemoryException)
                {
                    failed ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(problem);
                    // Moves that keep failing and keep asking for another would go on for ever.
                    if (++inARow == HandOver.Tries) _next = null;
                }
            }
        }
        finally { _isRunning = false; }
        if (inARow > 0) lastFailed?.Invoke();
        while (!_isRunning && _after.TryDequeue(out var then)) then();
        failed?.Throw();
        return true;
    }

    /// <summary>Does this now, or, while moves are running, when the last of them is done.</summary>
    public void Then(Action action)
    {
        if (_isRunning) _after.Enqueue(action);
        else action();
    }
}

/// <summary>
/// The regular look at the keyboard also has to see to the prompts of Windows. A move of the keyboard that fails inside a
/// look is noted, once for each look, and the look goes on. The person is told of the first one only, because a move that
/// keeps failing would otherwise be silent. Elsewhere the error goes on to the caller. All on one thread.
/// </summary>
/// <param name="note">Takes the first failure of a look.</param>
/// <param name="tell">Takes the first failure of all looks.</param>
public sealed class LookGuard(Action<Exception> note, Action<Exception> tell)
{
    private int _depth;
    private bool _isNoted, _isTold;

    public void During(Action look)
    {
        if (_depth++ == 0) _isNoted = false;
        try { look(); }
        finally { _depth--; }
    }

    public void Move(Action move)
    {
        try { move(); }
        catch (Exception problem) when (_depth > 0 && problem is not OutOfMemoryException)
        {
            if (!_isNoted) note(problem);
            _isNoted = true;
            if (_isTold) return;
            _isTold = true;
            tell(problem);
        }
    }
}

/// <summary>
/// A request for the keyboard can wait for the moves that run. While the keyboard is stuck, after a move that failed or
/// did not get it back, none is sent: the newest is kept for when a move has succeeded. All on one thread.
/// </summary>
public sealed class HeldRequest<T> where T : class
{
    private T? _held;

    /// <summary>Keeps this one, which could not even be asked for now.</summary>
    public void Keep(T to) => _held = to;

    public void Send(T to, bool isWanted, bool isStuck, Action<T> send)
    {
        if (!isWanted) return;
        if (isStuck) _held = to;
        else send(to);
    }

    /// <summary>The one that was kept, once, if it is still the one that should have the keyboard.</summary>
    public T? Take(Func<T, bool> isStillWanted)
    {
        var held = _held;
        _held = null;
        return held is not null && isStillWanted(held) ? held : null;
    }

    /// <summary>The keyboard was given to a window of this program: nothing waits for it any more.</summary>
    public void Drop() => _held = null;

    public void Forget(T to)
    {
        if (_held == to) _held = null;
    }
}

/// <summary>The order in which the keyboard moves from one window of a connection to another.</summary>
public static class HandOver
{
    public const int Tries = 3;

    /// <summary>
    /// First the windows that must not have the keyboard are closed to input, which does not take it from them. Then it is
    /// taken back, and read back, because a connection can have taken it just before. Only then is the one window that may
    /// have it opened. When a connection kept the keyboard, nothing is opened. A move that a newer one has overtaken ends at
    /// once.
    /// </summary>
    public static Moved Do(Func<bool> isOvertaken, Action closeOthers, Action<int> takeBack, Func<bool> isStillWithOne, Action openTheOne)
    {
        closeOthers();
        if (isOvertaken()) return Moved.Overtaken;
        takeBack(1);
        for (var tries = 1; !isOvertaken() && isStillWithOne(); tries++)
        {
            if (tries == Tries) return Moved.Kept;
            takeBack(tries + 1);
        }
        if (isOvertaken()) return Moved.Overtaken;
        openTheOne();
        return isOvertaken() ? Moved.Overtaken : Moved.Opened;
    }
}
