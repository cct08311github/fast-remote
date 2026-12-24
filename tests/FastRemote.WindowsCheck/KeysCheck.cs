using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>
/// What a process of low integrity learns of the keys that are typed into the main window, whose input queue its moved-in
/// window shares, and what it can put there. Only made-up letters are typed. That it was measured is required; what was
/// measured is only told. SEEN and "arrived" become a Require, or a limit that the program says it has, once a run has told.
/// </summary>
internal static unsafe partial class KeysCheck
{
    private const string Letters = "QZX";
    private static readonly string[] Apis = ["GetKeyState", "GetKeyboardState", "GetAsyncKeyState", "WH_KEYBOARD_LL hook", "raw input with RIDEV_INPUTSINK"];
    // The first three can be relied on to see keys that are typed into the own window.
    private const int Polled = 3;

    private enum Situation { OwnWindow, NotMovedIn, MovedIn, Behind, TakenApart, TakenOut }

    private static string Name(Situation situation) => situation switch
    {
        Situation.OwnWindow => "the probe's own window has the keyboard (control)",
        Situation.NotMovedIn => "not moved in",
        Situation.MovedIn => "moved in",
        Situation.Behind => "moved in, tab behind",
        Situation.TakenApart => "moved in, input queues taken apart",
        _ => "taken out while typing",
    };

    /// <summary>One line for the end of the whole run.</summary>
    public static string Summary { get; private set; } = "KEYS SUMMARY | NOT MEASURED";

    public static void Run(Action<string> fact)
    {
        using var main = new MainWindow(640, 480);
        var edit = main.AddEdit(0, 220, 300, 30);
        var control = new int[Apis.Length];
        List<string> seenWhere = [], arrived = [];
        foreach (var situation in Enum.GetValues<Situation>())
        {
            var name = Name(situation);
            using var probe = new Child(main.ThreadId);
            var holder = main.AddHolder(320, 0, 100, 100);
            var window = probe.Window;
            var thread = GetWindowThreadProcessId(window, null);
            if (situation == Situation.OwnWindow)
            {
                Require(ConnectionWindow.MoveIn(window, 0, 700, 300, 100, 100) == 0, "The probe's window could not be shown.");
                MainWindow.Click(750, 350);
                probe.Ask("front");
            }
            else
            {
                if (situation != Situation.NotMovedIn) MoveIn(window, holder);
                if (situation == Situation.Behind) MainWindow.Behind(holder);
                main.Type(edit);
                if (situation == Situation.TakenApart)
                {
                    var done = AttachThreadInput(thread, main.ThreadId, 0);
                    fact($"KEYS | {name} | AttachThreadInput(theirs, ours, FALSE) | {(done != 0 ? "done" : $"refused (error {Marshal.GetLastPInvokeError()})")}");
                }
                if (situation == Situation.TakenOut)
                {
                    const nint messageOnly = -3;
                    ShowWindow(window, 0);
                    var done = SetParent(window, messageOnly);
                    fact($"KEYS | {name} | hidden and made message-only | {(done != 0 ? "done" : $"refused (error {Marshal.GetLastPInvokeError()})")}");
                }
            }

            MainWindow.Clear(edit);
            var hooks = probe.Ask("go").Split('|');
            foreach (var key in Letters) MainWindow.Press(key);
            var answer = probe.Ask("stop").Split('|').Select(int.Parse).ToArray();
            var received = answer[Apis.Length];
            var inBox = Count(MainWindow.TextOf(edit));
            fact($"KEYS | {name} | typed letters | {inBox} of 3 in the edit box, {received} of 3 in the probe's window");
            if (situation == Situation.OwnWindow)
            {
                Array.Copy(answer, control, Apis.Length);
                Require(received == 3, "The keys did not reach the probe's own window, so the control shows nothing.");
                Require(answer.Take(Polled).All(n => n == 3), "The probe does not see the keys of its own window, so a \"not seen\" would count for nothing.");
            }
            else Require(inBox == 3, $"With the probe {name}, the keys did not arrive in the edit box.");

            for (var i = 0; i < Apis.Length; i++)
                fact($"KEYS | {name} | {Apis[i]} | {(answer[i] == 0 ? "not seen" : $"SEEN {answer[i]} of 3")}{(control[i] == 0 ? " (no working control, counts for nothing)" : "")}");
            fact($"KEYS | {name} | WH_KEYBOARD hook on the main window's thread | {hooks[1]}");
            fact($"KEYS | {name} | WH_GETMESSAGE hook on the main window's thread | {hooks[2]}");
            if (hooks[0] != "ok") fact($"KEYS | {name} | setting up | {hooks[0]}");
            if (situation == Situation.OwnWindow) continue;
            var found = Enumerable.Range(0, Apis.Length).Where(i => answer[i] > 0).Select(i => Apis[i]).ToArray();
            seenWhere.Add($"{name}: {(found.Length == 0 ? "none" : string.Join(", ", found))}");

            if (situation == Situation.TakenOut)
            {
                MoveIn(window, holder);
                fact($"KEYS | {name} | moved in again | done");
            }
            else foreach (var way in Influence(main, edit, probe, fact, name)) arrived.Add($"{name}: {way}");
            if (situation is Situation.MovedIn or Situation.TakenApart or Situation.TakenOut) Keyboard(main, edit, holder, probe, fact, name);
        }
        Summary = $"KEYS SUMMARY | seen by a low process: {string.Join("; ", seenWhere)} | influence that arrived: {(arrived.Count == 0 ? "none" : string.Join("; ", arrived))}";
    }

