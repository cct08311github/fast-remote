namespace FastRemote.Core;

/// <summary>The size of a remote desktop in pixels, and the scaling of its text in percent.</summary>
public readonly record struct DesktopSize(int Width, int Height, int Scale)
{
    /// <summary>The most pixels that a server takes in either direction.</summary>
    public const int Largest = 8192;

    /// <summary>What a server takes: 200 to 8192 pixels with an even width, and 100 to 500 percent.</summary>
    public static DesktopSize Fit(int width, int height, int scale = 100) =>
        new(Math.Clamp(width, 200, Largest) & ~1, Math.Clamp(height, 200, Largest), Math.Clamp(scale, 100, 500));

    /// <summary>The second number that goes with the scaling. Windows knows only three.</summary>
    public int DeviceScale => Scale >= 180 ? 180 : Scale >= 140 ? 140 : 100;
}

/// <summary>Says when to ask the server for a new size, so that the remote desktop gets the size of its window.</summary>
public sealed class Resizes
{
    /// <summary>How often one size is asked for when nothing comes back.</summary>
    public const int Tries = 5;

    private DesktopSize _has, _asked;
    private int _tries;
    private bool _answered;
    // Sizes asked for before the present one, for which no report has come yet.
    private readonly HashSet<(int, int)> _open = [];

    public void Connecting(DesktopSize size)
    {
        (_has, _asked) = (size, default);
        _open.Clear();
    }

    /// <summary>The server says how large the remote desktop is now.</summary>
    public void Changed(int width, int height)
    {
        // No answer to the present request: the size that it had already, which can be a late report from the start,
        // and a size that was asked for before.
        var earlier = _open.Remove((width, height)) && (width, height) != (_asked.Width, _asked.Height);
        if (!earlier && (width, height) != (_has.Width, _has.Height)) _answered = true;
        _has = new(width, height, _asked == default ? _has.Scale : _asked.Scale);
    }

    /// <summary>
    /// The request was not refused. A change of the scaling alone may bring no report, so it counts as done.
    /// </summary>
    public void Accepted()
    {
        if ((_asked.Width, _asked.Height) == (_has.Width, _has.Height)) _has = _asked;
    }

    /// <summary>
    /// The size to ask for now, or null. A size that the server answered with another one is not asked for again, because
    /// the server rounds or limits it.
    /// </summary>
    public DesktopSize? Next(DesktopSize window)
    {
        if (window == _has) return null;
        if (window != _asked)
        {
            if (_asked != default && !_answered) _open.Add((_asked.Width, _asked.Height));
            (_asked, _tries, _answered) = (window, 0, false);
        }
        if (_answered || _tries == Tries) return null;
        _tries++;
        return window;
    }
}
