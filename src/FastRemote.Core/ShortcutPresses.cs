namespace FastRemote.Core;

/// <summary>
/// A connection process says that a shortcut was pressed in its remote screen. One that a server has taken over could say
/// so at any moment and turn the typing to another connection. So the main window looks at the keyboard itself: Ctrl and
/// the key must be down now, or have been a moment ago, and one press does one thing.
/// </summary>
public sealed class ShortcutPresses
{
    /// <summary>For how long a press that a look has seen counts, in milliseconds. A report takes a moment.</summary>
    public const int Remembered = 300;

    private readonly Dictionary<int, (bool Shift, long At)> _seen = [];
    private readonly HashSet<int> _used = [];

    /// <summary>A press has been acted on, and the key has not been seen up since. Then the looks come often.</summary>
    public bool IsWaitingForRelease => _used.Count > 0;

    /// <summary>What the keyboard says about one key, at each look.</summary>
    public void Look(int key, bool isDown, bool control, bool shift, long now)
    {
        if (!isDown) _used.Remove(key);
        else if (control && !_used.Contains(key)) _seen[key] = (shift, now);
    }

    /// <summary>The press that is under way has been acted on, also when the main window itself got the key.</summary>
    public void Used(int key)
    {
        _used.Add(key);
        _seen.Remove(key);
    }

    /// <summary>Whether a report is true, with the keyboard as it is now. It is true once for each press.</summary>
    public bool Take(int key, bool shift, bool isDown, bool control, bool isShiftDown, long now)
    {
        Look(key, isDown, control, isShiftDown, now);
        if (!_seen.TryGetValue(key, out var seen) || seen.Shift != shift || now - seen.At > Remembered) return false;
        Used(key);
        return true;
    }
}
