using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.App;

/// <summary>
/// Decides who has the keyboard: a window of this program, or the one connection that the person sees. The Remote Desktop
/// control takes the keyboard on a thread of its own, sometimes a moment after it was given to somebody else. Then text
/// would go to the wrong computer, so this keeps looking and takes it back.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class Keyboard
{
    // Right after a change it looks often. Later it only makes sure that no hidden connection has the keyboard.
    private const int Often = 30, Rarely = 250, OftenFor = 1000, RaiseFor = 500, PushEvery = 250;
    private const uint TopOfParents = 2, OwnerOf = 4, Above = 3;
    private const int ExtendedStyle = -20;
    private const int ClassStyle = -26;
    private const nint NeverActive = 0x08000000;
    // Without a new size or place, without activating, and without waiting for the other process.
    private const uint OnlyRaise = 0x1 | 0x2 | 0x10 | 0x4000;
    private static readonly LookGuard Guard = new(problem => Note($"a move of the keyboard failed in a look: {problem.GetType().Name}"),
        // Posted, so that the message opens after the look.
        problem => Dispatcher.UIThread.Post(() =>
        {
            if ((Application.Current as FastRemoteApp)?.Window is { } main)
                _ = Ask.Tell(main, "鍵盤沒有切換成功", $"打字前請先確認游標在哪個視窗。如果一直如此，請重新啟動 FastRemote。錯誤類型：{problem.GetType().Name}");
        }));
    private static readonly HeldRequest<RdpProcess> Held = new();
    private static readonly GrabRule<RdpProcess> Grabs = new();
    private static readonly BarGuard<RdpProcess> OffBar = new();
    private static readonly HeldWindow Dragged = new();
    private static readonly UnreadBars Unread = new();
    // When the bars were looked at before.
    private static long _barsLookedAt;
    private static readonly LatePress Late = new();
    // The visible windows of connections, for the look at the bars.
    private static readonly List<nint> Shown = [];
    private static readonly DispatcherTimer Look = new(TimeSpan.FromMilliseconds(Often), DispatcherPriority.Input, (_, _) => Guard.During(Check));
    private static nint _window;
    // The top window that had the keyboard when the prompts were last collected.
    private static nint _focusRoot;
    private static RdpProcess? _connection;
    private static long _since;
    // The last prompt of Windows that had the keyboard or was clicked.
    private static nint _prompt;
    // Its process, the process whose prompt lost the keyboard just now, and the one that the program last pushed itself in
    // front of. By process, because one can use another window each time.
    private static int _promptOwner, _refused, _pushed;
    private static readonly PromptClicks Clicks = new();
    // The prompts that can be plainly seen, see PromptRule.Hidden, and where they are. Only these can be clicked, and only
    // these are kept above the main window. And whether a connection shows a window that is none of them.
    private static readonly List<nint> Visible = [];
    private static readonly List<SeenPrompt> Places = [];
    private static bool _hasHidden;
    private static readonly Typing Keys = new();
    // At the last look a connection had the keyboard that should not have it.
    private static bool _isWrong;
    private static long _raiseUntil, _pushedAt;
    private static readonly KeyboardRule Rule = new();
    // Whether the person clicked into the picture of the connection, which then has the keyboard without being given it.
    // And whether the last press was on a picture.
    private static bool _isInPicture, _hadPrompt, _isStuck, _onPicture, _wasOnPicture;
    // What the connection that should have the keyboard said, and what has happened since it was asked.
    private static bool _isNotGot, _isElsewhere;
    private static int _asked;
    // The connection that had the keyboard when a prompt was clicked, and the place in that prompt where it was.
    private static RdpProcess? _return;
    private static nint _inPrompt;
    private static InFront _seenInFront;

    /// <summary>How often a connection kept the keyboard although its window was closed to input. For the self-test.</summary>
    public static int Stuck { get; private set; }

    /// <summary>How often the keyboard had to be taken back more than once when windows were closed. For the self-test.</summary>
    public static int Retried { get; private set; }

    /// <summary>Until the person goes back to a connection, none gets the keyboard by itself.</summary>
    public static bool IsHeld => Rule.IsHeld;

    /// <summary>Whether this activation of the main window may give the keyboard to the connection in front.</summary>
    public static bool MayTakeOnActivation()
    {
        HasPrompt();
        return Rule.MayTakeOnActivation(Environment.TickCount64);
    }

    /// <summary>The search was closed.</summary>
    public static void SearchClosed() => Rule.SearchClosed(HasPrompt());

    /// <summary>The person chose a tab, or closed the search.</summary>
    public static void Release() => Rule.Release();

    /// <summary>
    /// Another window of the program has the tab in front now, without the person choosing it. No connection gets the
    /// keyboard until a press on a picture or a chosen tab, and nothing seen before counts as such a press.
    /// </summary>
    public static void Hold()
    {
        Rule.Hold();
        (_connection, _return, _isInPicture, _onPicture, _wasOnPicture) = (null, null, false, false, false);
        Held.Drop();
    }

    // A window of the program asks something, or a card for a password is in the tab in front.
    private static bool IsAsking => (Application.Current as FastRemoteApp)?.Window?.IsAsking == true;

    /// <summary>Whether the window of a connection may be open to input: not while the search or a prompt is open.</summary>
    public static bool MayOpen()
    {
        HasPrompt();
        var isAnswering = _prompt != 0 && Clicks.Answering == _prompt && IsWindowVisible(_prompt) != 0 && ProcessOf(_prompt) == _promptOwner;
        return Rule.MayOpen(SearchHandle() != 0, isAnswering, IsAsking);
    }

    /// <summary>The window of the search while it is open, else 0.</summary>
    private static nint SearchHandle() =>
        (Application.Current as FastRemoteApp)?.Window?.SearchBox is { IsOpen: true } box && box.TryGetPlatformHandle() is { } handle ? handle.Handle : 0;

    /// <summary>Whether a prompt of Windows for a connection is waiting for the person.</summary>
    public static bool HasPrompt()
    {
        Collect();
        var has = Visible.Count > 0 || _prompt != 0 && IsWindowVisible(_prompt) != 0 && ProcessOf(_prompt) == _promptOwner;
        Rule.Prompts(has, _connection is not null || _isInPicture, Environment.TickCount64);
        if (!has) return false;
        // The looks that follow see when it is gone, and open the window of the tab again.
        _hadPrompt = true;
        Expect();
        return true;
    }

    /// <summary>How often a connection had the keyboard that should not have had it. For the page with the results.</summary>
    public static int TakenBack { get; private set; }

    /// <summary>The highest count of grabs that any connection has reached, see <see cref="GrabRule{T}"/>. For the self-test.</summary>
    public static int MostGrabs => Grabs.Highest;

    /// <summary>What is counted for this process now. For the self-test.</summary>
    public static int GrabsOf(int process) => Watchdog.Find(process) is { } connection ? Grabs.CountOf(connection) : 0;

    /// <summary>Whether this process has undone a take-back once while the person typed here. For the self-test.</summary>
    public static bool HasUndone(int process) => Watchdog.Find(process) is { } connection && Grabs.HasUndone(connection, Environment.TickCount64);

    /// <summary>The person chose the tab of this process, or clicked on its picture or its prompt.</summary>
    public static void PersonChose(int process)
    {
        if (Watchdog.Find(process) is { } connection) Grabs.Chosen(connection);
    }

    // The window of the program that has the tab in front. With no tab in a window of its own it is the main window.
    private static nint Shell => (Application.Current as FastRemoteApp)?.Window?.Front.TryGetPlatformHandle()?.Handle ?? 0;

    private static bool IsFrame(nint window) => (Application.Current as FastRemoteApp)?.Window?.IsFrame(window) == true;

    // A window that came after the start of this look is not in the list yet, and at the next look it is.
    private static int ApartFor(nint root) => GrabRule<RdpProcess>.Apart(IsFrame(root), Visible.Contains(root));

    /// <summary>
    /// Whether the person is typing in a place of this program: the search, a window like the management of the accounts, or
    /// the question for a password in the tab in front. Not a terminal in front, which is there nearly all the time.
    /// </summary>
    private static bool IsTypingHere =>
        (Application.Current as FastRemoteApp)?.Window is { } main && (main.SearchBox is { IsOpen: true } || main.IsAsking);

    private static nint RootOf(nint window) => window == 0 ? 0 : GetAncestor(window, TopOfParents);

    /// <summary>
    /// Every move of the keyboard away from a connection goes through here. Only the moves of <see cref="Allow"/> are made
    /// elsewhere, and are told to the same rule. One that has it again after this is counted.
    /// <para>
    /// With 0 no window gets the focus. Windows then sends the keys to the active window, so a window of this program is made
    /// the active one first. Where that does not work, the active window is still that of the connection: it goes on getting
    /// keys, still has the keyboard for every question here, and is counted when it was taken from it.
    /// </para>
    /// </summary>
    private static void Put(nint window, bool inFront = false)
    {
        var keys = WindowWithKeyboard();
        var had = ProcessOf(keys);
        // The window that had it can be gone by now, when the process makes a new one each time.
        bool IsIts(nint was) => was != 0 && (ProcessOf(was) == had || IsWindow(was) == 0);
        bool Move()
        {
            if (window == 0)
            {
                var wasActive = IsIts(SetActiveWindow(Usable(Shell)));
                return Owner() == had ? IsIts(SetFocus(0)) || wasActive : wasActive;
            }
            var couldMove = SharesInputWith(had) && CanTake(window);
            // A prompt can have an input of its own, which SetFocus does not reach. Then only this takes the keyboard from it.
            // Read back at once: what the call returns is not enough.
            var isWithout = inFront && SetForegroundWindow(RootOf(window)) != 0 && Owner() != had;
            var was = SetFocus(window);
            var error = Marshal.GetLastPInvokeError();
            return isWithout || KeysGo.IsTakenAgain(IsIts(was), was == 0, error, couldMove);
        }
        if (Watchdog.Find(had) is not { } connection)
        {
            Move();
            return;
        }
        // The prompt that is answered can belong to the same process as the one that took the keyboard from it.
        RdpProcess? Holder() => window != 0 && ProcessOf(window) == had && RootOf(WindowWithKeyboard()) == RootOf(window) ? null : Watchdog.Find(Owner());
        if (Grabs.Move(connection, Move, Holder, Environment.TickCount64, ApartFor(RootOf(keys)), IsTypingHere)) End(connection);
    }

    /// <summary>Whether the input of this thread is joined with that of the process, so that SetFocus here can take it from it.</summary>
    private static bool SharesInputWith(int process) =>
        Info(GetCurrentThreadId()) is var mine && ProcessOf(mine.Focus != 0 ? mine.Focus : mine.Active) == process;

    private static bool CanTake(nint window) =>
        IsWindowEnabled(window) != 0 && IsWindowEnabled(RootOf(window)) != 0 && IsWindowVisible(window) != 0 && IsIconic(RootOf(window)) == 0;

    // A connection has the keyboard that should not have it.
    private static void Grabbed(int process, long now, nint root)
    {
        // So that the time in which it holds on is seen.
        _isWrong = true;
        LookEvery(Often);
        if (Watchdog.Find(process) is { } connection && Grabs.Took(connection, now, Clicks.IsRead(root, now) && !Keys.IsRecent(now))) End(connection);
    }

    // At the start of a look, before anything in it moves the keyboard: one that it was taken from has it again.
    private static void SeeWhoTookItAgain(MainWindow? main, bool isSearching, bool hasPrompt, long now)
    {
        var keys = WindowWithKeyboard();
        if (Watchdog.Find(ProcessOf(keys)) is not { } connection || connection == _connection) return;
        var root = RootOf(keys);
        if (root == Clicks.Answering || root == Shell && IsRightlyInFront(main, connection.Id, isSearching, hasPrompt)) return;
        if (Grabs.Again(connection, now, ApartFor(root), IsTypingHere)) End(connection);
    }

    // Without a click only while the main window is in front: with a search or a question open, the typing is meant for that.
    private static bool IsRightlyInFront(MainWindow? main, int process, bool isSearching, bool hasPrompt) =>
        main?.Current is RdpTab tab && tab.ProcessId == process && Environment.TickCount64 - _since >= OftenFor && main.FrontIsActive && Rule.MayGive(isSearching, hasPrompt, main.IsAsking);

    // Took the keyboard too often, or covered a bar too often.
    private static void End(RdpProcess connection, string why = RdpProcess.Grabbing)
    {
        Note(why switch
        {
            RdpProcess.Grabbing => "a connection took the keyboard again and again, it is ended",
            RdpProcess.Covering => "a connection covered the bar again and again, it is ended",
            RdpProcess.NoRoom => "a window of a connection has no room off the bar, the connection is ended",
            _ => "it cannot be made sure that the bar is free, the connection is ended",
        });
        // While its window is still there: the front goes from it to this program, never away from another one.
        if (ProcessOf(GetForegroundWindow()) == connection.Id)
        {
            var mine = Usable(Shell);
            SetForegroundWindow(mine);
            SetFocus(mine);
        }
        connection.EndForMisbehaving(why);
    }

    /// <summary>
    /// Moves every visible window of a connection that lies on a bar off it, see <see cref="BarRule.Off"/>. Only its
    /// place changes: no focus, no order among the windows. None while the person holds a button on a window that this
    /// keeps from moving, see <see cref="BarRule.Waits"/>. A connection with a window that fits nowhere off the bars is ended,
    /// and so is every one with a window when the bars cannot be read for too long, see <see cref="UnreadBars"/>. True when a
    /// window lies on a bar, or not every bar is known.
    /// </summary>
    /// <param name="isDown">Any button of the mouse.</param>
    private static bool KeepOffBars(MainWindow? main, (nint Window, bool IsOwn) held, bool isDown, long now)
    {
        var since = now - _barsLookedAt;
        _barsLookedAt = now;
        if (main is null || !Watchdog.HasAny)
        {
            Unread.Look(true, false, now);
            return false;
        }
        IReadOnlyList<BarPlace> read = [];
        var isAll = false;
        // The rest of the look, about the keyboard, goes on, and the next one asks again.
        try
        {
            (read, isAll) = main.ReadBars();
            read = WithoutHidden(main, read);
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Note($"the places of the bars are not known: {problem.GetType().Name}"); }
        var isUnreadTooLong = Unread.Look(isAll, true, now);
        if (read.Count == 0 && isAll) return false;
        List<PlaceBox> bars = [.. read.Select(bar => bar.Box)];
        Shown.Clear();
        EnumWindows(&AddShown, 0);
        if (isUnreadTooLong)
        {
            // Not one of them can be said to be off the bar that is not known.
            foreach (var connection in Shown.Select(window => Watchdog.Find(ProcessOf(window))).OfType<RdpProcess>().Distinct().ToArray())
                End(connection, RdpProcess.Unseen);
            return true;
        }
        // Only the place. And without waiting: a process that does not answer must not stop the program.
        const uint onlyMove = 0x1 | 0x4 | 0x10 | 0x200 | 0x4000;
        var area = stackalloc int[4];
        var isCovered = false;
        foreach (var window in Shown)
        {
            try
            {
                if (GetWindowRect(window, area) == 0) continue;
                var its = new PlaceBox(area[0], area[1], area[2], area[3]);
                var isCloaked = IsCloaked(window);
                var on = bars.FindIndex(bar => BarRule.Covers(its, bar, isCloaked));
                if (on < 0) continue;
                isCovered = true;
                if (Watchdog.Find(ProcessOf(window)) is not { } connection) continue;
                // Not moved and not counted while the button is held, for as long as the connection has time for that.
                if (BarRule.Waits(window, held.Window, held.IsOwn) && OffBar.Stays(connection, now, since)) continue;
                var place = BarRule.Off(its, bars, AreaOf(read[on]));
                // Asked at every look, so that the time is seen to run.
                var hasNoRoom = place is null && OffBar.HasNoRoom(connection, now, since);
                // A dialog that the person drags over a bar is not counted against it, for as long as it has time for that.
                // One that has no place is counted all the same.
                var isCounted = place is null || !isDown || !OffBar.Stays(connection, now, since);
                var (move, end) = OffBar.Act(connection, window, now, isCounted);
                if (move && place is var (x, y))
                {
                    Note("a window of a connection is moved off the bar");
                    // What it lay over comes out: a prompt there has to stand its time again before a press chooses it.
                    if (SetWindowPos(window, 0, x, y, 0, 0, onlyMove) != 0 && Places.Any(p => p.Window != window && its.Overlaps(new(p.Left, p.Top, p.Right, p.Bottom))))
                        Clicks.Uncovered(now);
                }
                if (end || hasNoRoom) End(connection, place is null ? RdpProcess.NoRoom : RdpProcess.Covering);
            }
            // The other windows, and the rest of this look, are seen to all the same. One that cannot be moved must not stay.
            catch (Exception problem) when (problem is not OutOfMemoryException)
            {
                Note($"a window of a connection could not be kept off the bar: {problem.GetType().Name}");
                if (Watchdog.Find(ProcessOf(window)) is { } connection) End(connection, RdpProcess.Unseen);
            }
        }
        return isCovered || !isAll;
    }

    // Without the bars that cannot be seen, see BarRule.IsHidden. Only the program's own frames are asked, never a window of
    // another process. In any doubt a bar stays.
    private static IReadOnlyList<BarPlace> WithoutHidden(MainWindow main, IReadOnlyList<BarPlace> read)
    {
        var frames = main.Frames.Select(frame => frame.TryGetPlatformHandle()?.Handle ?? 0).Where(handle => handle != 0).ToArray();
        // With one window nothing of the program lies over another.
        if (frames.Length < 2) return read;
        var areas = frames.Select(frame => (Window: frame, Area: ClientAreaOf(frame))).ToArray();
        // The order of the windows is only asked about one that holds the whole bar.
        return [.. read.Where(bar => bar.Frame == 0 || !areas.Any(other => other.Window != bar.Frame && other.Area is { } area
            && BarRule.IsHidden(bar.Box, [area]) && !IsBelow(other.Window, bar.Frame)))];
    }

    // What a window that is seen paints, in pixels of the desktop: without the see-through borders around it. Null when it
    // is not seen or this cannot be told.
    private static PlaceBox? ClientAreaOf(nint window)
    {
        const uint cloaked = 14;
        var why = 0;
        if (IsWindowVisible(window) == 0 || IsIconic(window) != 0 || DwmGetWindowAttribute(window, cloaked, &why, sizeof(int)) != 0 || why != 0) return null;
        var area = stackalloc int[4];
        if (GetClientRect(window, area) == 0) return null;
        Point from = new() { X = area[0], Y = area[1] }, to = new() { X = area[2], Y = area[3] };
        return ClientToScreen(window, &from) != 0 && ClientToScreen(window, &to) != 0 ? new(from.X, from.Y, to.X, to.Y) : null;
    }

    // Where a window can be put on the monitor of a bar: all of it beside a full screen, else what the taskbar leaves. When
    // Windows names no monitor, everything below the bar.
    private static PlaceBox AreaOf(BarPlace place)
    {
        var bar = place.Box;
        var area = stackalloc int[4] { bar.Left, bar.Top, bar.Right, bar.Bottom };
        var monitor = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        const uint nearest = 2;
        return MonitorFromRect(area, nearest) is not 0 and var on && GetMonitorInfoW(on, &monitor) != 0
            ? place.IsFullScreen ? new(monitor.Left, monitor.Top, monitor.Right, monitor.Bottom) : new(monitor.WorkLeft, monitor.WorkTop, monitor.WorkRight, monitor.WorkBottom)
            : new(bar.Left, bar.Bottom, bar.Right, int.MaxValue);
    }

    // Every one, without what makes a window a prompt or not: none of them belongs on a bar.
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int AddShown(nint window, nint value)
    {
        if (IsWindowVisible(window) != 0 && IsIconic(window) == 0 && Watchdog.Has(ProcessOf(window))) Shown.Add(window);
        return 1;
    }

    private static bool IsCloaked(nint window)
    {
        const uint cloaked = 14;
        var why = 0;
        return DwmGetWindowAttribute(window, cloaked, &why, sizeof(int)) == 0 && why != 0;
    }

    private static long _traceStart;
    private static List<string>? _trace;
    private static string _noted = "";
    private static int _repeats;

    /// <summary>
    /// For the self-test: what happened to the keyboard, with the time in ms. Without anything that was typed and without the
    /// names of hosts. Null, which is how the program runs, records nothing.
    /// </summary>
    public static List<string>? Trace
    {
        get => _trace;
        set => (_trace, _traceStart, _noted, _repeats) = (value, Environment.TickCount64, "", 0);
    }

    public static void Note(string what)
    {
        if (_trace is not { } trace) return;
        var main = (Application.Current as FastRemoteApp)?.Window;
        string Whose(nint window)
        {
            var process = ProcessOf(window);
            if (window == 0) return "0";
            if (process == Environment.ProcessId) return "this program";
            var tab = main?.Tabs.ToList().FindIndex(t => t is RdpTab rdp && rdp.ProcessId == process) ?? -1;
            return tab >= 0 ? $"the connection of tab {tab}" : Watchdog.Has(process) ? "a connection without a tab" : "another program";
        }
        string Named(nint window) => window == 0 ? "0" : $"{ClassOf(window)} of {Whose(window)}";
        Collect();
        var box = main?.SearchBox;
        var line = $"{what}; in front {Named(GetForegroundWindow())}; focus {Named(WindowWithFocus())}; keys go to {Named(WindowWithKeyboard())}; search {(box is not { IsVisible: true } ? "closed" : box.IsActive ? "active" : "not active")}; main window {(main?.IsActive == true ? "active" : "not active")}; known prompt {Named(_prompt)}{(_prompt != 0 && Clicks.Answering == _prompt ? " (clicked)" : "")}; visible prompts [{string.Join(", ", Visible.Select(Named))}]; held {Rule.IsHeld}";
        // The same again, like an escalation at every look, is counted and not written out.
        if (line == _noted && trace.Count > 0)
        {
            trace[^1] = $"{trace[^1].Split(" (and ")[0]} (and {++_repeats} times more until +{Environment.TickCount64 - _traceStart} ms)";
            return;
        }
        (_noted, _repeats) = (line, 0);
        if (trace.Count < 400) trace.Add($"+{Environment.TickCount64 - _traceStart} ms {line}");
    }

    private static string ClassOf(nint window)
    {
        var name = stackalloc char[100];
        return new string(name, 0, GetClassNameW(window, name, 100));
    }

    /// <summary>The keyboard is for a window of this program.</summary>
    public static void Here(TopLevel window)
    {
        if (window.TryGetPlatformHandle() is not { } handle) return;
        Note($"Here, {window.GetType().Name}");
        (_window, _connection, _isInPicture, _return) = (handle.Handle, null, false, null);
        // A request from before must not take the keyboard from this window later.
        Held.Drop();
        Put(_window);
        Watch();
    }

    /// <summary>The keyboard is for the connection in the current tab.</summary>
    public static void There(RdpProcess connection)
    {
        // Whoever asks: not while the search or a prompt is open, nor after a search that ended without the person.
        if (_isStuck || !MayOpen() || HasPrompt() || IsAsking)
        {
            Note("There, refused");
            if (_isStuck) Held.Keep(connection);
            Expect();
            return;
        }
        Note("There");
        // Its release goes to the connection and is not seen here.
        (Application.Current as FastRemoteApp)?.Window?.ForgetHeldKey();
        (_connection, _return) = (connection, null);
        (_asked, _isNotGot, _isElsewhere) = (0, false, false);
        // What was pressed until now is not a click elsewhere after this.
        GetAsyncKeyState(1);
        GetAsyncKeyState(2);
        Late.Drop();
        AskForFocus(connection);
        Watch();
    }

    /// <summary>What a connection says after it was asked to take the keyboard. The next look decides what follows.</summary>
    public static void FocusReported(RdpProcess connection, bool got, string? text)
    {
        Note($"a connection says that it {(got ? "got" : "did NOT get")} the keyboard: {text}");
        if (got || _connection != connection) return;
        _isNotGot = true;
        Expect();
    }

    /// <summary>The process that gets what is typed now, or 0. Who has the keyboard is always decided by this.</summary>
    public static int Owner() => ProcessOf(WindowWithKeyboard());

    /// <summary>The window that gets what is typed now, also when it is only active and has no focus, or 0.</summary>
    public static nint WindowWithKeyboard()
    {
        var info = Info(0);
        return KeysGo.To(info.Focus, info.Active, info.Focus == 0 && info.Active == 0 ? GetForegroundWindow() : 0);
    }

    /// <summary>
    /// The window that really has the focus, or 0. Only for what needs that: whether typing works there, and not whether a
    /// connection gets keys.
    /// </summary>
    public static nint WindowWithFocus() => Info(0).Focus;

    /// <summary>The process of <see cref="WindowWithFocus"/>, or 0.</summary>
    public static int FocusOwner() => ProcessOf(WindowWithFocus());

    // Of a thread, or with 0 of the one in front. Empty when Windows knows nothing.
    private static GuiInfo Info(uint thread)
    {
        var info = new GuiInfo { Size = (uint)sizeof(GuiInfo) };
        return GetGUIThreadInfo(thread, &info) != 0 ? info : default;
    }

    /// <summary>
    /// Whether the person can see something to answer for this connection: a window of its own, like a certificate warning,
    /// or the window in which Windows asks for a sign-in, which belongs to another process. Also one that is minimized or on
    /// another virtual desktop, where the person can still go.
    /// </summary>
    public static bool ShowsPrompt(int process)
    {
        var brokers = System.Diagnostics.Process.GetProcessesByName("CredentialUIBroker");
        var asking = brokers.Select(b => b.Id).ToHashSet();
        foreach (var broker in brokers) broker.Dispose();
        var name = stackalloc char[100];
        for (var window = FindWindowExW(0, 0, 0, 0); window != 0; window = FindWindowExW(0, window, 0, 0))
        {
            if (IsWindowVisible(window) == 0) continue;
            var owner = ProcessOf(window);
            if (asking.Contains(owner)) return true;
            if (owner == process && PromptRule.IsPrompt((nuint)GetClassLongPtrW(window, ClassStyle), new string(name, 0, GetClassNameW(window, name, 100)), hasKeyboard: false)) return true;
        }
        return false;
    }

    private static int ProcessOf(nint window)
    {
        uint process = 0;
        if (window != 0) GetWindowThreadProcessId(window, &process);
        return (int)process;
    }

    /// <summary>A connection has started. A prompt of Windows can come with it.</summary>
    public static void Expect()
    {
        LookEvery(Often);
        if (!Look.IsEnabled) Look.Start();
    }

    // Setting the interval starts the wait again, so reports that come more often than it would keep every look away.
    private static void LookEvery(int milliseconds)
    {
        var interval = TimeSpan.FromMilliseconds(milliseconds);
        if (Look.Interval != interval) Look.Interval = interval;
    }

    /// <summary>A press from before the search was opened, like the one that opened it, is not a click outside it.</summary>
    public static void SearchOpened()
    {
        Rule.SearchOpened();
        GetAsyncKeyState(1);
        GetAsyncKeyState(2);
        Late.Drop();
    }

    /// <summary>Whether the pointer is over this window, as it is when a click activates it.</summary>
    public static bool IsPointerOn(TopLevel window) => UnderPointer() is not 0 and var under && under == window.TryGetPlatformHandle()?.Handle;

    /// <summary>Another window is active now than the search. The looks that follow decide what that means.</summary>
    public static void SearchLeft()
    {
        Note("the search was deactivated");
        Expect();
    }

    /// <summary>
    /// Closes the windows of connections to input and opens the one of this tab, in the order that does not leave the
    /// keyboard in a closed one. Null opens none.
    /// </summary>
    public static void Allow(IReadOnlyList<Tab> tabs, Tab? open)
    {
        var shell = Shell;
        var had = Watchdog.Find(Owner());
        Guard.Move(() => KeyboardMove.Do(shell, open is RdpTab rdp ? rdp.Holder : 0, isOvertaken =>
            {
                // A copy: a message that is handed over meanwhile can close a tab.
                foreach (var tab in tabs.ToArray())
                {
                    if (tab != open) tab.MayHaveKeyboard(false);
                    if (isOvertaken()) break;
                }
            },
            () => open?.MayHaveKeyboard(true), () => Usable(shell), Note, (moved, wasRetried) =>
            {
                if (wasRetried) Retried++;
                // Before anything below asks a connection to take it.
                if (had is not null && Owner() != had.Id) Grabs.Moved(had, Environment.TickCount64);
                var wasStuck = _isStuck;
                _isStuck = moved == Moved.Kept;
                if (!_isStuck)
                {
                    // What waited for the keyboard while it was stuck is asked for now, if it is still in front.
                    if (wasStuck && Held.Take(IsInFront) is { } waiting) There(waiting);
                    return;
                }
                open?.MayHaveKeyboard(false);
                Stuck++;
                Note("a connection kept the keyboard although its window is closed to input");
                // The looks that follow go on trying.
                Expect();
            },
            // A move that failed may have left the keyboard with a connection that is not in front. The next look moves it
            // again, and until then no connection is given it.
            () =>
            {
                _isStuck = true;
                Expect();
            }));
    }

    private static bool IsInFront(RdpProcess connection) =>
        (Application.Current as FastRemoteApp)?.Window?.Current is RdpTab tab && tab.ProcessId == connection.Id;

    // While a move of the keyboard runs, the window of the connection can still be closed to input, so it is asked after it.
    private static void AskForFocus(RdpProcess connection) => KeyboardMove.After(() =>
    {
        Held.Send(connection, _connection == connection, _isStuck, to =>
        {
            Grabs.Given(to);
            to.Send("focus");
        });
    });

    /// <summary>A connection has ended. Nothing must be sent to it any more.</summary>
    public static void Forget(RdpProcess connection)
    {
        if (_connection == connection) _connection = null;
        if (_return == connection) _return = null;
        Held.Forget(connection);
        Grabs.Forget(connection);
        OffBar.Forget(connection);
        // It can have been the one that was clicked into.
        _isInPicture = false;
    }

    /// <summary>
    /// Nothing comes from the process any more. A tab that closes forgets it before that, and until its process has ended it
    /// can take the keyboard and be counted again.
    /// </summary>
    public static void Over(RdpProcess connection)
    {
        Grabs.Forget(connection);
        OffBar.Forget(connection);
    }

    private static void Watch()
    {
        Clicks.Discard();
        _since = Environment.TickCount64;
        Expect();
    }

    private const int ControlKey = 0x11, ShiftKey = 0x10, TabKey = 0x09, LetterK = 0x4B;
    private static readonly ShortcutPresses Shortcuts = new();

    private static bool IsDown(int key) => GetAsyncKeyState(key) < 0;

    /// <summary>Whether the shortcut that a connection reports was really pressed. True once for each press.</summary>
    public static bool TakeShortcut(int key, bool shift)
    {
        if (key is not (TabKey or LetterK) || !Shortcuts.Take(key, shift, IsDown(key), IsDown(ControlKey), IsDown(ShiftKey), Environment.TickCount64)) return false;
        // To see soon that the key is let go.
        Expect();
        return true;
    }

    /// <summary>The main window has acted on this key itself, so a report about the same press does nothing.</summary>
    public static void ShortcutUsed(int key)
    {
        Shortcuts.Used(key);
        Expect();
    }

    private static void Check()
    {
        var control = IsDown(ControlKey);
        foreach (var key in (ReadOnlySpan<int>)[TabKey, LetterK]) Shortcuts.Look(key, IsDown(key), control, IsDown(ShiftKey), Environment.TickCount64);
        // Before the buttons are read: what is in this list was there before any press that the next look finds.
        Collect();
        var now = Environment.TickCount64;
        Clicks.Saw(Places, now);
        // One that was clicked and cannot be plainly seen any more: the person does not know that it has the keyboard.
        if (Clicks.Answering is not 0 and var chosen && IsWindowVisible(chosen) != 0 && !Visible.Contains(chosen))
        {
            Note($"the prompt that was clicked is hidden: {WhyHidden(chosen)}");
            Clicks.Closed(chosen);
        }
        // Before the buttons: a press that brought a window to the front is then among what they say.
        var inFront = GetForegroundWindow();
        // Read at every look, so that a press from long ago is not counted later.
        var (left, right) = Late.Start(GetAsyncKeyState(1), GetAsyncKeyState(2));
        var (down, pressed) = ((left | right) < 0, ((left | right) & 1) != 0);
        // These are the buttons of the mouse itself, whichever the person has chosen to click with.
        const int isSwapped = 23;
        var mainButton = GetSystemMetrics(isSwapped) != 0 ? right : left;
        var pressedOn = Clicks.Buttons(down, pressed, mainButton < 0, (mainButton & 1) != 0, down || pressed || Visible.Count > 0 ? UnderPointer() : 0, now);
        var input = new InputInfo { Size = (uint)sizeof(InputInfo) };
        Point at;
        if (GetLastInputInfo(&input) != 0 && GetCursorPos(&at) != 0) Keys.Look(input.Time, (at.X, at.Y), down || pressed, now);
        if (Clicks.TakeEarly() is not 0 and var early && Watchdog.Find(ProcessOf(early)) is { } its) Grabs.Pressed(its, now);
        var main = (Application.Current as FastRemoteApp)?.Window;
        // At every look, before anything that ends it early.
        // A press on the picture is on a window of the connection, although its top window is one of the program.
        var isPressOwn = pressedOn != 0 && IsFrame(pressedOn) && ProcessOf(Innermost(pressedOn)) == Environment.ProcessId;
        var isOnBar = KeepOffBars(main, Dragged.Look(down, pressed, pressedOn, isPressOwn, now), down, now);
        var shell = Shell;
        var box = main?.SearchBox is { IsVisible: true } shown ? shown : null;
        var isGone = _prompt != 0 && (IsWindow(_prompt) == 0 || IsWindowVisible(_prompt) == 0 || ProcessOf(_prompt) != _promptOwner);
        var hasPrompt = Visible.Count > 0 || _prompt != 0 && !isGone;
        // The last prompt is gone: the window of the tab in front may be open to input again.
        var isOver = _hadPrompt && !hasPrompt;
        _hadPrompt = hasPrompt;
        Rule.Prompts(hasPrompt, _connection is not null || _isInPicture, now);
        // Not at a press, which may be what gives it the keyboard: the rest of the look sees to that.
        if (!down && !pressed) SeeWhoTookItAgain(main, box is not null, hasPrompt, now);
        // Or a connection kept the keyboard at the last change, and it is tried again.
        if (isOver || _isStuck) main?.AllowKeyboard();
        if (isGone) PromptGone(main, shell);
        var isFresh = Environment.TickCount64 - _since < OftenFor;
        var picture = PictureUnderPointer(main);
        var (isOn, wasOn) = (picture is not null, _wasOnPicture);
        _wasOnPicture = isOn;
        if (pressedOn != 0) _onPicture = isOn && GetForegroundWindow() == shell;
        if (pressedOn != 0 && _onPicture && main?.Current is RdpTab pressedTab) PersonChose(pressedTab.ProcessId);
        if (pressedOn != 0 && pressed && !isOn) _isElsewhere = true;
        if (!isFresh && !Watchdog.HasAny && _prompt == 0 && box is null && !_isStuck)
        {
            Clicks.Forget();
            Look.Stop();
            return;
        }
        // Prompts of Windows appear while a connection signs in, and one that was not clicked must not have the keyboard long.
        // Often while the search is open or the keyboard is held, so that the pointer is read close to where a press was.
        var isBusy = isOnBar || OffBar.HasMovedRecently(now) || IsAsking && Watchdog.HasAny || control || Shortcuts.IsWaitingForRelease || isFresh || _isStuck || hasPrompt || _hasHidden || _refused != 0 || _isWrong || box is not null || Rule.IsHeld || _hadPrompt && _connection is null || _prompt != 0 && Clicks.Answering != _prompt || main?.Tabs.Any(t => t is RdpTab { ProcessId: not 0 } tab && (tab.State == TabState.Connecting || tab.IsAsking)) == true;
        LookEvery(isBusy ? Often : Rarely);
        _isWrong = false;

        var wasSearching = box is not null;
        if (box?.TryGetPlatformHandle()?.Handle is { } search && LookAtSearch(box, search, inFront, shell, pressedOn, hasPrompt)) box = null;
        // A press on the picture asks for that connection, also when it is the press that closed the search. Its window was
        // closed to input then, so the press reached the main window and the keyboard has to be given.
        if (box is null && shell != 0 && pressedOn == shell && !IsAsking && (wasSearching || Rule.IsHeld) && picture is { } asked && KeyboardRule.IsPressForPicture(isOn, wasOn, GetForegroundWindow() == shell))
        {
            Note("a press on the picture");
            Rule.Release();
            main!.AllowKeyboard();
            // After what the press does to the window itself.
            Dispatcher.UIThread.Post(asked.TakeKeyboard, DispatcherPriority.Background);
        }

        if (_isNotGot)
        {
            _isNotGot = false;
            if (_connection is { } wanted && main?.Current is RdpTab front && front.ProcessId == wanted.Id
                && KeyboardRule.MayAskAgain(_asked, true, IsWindowEnabled(front.Holder) != 0, GetForegroundWindow() == shell, box is not null, hasPrompt, Rule.IsHeld, _isElsewhere))
            {
                _asked++;
                Note($"the connection is asked again, {_asked}");
                AskForFocus(wanted);
            }
        }

        // A prompt that was clicked at an earlier look, now that the button is up. The keyboard may have been taken back since
        // the click. And Windows does not give it by itself to a window that is in front already.
        if (Clicks.TakeToFront(down, pressed) is not 0 and var waiting && IsWindowVisible(waiting) != 0 && IsWindowEnabled(waiting) != 0 && RootOf(WindowWithFocus()) != waiting
            // Still a window of a connection, and not over another program: time has passed since the click.
            && Watchdog.Has(ProcessOf(waiting)) && IsOursInFront())
        {
            Note("the clicked prompt is brought to the front");
            SetForegroundWindow(waiting);
            if (WindowWithFocus() == 0) SetFocus(waiting);
        }

        if (Clicks.TakeClick(now) is not 0 and var clicked)
        {
            (_prompt, _promptOwner, _refused) = (clicked, ProcessOf(clicked), 0);
            Note("a prompt was clicked");
            PersonChose(_promptOwner);
            Rule.PromptClicked(box is not null, main?.Current is not RdpTab || _connection is not null || _return is not null || _isInPicture);
            // Nothing may go to a connection while it is answered. Where to return is kept by itself.
            (_connection, _return, _inPrompt) = (null, _connection ?? _return, 0);
            // What the person typed in the search stays in it for the next time.
            if (box is not null)
            {
                Note("Hide of the search, called for the clicked prompt");
                box.Hide();
                box = null;
            }
            // Until it is answered no connection can take the keyboard from it.
            main?.AllowKeyboard();
            // Whether it has the keyboard is seen to when the button is up, see above.
        }

        if (box?.TryGetPlatformHandle()?.Handle is { } over) KeepOffPrompts(box, over, down || pressed, hasPrompt);

        // Without a focus the keys go to the active window, so the two can differ.
        var focus = WindowWithFocus();
        var keys = WindowWithKeyboard();
        var owner = ProcessOf(keys);
        Grabs.NowWith(Watchdog.Find(owner));
        // A window of a connection that is not inside the main window is a prompt, whichever tab it belongs to.
        var root = RootOf(keys);
        var isPrompt = FrameRule.IsAway(root, IsFrame(root), Watchdog.Has(owner));
        var answered = Clicks.Answering is not 0 and var a && IsWindowVisible(a) != 0 ? a : 0;
        var isSecond = isPrompt && answered != 0 && root != answered;
        // The main window can be active for a moment before the focus is anywhere. That is not yet away from the prompt.
        Clicks.Focus(focus != 0 || isPrompt ? root : 0, now, isSecond);
        if (answered != 0 && root == answered && focus != 0) _inPrompt = focus;
        // Another prompt came while one is answered. The rest of what is typed belongs to the one that was clicked.
        if (isSecond && Clicks.Answering == answered)
        {
            Note("back to the prompt that is answered");
            TakenBack++;
            Grabbed(owner, now, root);
            Put(IsChild(answered, _inPrompt) != 0 ? _inPrompt : answered, inFront: true);
            // Read back. A prompt that nobody clicked must not be left with the keyboard: Enter would answer it.
            if (IsInOtherPrompt(answered, shell))
            {
                Put(Usable(shell), inFront: true);
                // Or a terminal in the main window gets the rest of what is typed, and sends it to its host.
                main?.KeepToFrame();
                if (IsInOtherPrompt(answered, shell)) Put(0);
            }
            return;
        }
        // One that cannot be plainly seen has no part in anything but losing the keyboard.
        if (isPrompt && Visible.Contains(root)) (_prompt, _promptOwner) = (root, owner);
        if (isPrompt)
        {
            var step = PromptRule.Next(Clicks.Answering == root, _refused == owner);
            if (step == PromptStep.Leave)
            {
                _refused = 0;
                // It has the keyboard rightly. Another prompt of the same process that takes it from this one does not.
                if (Watchdog.Find(owner) is { } answering) Grabs.Given(answering);
                Grabs.NowWith(null);
                return;
            }
            // A press that came after the buttons were read can be what gave it the keyboard: the next look knows.
            if (Late.Wait(GetAsyncKeyState(1), GetAsyncKeyState(2), Visible.Contains(root) && UnderPointer() == root))
            {
                Note("a prompt has the keyboard after a press that the next look sees");
                LookEvery(Often);
                return;
            }
            TakenBack++;
            // That a prompt gave the keyboard up is only believed at a later look: one that holds on can still be clicked.
            Grabbed(owner, now, root);
            Note(step == PromptStep.TakeBack ? "taking back from a prompt" : "escalating against a prompt");
            if (step == PromptStep.TakeBack)
            {
                // By the program itself and at once, as below for a window in the main window.
                Put(Usable(shell));
                GiveBack(shell);
            }
            else
            {
                // The normal way did not work, for example when the prompt has disabled the main window. Then no window gets the focus.
                // Not the main window while a search or a question of this program is open: that would give it to the connection.
                // A prompt that keeps resisting is not fought with everything at every look.
                var isDue = _pushed != owner || now - _pushedAt >= PushEvery;
                if (isDue) (_pushed, _pushedAt) = (owner, now);
                PutOrNowhere(Usable(shell), owner, inFront: isDue);
                if (isDue && _connection is { } theirs) AskForFocus(theirs);
            }
            (_refused, _raiseUntil) = (owner, Environment.TickCount64 + RaiseFor);
        }
        // Taking the keyboard back brings the main window forward. The prompt stays where it can be seen and clicked. Not
        // over another program, and a search or a question of this program stays above it, see Raise.
        if (Visible.Contains(_prompt) && Clicks.Answering != _prompt && Environment.TickCount64 < _raiseUntil && shell != 0 && IsIconic(shell) == 0 && IsOursInFront()) Raise(_prompt, shell);
        if (isPrompt) return;
        // A prompt of a connection does not belong to the main window, so nothing else keeps it above that one. Raised
        // without giving it the keyboard. Only while the person is at the main window itself: it must not come up over what
        // they are about to click in a search, a question or another program.
        if (box is null && shell != 0 && main is { FrontIsActive: true, HasOtherWindow: false } && IsIconic(shell) == 0)
            foreach (var prompt in Visible)
                if (IsBelow(prompt, shell)) Raise(prompt, shell);
        if (focus != 0) _refused = 0;

        if (Watchdog.Find(owner) is not { } holder) return;
        if (holder == _connection)
        {
            Grabs.Given(holder);
            return;
        }
        // A click into the remote screen that the person sees gives it the keyboard, and that is right.
        var isShown = main?.Current is RdpTab tab && tab.ProcessId == owner;
        // A press on the sidebar or a button is none into the picture.
        var isClicked = _onPicture && (down || pressedOn != 0) && !IsAsking;
        if (isShown && isClicked || IsRightlyInFront(main, owner, box is not null, hasPrompt))
        {
            Grabs.Given(holder);
            Grabs.NowWith(null);
            Note($"the picture keeps the keyboard, {(isClicked ? "it was clicked" : "the main window is active")}");
            (_connection, _return, _isInPicture) = (null, null, true);
            return;
        }
        Note("taking back from a connection");
        TakenBack++;
        // By the program itself and at once, also when a connection is then asked to take it: only so is it known that one
        // which has it after this took it again, and was not just waiting for another to take it.
        Grabbed(owner, now, root);
        PutOrNowhere(Usable(shell), owner);
        GiveBack(shell);
        // Nothing here can be clicked, so it is read back at once: one that grabs again right away counts again.
        Grabs.NowWith(Watchdog.Find(Owner()));
    }

    /// <summary>Puts a prompt directly above the main window, under whatever else is above that one.</summary>
    private static void Raise(nint prompt, nint shell)
    {
        const nint topmost = 0x8;
        var above = GetWindow(shell, Above);
        if (above == prompt) return;
        // After a window that stays on top, it would stay on top as well. Then the top of the others is directly above.
        SetWindowPos(prompt, above != 0 && (GetWindowLongPtrW(above, ExtendedStyle) & topmost) == 0 ? above : 0, 0, 0, 0, 0, OnlyRaise);
    }

    private static bool IsOursInFront()
    {
        var front = ProcessOf(GetForegroundWindow());
        return front == 0 || front == Environment.ProcessId || Watchdog.Has(front);
    }

    private static bool IsBelow(nint window, nint other)
    {
        for (var above = GetWindow(other, Above); above != 0; above = GetWindow(above, Above))
            if (above == window) return false;
        return true;
    }

    private static bool IsInOtherPrompt(nint answered, nint shell)
    {
        var keys = WindowWithKeyboard();
        var root = RootOf(keys);
        return root != answered && FrameRule.IsAway(root, root == shell || IsFrame(root), Watchdog.Has(ProcessOf(keys)));
    }

    /// <summary>One look while the search is open. True when it has closed.</summary>
    private static bool LookAtSearch(SearchWindow box, nint search, nint front, nint shell, nint pressedOn, bool hasPrompt)
    {
        var process = ProcessOf(front);
        var kind = front == 0 ? InFront.Nothing : front == search ? InFront.Search : process == Environment.ProcessId ? InFront.Own : Watchdog.Has(process) ? InFront.Connection : InFront.Other;
        // A menu of the text box is a window of its own that belongs to the search.
        var isElsewhere = pressedOn != 0 && ProcessOf(pressedOn) == Environment.ProcessId && pressedOn != search && GetWindow(pressedOn, OwnerOf) != search;
        if (kind != _seenInFront)
        {
            _seenInFront = kind;
            Note($"with the search open, in front is now: {kind}");
        }
        if (Rule.LookAtSearch(front, kind, isElsewhere, hasPrompt))
        {
            Note($"Hide of the search, called for {(isElsewhere ? "a click elsewhere" : "another program in front")}");
            _seenInFront = InFront.Nothing;
            box.Hide();
            return true;
        }
        // In doubt it stays and gets the keyboard back. A question of this program that is open keeps it.
        if (IsFrame(front))
        {
            Note("the search gets the keyboard back");
            (_window, _connection, _isInPicture, _return) = (search, null, false, null);
            Put(search, inFront: true);
        }
        return false;
    }

    /// <summary>
    /// A prompt under the search can be neither seen nor reached, so the search moves off it. Only its place changes: it is
    /// not activated, keeps its place among the windows, and the keyboard stays where it is. A prompt that it uncovers has to
    /// stand again before a press chooses it, see <see cref="PromptClicks.Uncovered"/>. Not while the pointer is on the search
    /// or a button is down: a click meant for the search would go to what it uncovers. It does not go under the pointer, and
    /// not more often than <see cref="SearchPlace.Moves"/> while it is open. It is not moved back.
    /// </summary>
    private static void KeepOffPrompts(SearchWindow box, nint search, bool isButtonDown, bool hasPrompt)
    {
        var area = stackalloc int[4];
        if (!hasPrompt || GetWindowRect(search, area) == 0)
        {
            box.SaysPrompt = false;
            return;
        }
        var its = new PlaceBox(area[0], area[1], area[2], area[3]);
        var prompts = Places.Where(p => PromptRule.KeepsSearchOff(p.Over.Select(ProcessOf), Environment.ProcessId, Watchdog.Has)).Select(p => new PlaceBox(p.Left, p.Top, p.Right, p.Bottom)).ToList();
        Point pointer;
        var monitor = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        const uint nearest = 2;
        if (box.Moved < SearchPlace.Moves && !isButtonDown && GetCursorPos(&pointer) != 0 && !its.Contains(pointer.X, pointer.Y)
            && MonitorFromRect(area, nearest) is not 0 and var on && GetMonitorInfoW(on, &monitor) != 0
            && SearchPlace.Away(its, prompts, new(monitor.WorkLeft, monitor.WorkTop, monitor.WorkRight, monitor.WorkBottom), (pointer.X, pointer.Y)) is var (x, y))
        {
            const uint onlyMove = 0x1 | 0x4 | 0x10;
            Note("the search moves off a prompt");
            if (SetWindowPos(search, 0, x, y, 0, 0, onlyMove) != 0)
            {
                Clicks.Uncovered(Environment.TickCount64);
                box.Moved++;
                its = new(x, y, x + its.Right - its.Left, y + its.Bottom - its.Top);
            }
        }
        box.SaysPrompt = prompts.Any(its.Overlaps);
    }

    /// <summary>
    /// When the process still has the keyboard, or has it again, no window gets the focus, also while the main window is
    /// disabled. Whether keys then stay away from the process depends on which window is active, see <see cref="Put"/>.
    /// </summary>
    private static void PutOrNowhere(nint window, int process, bool inFront = false)
    {
        Put(window, inFront);
        if (Owner() == process) Put(0);
    }

    /// <summary>To where the keyboard belongs.</summary>
    private static void GiveBack(nint shell)
    {
        var search = SearchHandle();
        switch (KeyboardRule.BackTo(search != 0, _connection is not null))
        {
            case KeyboardGoes.ToSearch:
                // Activated as well, or the main window is the active one and the search looks as if it were left.
                Put(search, inFront: true);
                break;
            case KeyboardGoes.ToConnection: AskForFocus(_connection!); break;
            default: Put(Usable(shell)); break;
        }
    }

    /// <summary>The window of this program that should have the keyboard.</summary>
    private static nint Usable(nint shell)
    {
        if (SearchHandle() is not 0 and var search && IsWindowEnabled(search) != 0) return search;
        // The window that had it can be closed or hidden by now. Windows would leave the keyboard where it is.
        if ((IsWindow(_window) == 0 || IsWindowVisible(_window) == 0 || IsWindowEnabled(_window) == 0 || ProcessOf(_window) != Environment.ProcessId) && shell != 0) _window = shell;
        return _window;
    }

    private static void PromptGone(MainWindow? main, nint shell)
    {
        Note("the known prompt is gone");
        Clicks.Closed(_prompt);
        // Not _refused: a process that makes a new prompt each time is still the one that lost the keyboard just now.
        _prompt = 0;
        var back = _return;
        _return = null;
        // It was answered: the window of the tab in front may be open again, also with another prompt elsewhere.
        main?.AllowKeyboard();
        // Never away from another program.
        var front = GetForegroundWindow();
        var process = ProcessOf(front);
        if (front != 0 && process != Environment.ProcessId && !Watchdog.Has(process)) return;
        Collect();
        var others = Visible.Count > 0;
        if (KeyboardRule.AfterAnswer(others, Rule.IsHeld, back is not null || _connection is not null) == KeyboardGoes.ToConnection) _connection ??= back;
        else if (others)
        {
            Note("another prompt is open, the keyboard goes to the window");
            _connection = null;
            Put(Usable(shell));
            main?.KeepToFrame();
            return;
        }
        // After a click into the picture that the person sees, the keyboard belongs there.
        var focus = WindowWithFocus();
        if (SearchHandle() == 0 && !Rule.IsHeld && _connection is null && main?.Current is RdpTab tab && focus != 0 && ProcessOf(focus) == tab.ProcessId && GetAncestor(focus, TopOfParents) == shell) return;
        GiveBack(shell);
        if (Rule.IsHeld) main?.KeepToFrame();
    }

    /// <summary>The prompts that can be seen now.</summary>
    private static void Collect()
    {
        Visible.Clear();
        Places.Clear();
        _hasHidden = false;
        _focusRoot = RootOf(WindowWithKeyboard());
        if (Watchdog.HasAny) EnumWindows(&Add, 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int Add(nint window, nint value)
    {
        if (IsWindowVisible(window) == 0 || !Watchdog.Has(ProcessOf(window))) return 1;
        // Not a window that cannot have the keyboard or has no size: nobody could answer that one.
        var area = stackalloc int[4];
        if ((GetWindowLongPtrW(window, ExtendedStyle) & NeverActive) == 0 && GetWindowRect(window, area) != 0 && area[2] > area[0] && area[3] > area[1])
        {
            var name = stackalloc char[64];
            var length = GetClassNameW(window, name, 64);
            if (PromptRule.IsPrompt((nuint)GetClassLongPtrW(window, ClassStyle), new string(name, 0, length), window == _focusRoot))
            {
                if (WhyHidden(window) is not null) _hasHidden = true;
                else
                {
                    Visible.Add(window);
                    var (over, isCovered) = Over(window, area);
                    Places.Add(new(window, area[0], area[1], area[2], area[3], over, isCovered));
                }
            }
        }
        return 1;
    }

    /// <summary>For the self-test: how many windows count as lying over this one.</summary>
    public static int WindowsOver(nint window)
    {
        var area = stackalloc int[4];
        return GetWindowRect(window, area) == 0 ? -1 : Over(window, area).Windows.Count;
    }

    /// <summary>
    /// Which windows lie over a part of this one, and whether those of this program leave nothing of it. A window of
    /// another program counts when it hides something, see <see cref="PromptRule.Covers"/>. That is asked last, and only
    /// about the few that overlap a prompt.
    /// </summary>
    private static (List<nint> Windows, bool IsCovered) Over(nint window, int* area)
    {
        var its = stackalloc int[4];
        var windows = new List<nint>();
        const int without = 4, nothing = 1;
        var isCovered = false;
        nint left = 0, one = 0;
        for (var above = GetWindow(window, Above); above != 0; above = GetWindow(above, Above))
            if (IsWindowVisible(above) != 0 && IsIconic(above) == 0 && GetWindowRect(above, its) != 0
                && its[0] < area[2] && its[2] > area[0] && its[1] < area[3] && its[3] > area[1])
            {
                if (ProcessOf(above) != Environment.ProcessId)
                {
                    var (width, height) = (Math.Min(its[2], area[2]) - Math.Max(its[0], area[0]), Math.Min(its[3], area[3]) - Math.Max(its[1], area[1]));
                    // Asked before anything else: most that touch only the edge are ruled out by this alone.
                    if (Math.Min(width, height) >= PromptRule.LeastOverlap && LookOf(above) is { } look && PromptRule.Covers(look, width, height)) windows.Add(above);
                    continue;
                }
                windows.Add(above);
                if (left == 0) (left, one) = (CreateRectRgn(area[0], area[1], area[2], area[3]), CreateRectRgn(0, 0, 0, 0));
                SetRectRgn(one, its[0], its[1], its[2], its[3]);
                isCovered = CombineRgn(left, left, one, without) == nothing;
            }
        if (left != 0) DeleteObject(left);
        if (one != 0) DeleteObject(one);
        return (windows, isCovered);
    }

    /// <summary>Why the person may not see this window as a prompt, or null, see <see cref="PromptRule.Hidden"/>.</summary>
    public static string? WhyHidden(nint window) => LookOf(window) is { } look ? PromptRule.Hidden(look) : "gone";

    private static WindowLook? LookOf(nint window)
    {
        var area = stackalloc int[4];
        if (GetWindowRect(window, area) == 0) return null;
        var (width, height) = (area[2] - area[0], area[3] - area[1]);
        uint key, flags;
        byte alpha;
        (byte, uint)? layer = GetLayeredWindowAttributes(window, &key, &alpha, &flags) != 0 ? (alpha, flags) : null;
        if (_region == 0) _region = CreateRectRgn(0, 0, 0, 0);
        var region = GetWindowRgn(window, _region);
        var box = stackalloc int[4];
        var isWhole = region != 0 && GetRgnBox(_region, box) != 0 && box[0] <= 0 && box[1] <= 0 && box[2] >= width && box[3] >= height;
        var isCloaked = IsCloaked(window);
        var monitor = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        var (across, down) = MonitorFromRect(area, 0) is not 0 and var most && GetMonitorInfoW(most, &monitor) != 0
            ? (Math.Min(area[2], monitor.Right) - Math.Max(area[0], monitor.Left), Math.Min(area[3], monitor.Bottom) - Math.Max(area[1], monitor.Top)) : (0, 0);
        return new(width, height, GetWindowLongPtrW(window, ExtendedStyle), layer, region, isWhole, isCloaked, across, down);
    }

    // Used again each time, for a copy of the region of a window. Like all of this class only on the thread of the main window.
    private static nint _region;

    /// <summary>The tab in front, when the pointer is over the picture of its connection.</summary>
    private static Tab? PictureUnderPointer(MainWindow? main)
    {
        Point point;
        // Also while it is still connecting and shows the sign-in screen of the server.
        if (main?.Current is not { State: not TabState.Ended } tab || GetCursorPos(&point) == 0) return null;
        var shell = Shell;
        var under = WindowFromPoint(point);
        if (tab is RdpTab { ProcessId: not 0, Holder: not 0 and var holder })
        {
            var area = stackalloc int[4];
            var isInArea = IsWindowVisible(holder) != 0 && GetWindowRect(holder, area) != 0 && point.X >= area[0] && point.X < area[2] && point.Y >= area[1] && point.Y < area[3];
            // The layout puts a window of its own between the place and the main window.
            var isAround = under != 0 && IsChild(under, holder) != 0 && (under == shell || IsChild(shell, under) != 0);
            return KeyboardRule.IsOnPicture(under == holder || IsChild(holder, under) != 0, isAround, isInArea, IsWindowEnabled(holder) != 0) ? tab : null;
        }
        // A terminal is drawn by the main window itself.
        if (tab is not SshTab { View: { IsEffectivelyVisible: true } view } || under != shell) return null;
        var from = view.PointToScreen(default);
        var to = view.PointToScreen(new Avalonia.Point(view.Bounds.Width, view.Bounds.Height));
        return point.X >= from.X && point.X < to.X && point.Y >= from.Y && point.Y < to.Y ? tab : null;
    }

    private static nint UnderPointer()
    {
        Point point;
        return GetCursorPos(&point) != 0 && WindowFromPoint(point) is not 0 and var window ? GetAncestor(window, TopOfParents) : 0;
    }

    // The innermost window under the pointer. Also one that is closed to input, which WindowFromPoint passes over.
    private static nint Innermost(nint top)
    {
        const uint skipInvisible = 0x1, skipTransparent = 0x4;
        Point at;
        if (GetCursorPos(&at) == 0) return 0;
        for (var window = top; ;)
        {
            var inside = at;
            var child = ScreenToClient(window, &inside) != 0 ? ChildWindowFromPointEx(window, inside, skipInvisible | skipTransparent) : 0;
            if (child == 0 || child == window) return window;
            window = child;
        }
    }

    private struct Point
    {
        public int X, Y;
    }

    private struct InputInfo
    {
        public uint Size, Time;
    }

    private struct MonitorInfo
    {
        public uint Size;
        public int Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
    }

    private struct GuiInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, Menu, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32", SetLastError = true)] private static partial nint SetFocus(nint window);
    [LibraryImport("user32")] private static partial nint SetActiveWindow(nint window);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32")] private static partial nint GetWindow(nint window, uint which);
    [LibraryImport("user32")] private static partial int IsIconic(nint window);
    [LibraryImport("user32")] private static partial int IsChild(nint parent, nint window);
    [LibraryImport("user32")] private static partial nint GetWindowLongPtrW(nint window, int which);
    [LibraryImport("user32")] private static partial int GetWindowRect(nint window, int* area);
    [LibraryImport("user32")] private static partial int GetClassNameW(nint window, char* name, int size);
    [LibraryImport("user32")] private static partial nint FindWindowExW(nint parent, nint after, nint windowClass, nint title);
    [LibraryImport("user32")] private static partial int EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> each, nint value);
    [LibraryImport("user32")] private static partial int GetGUIThreadInfo(uint thread, GuiInfo* info);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial short GetAsyncKeyState(int key);
    [LibraryImport("user32")] private static partial nint GetAncestor(nint window, uint flags);
    [LibraryImport("user32")] private static partial int IsWindow(nint window);
    [LibraryImport("user32")] private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32")] private static partial nint GetClassLongPtrW(nint window, int index);
    [LibraryImport("user32")] private static partial int IsWindowEnabled(nint window);
    [LibraryImport("user32")] private static partial int SetForegroundWindow(nint window);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static partial int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("user32")] private static partial int GetLayeredWindowAttributes(nint window, uint* key, byte* alpha, uint* flags);
    [LibraryImport("user32")] private static partial int GetWindowRgn(nint window, nint region);
    [LibraryImport("gdi32")] private static partial nint CreateRectRgn(int left, int top, int right, int bottom);
    [LibraryImport("gdi32")] private static partial int SetRectRgn(nint region, int left, int top, int right, int bottom);
    [LibraryImport("gdi32")] private static partial int CombineRgn(nint to, nint one, nint other, int how);
    [LibraryImport("gdi32")] private static partial int DeleteObject(nint item);
    [LibraryImport("user32")] private static partial nint MonitorFromRect(int* area, uint otherwise);
    [LibraryImport("user32")] private static partial int GetMonitorInfoW(nint monitor, MonitorInfo* info);
    [LibraryImport("user32")] private static partial int GetLastInputInfo(InputInfo* info);
    [LibraryImport("gdi32")] private static partial int GetRgnBox(nint region, int* box);
    [LibraryImport("dwmapi")] private static partial int DwmGetWindowAttribute(nint window, uint which, int* value, uint size);
    [LibraryImport("user32")] private static partial int GetCursorPos(Point* point);
    [LibraryImport("user32")] private static partial nint WindowFromPoint(Point point);
    [LibraryImport("user32")] private static partial int ScreenToClient(nint window, Point* point);
    [LibraryImport("user32")] private static partial int ClientToScreen(nint window, Point* point);
    [LibraryImport("user32")] private static partial int GetClientRect(nint window, int* area);
    [LibraryImport("user32")] private static partial nint ChildWindowFromPointEx(nint window, Point point, uint skip);
}
