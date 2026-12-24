namespace FastRemote.Core;

/// <summary>
/// When a connection takes the keyboard so often without the person that it is ended. Taking it back is not enough: from one
/// look to the next it sees what is typed.
/// <para>
/// Counted is that it takes the keyboard again: after it was found without it. One that keeps hold counts once, at however
/// many looks that is seen, so neither a slow computer nor a prompt that resists and can still be clicked adds up.
/// </para>
/// <para>
/// The keyboard is looked at every 30 ms while something happens, and one count needs a look, so a process that grabs again
/// at once is ended after 11 looks, in about a third of a second (at 250 ms, in under 3 s). What is normal is far below: a
/// new window of Windows, or a control that asks when it connects or connects again, counts once each, so two or three.
/// </para>
/// </summary>
public sealed class GrabRule<T> where T : class
{
    /// <summary>So often within <see cref="Span"/> is put up with. The next time ends the connection.</summary>
    public const int Most = 10;

    /// <summary>In milliseconds.</summary>
    public const int Span = 30_000;

    private sealed class Grabs
    {
        public readonly Queue<long> Times = [];
        public bool IsHolding;
    }

    private readonly Dictionary<T, Grabs> _all = [];

    /// <summary>The highest count that any connection has reached. For the self-test.</summary>
    public int Highest { get; private set; }

    /// <summary>One that should not have the keyboard has it at this look. True when it is to be ended.</summary>
    /// <param name="who">The connection.</param>
    /// <param name="now">In milliseconds.</param>
    public bool Took(T who, long now)
    {
        if (!_all.TryGetValue(who, out var its)) _all[who] = its = new();
        if (its.IsHolding) return false;
        its.IsHolding = true;
        while (its.Times.TryPeek(out var old) && now - old >= Span) its.Times.Dequeue();
        its.Times.Enqueue(now);
        Highest = Math.Max(Highest, its.Times.Count);
        return its.Times.Count > Most;
    }

    /// <summary>Who has the keyboard now, or null for no connection. Every other one has given it up.</summary>
    public void NowWith(T? who)
    {
        foreach (var (connection, its) in _all)
            if (!ReferenceEquals(connection, who)) its.IsHolding = false;
    }

    /// <summary>The person clicked its picture or its prompt, or chose its tab: what was before counts no more.</summary>
    public void Chosen(T who)
    {
        if (_all.TryGetValue(who, out var its)) its.Times.Clear();
    }

    /// <summary>It has ended.</summary>
    public void Forget(T who) => _all.Remove(who);
}
