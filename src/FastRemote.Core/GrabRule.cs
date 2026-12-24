namespace FastRemote.Core;

/// <summary>
/// When a connection takes the keyboard so often without the person that it is ended. Taking it back is not enough: from one
/// look to the next it sees what is typed.
/// <para>
/// Counted is a process, whichever of its windows it takes the keyboard with. One whose window is active while no window has
/// the focus has the keyboard as well, see <see cref="KeysGo"/>. It counts when it has the keyboard without a
/// right to it and was found without it before. One that is only seen to have it still, at however many looks, counts once:
/// nobody may have been able to take it from it yet, on a slow computer or while a connection that was asked to take it has
/// not answered.
/// </para>
/// <para>
/// It also counts when the program has taken the keyboard from it and it has it again, at once or at a later look. Every
/// move of the program is asked about, see <see cref="Move"/>, and a process that hangs cannot do this. Then at most one
/// count in <see cref="ApartOfAWindow"/> for a window in the main window, and one in <see cref="ApartOfAPrompt"/> for a
/// prompt nobody clicked, which the person may still be about to click. So it is ended after about 3 s and about 10 s. One
/// that a look finds without it in between counts each time, so with a look every 30 ms it can be ended in a third of a
/// second. What is normal is far below: a new window of Windows, or a control that asks when it connects or connects again,
/// counts once each, so two or three.
/// </para>
/// <para>
/// Not caught:
/// one that takes it no more often than <see cref="Most"/> times in <see cref="Span"/>;
/// one that takes it after a look and gives it back before the next, which no look sees;
/// of two connections that hand it to each other, one that never has it at a look: only the other is counted, and ended;
/// one that holds on while the program cannot move the keyboard at all, neither to its window nor away from every window,
/// as when Windows refuses to bring the program to the front;
/// one that gets keys without having the keyboard: those it has registered with Windows as hot keys, which then reach
/// nobody else, and those that a menu it has opened may get while the focus is elsewhere, which has not been tried;
/// the connection that the keyboard is meant for, when its own prompt takes it a moment after it was asked to take it: that
/// can be what it was asked, and what is typed is for that connection anyway.
/// And the connection in front, while the main window is active and no search or prompt is open, has the keyboard rightly
/// and is never counted.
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
        // It had the keyboard without a right to it when it was last looked at. And the program has taken it from it since the
        // last count, and has not given it back.
        public bool IsHolding, IsMoved;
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
    /// The program moves the keyboard away from this one. This is asked about every such move, whatever it is for. True when
    /// it is to be ended.
    /// </summary>
    /// <param name="from">The connection that has the keyboard.</param>
    /// <param name="move">Moves it. True when the call itself says that it took the keyboard from this connection.</param>
    /// <param name="holder">Which connection has the keyboard where it should not, or null.</param>
    /// <param name="now">In milliseconds.</param>
    /// <param name="apart"><see cref="ApartOfAWindow"/> or <see cref="ApartOfAPrompt"/>.</param>
    public bool Move(T from, Func<bool> move, Func<T?> holder, long now, int apart)
    {
        var isTaken = move();
        var isBack = ReferenceEquals(holder(), from);
        // A call that failed, and left the keyboard where it was, says nothing about who holds on.
        if (isTaken || !isBack) Moved(from);
        return isBack && Again(from, now, apart);
    }

    /// <summary>The program has taken the keyboard from this one.</summary>
    public void Moved(T from) => Of(from).IsMoved = true;

    /// <summary>
    /// This one has the keyboard, without a right to it. Counts when the program had taken it from it. True when it is to be
    /// ended.
    /// </summary>
    public bool Again(T who, long now, int apart)
    {
        var its = Of(who);
        return its.IsMoved && (!its.IsHolding || now - its.CountedAt >= apart) && Count(its, now);
    }

    /// <summary>It was asked to take the keyboard, or has it rightly: that it has it is no answer to an earlier move.</summary>
    public void Given(T who)
    {
        if (_all.TryGetValue(who, out var its)) its.IsMoved = false;
    }

    private Grabs Of(T who)
    {
        if (!_all.TryGetValue(who, out var its)) _all[who] = its = new();
        return its;
    }

    private bool Count(Grabs its, long now)
    {
        (its.IsHolding, its.IsMoved, its.CountedAt) = (true, false, now);
        while (its.Times.TryPeek(out var old) && now - old >= Span) its.Times.Dequeue();
        its.Times.Enqueue(now);
        Highest = Math.Max(Highest, its.Times.Count);
        return its.Times.Count > Most;
    }

    /// <summary>Who has the keyboard now, or null for no connection or one that has it rightly. Every other one has given it up.</summary>
    public void NowWith(T? who)
    {
        foreach (var (connection, its) in _all)
            if (!ReferenceEquals(connection, who)) its.IsHolding = false;
    }

    /// <summary>The person clicked its picture or its prompt, or chose its tab: what was before counts no more.</summary>
    public void Chosen(T who)
    {
        if (!_all.TryGetValue(who, out var its)) return;
        its.Times.Clear();
        its.IsMoved = false;
    }

    /// <summary>It has ended.</summary>
    public void Forget(T who) => _all.Remove(who);
}