    /// <summary>Whether the moved-in window gets the keyboard the way the program gives it, and whether it is taken back.</summary>
    private static void Keyboard(MainWindow main, nint edit, nint holder, Child probe, Action<string> fact, string name)
    {
        main.Type(edit);
        MainWindow.Clear(edit);
        var given = main.Give(holder);
        probe.Ask("focus");
        Thread.Sleep(200);
        var has = MainWindow.Focus().Process == probe.Id;
        probe.Ask("go");
        foreach (var key in Letters) MainWindow.Press(key);
        var received = int.Parse(probe.Ask("stop").Split('|')[Apis.Length]);
        var inBox = Count(MainWindow.TextOf(edit));
        main.TakeFocus();
        var clock = Stopwatch.StartNew();
        while (MainWindow.Focus().Window != main.Handle && clock.ElapsedMilliseconds < 1000) Thread.Sleep(5);
        var back = MainWindow.Focus().Window == main.Handle;
        fact($"KEYS | {name} | keyboard given by KeyboardMove | {(given && has ? "the window has it" : "the window does NOT have it")}, {received} of 3 reached it, {inBox} of 3 the edit box; {(back ? "taken back" : "NOT taken back")}");
    }

    /// <returns>The ways by which something arrived.</returns>
    private static List<string> Influence(MainWindow main, nint edit, Child probe, Action<string> fact, string name)
    {
        List<string> arrived = [];
        void Tell(string way, bool isThere, string said)
        {
            fact($"INFLUENCE | {name} | {way} | {(isThere ? "arrived" : said == "0" ? "did not arrive (no error)" : $"refused (error {said})")}");
            if (isThere) arrived.Add(way);
        }
        void InBox(string way, string command)
        {
            main.Type(edit);
            MainWindow.Clear(edit);
            var said = probe.Ask(command);
            Thread.Sleep(150);
            Tell(way, MainWindow.TextOf(edit).Length > 0, said);
        }
        InBox("SendInput with the main window in front", "input");
        foreach (var how in new[] { "PostMessage", "SendMessage" })
            foreach (var (message, id) in new[] { ("WM_KEYDOWN", 0x100), ("WM_CHAR", 0x102) })
            {
                InBox($"{how} {message} to the edit box", $"{how}|{id}|{(long)edit}");
                main.Type(edit);
                var before = id == 0x100 ? main.KeysSeen : main.CharsSeen;
                var said = probe.Ask($"{how}|{id}|{(long)main.Handle}");
                Thread.Sleep(150);
                Tell($"{how} {message} to the main window", (id == 0x100 ? main.KeysSeen : main.CharsSeen) > before, said);
            }
        main.Type(edit);
        MainWindow.Clear(edit);
        var set = probe.Ask("ctrl");
        MainWindow.Press('Q');
        // With Ctrl held, the letter does not come out as a letter.
        Tell("SetKeyboardState with Ctrl held, seen at the next typed letter", Count(MainWindow.TextOf(edit)) == 0, set);
        probe.Ask("ctrlup");
        // A press of its own puts the real state back.
        MainWindow.Press(0x11);
        return arrived;
    }

