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
    public bool MayOpen(bool isSearchOpen, bool isAnswering) => !IsHeld && !isSearchOpen && !isAnswering;

    /// <summary>The search has been opened: what was seen in front before counts no more.</summary>
    public void SearchOpened() => _other = 0;

    /// <summary>
    /// Whether a press on a window is a press on the picture of the connection in front, and not merely one somewhere in the
    /// main window. A place that is closed to input is not named as the window under the pointer: the main window is.
    /// </summary>
    public static bool IsOnPicture(nint under, nint main, bool isPlaceOrInside, bool isInPlacesArea, bool isPlaceOpen) =>
        isPlaceOrInside || !isPlaceOpen && isInPlacesArea && under == main;

    /// <summary>Where the keyboard goes after a prompt is gone. With another one open, not to a connection.</summary>
    public static KeyboardGoes AfterAnswer(bool hasOtherPrompt, bool isHeld, bool hadConnection) =>
        hasOtherPrompt || isHeld || !hadConnection ? KeyboardGoes.ToWindow : KeyboardGoes.ToConnection;

    /// <summary>Where the keyboard goes when it is taken back.</summary>
    public static KeyboardGoes BackTo(bool isSearchOpen, bool hasConnection) =>
        isSearchOpen ? KeyboardGoes.ToSearch : hasConnection ? KeyboardGoes.ToConnection : KeyboardGoes.ToWindow;

    /// <summary>Whether a connection may be given the keyboard now.</summary>
    public bool MayGive(bool isSearchOpen, bool hasPrompt) => !IsHeld && !isSearchOpen && !hasPrompt;
}

public enum KeyboardGoes { ToSearch, ToConnection, ToWindow }

/// <summary>The order in which the keyboard moves from one window of a connection to another.</summary>
public static class HandOver
{
    public const int Tries = 3;

    /// <summary>
    /// First the windows that must not have the keyboard are closed to input, which does not take it from them. Then it is
    /// taken back, and read back, because a connection can have taken it just before. Only then is the one window that may
    /// have it opened. False when a connection kept the keyboard: then nothing is opened.
    /// </summary>
    public static bool Do(Action closeOthers, Action<int> takeBack, Func<bool> isStillWithOne, Action openTheOne)
    {
        closeOthers();
        takeBack(1);
        for (var tries = 1; isStillWithOne(); tries++)
        {
            if (tries == Tries) return false;
            takeBack(tries + 1);
        }
        openTheOne();
        return true;
    }
}
