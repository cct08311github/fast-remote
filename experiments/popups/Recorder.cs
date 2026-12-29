using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FastRemote.Rdp;
using FastRemote.WindowsCheck;

namespace PopupTry;

/// <summary>What is known of one top-level window. Times are those of Environment.TickCount64.</summary>
internal sealed class Window
{
    public nint Handle;
    public int Process, OwnerProcess;
    public string Name = "", Class = "", Title = "", OwnerClass = "", FirstText = "";
    public long Style, ExtendedStyle;
    public (int Left, int Top, int Right, int Bottom) Area;
    public long? Created, Shown, LastShown, Hidden, Destroyed, VisibleSince;
    /// <summary>The times in which it was plainly visible and that have ended.</summary>
    public List<(long From, long To)> Intervals = [];
    // The three below are of the time since the mark, set in the copies that Since gives.
    public long VisibleFor;
    /// <summary>When it first became plainly visible.</summary>
    public long? Appeared;
    /// <summary>A top-level window that was visible, larger than a point, not cloaked and on the screen.</summary>
    public bool Plain;
    /// <summary>It was later seen inside another window, whose class is that of its root then.</summary>
    public bool Moved;
    public string RootClass = "";
    public bool Front, ByHook, Existing, Unread, Captured, Connection;

    public bool IsConnectionWindow => Class == ConnectionWindow.ClassName;

    public Window Copy() => (Window)MemberwiseClone();
}

/// <summary>
/// Notes each top-level window of each other process: by the events of Windows on a thread with a message loop, and by a
/// look every 10 ms at what is visible, which adds what the events missed.
/// </summary>
internal sealed unsafe partial class Recorder : IDisposable
{
    private const uint Foreground = 3, Create = 0x8000, Destroy = 0x8001, Show = 0x8002, Hide = 0x8003;
    private const int MostPictures = 150;

    private static Recorder? _current;
    private readonly Lock _gate = new();
    private readonly List<Window> _all = [];
    private readonly Dictionary<nint, Window> _latest = [];
    private readonly HashSet<int> _connections = [];
    private readonly ConcurrentBag<Task> _captures = [];
    private readonly Thread _events, _looks;
    private readonly ManualResetEventSlim _ready = new();
    private readonly string _folder;
    private readonly string[] _secrets;
    private volatile bool _isOver;
    private uint _thread;
    private int _pictures;
    private string? _problem;

