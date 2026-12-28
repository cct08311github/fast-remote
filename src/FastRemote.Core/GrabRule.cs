namespace FastRemote.Core;

/// <summary>
/// When a connection takes the keyboard so often without the person that it is ended. Taking it back is not enough: from one
/// look to the next it sees what is typed.
/// <para>
/// Counted is a process, whichever of its windows it takes the keyboard with. One whose window is active while no window has
/// the focus has the keyboard as well, see <see cref="KeysGo"/>. It counts when it has the keyboard without a
/// right to it and was found without it before. One that is only seen to have it still counts once in
/// <see cref="ApartOfAPrompt"/>, whatever came of taking it back: also one that the program cannot take it from must not
/// have it for good. That is time in which the program looked. From one look to the next at most <see cref="MostOfALook"/>
/// of it counts, so a computer that stood still, or was asleep, ends nobody. So with looks more than about 270 ms apart
/// holding on ends nobody either: the program looks often while one holds on. Not answering is no excuse: a process could
/// just do that. A prompt that the person is reading is an excuse, as long as nobody types: where Windows does not let the
/// program take the keyboard from it, a question that is left open would else end its connection. What is typed then is
/// what it could take, so that time counts.
/// </para>
/// <para>
/// It also counts when the program has taken the keyboard from it and it has it again, at once or at a later look. Every
/// move of the program is asked about, see <see cref="Move"/>, and a process that hangs cannot do this. Then at most one
/// count in <see cref="ApartOfAWindow"/>, which ends it after about 3 s. Only for a prompt that is plainly visible it is one
/// in <see cref="ApartOfAPrompt"/>, so about 10 s: the person may still be about to click that one. One that they cannot
/// plainly see they will not click, see <see cref="Apart"/>. It is not ended at the first time: a prompt that is just being
/// made or still fades in, a hidden window that Windows makes for itself, a tooltip and the window of an input method cannot
/// be plainly seen either, and may take the keyboard a few times. One that a look finds without it in between counts each
/// time, so with a look every 30 ms it can be ended in a third of a second. What is normal is far below: a new window of
/// Windows, or a control that asks when it connects or connects again, counts once each, so two or three.
/// </para>
/// <para>
/// While the person types in a place of the program itself, like the search or the management of the accounts, a password can
/// be what is typed, and none of that is put up with: the second time that taking it back is undone ends it, see
/// <see cref="Undone"/>. Taking the keyboard is no such time, only having it again right after it was taken away. A prompt
/// that comes up for a good reason just then takes it once, loses it and stands there without it. While it is being made it
/// can take it more than once, with its window and then with its button, so what follows within
/// <see cref="ApartOfAWindow"/> is the same time. Two prompts of one connection can both do that, but the second only comes
/// after the first was answered with a click, and that starts everything again, see <see cref="Chosen"/>.
/// </para>
/// <para>
/// Not caught:
/// one with a prompt that is plainly visible has those 10 s, and so has any window that is only seen to hold on;
/// one that waits for longer than <see cref="Soon"/> each time before it takes it again, while the person types in a place of
/// the program: that is no different from a prompt that comes up, so it has the times of all others;
/// one that takes it no more often than <see cref="Most"/> times in <see cref="Span"/>;
/// one that takes it after a look and gives it back before the next, which no look sees;
/// of two connections that hand it to each other, one that never has it at a look: only the other is counted, and ended;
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

    /// <summary>The least time between two counts of one that has the keyboard in such a window.</summary>
    /// <param name="isInMain">In the main window.</param>
    /// <param name="isPlain">A window of its own that the person can plainly see, see <see cref="PromptRule.Hidden"/>.</param>
    public static int Apart(bool isInMain, bool isPlain) => !isInMain && isPlain ? ApartOfAPrompt : ApartOfAWindow;

    /// <summary>The most that the time between two looks counts for holding on, in milliseconds.</summary>
    public const int MostOfALook = 100;

    /// <summary>
    /// So long after a press of the person on a prompt, that does not choose it, it is not counted that the prompt has the
    /// keyboard. In milliseconds, and only once in <see cref="Span"/>.
    /// </summary>
    public const int Excused = 1000;

    /// <summary>One that has the keyboard again so soon after it was taken from it has undone that. In milliseconds.</summary>
    public const int Soon = 250;

    private sealed class Grabs
    {
        public readonly Queue<long> Times = [];
        // It had the keyboard without a right to it when it was last looked at. And the program has taken it from it since the
        // last count, and has not given it back.
        public bool IsHolding, IsMoved;
        public long CountedAt;
        // How long it was seen to hold on since the last count, and when it was last seen.
        public long Held, SeenAt;
        public long? PressedAt;
        // When the program last took it from it, and when that was first undone while the person typed in the program.
        public long? MovedAt, UndoneAt;
    }

    private readonly Dictionary<T, Grabs> _all = [];

    /// <summary>The highest count that any connection has reached. For the self-test.</summary>
    public int Highest { get; private set; }

    /// <summary>What is counted for this one now. For the self-test.</summary>
    public int CountOf(T who) => _all.TryGetValue(who, out var its) ? its.Times.Count : 0;

    /// <summary>Whether it has undone a take-back while the person typed here, so that the next time ends it. For the self-test.</summary>
    public bool HasUndone(T who, long now) => _all.TryGetValue(who, out var its) && now - its.UndoneAt < Span;

    /// <summary>One that should not have the keyboard has it at this look. True when it is to be ended.</summary>
    /// <param name="who">The connection.</param>
    /// <param name="now">In milliseconds.</param>
    /// <param name="isRead">It has it with a prompt that the person sees, and nobody types.</param>
    public bool Took(T who, long now, bool isRead = false)
    {
        var its = Of(who);
        if (!its.IsHolding) return Count(its, now);
        if (!isRead) its.Held += Math.Min(now - its.SeenAt, MostOfALook);
        its.SeenAt = now;
        return its.Held >= ApartOfAPrompt && Count(its, now);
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
    /// <param name="isTyping">The person types in a place of the program itself.</param>
    public bool Move(T from, Func<bool> move, Func<T?> holder, long now, int apart, bool isTyping = false)
    {
        var isTaken = move();
        var isBack = ReferenceEquals(holder(), from);
        // A call that failed, and left the keyboard where it was, says nothing about who holds on.
        if (isTaken || !isBack) Moved(from, now);
        return isBack && Again(from, now, apart, isTyping);
    }

    /// <summary>The program has taken the keyboard from this one.</summary>
    public void Moved(T from, long now)
    {
        var its = Of(from);
        (its.IsMoved, its.MovedAt) = (true, now);
    }

    /// <summary>
    /// This one has the keyboard, without a right to it. Counts when the program had taken it from it. True when it is to be
    /// ended.
    /// </summary>
    public bool Again(T who, long now, int apart, bool isTyping = false)
    {
        var its = Of(who);
        if (!its.IsMoved) return false;
        var isUndone = isTyping && Undone(its, now);
        return (!its.IsHolding || now - its.CountedAt >= apart) && Count(its, now) || isUndone;
    }

    /// <summary>
    /// It has the keyboard that the program had taken from it. True at the second time in <see cref="Span"/> that this was
    /// soon after, and not in the same moment as the first. Not after a press on its prompt: that is Windows.
    /// </summary>
    private static bool Undone(Grabs its, long now)
    {
        if (!(now - its.MovedAt <= Soon) || now - its.PressedAt <= Excused) return false;
        if (now - its.UndoneAt < Span) return now - its.UndoneAt >= ApartOfAWindow;
        its.UndoneAt = now;
        return false;
    }

    /// <summary>It was asked to take the keyboard, or has it rightly: that it has it is no answer to an earlier move.</summary>
    public void Given(T who)
    {
        if (_all.TryGetValue(who, out var its)) (its.IsMoved, its.Held) = (false, 0);
    }

    private Grabs Of(T who)
    {
        if (!_all.TryGetValue(who, out var its)) _all[who] = its = new();
        return its;
    }

    private bool Count(Grabs its, long now)
    {
        (its.IsHolding, its.IsMoved, its.CountedAt, its.Held, its.SeenAt) = (true, false, now, 0, now);
        if (now - its.PressedAt <= Excused) return false;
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
        (its.IsMoved, its.Held, its.UndoneAt) = (false, 0, null);
    }

    /// <summary>The person pressed on a prompt of it that this does not choose. What Windows does then is no grab.</summary>
    public void Pressed(T who, long now)
    {
        var its = Of(who);
        if (its.PressedAt is not { } before || now - before >= Span) its.PressedAt = now;
    }

    /// <summary>It has ended.</summary>
    public void Forget(T who) => _all.Remove(who);
}
