using System.Runtime.InteropServices;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>
/// A plain window on a thread of its own, in place of the real main window. It notes how long its thread stands still,
/// because that is what a person feels when a connection inside it hangs.
/// </summary>
internal sealed unsafe partial class MainWindow : IDisposable
{
    private static MainWindow? _current;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _open = new();
    private long _lastBeat;
    private long _longestStop;
    // Only used on the thread of the window.
    private readonly List<nint> _places = [];
    public nint Handle { get; private set; }
    public uint ThreadId { get; private set; }
    public int KeysSeen;
    public int CharsSeen;
    /// <summary>At how many changes the keyboard had to be taken back more than once.</summary>
    public volatile int Retried;
    public volatile string LastTake = "";
    // The changes that were asked for with Give, and the last of them that has been carried out.
    private int _asked;
    private volatile int _done;

    public MainWindow(int width, int height)
    {
        _current = this;
        _thread = new Thread(() => Run(width, height)) { IsBackground = true, Name = "Main window" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _open.Wait();
    }

    /// <summary>The longest time in milliseconds that the thread stood still since the last call.</summary>
    public long LongestStop()
    {
        var running = Environment.TickCount64 - Interlocked.Read(ref _lastBeat);
        return Math.Max(running, Interlocked.Exchange(ref _longestStop, 0));
    }

    /// <summary>Takes the keyboard back, and closes the windows of all connections to input.</summary>
    public void TakeFocus() => PostMessageW(Handle, 0x8001, 0, 0);

    /// <summary>A window for one connection inside this one, like the program makes for each tab. It starts closed to input.</summary>
    public nint AddHolder(int x, int y, int width, int height) => SendMessageW(Handle, 0x8002, (nint)((uint)x | (long)y << 32), (nint)((uint)width | (long)height << 32));

    /// <summary>An edit box in this window, as one that a person types into.</summary>
    public nint AddEdit(int x, int y, int width, int height) => SendMessageW(Handle, 0x8004, (nint)((uint)x | (long)y << 32), (nint)((uint)width | (long)height << 32));

    /// <summary>Puts this window in front with the keyboard in that box.</summary>
    public void Type(nint edit)
    {
        var (x, y) = Corner(edit);
        Click(x + 10, y + 10);
        SendMessageW(Handle, 0x8005, edit, 0);
    }

    public static void Clear(nint edit)
    {
        fixed (char* nothing = "") SendMessageW(edit, 0xC, 0, (nint)nothing);
    }

    /// <summary>A window for one connection as the program leaves it for a tab behind: closed to input and hidden.</summary>
    public static void Behind(nint place)
    {
        EnableWindow(place, 0);
        ShowWindow(place, 0);
    }

    public static string TextOf(nint window)
    {
        var text = stackalloc char[200];
        return new string(text, 0, (int)SendMessageW(window, 0xD, 200, (nint)text));
    }

    /// <summary>
    /// Opens one of those windows to input and closes the others. Done when this returns: asked while another change runs,
    /// it is carried out after that one. False when that took too long.
    /// </summary>
    public bool Give(nint place)
    {
        var number = Interlocked.Increment(ref _asked);
        SendMessageW(Handle, 0x8003, place, number);
        return SpinWait.SpinUntil(() => _done >= number, 5000);
    }

    public static bool IsOpen(nint place) => IsWindowEnabled(place) != 0;

    private void Run(int width, int height)
    {
        ThreadId = GetCurrentThreadId();
        fixed (char* name = "FastRemote.Check", title = "Main window")
        {
            var windowClass = new WindowClass { Size = (uint)sizeof(WindowClass), Procedure = &Procedure, Name = name, Background = 6 };
            RegisterClassExW(&windowClass);
            Handle = CreateWindowExW(0, name, title, 0x10CF0000 | 0x02000000, 20, 20, width, height, 0, 0, 0, 0);
        }
        SetTimer(Handle, 1, 10, 0);
        _lastBeat = Environment.TickCount64;
        SetForegroundWindow(Handle);
        _open.Set();
        Message message;
        while (GetMessageW(&message, 0, 0, 0) > 0)
        {
            Beat();
            // So that what is typed reaches an edit box as characters.
            TranslateMessage(&message);
            DispatchMessageW(&message);
            Beat();
        }
    }

    private void Beat()
    {
        var now = Environment.TickCount64;
        var stop = now - Interlocked.Exchange(ref _lastBeat, now);
        if (stop > Interlocked.Read(ref _longestStop)) Interlocked.Exchange(ref _longestStop, stop);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint Procedure(nint window, uint message, nint w, nint l)
    {
        switch (message)
        {
            // The same order as in the program, by the same code.
            case 0x8001 or 0x8003:
                if (message == 0x8003) _current!.Move(window, w, (int)l);
                else _current!.Move(window, 0, Volatile.Read(ref _current._asked));
                return 0;
            case 0x8002: return _current!.MakePlace(window, (int)w, (int)(w >> 32), (int)l, (int)(l >> 32));
            case 0x8004: return _current!.MakeEdit(window, (int)w, (int)(w >> 32), (int)l, (int)(l >> 32));
            case 0x8005: SetFocus(w); return 0;
            case 0x100: Interlocked.Increment(ref _current!.KeysSeen); return 0;
            case 0x102: Interlocked.Increment(ref _current!.CharsSeen); break;
            case 0x2: PostQuitMessage(0); return 0;
        }
        return DefWindowProcW(window, message, w, l);
    }

    private void Move(nint window, nint open, int number)
    {
        var after = $"right after closing the windows:";
        KeyboardMove.Do(window, open, isOvertaken =>
            {
                foreach (var place in _places)
                {
                    if (place != open) EnableWindow(place, 0);
                    if (isOvertaken()) return;
                }
                after += $" the focus was with {Describe(window)}";
            },
            () => { if (open != 0) EnableWindow(open, 1); }, () => window, step => after += $", {step}, then the focus was with {Describe(window)}", (moved, wasRetried) =>
            {
                if (wasRetried) Retried++;
                // For a wrong turn: what had the keyboard at each step of the last change.
                LastTake = $"{after}{(moved == Moved.Kept ? "; A CONNECTION KEPT IT" : "")}";
                _done = number;
            });
    }

    private static string Describe(nint window)
    {
        var (focus, process) = Focus();
        return $"process {process} {(focus == window ? "(this window)" : ClassOf(focus))}";
    }

    private nint MakeEdit(nint parent, int x, int y, int width, int height)
    {
        const uint childVisibleBorder = 0x40000000 | 0x10000000 | 0x00800000;
        fixed (char* kind = "EDIT")
            return CreateWindowExW(0, kind, null, childVisibleBorder, x, y, width, height, parent, 0, 0, 0);
    }

    private nint MakePlace(nint parent, int x, int y, int width, int height)
    {
        const uint childVisibleDisabled = 0x40000000 | 0x10000000 | 0x08000000 | 0x02000000 | 0x04000000;
        nint place;
        fixed (char* kind = "STATIC")
            place = CreateWindowExW(0, kind, kind, childVisibleDisabled, x, y, width, height, parent, 0, 0, 0);
        _places.Add(place);
        return place;
    }

    public void Dispose()
    {
        PostMessageW(Handle, 0x10, 0, 0);
        _thread.Join(5000);
    }

    /// <summary>The visible windows of any program with this process name.</summary>
    public static List<nint> ShownBy(string process) => Shown(number =>
    {
        try
        {
            using var owner = System.Diagnostics.Process.GetProcessById((int)number);
            return owner.ProcessName == process;
        }
        // The process ended in the meantime.
        catch (Exception problem) when (problem is ArgumentException or InvalidOperationException) { return false; }
    });

    /// <summary>The visible top-level windows of one process.</summary>
    public static List<nint> ShownOfProcess(int process) => Shown(number => number == process);

    private static List<nint> Shown(Func<uint, bool> isWanted)
    {
        List<nint> all = [];
        for (var window = FindWindowExW(0, 0, 0, 0); window != 0; window = FindWindowExW(0, window, 0, 0))
        {
            uint number = 0;
            if (IsWindowVisible(window) != 0 && GetWindowThreadProcessId(window, &number) != 0 && isWanted(number)) all.Add(window);
        }
        return all;
    }

    /// <summary>The visible and enabled buttons anywhere inside a window, also of another process.</summary>
    public static List<nint> Buttons(nint window)
    {
        List<nint> all = [];
        for (var child = FindWindowExW(window, 0, 0, 0); child != 0; child = FindWindowExW(window, child, 0, 0))
        {
            if (ClassOf(child) == "Button" && IsShown(child) && IsOpen(child)) all.Add(child);
            all.AddRange(Buttons(child));
        }
        return all;
    }

    /// <summary>The text of a control of another process, which GetWindowText does not read.</summary>
    public static string ReadText(nint window)
    {
        var text = stackalloc char[200];
        nint length = 0;
        const uint getText = 0x000D, abortIfHung = 2;
        SendMessageTimeoutW(window, getText, 200, (nint)text, abortIfHung, 1000, &length);
        return new string(text, 0, (int)length);
    }

    public static bool IsShown(nint window) => IsWindowVisible(window) != 0;

    public static (int X, int Y) Middle(nint window)
    {
        var area = stackalloc int[4];
        GetWindowRect(window, area);
        return ((area[0] + area[2]) / 2, (area[1] + area[3]) / 2);
    }

    /// <summary>Whether this window is what a click at this place of the screen reaches.</summary>
    public static bool IsAt(nint window, int x, int y) => WindowFromPoint((uint)x | (long)y << 32) == window;

    /// <summary>Puts a window above all others, without activating or moving it.</summary>
    public static void Raise(nint window)
    {
        const nint topmost = -1;
        const uint noSize = 0x1, noMove = 0x2, noActivate = 0x10;
        SetWindowPos(window, topmost, 0, 0, 0, 0, noSize | noMove | noActivate);
    }

    /// <summary>The window that has the keyboard, and the process that it belongs to.</summary>
    public static (nint Window, uint Process) Focus()
    {
        var info = new GuiInfo { Size = (uint)sizeof(GuiInfo) };
        GetGUIThreadInfo(0, &info);
        uint process = 0;
        if (info.Focus != 0) GetWindowThreadProcessId(info.Focus, &process);
        return (info.Focus, process);
    }

    /// <summary>The window that gets what is typed, also when it is only active and has no focus, and its process. As the program sees it.</summary>
    public static (nint Window, uint Process) Keyboard()
    {
        var info = new GuiInfo { Size = (uint)sizeof(GuiInfo) };
        if (GetGUIThreadInfo(0, &info) == 0) info = default;
        var window = KeysGo.To(info.Focus, info.Active, info.Focus == 0 && info.Active == 0 ? GetForegroundWindow() : 0);
        uint process = 0;
        if (window != 0) GetWindowThreadProcessId(window, &process);
        return (window, process);
    }

    public static (int X, int Y) Corner(nint window)
    {
        var point = stackalloc int[2];
        ClientToScreen(window, point);
        return (point[0], point[1]);
    }

    public static (int Width, int Height) Size(nint window)
    {
        var area = stackalloc int[4];
        GetClientRect(window, area);
        return (area[2], area[3]);
    }

    public static string ClassOf(nint window)
    {
        var name = stackalloc char[100];
        return new string(name, 0, GetClassNameW(window, name, 100));
    }

    /// <summary>The window in front, and its process.</summary>
    public static string Front()
    {
        uint process = 0;
        var window = GetForegroundWindow();
        if (window != 0) GetWindowThreadProcessId(window, &process);
        return $"{(window == 0 ? "nothing" : ClassOf(window))} of {process}";
    }

    /// <summary>Presses Ctrl+Shift+K like a keyboard does, for whichever window has the focus.</summary>
    public static void PressSearch() => Chord(0x11, 0x10, 0x4B);

    public static void PressFullSearch() => Chord(0x11, 0x12, 0x20);

    /// <summary>Presses Ctrl+Alt+Break, which leaves full screen.</summary>
    public static void PressBreak() => Chord(0x11, 0x12, 0x13);

    /// <summary>Presses Ctrl+Tab, which goes to the next tab.</summary>
    public static void PressNextTab() => Chord(0x11, 0x09);

    private static void Chord(params byte[] keys)
    {
        foreach (var key in keys) { keybd_event(key, (byte)MapVirtualKeyW(key, 0), 0, 0); Thread.Sleep(40); }
        foreach (var key in keys.Reverse()) { keybd_event(key, (byte)MapVirtualKeyW(key, 0), 2, 0); Thread.Sleep(40); }
    }

    /// <summary>Clicks the left button at a place on the screen, as a mouse does.</summary>
    public static void Click(int x, int y)
    {
        SetCursorPos(x, y);
        Thread.Sleep(100);
        const uint down = 0x2, up = 0x4;
        Send(new Input { MouseFlags = down });
        Thread.Sleep(100);
        Send(new Input { MouseFlags = up });
        Thread.Sleep(100);
    }

    /// <summary>
    /// Shows a window of this program, which is another one for the program under test, and clicks it, so that it really is
    /// in front. Disposing takes it away.
    /// </summary>
    public static IDisposable ShowOther(int x, int y)
    {
        var shown = new ManualResetEventSlim();
        uint id = 0;
        var thread = new Thread(() =>
        {
            // A static control takes clicks only with SS_NOTIFY.
            const uint popupVisible = 0x80000000 | 0x10000000, notify = 0x100, topmost = 0x8, quit = 0x12;
            nint window;
            fixed (char* kind = "STATIC")
                window = CreateWindowExW(topmost, kind, kind, popupVisible | notify, x, y, 200, 120, 0, 0, 0, 0);
            id = GetCurrentThreadId();
            shown.Set();
            Message message;
            while (GetMessageW(&message, 0, 0, 0) > 0 && message.Id != quit) DispatchMessageW(&message);
            DestroyWindow(window);
        }) { IsBackground = true };
        thread.Start();
        shown.Wait(5000);
        Thread.Sleep(100);
        Click(x + 100, y + 60);
        return new Other(() =>
        {
            PostThreadMessageW(id, 0x12, 0, 0);
            thread.Join(5000);
        });
    }

    private sealed class Other(Action end) : IDisposable
    {
        public void Dispose() => end();
    }

    /// <summary>Presses Enter like a keyboard does, for whichever window has the focus.</summary>
    public static void PressEnter() => Press(0x0D);

    /// <summary>Presses a key like a keyboard does, for whichever window has the focus.</summary>
    public static void Press(ushort key)
    {
        const uint keyboard = 1, up = 2;
        var scan = (ushort)MapVirtualKeyW(key, 0);
        Send(new Input { Type = keyboard, Key = key, Scan = scan });
        Thread.Sleep(60);
        Send(new Input { Type = keyboard, Key = key, Scan = scan, KeyFlags = up });
        Thread.Sleep(100);
    }

    private static void Send(Input input)
    {
        if (SendInput(1, &input, sizeof(Input)) != 1) Console.WriteLine("    Windows did not take the input.");
    }

    /// <summary>INPUT on a 64-bit Windows: the kind, and from byte 8 either MOUSEINPUT or KEYBDINPUT.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint KeyFlags;
        [FieldOffset(20)] public uint MouseFlags;
    }

    private struct WindowClass
    {
        public uint Size, Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public char* Menu, Name;
        public nint SmallIcon;
    }

    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint W, L;
        public uint Time;
        public int X, Y;
    }

