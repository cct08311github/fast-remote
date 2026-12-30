namespace FastRemote.Core;

/// <summary>
/// When a tab may open a question in a window of its own. Such a window takes the keyboard, so it must not come up while the
/// person types somewhere else.
/// </summary>
public static class QuestionRule
{
    /// <summary>Keys and clicks that were meant for something else arrive in the first moment, so no yes counts then.</summary>
    public const int SettleMilliseconds = 600;

    /// <param name="isInFront">The tab is the one that the person looks at.</param>
    /// <param name="isActive">
    /// The main window is the active one. A question that opens while the person works in another program waits behind it,
    /// and its first moment, in which no yes counts, would be over before they see it.
    /// </param>
    /// <param name="isSearchOpen">The person is typing in the search.</param>
    /// <param name="isOtherWindowOpen">Another window of the program is open, also the question of another tab.</param>
    /// <param name="isPromptWaiting">Windows is asking something for a connection.</param>
    public static bool MayAsk(bool isInFront, bool isActive, bool isSearchOpen, bool isOtherWindowOpen, bool isPromptWaiting) =>
        isInFront && isActive && !isSearchOpen && !isOtherWindowOpen && !isPromptWaiting;

    public static bool IsTooSoon(long millisecondsSinceOpened) => millisecondsSinceOpened < SettleMilliseconds;
}

public enum CloseStep { Close, Ask, Stay }

/// <summary>What a request to close the main window does.</summary>
public static class CloseRule
{
    /// <param name="isEnding">The person said yes, and what was under way is being stopped and tidied up.</param>
    /// <param name="isEnded">That is over.</param>
    /// <param name="isShutdown">Windows is shutting down, which waits for nobody.</param>
    /// <param name="isAnythingOpen">Closing would cut something off.</param>
    /// <param name="isAsking">The question about that is open already.</param>
    public static CloseStep On(bool isEnding, bool isEnded, bool isShutdown, bool isAnythingOpen, bool isAsking) =>
        isShutdown || isEnded ? CloseStep.Close
        : isEnding || isAsking ? CloseStep.Stay
        : isAnythingOpen ? CloseStep.Ask : CloseStep.Close;
}

/// <summary>Which open tab may stand for what was asked for.</summary>
public static class TabRule
{
    /// <summary>
    /// Whether a tab is signed in the way that was asked for: with the saved account, or with the same typed user name.
    /// Another user can have other rights, so an unknown name is never the same.
    /// </summary>
    public static bool IsSameSignIn(bool hasAnother, string? hasUser, bool wantsAnother, string? wantsUser) =>
        hasAnother == wantsAnother && (!wantsAnother || wantsUser is not null && string.Equals(hasUser, wantsUser, StringComparison.Ordinal));
}

/// <summary>Where an SSH tab actually signed in. A changed default cannot rename that session.</summary>
public sealed record SshDestination(string Address, int Port, string User, string Keys, Guid? AccountId)
{
    public bool Matches(Host requested, Guid? account, string? user) =>
        requested.Protocol == Protocol.Ssh && requested.Address == Address && requested.RealPort == Port &&
        account == AccountId && !string.IsNullOrEmpty(user) && User == user;
}
