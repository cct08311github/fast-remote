namespace FastRemote.Core;

/// <summary>Whether a removed password may still be in an old file, and whether it is worth another try by itself.</summary>
public sealed class Leftover
{
    // A file that stays held is left to the next save and the next start.
    public const int Tries = 10;
    private int _tries;

    public bool IsLeft { get; private set; }

    /// <summary>Whether the timer should run.</summary>
    public bool MayRetry => IsLeft && _tries < Tries;

    public void Saved(bool isClean) => (IsLeft, _tries) = (!isClean, 0);

    public void Tried(Cleaning result)
    {
        _tries++;
        // Nothing is learnt from a try that did not look.
        if (result != Cleaning.NotLooked) IsLeft = result == Cleaning.Left;
    }
}
