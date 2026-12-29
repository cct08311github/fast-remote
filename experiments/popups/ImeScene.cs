using System.Diagnostics;
using System.Runtime.InteropServices;
using FastRemote.WindowsCheck;

namespace PopupTry;

/// <summary>
/// Which windows appear while a person with a local input method types. It types ordinary keys into the experiment's own
/// windows only; no hooks, nothing global but the choice of the input method on this throwaway computer. The way of
/// tests/FastRemote.WindowsCheck/Ime.cs.
/// </summary>
internal static partial class Scenes
{
    /// <summary>A Chinese input method of Windows and the keys that are tried with it.</summary>
    private sealed record Method(string Name, string Service, string Profile, byte[] Keys, string Letters);

    // 5 j / space j p 6, as Ime.cs types it: zhong wen on the standard Bopomofo keyboard.
    private static readonly byte[] ImeKeys = [0x35, 0x4A, 0xBF, 0x20, 0x4A, 0x50, 0x36];
    private const string ImeLetters = "5j/ jp6";
    private const string Bopomofo = "B115690A-EA02-48D5-A231-E3578D2FDF80", Shared = "531FDEBF-9B4C-4A43-A2AA-960E8FCDC732";
    private const string Changjie = "4BDF9F03-C7D3-11D4-B2AB-0080C882687E", Quick = "6024B45F-5C54-11D4-B921-0080C882687E";
    private static readonly Method[] Methods =
    [
        new("Bopomofo", Bopomofo, "B2F9C502-1742-11D4-9790-0080C882687E", ImeKeys, ImeLetters),
        new("Changjie", Shared, Changjie, ImeKeys, ImeLetters),
        new("Quick", Shared, Quick, ImeKeys, ImeLetters),
        // Changjie and Quick do not compose from digits, so letters too: H Q I and H I, the codes of one common character.
        new("Changjie, letters", Shared, Changjie, [0x48, 0x51, 0x49], "hqi"),
        new("Quick, letters", Shared, Quick, [0x48, 0x49], "hi"),
    ];
    private static Method? _method;
    private static bool _isIme;
    private static string _noMethod = "the control did not run";

    private static void PlanIme()
    {
        Rows.Add(new Row { Scene = "ime-control", Name = "IME control: candidates in a plain edit box", Repetition = 1, Body = ImeControl });
        for (var i = 1; i <= 3; i++)
            Rows.Add(new Row { Scene = "ime", Name = "10a typing, input method switched on after the sign-in", Repetition = i, Body = row => Typing(row, before: false) });
        for (var i = 1; i <= 2; i++)
            Rows.Add(new Row { Scene = "ime", Name = "10b typing, input method switched on before the connection", Repetition = i, Body = row => Typing(row, before: true) });
    }

    private static string ImeText() =>
        $"Input method used: {_method?.Name ?? $"NONE ({_noMethod})"}. The rows of typing list what appeared from the first key on.\n\n"
        + "A row of typing without a local window does not distinguish \"the connection does not use the local input method\" from \"it was off\": "
        + "that the method gives candidates is shown by the control, and of the session's thread only the layout is checked.\n\n"
        + "Candidates of an input method inside the remote computer are part of the picture and make no local window. This is reasoning, not measured.\n\n";