    public Recorder(string folder)
    {
        _folder = folder;
        _secrets = [.. Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase))
            .Select(k => Environment.GetEnvironmentVariable(k) ?? "").Where(v => v.Length > 0)];
        _current = this;
        // What is there already is noted first, so that it does not count as new later.
        Look(existing: true);
        _events = new Thread(Listen) { IsBackground = true, Name = "Window events" };
        _events.Start();
        _ready.Wait(10_000);
        if (_problem is not null) throw new InvalidOperationException(_problem);
        _looks = new Thread(() =>
        {
            for (; !_isOver; Thread.Sleep(10))
            {
                try { Look(existing: false); }
                catch (Exception problem) when (problem is not OutOfMemoryException) { Console.WriteLine($"    recorder, look: {problem.GetType().Name}: {problem.Message}"); }
            }
        }) { IsBackground = true, Name = "Window looks" };
        _looks.Start();
    }

    public long Mark() => Environment.TickCount64;

    /// <summary>Copies of the windows that were created or shown since the mark. What is visible still counts until now.</summary>
    public Window[] Since(long mark)
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            return [.. _all.Where(w => !w.Existing && (w.Created >= mark || w.Shown >= mark) || w.LastShown >= mark
                || w.VisibleSince >= mark || w.Intervals.Any(i => i.From >= mark)).Select(w =>
            {
                var copy = w.Copy();
                (long From, long To)[] times = copy.VisibleSince is { } since ? [.. w.Intervals, (since, now)] : [.. w.Intervals];
                var after = times.Where(i => i.To >= mark).ToArray();
                copy.Plain = after.Length > 0;
                copy.VisibleFor = after.Sum(i => Math.Max(0, i.To - Math.Max(i.From, mark)));
                copy.Appeared = times.Where(i => i.From >= mark).Select(i => (long?)i.From).FirstOrDefault();
                copy.Connection = _connections.Contains(copy.Process);
                return copy;
            })];
        }
    }

    /// <summary>Waits for the pictures and texts that are being taken.</summary>
    public void Settle()
    {
        Thread.Sleep(400);
        if (!Task.WaitAll([.. _captures], 30_000)) Console.WriteLine("    recorder: a capture did not end within 30 s");
    }

    public void Dispose()
    {
        _isOver = true;
        _looks.Join(5000);
        PostThreadMessageW(_thread, 0x12, 0, 0);
        _events.Join(5000);
        Settle();
        _current = null;
    }

    private void Listen()
    {
        _thread = GetCurrentThreadId();
        Message message;
        // Makes the queue of this thread before anything is posted to it.
        PeekMessageW(&message, 0, 0, 0, 0);
        var front = SetWinEventHook(Foreground, Foreground, 0, &OnEvent, 0, 0, 0);
        var windows = SetWinEventHook(Create, Hide, 0, &OnEvent, 0, 0, 0);
        if (front == 0 || windows == 0) _problem = "SetWinEventHook failed.";
        _ready.Set();
        while (GetMessageW(&message, 0, 0, 0) > 0) DispatchMessageW(&message);
        if (front != 0) UnhookWinEvent(front);
        if (windows != 0) UnhookWinEvent(windows);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnEvent(nint hook, uint kind, nint window, int thing, int child, uint thread, uint time)
    {
        // Only windows themselves: OBJID_WINDOW, no child object.
        if (thing != 0 || child != 0 || window == 0 || _current is not { } recorder) return;
        try
        {
            var now = Environment.TickCount64;
            // The time of the event is the lower half of the same clock.
            recorder.Happened(kind, window, thread, now - (uint)((uint)now - time));
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Console.WriteLine($"    recorder, event: {problem.GetType().Name}: {problem.Message}"); }
    }

    private void Happened(uint kind, nint handle, uint thread, long at)
    {
        uint process = 0;
        GetWindowThreadProcessId(handle, &process);
        var gone = process == 0;
        if (gone) process = ProcessOfThread(thread);
        if (process == Environment.ProcessId) return;
        lock (_gate)
        {
            // Noted also for a window that is inside another one: the main window moves the connection's window in.
            if (!gone && ClassOf(handle) == ConnectionWindow.ClassName) _connections.Add((int)process);
            _latest.TryGetValue(handle, out var window);
            if (kind == Create)
            {
                // The look can have been first.
                if (window is not { ByHook: false, Created: null, Destroyed: null } || window.Process != (int)process) window = null;
            }
            else if (window is not null && !gone && window.Process != (int)process) window = null;
            if (window is null)
            {
                if (!gone && GetAncestor(handle, 2) != handle) return;
                // Of a window that nothing is known of, its end says nothing.
                if (gone && kind is Hide or Destroy) return;
                window = Add(handle, (int)process);
            }
            window.ByHook = true;
            if (!gone)
            {
                Read(window);
                NoteRoot(window);
            }
            else if (window.Class.Length == 0) window.Unread = true;
            switch (kind)
            {
                case Create: window.Created ??= at; break;
                case Show:
                    window.Shown ??= at;
                    window.LastShown = at;
                    if (!gone && IsPlain(handle)) Seen(window, at);
                    break;
                case Hide: window.Hidden = at; Close(window, at); break;
                case Destroy: window.Destroyed = at; Close(window, at); break;
                case Foreground: window.Front = true; break;
            }
        }
    }

    private void Look(bool existing)
    {
        var front = GetForegroundWindow();
        for (var handle = FindWindowExW(0, 0, 0, 0); handle != 0; handle = FindWindowExW(0, handle, 0, 0))
        {
            if (IsWindowVisible(handle) == 0) continue;
            uint process = 0;
            if (GetWindowThreadProcessId(handle, &process) == 0 || process == Environment.ProcessId) continue;
            lock (_gate)
            {
                var now = Environment.TickCount64;
                if (!_latest.TryGetValue(handle, out var window) || window.Destroyed is not null || window.Process != (int)process)
                {
                    window = Add(handle, (int)process);
                    window.Existing = existing;
                    window.ByHook = existing;
                    Read(window);
                    window.Shown = existing ? 0 : now;
                    window.LastShown = window.Shown;
                }
                if (handle == front) window.Front = true;
                if (!IsPlain(handle)) continue;
                window.Shown ??= now;
                // It can get there without an event of showing, as when a window that was there gets a size.
                if (window.VisibleSince is null && !existing) window.LastShown = now;
                Seen(window, now);
            }
        }
        lock (_gate)
        {
            foreach (var window in _latest.Values)
                if (!window.Moved && window.Destroyed is null) NoteRoot(window);
            foreach (var window in _all)
                if (window.VisibleSince is not null && (IsWindow(window.Handle) == 0 || !IsPlain(window.Handle))) Close(window, Environment.TickCount64);
        }
    }

    private static void NoteRoot(Window window)
    {
        uint process = 0;
        // Gone, or the handle is another window by now.
        if (GetWindowThreadProcessId(window.Handle, &process) == 0 || process != window.Process) return;
        var root = GetAncestor(window.Handle, 2);
        if (root == 0 || root == window.Handle) return;
        (window.Moved, window.RootClass) = (true, ClassOf(root));
    }

    private Window Add(nint handle, int process)
    {
        var window = new Window { Handle = handle, Process = process, Name = NameOf((uint)process) };
        _all.Add(window);
        _latest[handle] = window;
        return window;
    }

    private void Read(Window window)
    {
        var handle = window.Handle;
        var kind = ClassOf(handle);
        if (kind.Length == 0)
        {
            if (window.Class.Length == 0) window.Unread = true;
            return;
        }
        window.Class = kind;
        if (kind == ConnectionWindow.ClassName) _connections.Add(window.Process);
        var text = stackalloc char[300];
        // Of another process this takes the title that Windows holds, without a message to the window.
        var length = GetWindowTextW(handle, text, 300);
        if (length > 0) window.Title = Redact(new string(text, 0, length));
        window.Style = GetWindowLongPtrW(handle, -16);
        window.ExtendedStyle = GetWindowLongPtrW(handle, -20);
        var area = stackalloc int[4];
        if (GetWindowRect(handle, area) != 0) window.Area = (area[0], area[1], area[2], area[3]);
        var owner = GetWindow(handle, 4);
        if (owner == 0) return;
        uint process = 0;
        GetWindowThreadProcessId(owner, &process);
        (window.OwnerClass, window.OwnerProcess) = (ClassOf(owner), (int)process);
    }

    private void Seen(Window window, long at)
    {
        window.VisibleSince ??= at;
        if (window.Captured || window.Existing || window.IsConnectionWindow) return;
        if (window.Class != "#32770" && !_connections.Contains(window.Process)) return;
        window.Captured = true;
        if (++_pictures > MostPictures) return;
        var number = _pictures;
        _captures.Add(Task.Run(() => Capture(window, number)));
    }

    private static void Close(Window window, long at)
    {
        if (window.VisibleSince is not { } since) return;
        window.Intervals.Add((since, Math.Max(since, at)));
        window.VisibleSince = null;
    }

    private void Capture(Window window, int number)
    {
        try
        {
            Thread.Sleep(300);
            var handle = window.Handle;
            if (IsWindow(handle) == 0 || !IsPlain(handle)) return;
            Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_folder, $"window-{number}.png"));
            var lines = new List<string>();
            var first = "";
            for (var child = FindWindowExW(handle, 0, 0, 0); child != 0 && first.Length == 0; child = FindWindowExW(handle, child, 0, 0))
                first = MainWindow.ReadText(child).ReplaceLineEndings(" ").Trim();
            DialogWatch.Write(handle, window.Process, line => lines.Add(Redact(line)));
            // A dialog that draws its parts itself has no child window with a text.
            if (first.Length == 0)
                first = lines.Select(l => l.Split('|', StringSplitOptions.TrimEntries)).Where(p => p.Length >= 4 && p[0].StartsWith("automation", StringComparison.Ordinal) && p[2].Length > 0 && p[2] != window.Title)
                    .Select(p => p[2]).FirstOrDefault() ?? "";
            lock (_gate) window.FirstText = Redact(first);
            File.WriteAllLines(Path.Combine(_folder, $"window-{number}.txt"), lines);
            foreach (var line in lines) Console.WriteLine($"    window {number}: {line}");
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Console.WriteLine($"    recorder, capture {number}: {problem.GetType().Name}: {problem.Message}"); }
    }

    public string Redact(string text)
    {
        foreach (var secret in _secrets) text = text.Replace(secret, "***", StringComparison.Ordinal);
        return text;
    }

    private static bool IsPlain(nint window)
    {
        // Inside another window it is part of that one, not a window of its own. GA_ROOT.
        if (IsWindowVisible(window) == 0 || GetAncestor(window, 2) != window) return false;
        var area = stackalloc int[4];
        if (GetWindowRect(window, area) == 0 || area[2] - area[0] <= 1 || area[3] - area[1] <= 1) return false;
        var cloaked = 0;
        if (DwmGetWindowAttribute(window, 14, &cloaked, 4) == 0 && cloaked != 0) return false;
        var (x, y) = (GetSystemMetrics(76), GetSystemMetrics(77));
        return area[2] > x && area[3] > y && area[0] < x + GetSystemMetrics(78) && area[1] < y + GetSystemMetrics(79);
    }

    private static string ClassOf(nint window)
    {
        var name = stackalloc char[256];
        return new string(name, 0, GetClassNameW(window, name, 256));
    }

    private static uint ProcessOfThread(uint thread)
    {
        var handle = OpenThread(0x800, 0, thread);
        if (handle == 0) return 0;
        var process = GetProcessIdOfThread(handle);
        CloseHandle(handle);
        return process;
    }

    /// <summary>The name of the program without ".exe", or "?" when the process cannot be asked any more.</summary>
    private static string NameOf(uint process)
    {
        var handle = OpenProcess(0x1000, 0, process);
        if (handle == 0) return "?";
        var path = stackalloc char[1000];
        uint size = 1000;
        var done = QueryFullProcessImageNameW(handle, 0, path, &size) != 0;
        CloseHandle(handle);
        return done ? Path.GetFileNameWithoutExtension(new string(path, 0, (int)size)) : "?";
    }

    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint W, L;
        public uint Time;
        public int X, Y;
    }

    [LibraryImport("user32")] private static partial nint SetWinEventHook(uint first, uint last, nint module, delegate* unmanaged[Stdcall]<nint, uint, nint, int, int, uint, uint, void> procedure, uint process, uint thread, uint flags);
    [LibraryImport("user32")] private static partial int UnhookWinEvent(nint hook);
    [LibraryImport("user32")] private static partial int GetMessageW(Message* message, nint window, uint first, uint last);
    [LibraryImport("user32")] private static partial int PeekMessageW(Message* message, nint window, uint first, uint last, uint remove);
    [LibraryImport("user32")] private static partial nint DispatchMessageW(Message* message);
    [LibraryImport("user32")] private static partial int PostThreadMessageW(uint thread, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial nint FindWindowExW(nint parent, nint after, nint windowClass, nint title);
    [LibraryImport("user32")] private static partial int IsWindow(nint window);
    [LibraryImport("user32")] private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial nint GetAncestor(nint window, uint which);
    [LibraryImport("user32")] private static partial nint GetWindow(nint window, uint which);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static partial int GetClassNameW(nint window, char* name, int size);
    [LibraryImport("user32")] private static partial int GetWindowTextW(nint window, char* text, int size);
    [LibraryImport("user32")] private static partial nint GetWindowLongPtrW(nint window, int index);
    [LibraryImport("user32")] private static partial int GetWindowRect(nint window, int* area);
    [LibraryImport("user32")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("dwmapi")] private static partial int DwmGetWindowAttribute(nint window, int attribute, int* value, int size);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32")] private static partial nint OpenThread(uint access, int inherit, uint thread);
    [LibraryImport("kernel32")] private static partial uint GetProcessIdOfThread(nint thread);
    [LibraryImport("kernel32")] private static partial nint OpenProcess(uint access, int inherit, uint process);
    [LibraryImport("kernel32")] private static partial int QueryFullProcessImageNameW(nint process, uint flags, char* path, uint* size);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
}