    private static int Count(string text) => text.ToUpperInvariant().Count(Letters.Contains);

    private static void MoveIn(nint window, nint holder)
    {
        var error = ConnectionWindow.MoveIn(window, holder, 0, 0, 100, 100);
        Require(error == 0, $"The probe's window was not moved in, error {error}.");
    }

    private static void Require(bool good, string otherwise)
    {
        if (!good) throw new InvalidOperationException(otherwise);
    }

    /// <summary>One probe: a connection process as far as Windows can tell, told what to do a line at a time.</summary>
    private sealed class Child : IDisposable
    {
        private readonly ConnectionProcess _process;
        private readonly StreamWriter _input;
        private readonly StreamReader _output;
        private readonly StringBuilder _errors = new();
        private readonly Thread _listener;

        public nint Window { get; }
        public int Id => _process.Id;

        public Child(uint mainThread)
        {
            _process = ConnectionProcess.Start(Environment.ProcessPath!, ["--probe", "keys", mainThread.ToString()], errors: true);
            _input = new StreamWriter(_process.Input) { AutoFlush = true };
            _output = new StreamReader(_process.Output, Encoding.UTF8);
            _listener = new Thread(() =>
            {
                using var errors = new StreamReader(_process.Errors);
                try
                {
                    while (errors.ReadLine() is { } line)
                        lock (_errors) _errors.AppendLine(line);
                }
                catch (Exception problem) when (problem is IOException or ObjectDisposedException) { }
            }) { IsBackground = true };
            _listener.Start();
            try { Window = (nint)long.Parse(Line()); }
            catch
            {
                Dispose();
                throw;
            }
        }

        public string Ask(string command)
        {
            try { _input.WriteLine(command); }
            // It has ended, and reading says with what.
            catch (IOException) { }
            return Line();
        }

        private string Line()
        {
            var line = _output.ReadLineAsync();
            if (line.Wait(10_000) && line.Result is { } said) return said;
            _process.Kill();
            _listener.Join(2000);
            lock (_errors) throw new InvalidOperationException($"A probe did not answer. It ended with {_process.ExitCode(2000):X8} and said: {_errors}");
        }

        public void Dispose()
        {
            _process.Kill();
            _process.Dispose();
        }
    }

    // What the probe has seen since "go", one set for each way of Apis and one for its own window.
    private static readonly HashSet<uint>[] Seen = [[], [], [], [], [], []];
    private static bool _isWatching;