    private static void ImeControl(Row row)
    {
        var tried = new List<string>();
        var layout = Layout("00000404", isDefault: true);
        foreach (var method in Methods)
        {
            using var box = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["--edit-box"]) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false })!;
            try
            {
                var window = (nint)long.Parse(Line(box));
                var (x, y) = MainWindow.Corner(window);
                MainWindow.Click(x + 50, y + 50);
                Thread.Sleep(500);
                Switch(window, layout);
                box.StandardInput.WriteLine($"{method.Service} {method.Profile}");
                var state = Line(box);
                Console.WriteLine($"  {method.Name}: {state}");
                // What shows that the input method changed is over by then.
                Thread.Sleep(2000);
                Require(MainWindow.Focus().Window == window, "the edit box does not have the keyboard");
                row.Processes.Clear();
                row.Processes.Add(box.Id);
                row.Mark = _recorder.Mark();
                foreach (var key in method.Keys) MainWindow.Press(key);
                Thread.Sleep(600);
                var text = MainWindow.ReadText(window);
                MainWindow.Press(0x28);
                Thread.Sleep(1000);
                Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"ime-control-{tried.Count + 1}.png"));
                var seen = _recorder.Since(row.Mark).Where(w => w.Plain && w.Appeared is not null && w.Handle != window).ToArray();
                MainWindow.Press(0x1B);
                MainWindow.Press(0x1B);
                // Letters in the box mean that no input method took the keys, whatever else came up.
                var isLetters = text.Contains(method.Letters, StringComparison.OrdinalIgnoreCase);
                var active = state.Contains($"profile {{{method.Profile}}}", StringComparison.OrdinalIgnoreCase);
                tried.Add($"{method.Name}: {(active ? "active" : "NOT ACTIVE")}, the box got {(text.Length == 0 ? "nothing" : string.Join(' ', text.Select(c => $"U+{(int)c:X4}")))}, {seen.Length} window(s)");
                Console.WriteLine($"  {tried[^1]}");
                row.Note = string.Join("; ", tried);
                if (active && !isLetters && seen.Length > 0)
                {
                    _method = method;
                    return;
                }
                _recorder.Settle();
            }
            // This method could not be tried: the next one is.
            catch (NotReached problem)
            {
                tried.Add($"{method.Name}: {problem.Message}");
                Console.WriteLine($"  {tried[^1]}");
                row.Note = string.Join("; ", tried);
            }
            finally
            {
                box.Kill();
                box.WaitForExit(5000);
            }
        }
        _noMethod = $"no input method gave a window in a plain edit box: {string.Join("; ", tried)}";
        throw new NotReached(_noMethod);
    }

    private static void Typing(Row row, bool before)
    {
        var method = _method ?? throw new NotReached(_noMethod);
        var chinese = Layout("00000404", isDefault: before);
        // New threads start with this one.
        if (!before) Layout("00000409", isDefault: true);
        var activated = before ? Activate(method, chinese) : "";
        var session = Start(row, "typing");
        SignIn(session, Settings());
        Hold(session, 5);
        var main = row.Main!;
        // A click on the title bar, so that the main window is in front as for a person who types there.
        var (x, y) = MainWindow.Corner(main.Handle);
        MainWindow.Click(x + 300, y - 12);
        Require(main.Give(row.Places[0]), "the main window did not carry out the change of the keyboard");
        session.Send("focus");
        var clock = Stopwatch.StartNew();
        while (MainWindow.Focus().Process != session.Process.Id && clock.Elapsed.TotalSeconds < 5) Thread.Sleep(100);
        var (focus, process) = MainWindow.Focus();
        Require(process == session.Process.Id, $"the connection process did not get the keyboard; in front {MainWindow.Front()}");
        Require(GetForegroundWindow() == main.Handle, $"the main window is not in front, but {MainWindow.Front()}");
        // Switched on before the connection, the new threads have it from their start, and nothing is sent to them.
        if (!before)
        {
            Switch(focus, chinese);
            activated = Activate(method, chinese);
        }
        Thread.Sleep(2000);
        var layout = LayoutOf(focus);
        // What is said about the profile is of the activating thread, not of the session's: told, not required.
        row.Note = $"{method.Name}; in front {MainWindow.Front()}; keyboard with [{MainWindow.ClassOf(focus)}]; layout of its thread 0x{layout:X}; asked on the activating thread: {activated}";
        Require((layout & 0xFFFF) == 0x0404, $"the session's thread has the layout 0x{layout:X}, not one of Traditional Chinese");
        Require(MainWindow.Focus().Process == session.Process.Id, "the connection process lost the keyboard before the first key");
        row.Mark = _recorder.Mark();
        foreach (var key in method.Keys) MainWindow.Press(key);
        MainWindow.Press(0x28);
        Thread.Sleep(1000);
        Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"ime-{(before ? "before" : "after")}-{row.Repetition}.png"));
        row.Note += $"; after the keys: in front {MainWindow.Front()}, the keyboard {(MainWindow.Focus().Process == session.Process.Id ? "still with the connection process" : "NOT with the connection process")}";
        MainWindow.Press(0x1B);
        MainWindow.Press(0x1B);
        Hold(session, 2);
        Disconnect(session);
    }

    private static string Line(Process process)
    {
        var line = process.StandardOutput.ReadLineAsync();
        if (!line.Wait(20_000) || line.Result is not { } said) throw new NotReached("the process of the edit box does not answer");
        return said;
    }

    // ---- the input method ----

    private static nint Layout(string id, bool isDefault)
    {
        unsafe
        {
            nint layout;
            fixed (char* text = id) layout = LoadKeyboardLayoutW(text, 0x1 | 0x2);
            if (isDefault && SystemParametersInfoW(0x5A, 0, &layout, 0x2) == 0) Console.WriteLine($"  the layout {id} was not set as default");
            return layout;
        }
    }

    /// <summary>What the choice of a language in the taskbar sends.</summary>
    private static void Switch(nint window, nint layout)
    {
        MainWindow.PostMessageW(window, 0x50, 0, layout);
        Thread.Sleep(700);
    }

    private static unsafe nint LayoutOf(nint window)
    {
        uint process = 0;
        return GetKeyboardLayout(GetWindowThreadProcessId(window, &process));
    }

    /// <summary>
    /// Makes it the active one for the session, from a thread of its own. That thread takes the Chinese layout first,
    /// because Windows answers with the profile of the calling thread's language.
    /// </summary>
    private static string Activate(Method method, nint chinese)
    {
        var said = "";
        var thread = new Thread(() =>
        {
            var switched = ActivateKeyboardLayout(chinese, 0) != 0;
            said = $"{(switched ? "" : "the thread of the activation did not take the Chinese layout, ")}{Profile(method.Service, method.Profile)}";
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread.Join(15_000) ? said : "the activation did not end";
    }

    /// <summary>As Ime.Profile: activates the text service for the session and says which one is active then. The numbers are those of msctf.h.</summary>
    private static unsafe string Profile(string serviceId, string profileId)
    {
        var managerClass = new Guid("33C53A50-F456-4884-B049-85FD643ECFED");
        var managerInterface = new Guid("71C6E74C-0F28-11D8-A82A-00065B84435C");
        void* manager;
        var answer = CoCreateInstance(&managerClass, 0, 1, &managerInterface, &manager);
        if (answer < 0) return $"no manager of profiles, 0x{answer:X8}";
        var table = *(void***)manager;
        var service = new Guid(serviceId);
        var profile = new Guid(profileId);
        // ActivateProfile: a text service, for the session, enabled, whatever the language is now.
        answer = ((delegate* unmanaged<void*, uint, ushort, Guid*, Guid*, nint, uint, int>)table[3])(manager, 1, 0x0404, &service, &profile, 0, 0x20000000 | 0x1 | 0x4);
        var said = $"ActivateProfile 0x{answer:X8}, ";
        // GetActiveProfile of GUID_TFCAT_TIP_KEYBOARD, into a TF_INPUTPROCESSORPROFILE of 88 bytes.
        var keyboard = new Guid("34745C63-B2F0-4784-8B67-5E12C8701A31");
        var active = stackalloc byte[88];
        new Span<byte>(active, 88).Clear();
        answer = ((delegate* unmanaged<void*, Guid*, byte*, int>)table[10])(manager, &keyboard, active);
        ((delegate* unmanaged<void*, uint>)table[2])(manager);
        return $"{said}active profile 0x{answer:X8}: language 0x{*(ushort*)(active + 4):X4}, service {*(Guid*)(active + 8):B}, profile {*(Guid*)(active + 24):B}";
    }

    // ---- the process of the edit box ----

    /// <summary>
    /// A window that is nothing but the edit box of Windows. Says its handle; then reads "service profile", activates that
    /// on the thread of the window, opens the input method and says what is active. It runs until it is ended.
    /// </summary>
    public static unsafe int EditBox()
    {
        nint box = 0;
        var thread = 0u;
        using var open = new ManualResetEventSlim();
        var wanted = new string[2];
        var runner = new Thread(() =>
        {
            thread = GetCurrentThreadId();
            fixed (char* name = "EDIT", title = "") box = CreateWindowExW(0, name, title, 0x10CF0000, 40, 40, 600, 200, 0, 0, 0, 0);
            open.Set();
            Message message;
            while (GetMessageW(&message, 0, 0, 0) > 0)
            {
                if (message.Window == 0 && message.Id == 0x8000)
                {
                    var said = Profile(wanted[0], wanted[1]);
                    var context = ImmGetContext(box);
                    // Closed, it would let the keys through as letters.
                    if (context != 0)
                    {
                        if (ImmGetOpenStatus(context) == 0) _ = ImmSetOpenStatus(context, 1);
                        said += $", context open {ImmGetOpenStatus(context) != 0}";
                        _ = ImmReleaseContext(box, context);
                    }
                    else said += ", no input context";
                    Console.WriteLine(said);
                    continue;
                }
                TranslateMessage(&message);
                DispatchMessageW(&message);
            }
        }) { IsBackground = true };
        runner.SetApartmentState(ApartmentState.STA);
        runner.Start();
        open.Wait();
        Console.WriteLine(box);
        while (Console.ReadLine() is { } line)
            if (line.Split(' ') is [var service, var profile])
            {
                (wanted[0], wanted[1]) = (service, profile);
                PostThreadMessageW(thread, 0x8000, 0, 0);
            }
        return 0;
    }

    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint W, L;
        public uint Time;
        public int X, Y;
    }

    [LibraryImport("ole32")] private static unsafe partial int CoCreateInstance(Guid* classId, nint outer, uint context, Guid* interfaceId, void** result);
    [LibraryImport("user32")] private static partial nint GetKeyboardLayout(uint thread);
    [LibraryImport("user32")] private static partial nint ActivateKeyboardLayout(nint layout, uint flags);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static unsafe partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("imm32")] private static partial nint ImmGetContext(nint window);
    [LibraryImport("imm32")] private static partial int ImmReleaseContext(nint window, nint context);
    [LibraryImport("imm32")] private static partial int ImmGetOpenStatus(nint context);
    [LibraryImport("imm32")] private static partial int ImmSetOpenStatus(nint context, int open);
    [LibraryImport("user32")] private static unsafe partial nint LoadKeyboardLayoutW(char* id, uint flags);
    [LibraryImport("user32")] private static unsafe partial int SystemParametersInfoW(uint action, uint number, void* value, uint flags);
    [LibraryImport("user32")] private static unsafe partial nint CreateWindowExW(uint extended, char* windowClass, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] private static unsafe partial int GetMessageW(Message* message, nint window, uint first, uint last);
    [LibraryImport("user32")] private static unsafe partial int TranslateMessage(Message* message);
    [LibraryImport("user32")] private static unsafe partial nint DispatchMessageW(Message* message);
    [LibraryImport("user32")] private static partial int PostThreadMessageW(uint thread, uint message, nint w, nint l);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
}
