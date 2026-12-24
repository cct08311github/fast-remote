using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using FastRemote.Core;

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
    private const uint TopOfParents = 2;
    // Without a new size or place, without activating, and without waiting for the other process.
    private const uint OnlyRaise = 0x1 | 0x2 | 0x10 | 0x4000;
    private static readonly DispatcherTimer Look = new(TimeSpan.FromMilliseconds(Often), DispatcherPriority.Input, (_, _) => Check());
    private static nint _window;
    private static RdpProcess? _connection;
    private static long _since;
    // The last prompt of Windows that had the keyboard or was clicked, the one that lost it just now, and the one that
    // the program last pushed itself in front of.
    private static nint _prompt, _refused, _pushed;
    private static int _promptOwner;
    private static readonly PromptClicks Clicks = new();
    private static readonly List<nint> Visible = [];
    private static long _raiseUntil, _pushedAt;

    /// <summary>How often a connection had the keyboard that should not have had it. For the page with the results.</summary>
    public static int TakenBack { get; private set; }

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
        Visible.Clear();
        if (Watchdog.HasAny) EnumWindows(&Collect, 0);
        var box = main?.SearchBox;
        var line = $"{what}; in front {Named(GetForegroundWindow())}; focus {Named(Focused())}; search {(box is not { IsVisible: true } ? "closed" : box.IsActive ? "active" : "not active")}; main window {(main?.IsActive == true ? "active" : "not active")}; known prompt {Named(_prompt)}{(_prompt != 0 && Clicks.Answering == _prompt ? " (clicked)" : "")}; visible prompts [{string.Join(", ", Visible.Select(Named))}]";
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
        (_window, _connection) = (handle.Handle, null);
        SetFocus(_window);
        Watch();
    }

    /// <summary>The keyboard is for the connection in the current tab.</summary>
    public static void There(RdpProcess connection)
    {
        Note("There");
        _connection = connection;
        connection.Send("focus");
        Watch();
    }

    /// <summary>The process that has the keyboard now, or 0.</summary>
    public static int Owner() => ProcessOf(Focused());

    /// <summary>The window that has the keyboard now, or 0. The self-test looks at it too.</summary>
    public static nint Focused()
    {
        var info = new GuiInfo { Size = (uint)sizeof(GuiInfo) };
        return GetGUIThreadInfo(0, &info) != 0 ? info.Focus : 0;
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
        Look.Interval = TimeSpan.FromMilliseconds(Often);
        Look.Start();
    }

    /// <summary>Whether a prompt of Windows that nobody has clicked is in front.</summary>
    public static bool IsPromptInFront()
    {
        var front = GetForegroundWindow();
        return front != 0 && front != Clicks.Answering && Watchdog.Has(ProcessOf(front));
    }

    /// <summary>A connection has ended. Nothing must be sent to it any more.</summary>
    public static void Forget(RdpProcess connection)
    {
        if (_connection == connection) _connection = null;
    }

    private static void Watch()
    {
        Clicks.Discard();
        _since = Environment.TickCount64;
        Look.Interval = TimeSpan.FromMilliseconds(Often);
        Look.Start();
    }

    private static void Check()
    {
        // Before the buttons are read: what is in this list was there before any press that the next look finds.
        Visible.Clear();
        if (Watchdog.HasAny) EnumWindows(&Collect, 0);
        // Read at every look, so that a press from long ago is not counted later.
        int left = GetAsyncKeyState(1), right = GetAsyncKeyState(2);
        var (down, pressed) = ((left | right) < 0, ((left | right) & 1) != 0);
        var now = Environment.TickCount64;
        Clicks.Buttons(down, pressed, down || pressed ? UnderPointer() : 0, now);
        Clicks.Saw(Visible);
        var main = (Application.Current as FastRemoteApp)?.Window;
        var shell = main?.TryGetPlatformHandle()?.Handle ?? 0;
        if (_prompt != 0 && (IsWindow(_prompt) == 0 || IsWindowVisible(_prompt) == 0 || ProcessOf(_prompt) != _promptOwner)) PromptGone(main, shell);

        var isFresh = Environment.TickCount64 - _since < OftenFor;
        if (!isFresh && !Watchdog.HasAny && _prompt == 0)
        {
            Clicks.Forget();
            Look.Stop();
            return;
        }
        // Prompts of Windows appear while a connection signs in, and one that was not clicked must not have the keyboard long.
        var isBusy = isFresh || _prompt != 0 && Clicks.Answering != _prompt || main?.Tabs.Any(t => t is RdpTab { ProcessId: not 0 } tab && (tab.State == TabState.Connecting || tab.IsAsking)) == true;
        Look.Interval = TimeSpan.FromMilliseconds(isBusy ? Often : Rarely);

        if (Clicks.TakeClick(now) is not 0 and var clicked)
        {
            (_prompt, _promptOwner, _refused) = (clicked, ProcessOf(clicked), 0);
            Note("a prompt was clicked");
            // What the person typed in the search stays in it for the next time.
            if (main?.SearchBox is { IsVisible: true } search)
            {
                Note("Hide of the search, called for the clicked prompt");
                search.Hide();
            }
            // The keyboard may have been taken back since the click. And Windows does not give it by itself to a window
            // that is in front already.
            if (GetAncestor(Focused(), TopOfParents) != clicked)
            {
                SetForegroundWindow(clicked);
                if (Focused() == 0) SetFocus(clicked);
            }
        }

        var focus = Focused();
        var owner = ProcessOf(focus);
        // A window of a connection that is not inside the main window is a prompt, whichever tab it belongs to.
        var root = focus == 0 ? 0 : GetAncestor(focus, TopOfParents);
        var isPrompt = root != 0 && root != shell && Watchdog.Has(owner);
        if (isPrompt) (_prompt, _promptOwner) = (root, owner);
        Clicks.Focus(root, now);
        if (isPrompt)
        {
            var step = PromptRule.Next(Clicks.Answering == root, _refused == root);
            if (step == PromptStep.Leave) { _refused = 0; return; }
            TakenBack++;
            Note(step == PromptStep.TakeBack ? "taking back from a prompt" : "escalating against a prompt");
            if (step == PromptStep.TakeBack) GiveBack(shell);
            else
            {
                // The normal way did not work, for example when the prompt has disabled the main window. Then keys go nowhere.
                // Not the main window while a search or a question of this program is open: that would give it to the connection.
                var mine = Usable(shell);
                // A prompt that keeps resisting is not fought with everything at every look.
                var isDue = _pushed != root || now - _pushedAt >= PushEvery;
                if (isDue) (_pushed, _pushedAt) = (root, now);
                if (isDue) SetForegroundWindow(mine);
                SetFocus(mine);
                if (GetAncestor(Focused(), TopOfParents) == root) SetFocus(0);
                if (isDue) _connection?.Send("focus");
            }
            (_refused, _raiseUntil) = (root, Environment.TickCount64 + RaiseFor);
        }
        // Taking the keyboard back brings the main window forward. The prompt stays where it can be seen and clicked.
        if (_prompt != 0 && Clicks.Answering != _prompt && Environment.TickCount64 < _raiseUntil) SetWindowPos(_prompt, 0, 0, 0, 0, 0, OnlyRaise);
        if (isPrompt) return;
        if (focus != 0) _refused = 0;

        if (owner == 0 || owner == _connection?.Id || !Watchdog.Has(owner)) return;
        // A click into the remote screen that the person sees gives it the keyboard, and that is right.
        // Without a click only while the main window is in front: with a search or a question open, the typing is meant for that.
        var isShown = main?.Current is RdpTab tab && tab.ProcessId == owner;
        if (isShown && (down || !isFresh && main!.IsActive))
        {
            Note($"the picture keeps the keyboard, {(down ? "a button is down" : "the main window is active")}");
            _connection = null;
            return;
        }
        Note("taking back from a connection");
        TakenBack++;
        GiveBack(shell);
    }

    /// <summary>To where the keyboard belongs.</summary>
    private static void GiveBack(nint shell)
    {
        if (_connection is { } right) { right.Send("focus"); return; }
        SetFocus(Usable(shell));
    }

    /// <summary>The window of this program that should have the keyboard.</summary>
    private static nint Usable(nint shell)
    {
        // The window that had it can be closed or hidden by now. Windows would leave the keyboard where it is.
        if ((IsWindow(_window) == 0 || IsWindowVisible(_window) == 0 || IsWindowEnabled(_window) == 0) && shell != 0) _window = shell;
        return _window;
    }

    private static void PromptGone(MainWindow? main, nint shell)
    {
        Note("the known prompt is gone");
        Clicks.Closed(_prompt);
        (_prompt, _refused) = (0, 0);
        // Never away from another program.
        var front = GetForegroundWindow();
        var process = ProcessOf(front);
        if (front != 0 && process != Environment.ProcessId && !Watchdog.Has(process)) return;
        // After a click into the picture that the person sees, the keyboard belongs there.
        var focus = Focused();
        if (_connection is null && main?.Current is RdpTab tab && focus != 0 && ProcessOf(focus) == tab.ProcessId && GetAncestor(focus, TopOfParents) == shell) return;
        GiveBack(shell);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int Collect(nint window, nint value)
    {
        if (IsWindowVisible(window) != 0 && Watchdog.Has(ProcessOf(window))) Visible.Add(window);
        return 1;
    }

    private static nint UnderPointer()
    {
        Point point;
        return GetCursorPos(&point) != 0 && WindowFromPoint(point) is not 0 and var window ? GetAncestor(window, TopOfParents) : 0;
    }

    private struct Point
    {
        public int X, Y;
    }

    private struct GuiInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, Menu, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32")] private static partial nint SetFocus(nint window);
    [LibraryImport("user32")] private static partial int GetClassNameW(nint window, char* name, int size);
    [LibraryImport("user32")] private static partial int EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> each, nint value);
    [LibraryImport("user32")] private static partial int GetGUIThreadInfo(uint thread, GuiInfo* info);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial short GetAsyncKeyState(int key);
    [LibraryImport("user32")] private static partial nint GetAncestor(nint window, uint flags);
    [LibraryImport("user32")] private static partial int IsWindow(nint window);
    [LibraryImport("user32")] private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32")] private static partial int IsWindowEnabled(nint window);
    [LibraryImport("user32")] private static partial int SetForegroundWindow(nint window);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static partial int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32")] private static partial int GetCursorPos(Point* point);
    [LibraryImport("user32")] private static partial nint WindowFromPoint(Point point);
}
