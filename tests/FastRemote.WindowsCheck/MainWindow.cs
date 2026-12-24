using System.Runtime.InteropServices;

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
    public volatile string LastTake = "";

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

    /// <summary>Opens one of those windows to input and closes the others. Done when this returns.</summary>
    public void Give(nint place) => SendMessageW(Handle, 0x8003, place, 0);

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
            // The same order as in the program: first take the keyboard back, then change who may have it.
            case 0x8001 or 0x8003:
                SetFocus(window);
                var taken = Focus();
                foreach (var place in _current!._places) EnableWindow(place, message == 0x8003 && place == w ? 1 : 0);
                var closed = Focus();
                // For a wrong turn: whether a connection got the keyboard before its window was closed to input, or after.
                _current.LastTake = $"right after SetFocus it was with process {taken.Process} {(taken.Window == window ? "(this window)" : ClassOf(taken.Window))}, right after closing the windows with {closed.Process} {(closed.Window == window ? "(this window)" : ClassOf(closed.Window))}";
                return 0;
            case 0x8002: return _current!.MakePlace(window, (int)w, (int)(w >> 32), (int)l, (int)(l >> 32));
            case 0x100: Interlocked.Increment(ref _current!.KeysSeen); return 0;
            case 0x2: PostQuitMessage(0); return 0;
        }
        return DefWindowProcW(window, message, w, l);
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

    /// <summary>The window that has the keyboard, and the process that it belongs to.</summary>
    public static (nint Window, uint Process) Focus()
    {
        var info = new GuiInfo { Size = (uint)sizeof(GuiInfo) };
        GetGUIThreadInfo(0, &info);
        uint process = 0;
        if (info.Focus != 0) GetWindowThreadProcessId(info.Focus, &process);
        return (info.Focus, process);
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
    public static void PressSearch()
    {
        byte[] keys = [0x11, 0x10, 0x4B];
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

    /// <summary>Presses Enter like a keyboard does, for whichever window has the focus.</summary>
    public static void PressEnter()
    {
        const uint keyboard = 1, up = 2;
        const ushort enter = 0x0D;
        var scan = (ushort)MapVirtualKeyW(enter, 0);
        Send(new Input { Type = keyboard, Key = enter, Scan = scan });
        Thread.Sleep(60);
        Send(new Input { Type = keyboard, Key = enter, Scan = scan, KeyFlags = up });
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
    [LibraryImport("user32")] public static partial int PostMessageW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial void PostQuitMessage(int code);
    [LibraryImport("user32")] private static partial nint SetTimer(nint window, nint id, uint milliseconds, nint callback);
    [LibraryImport("user32")] private static partial nint SetFocus(nint window);
    [LibraryImport("user32")] private static partial int SetForegroundWindow(nint window);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static partial int GetGUIThreadInfo(uint thread, GuiInfo* info);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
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
}
