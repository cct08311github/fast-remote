namespace FastRemote.Core;

/// <summary>
/// How much a connection process may send. A server that has taken it over could bury the main window in messages.
/// A healthy one sends a few a second: the most seen in the checks was 38, in a run that moved the keyboard 200 times.
/// </summary>
public sealed class ReportLimit
{
    public const int MostPerSecond = 200, MostWaiting = 200;

    private long _second;
    private int _count, _waiting;

    /// <summary>For each line, on the thread that reads. False when there are too many.</summary>
    public bool Came(long now)
    {
        if (now - _second >= 1000) (_second, _count) = (now, 0);
        return ++_count <= MostPerSecond;
    }

    /// <summary>Before a message is handed to the thread of the main window. False when too many wait for it.</summary>
    public bool MayWait() => Interlocked.Increment(ref _waiting) <= MostWaiting;

    /// <summary>The thread of the main window has taken one.</summary>
    public void Taken() => Interlocked.Decrement(ref _waiting);

    /// <summary>The kinds that a connection process sends. Anything else is not from this program.</summary>
    public static bool IsKnown(string? kind) => kind is
        "ready" or "asked" or "connecting" or "connected" or "signed in" or "disconnected" or "resized" or "dialog shown"
        or "dialog closed" or "sign-in error" or "fatal" or "problem" or "focus" or "shortcut" or "pong" or "ctrl-alt-del failed"
        or "certificate differs"
        // Only when the program tests itself.
        or "listening" or "prompt shown" or "prompt answered" or "prompt closed" or "prompt keys" or "ime window" or "fronted" or "bar window";
}
