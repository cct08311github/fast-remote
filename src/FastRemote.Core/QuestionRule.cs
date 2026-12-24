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
    /// <param name="isSearchOpen">The person is typing in the search.</param>
    /// <param name="isOtherWindowOpen">Another window of the program is open, also the question of another tab.</param>
    /// <param name="isPromptWaiting">Windows is asking something for a connection.</param>
    public static bool MayAsk(bool isInFront, bool isSearchOpen, bool isOtherWindowOpen, bool isPromptWaiting) =>
        isInFront && !isSearchOpen && !isOtherWindowOpen && !isPromptWaiting;

    public static bool IsTooSoon(long millisecondsSinceOpened) => millisecondsSinceOpened < SettleMilliseconds;
}