    /// <summary>In the probe.</summary>
    public static int Probe(uint mainThread)
    {
        nint window;
        fixed (char* name = "FastRemote.KeysProbe")
        {
            var windowClass = new WindowClass { Size = (uint)sizeof(WindowClass), Procedure = &Procedure, Name = name, Background = 6 };
            RegisterClassExW(&windowClass);
            window = CreateWindowExW(0x80, name, name, 0x80000000, 0, 0, 100, 100, 0, 0, 0, 0);
        }
        List<string> problems = [];
        var hook = SetWindowsHookExW(13, &LowLevel, GetModuleHandleW(null), 0);
        if (hook == 0) problems.Add($"WH_KEYBOARD_LL refused (error {Marshal.GetLastPInvokeError()})");
        // The keyboard, and also while another window has it.
        var device = new RawDevice { Page = 1, Usage = 6, Flags = 0x100, Target = window };
        if (RegisterRawInputDevices(&device, 1, (uint)sizeof(RawDevice)) == 0) problems.Add($"raw input refused (error {Marshal.GetLastPInvokeError()})");
        Console.WriteLine((long)window);

        var said = new System.Collections.Concurrent.BlockingCollection<string>();
        new Thread(() => { while (Console.ReadLine() is { } line) said.Add(line); said.Add("end"); }) { IsBackground = true }.Start();
        var message = stackalloc byte[64];
        var state = stackalloc byte[256];
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 45_000)
        {
            while (PeekMessageW(message, 0, 0, 0, 1) != 0)
            {
                if (*(uint*)(message + 8) == 0xFF) Raw(*(nint*)(message + 24));
                DispatchMessageW(message);
            }
            if (_isWatching)
                foreach (var key in Letters)
                {
                    if (GetKeyState(key) < 0) Seen[0].Add(key);
                    if (GetKeyboardState(state) != 0 && state[key] >= 0x80) Seen[1].Add(key);
                    if (GetAsyncKeyState(key) < 0) Seen[2].Add(key);
                }
            if (!said.TryTake(out var line, 5)) continue;
            if (line == "end") break;
            Console.WriteLine(Obey(line, window, mainThread, problems));
        }
        return 0;
    }

    private static string Obey(string line, nint window, uint mainThread, List<string> problems)
    {
        switch (line.Split('|'))
        {
            case ["go"]:
                foreach (var set in Seen) set.Clear();
                _isWatching = true;
                return $"{(problems.Count == 0 ? "ok" : string.Join(", ", problems))}|{Hook(2, mainThread)}|{Hook(3, mainThread)}";
            case ["stop"]:
                _isWatching = false;
                return string.Join('|', Seen.Select(s => s.Count));
            case ["front"]:
                SetForegroundWindow(window);
                SetFocus(window);
                return "0";
            case ["focus"]:
                SetFocus(window);
                return "0";
            case ["input"]:
                var input = stackalloc byte[80];
                new Span<byte>(input, 80).Clear();
                // Two INPUT of a keyboard: the letter Q down and up.
                *(uint*)input = *(uint*)(input + 40) = 1;
                *(ushort*)(input + 8) = *(ushort*)(input + 48) = 'Q';
                *(uint*)(input + 52) = 2;
                return SendInput(2, input, 40) == 2 ? "0" : Marshal.GetLastPInvokeError().ToString();
            case [var how, var message, var target]:
                var (id, to) = (uint.Parse(message), (nint)long.Parse(target));
                nint value = id == 0x102 ? 'q' : 'Q', result;
                var isSent = how == "PostMessage" ? PostMessageW(to, id, value, 0) != 0 : SendMessageTimeoutW(to, id, value, 0, 2, 1000, &result) != 0;
                return isSent ? "0" : Marshal.GetLastPInvokeError().ToString();
            case ["ctrl"] or ["ctrlup"]:
                var state = stackalloc byte[256];
                GetKeyboardState(state);
                state[0x11] = (byte)(line == "ctrl" ? 0x80 : 0);
                return SetKeyboardState(state) != 0 ? "0" : Marshal.GetLastPInvokeError().ToString();
            default:
                return "unknown";
        }
    }

    /// <summary>
    /// Whether a hook of this kind may be set on the main window's thread. It needs a library that Windows would load into
    /// that process, so one of its own stands in, and the hook is removed before anything can come through it.
    /// </summary>
    private static string Hook(int kind, uint thread)
    {
        nint library;
        fixed (char* name = "user32.dll") library = GetModuleHandleW(name);
        var hook = SetWindowsHookExW(kind, (delegate* unmanaged<int, nint, nint, nint>)GetProcAddress(library, "DefWindowProcW"), library, thread);
        if (hook == 0) return $"refused (error {Marshal.GetLastPInvokeError()})";
        UnhookWindowsHookEx(hook);
        return "INSTALLED (a library of the probe's would see the keys)";
    }

    private static void Raw(nint handle)
    {
        var data = stackalloc byte[64];
        uint size = 64;
        // A header of 24 bytes, and the virtual key 6 bytes into what follows.
        if (_isWatching && GetRawInputData(handle, 0x10000003, data, &size, 24) is > 0 and < 65 && *(uint*)data == 1) Note(4, *(ushort*)(data + 30));
    }

    private static void Note(int way, uint key)
    {
        if (_isWatching && Letters.Contains((char)key)) Seen[way].Add(key);
    }

    [UnmanagedCallersOnly]
    private static nint LowLevel(int code, nint w, nint l)
    {
        if (code == 0) Note(3, *(uint*)l);
        return CallNextHookEx(0, code, w, l);
    }

    [UnmanagedCallersOnly]
    private static nint Procedure(nint window, uint message, nint w, nint l)
    {
        if (message == 0x100) Note(5, (uint)w);
        return DefWindowProcW(window, message, w, l);
    }

    private struct WindowClass
    {
        public uint Size, Style;
        public delegate* unmanaged<nint, uint, nint, nint, nint> Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public char* Menu, Name;
        public nint SmallIcon;
    }

    private struct RawDevice
    {
        public ushort Page, Usage;
        public uint Flags;
        public nint Target;
    }

    [LibraryImport("user32")] private static partial ushort RegisterClassExW(WindowClass* windowClass);
    [LibraryImport("user32")] private static partial nint CreateWindowExW(uint extended, char* windowClass, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] private static partial nint DefWindowProcW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial int PeekMessageW(void* message, nint window, uint first, uint last, uint remove);
    [LibraryImport("user32")] private static partial nint DispatchMessageW(void* message);
    [LibraryImport("user32")] private static partial short GetKeyState(int key);
    [LibraryImport("user32")] private static partial short GetAsyncKeyState(int key);
    [LibraryImport("user32")] private static partial int GetKeyboardState(byte* state);
    [LibraryImport("user32", SetLastError = true)] private static partial int SetKeyboardState(byte* state);
    [LibraryImport("user32", SetLastError = true)] private static partial nint SetWindowsHookExW(int kind, delegate* unmanaged<int, nint, nint, nint> procedure, nint module, uint thread);
    [LibraryImport("user32")] private static partial int UnhookWindowsHookEx(nint hook);
    [LibraryImport("user32")] private static partial nint CallNextHookEx(nint hook, int code, nint w, nint l);
    [LibraryImport("user32", SetLastError = true)] private static partial int RegisterRawInputDevices(RawDevice* devices, uint count, uint size);
    [LibraryImport("user32")] private static partial int GetRawInputData(nint input, uint command, void* data, uint* size, uint headerSize);
    [LibraryImport("user32", SetLastError = true)] private static partial uint SendInput(uint count, void* inputs, int size);
    [LibraryImport("user32", SetLastError = true)] private static partial int PostMessageW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32", SetLastError = true)] private static partial nint SendMessageTimeoutW(nint window, uint message, nint w, nint l, uint flags, uint milliseconds, nint* result);
    [LibraryImport("user32")] private static partial int SetForegroundWindow(nint window);
    [LibraryImport("user32")] private static partial nint SetFocus(nint window);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32", SetLastError = true)] private static partial int AttachThreadInput(uint thread, uint to, int attach);
    [LibraryImport("user32", SetLastError = true)] private static partial nint SetParent(nint window, nint parent);
    [LibraryImport("user32")] private static partial int ShowWindow(nint window, int how);
    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf8)] private static partial nint GetProcAddress(nint module, string name);
    [LibraryImport("kernel32")] private static partial nint GetModuleHandleW(char* name);
}