    private struct GuiInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, Menu, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32")] private static partial ushort RegisterClassExW(WindowClass* windowClass);
    [LibraryImport("user32")] private static partial nint CreateWindowExW(uint extended, char* windowClass, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] private static partial nint DefWindowProcW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial int GetMessageW(Message* message, nint window, uint first, uint last);
    [LibraryImport("user32")] private static partial nint DispatchMessageW(Message* message);
    [LibraryImport("user32")] private static partial int TranslateMessage(Message* message);
    [LibraryImport("user32")] private static partial int ShowWindow(nint window, int how);
    [LibraryImport("user32")] public static partial int PostMessageW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial void PostQuitMessage(int code);
    [LibraryImport("user32")] private static partial nint SetTimer(nint window, nint id, uint milliseconds, nint callback);
    [LibraryImport("user32", SetLastError = true)] private static partial nint SetFocus(nint window);
    [LibraryImport("user32")] private static partial int SetForegroundWindow(nint window);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static partial int GetGUIThreadInfo(uint thread, GuiInfo* info);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial nint FindWindowExW(nint parent, nint after, nint windowClass, nint title);
    [LibraryImport("user32")] private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32")] private static partial int ClientToScreen(nint window, int* point);
    [LibraryImport("user32")] private static partial int GetClientRect(nint window, int* area);
    [LibraryImport("user32")] private static partial int GetClassNameW(nint window, char* name, int size);
    [LibraryImport("user32")] private static partial void keybd_event(byte key, byte scan, uint flags, nint extra);
    [LibraryImport("user32")] private static partial uint MapVirtualKeyW(uint code, uint kind);
    [LibraryImport("user32")] private static partial nint SendMessageW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial int EnableWindow(nint window, int enable);
    [LibraryImport("user32")] private static partial int IsWindowEnabled(nint window);
    [LibraryImport("user32")] private static partial int SetCursorPos(int x, int y);
    [LibraryImport("user32")] private static partial uint SendInput(uint count, Input* inputs, int size);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32")] private static partial int PostThreadMessageW(uint thread, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial int DestroyWindow(nint window);
    // A POINT is passed in one register, x in its lower half.
    [LibraryImport("user32")] private static partial nint WindowFromPoint(long point);
    [LibraryImport("user32")] private static partial int GetWindowRect(nint window, int* area);
    [LibraryImport("user32")] private static partial int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32")] private static partial nint SendMessageTimeoutW(nint window, uint message, nint w, nint l, uint how, uint milliseconds, nint* result);
}
