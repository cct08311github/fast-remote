namespace FastRemote.Core;

/// <summary>
/// When a connection takes the keyboard so often without the person that it is ended. Taking it back is not enough: from one
/// look to the next it sees what is typed.
/// <para>
/// Counted is that it takes the keyboard again: after it was found without it. One that is only seen to have it still, at
/// however many looks, counts once: nobody may have been able to take it from it yet, on a slow computer or while a
/// connection that was asked to take it has not answered.
/// </para>
/// <para>
/// One that will not give it up counts again: the program has moved the keyboard itself, the call did that, and it is with
/// that process once more. A process that hangs cannot do this. Then at most one count in <see cref="ApartOfAWindow"/> for
/// a window in the main window, and one in <see cref="ApartOfAPrompt"/> for a prompt nobody clicked, which the person may
/// still be about to click. So it is ended after about 3 s and about 10 s. One that lets go and grabs again counts each
/// time, so with a look every 30 ms it can be ended in a third of a second. What is normal is far below: a new window of
/// Windows, or a control that asks when it connects or connects again, counts once each, so two or three.
/// </para>
/// <para>
/// Not caught: one that takes it no more often than <see cref="Most"/> times in <see cref="Span"/>, or one that holds on
/// while the program cannot move the keyboard at all. And the connection in front, while the main window is active and no
/// search or prompt is open, has the keyboard rightly and is never counted.
/// </para>
/// </summary>
public sealed class GrabRule<T> where T : class
{
    /// <summary>So often within <see cref="Span"/> is put up with. The next time ends the connection.</summary>
    public const int Most = 10;

    /// <summary>In milliseconds.</summary>
    public const int Span = 30_000;

    /// <summary>The least time between two counts of one that will not give the keyboard up, in milliseconds.</summary>
    public const int ApartOfAWindow = 250, ApartOfAPrompt = 1000;

    private sealed class Grabs
    {
        public readonly Queue<long> Times = [];
        public bool IsHolding;
        public long CountedAt;
    }

    private readonly Dictionary<T, Grabs> _all = [];

    /// <summary>The highest count that any connection has reached. For the self-test.</summary>
    public int Highest { get; private set; }

    /// <summary>One that should not have the keyboard has it at this look. True when it is to be ended.</summary>
    /// <param name="who">The connection.</param>
    /// <param name="now">In milliseconds.</param>
    public bool Took(T who, long now)
    {
        var its = Of(who);
        return !its.IsHolding && Count(its, now);
    }

    /// <summary>
    /// The program has just moved the keyboard away, and it is with this one again. True when it is to be ended.
    /// </summary>
    /// <param name="who">The connection.</param>
    /// <param name="now">In milliseconds.</param>
    /// <param name="apart"><see cref="ApartOfAWindow"/> or <see cref="ApartOfAPrompt"/>.</param>
    public bool Kept(T who, long now, int apart)
    {
        var its = Of(who);
        return (!its.IsHolding || now - its.CountedAt >= apart) && Count(its, now);
    }

    private Grabs Of(T who)
    {
        if (!_all.TryGetValue(who, out var its)) _all[who] = its = new();
        return its;
    }

    private bool Count(Grabs its, long now)
    {
        (its.IsHolding, its.CountedAt) = (true, now);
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
