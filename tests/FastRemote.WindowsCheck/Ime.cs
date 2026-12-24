using System.Diagnostics;
using System.Runtime.InteropServices;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Types Chinese with the Bopomofo input method of Windows, with real keys, into a plain edit box of Windows and into the
/// program. The edit box says whether the input method works on this computer at all. The program runs as it is and with
/// the protection against old input methods, twice each in turn. What the protection does is only written down.
/// The input method is made ready by tools/prepare-ime.ps1.
/// </summary>
internal static unsafe partial class Ime
{
    private const string Expected = "\u4E2D\u6587";
    // 5 j / space is zhong, j p 6 is wen, on the standard Bopomofo keyboard.
    private static readonly byte[] Keys = [0x35, 0x4A, 0xBF, 0x20, 0x4A, 0x50, 0x36];
    private static readonly string[] Fields = ["name", "note", "search", "terminal"];

    public static int Run(string program, string results)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            Console.WriteLine("This presses keys and changes input settings. It only runs on GitHub.");
            return 2;
        }
        var facts = new List<string>();
        var failed = new List<string>();
        void Fact(string text)
        {
            facts.Add(text);
            Console.WriteLine($"  = {text}");
        }

        // The layout for Traditional Chinese, also as the one that new windows start with.
        nint layout;
        fixed (char* id = "00000404") layout = LoadKeyboardLayoutW(id, 0x1 | 0x2);
        var chosen = layout;
        var isDefault = SystemParametersInfoW(0x5A, 0, &chosen, 0x2) != 0;
        Fact($"keyboard layout 0x{layout:X}, set as default {isDefault}, ctfmon running {Process.GetProcessesByName("ctfmon").Length > 0}");

        // False means that nothing Chinese arrived. An exception means that the check itself is broken, and that fails.
        bool Plain(string when)
        {
            try { return PlainBox(layout, results, when, Fact); }
            catch (Exception problem)
            {
                failed.Add($"The plain edit box {when} the runs: {problem.Message}");
                return false;
            }
        }
        var works = Plain("before");
        // The setting of Microsoft "Configure Traditional Chinese IME version", 1 is the previous version. ctfmon is
        // started again, so that it reads the setting.
        void Version(string change, string what)
        {
            using var reg = Process.Start("reg", change);
            reg.WaitForExit();
            foreach (var old in Process.GetProcessesByName("ctfmon")) try { old.Kill(); } catch (Exception problem) { Fact($"ctfmon could not be ended: {problem.Message}"); }
            Thread.Sleep(1000);
            if (Process.GetProcessesByName("ctfmon").Length == 0) Process.Start(Path.Combine(Environment.SystemDirectory, "ctfmon.exe"));
            Thread.Sleep(3000);
            Fact($"set to the {what} version of Microsoft Bopomofo, reg.exe ended with {reg.ExitCode}");
        }
        const string setting = @"HKCU\Software\Policies\Microsoft\InputMethod\Settings\CHT /v ConfigureImeVersion /f";
        var previous = false;
        if (!works)
        {
            Version($"add {setting} /t REG_DWORD /d 1", "previous");
            previous = works = Plain("before-previous-version");
            // Of no help, so the runs are with the version that Windows starts with.
            if (!works) Version($"delete {setting}", "default");
        }

        try
        {
            using var session = new Session(program, "policy");
            session.Ready();
            var flags = Policy(session.Process);
            Fact($"connection process: policy 6 (extension points) 0x{flags:X}");
            if ((flags & 1) == 0) failed.Add("The connection process does not block extension points.");
        }
        catch (Exception problem) { failed.Add($"The connection process: {problem.Message}"); }

        // What each run said about its fields. In turns, so that something that only happens once does not look like a cause.
        string[] names = ["normal", "blocked", "normal-2", "blocked-2"];
        var runs = names.Select(_ => new Dictionary<string, string>()).ToArray();
        var asMeant = true;
        for (var i = 0; i < names.Length; i++)
        {
            var (run, blocked) = (names[i], i % 2 == 1);
            Console.WriteLine($"The program, {run}");
            try
            {
                var (good, flags) = Program(program, results, run, blocked, layout, Fact);
                runs[i] = good;
                Fact($"{run}: policy 6 (extension points) of the main process 0x{flags:X}");
                if ((flags & 1) != 0 != blocked)
                {
                    asMeant = false;
                    failed.Add($"{run}: the extension points policy is {(blocked ? "not " : "")}on.");
                }
                foreach (var field in Fields)
                {
                    var outcome = good.TryGetValue(field, out var said) ? said : "not reached";
                    Fact($"{run}: {field} {outcome}");
                    if (!blocked && works && outcome != "ok") failed.Add($"{run}: no Chinese in the {field} field ({outcome}).");
                }
            }
            catch (Exception problem)
            {
                if (blocked) Fact($"{run}: could not be run through: {problem.Message}");
                else failed.Add($"{run}: {problem.Message}");
                // Without this run there is nothing to compare, and the job has only so much time.
                break;
            }
        }
        // Again, so that a change of the input method between the runs is not taken for the effect of the protection.
        var stillWorks = works && Plain("after");
        LegacyInputMethod(program, results, Fact);

        var reached = runs.All(run => Fields.All(run.ContainsKey));
        bool AllOk(int run) => Fields.All(field => runs[run][field] == "ok");
        bool AllWithout(int run) => Fields.All(field => runs[run][field].StartsWith("no-input-method", StringComparison.Ordinal));
        // The first field that is not as the cause would leave it, for the reason of an open answer.
        string Unclear() => (from run in new[] { 1, 3 } from field in Fields where !runs[run][field].StartsWith("no-input-method", StringComparison.Ordinal) select $"{names[run]} {field}: {runs[run][field]}").First();
        var conclusion =
            !works ? "NOT TESTED, Bopomofo did not type Chinese into a plain edit box of Windows" :
            !asMeant ? "NOT TESTED, the extension points policy of a run was not as meant" :
            !reached ? "NOT TESTED, a run did not reach all fields" :
            !stillWorks ? "NOT TESTED, after the runs the plain edit box no longer got Chinese, so the runs cannot be compared" :
            !AllOk(0) && !AllOk(2) ? "FAILS IN BOTH, the program as it is does not get Chinese in every field" :
            !AllOk(0) || !AllOk(2) ? "INCONCLUSIVE, the two runs of the program as it is do not agree" :
            AllOk(1) && AllOk(3) ? "CAUSE NOT REPRODUCED, Chinese arrives with and without extension points blocked" :
            AllWithout(1) && AllWithout(3) ? "CAUSE CONFIRMED FOR THIS INPUT METHOD, Chinese arrives as the program is, and with extension points blocked the keys arrive as plain characters" :
            $"INCONCLUSIVE, blocked runs without the mark of a missing input method, for example {Unclear()}";
        if (previous) conclusion = $"{conclusion} (with the previous version of Microsoft Bopomofo only)";
        facts.Add($"CONCLUSION: {conclusion}");
        File.WriteAllLines($"{results}/facts.txt", facts);
        Console.WriteLine(failed.Count == 0 ? "Nothing failed." : $"{failed.Count} failed:\n  {string.Join("\n  ", failed)}");
        if (!conclusion.StartsWith("CAUSE CONFIRMED", StringComparison.Ordinal)) Console.WriteLine($"::warning::{conclusion}");
        Console.WriteLine($"CONCLUSION: {conclusion}");
        return failed.Count == 0 ? 0 : 1;
    }

    /// <summary>
    /// The protection is against input methods of the old kind, a file that ends in .ime. When Windows still has one, the
    /// program runs with it both ways, and the list of libraries says whether it got in. Only facts, nothing is required.
    /// </summary>
    private static void LegacyInputMethod(string program, string results, Action<string> fact)
    {
        var files = Directory.GetFiles(Environment.SystemDirectory, "*.ime");
        if (files.Length == 0)
        {
            fact("legacy input method: NOT TESTED, Windows on this computer has no .ime file in System32");
            return;
        }
        foreach (var file in files)
        {
            nint layout;
            fixed (char* path = file, name = "Check") layout = ImmInstallIMEW(path, name);
            fact($"legacy input method {Path.GetFileName(file)}: ImmInstallIME gave 0x{layout:X}");
            if (layout == 0) continue;
            foreach (var blocked in new[] { false, true })
            {
                var run = blocked ? "legacy-blocked" : "legacy-normal";
                try { Program(program, results, run, blocked, layout, fact); }
                catch (Exception problem) { fact($"{run}: could not be run through: {problem.Message}"); }
            }
            return;
        }
    }

    private static uint Policy(Process process)
    {
        uint flags = 0;
        if (GetProcessMitigationPolicy(process.Handle, 6, &flags, sizeof(uint)) == 0) throw new InvalidOperationException($"The policy cannot be read, error {Marshal.GetLastPInvokeError()}.");
        return flags;
    }

    /// <summary>Runs the program's test of its fields, and does what it asks for.</summary>
    private static (Dictionary<string, string> Results, uint Policy) Program(string program, string results, string run, bool blocked, nint layout, Action<string> fact)
    {
        var folder = Directory.CreateDirectory($"{results}/{run}").FullName;
        string[] arguments = blocked ? ["--selftest-ime", folder, "--block-legacy-ime"] : ["--selftest-ime", folder];
        using var app = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true })!;
        using var tooLong = new Timer(_ => { try { app.Kill(true); } catch (Exception) { } }, null, 90_000, Timeout.Infinite);
        var pictures = 0;
        var good = new Dictionary<string, string>();
        uint? policy = null;
        while (app.StandardOutput.ReadLine() is { } line)
        {
            Console.WriteLine($"    {line}");
            policy ??= Policy(app);
            var parts = line.Split(' ');
            if (parts[0] == "fact") fact($"{run}: {line[5..]}");
            if (parts[0] == "result") good[parts[1]] = string.Join(' ', parts[2..]);
            if (parts[0] != "stage") continue;
            switch (parts[1])
            {
                case "click": Click(int.Parse(parts[2]), int.Parse(parts[3])); break;
                case "layout": Use(MainWindow.Focus().Window, layout); break;
                case "search": Tap(0x11, down: true); Tap(0x4B); Tap(0x11, up: true); break;
                case "shift-type": Tap(0x10); Thread.Sleep(300); Type($"{results}/{run}-{parts[2]}-{++pictures}.png"); break;
                case "type": Type($"{results}/{run}-{parts[2]}-{++pictures}.png"); break;
            }
            app.StandardInput.WriteLine();
        }
        app.WaitForExit();
        if (app.ExitCode != 0) throw new InvalidOperationException($"The program ended with {app.ExitCode}.");
        return (good, policy ?? throw new InvalidOperationException("The program said nothing."));
    }

    private static void Use(nint window, nint layout)
    {
        // What the choice of a language in the taskbar sends.
        MainWindow.PostMessageW(window, 0x50, 0, layout);
        Thread.Sleep(700);
    }

    private static void Type(string picture)
    {
        foreach (var key in Keys) Tap(key, scanOnly: scanOnly);
        Thread.Sleep(600);
        // Before Enter, so that the picture shows what the input method shows.
        Screen.Save(Screen.Take(0, 0, 1024, 768), picture);
        Tap(0x0D, scanOnly: scanOnly);
    }

    /// <summary>One key as a keyboard sends it, with its scan code.</summary>
    private static void Tap(byte key, bool down = false, bool up = false, bool scanOnly = false)
    {
        var input = new Input { Type = 1, Key = scanOnly ? (ushort)0 : key, Scan = (ushort)MapVirtualKeyW(key, 0), Flags = scanOnly ? 0x8u : 0u };
        if (!up)
        {
            Send(input);
            Thread.Sleep(40);
        }
        if (!down)
        {
            input.Flags |= 2;
            Send(input);
            Thread.Sleep(80);
        }
    }

    private static void Click(int x, int y)
    {
        SetCursorPos(x, y);
        Thread.Sleep(100);
        Send(new Input { Type = 0, MouseFlags = 0x2 });
        Thread.Sleep(60);
        Send(new Input { Type = 0, MouseFlags = 0x4 });
    }

    private static void Send(Input input)
    {
        if (SendInput(1, &input, sizeof(Input)) != 1) throw new InvalidOperationException($"SendInput refused, error {Marshal.GetLastPInvokeError()}.");
    }

    /// <summary>The way the keys are sent: with the virtual key, or with the scan code alone.</summary>
    private static bool scanOnly;

    /// <summary>A window that is nothing but the edit box of Windows.</summary>
    private static bool PlainBox(nint layout, string results, string when, Action<string> fact)
    {
        nint box = 0;
        var thread = 0u;
        using var open = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        Action? job = null;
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
                    try { job!(); }
                    catch (Exception problem) { fact($"plain edit box: {problem.Message}"); }
                    done.Set();
                    continue;
                }
                TranslateMessage(&message);
                DispatchMessageW(&message);
            }
        }) { IsBackground = true };
        runner.SetApartmentState(ApartmentState.STA);
        runner.Start();
        open.Wait();

        // The input method can only be asked on the thread of the window.
        void OnBox(Action work)
        {
            job = work;
            done.Reset();
            PostThreadMessageW(thread, 0x8000, 0, 0);
            if (!done.Wait(15_000)) throw new InvalidOperationException("The thread of the edit box does not answer.");
        }
        void State(string moment, bool activate) => OnBox(() =>
        {
            fact($"plain edit box {moment}: {Profile(activate)}");
            var layoutNow = GetKeyboardLayout(0);
            var context = ImmGetContext(box);
            uint conversion = 0, sentence = 0;
            var isOpen = context != 0 && ImmGetOpenStatus(context) != 0;
            if (context != 0) ImmGetConversionStatus(context, &conversion, &sentence);
            fact($"plain edit box {moment}: layout 0x{layoutNow:X}, ImmIsIME {ImmIsIME(layoutNow) != 0}, context {context != 0}, open {isOpen}, conversion 0x{conversion:X}");
            // Closed, it would let the keys through as letters.
            if (activate && context != 0 && !isOpen) fact($"plain edit box {moment}: opened the input method, {ImmSetOpenStatus(context, 1) != 0}");
            if (context != 0) ImmReleaseContext(box, context);
        });

        try
        {
            var (x, y) = MainWindow.Corner(box);
            Click(x + 50, y + 50);
            Thread.Sleep(500);
            Use(box, layout);
            State($"{when} the runs, as found", activate: false);
            State($"{when} the runs, after ActivateProfile", activate: true);
            foreach (var name in new[] { "ctfmon", "TextInputHost", "ChtIME" })
            {
                var found = Process.GetProcessesByName(name);
                fact($"process {name}: {(found.Length == 0 ? "not running" : $"session {string.Join(' ', found.Select(process => process.SessionId))}")}, own session {Process.GetCurrentProcess().SessionId}");
            }
            var shifted = false;
            // Keys with virtual key and scan code, then with the scan code alone, each before and after Shift.
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (attempt % 2 == 1)
                {
                    Tap(0x10);
                    shifted = !shifted;
                }
                scanOnly = attempt >= 2;
                fixed (char* nothing = "") SetWindowTextW(box, nothing);
                Thread.Sleep(300);
                Type($"{results}/plain-{when}-{attempt + 1}.png");
                Thread.Sleep(700);
                var text = stackalloc char[100];
                var got = new string(text, 0, (int)SendMessageW(box, 0x0D, 100, (nint)text));
                fact($"plain edit box {when} the runs, try {attempt + 1}, {(scanOnly ? "scan codes only" : "virtual keys")}, {(shifted ? "after Shift" : "without Shift")}: got {string.Join(' ', got.Select(c => $"U+{(int)c:X4}"))}, has the keyboard {MainWindow.Focus().Window == box}");
                if (got != Expected) continue;
                if (shifted) Tap(0x10);
                return true;
            }
            scanOnly = false;
            if (shifted) Tap(0x10);
            State($"{when} the runs, after the keys", activate: false);
            foreach (ProcessModule module in Process.GetCurrentProcess().Modules)
                if (module.ModuleName.StartsWith("IMT", StringComparison.OrdinalIgnoreCase) || module.ModuleName.Contains("ime", StringComparison.OrdinalIgnoreCase))
                    fact($"plain edit box, library {module.FileName}");
            return false;
        }
        finally
        {
            PostThreadMessageW(thread, 0x12, 0, 0);
            runner.Join(5000);
        }
    }

    /// <summary>
    /// The profile that the Text Services Framework has active for the keyboard. With <paramref name="activate"/>, Microsoft
    /// Bopomofo is first made the active one for the session. The numbers are those of msctf.h.
    /// </summary>
    private static string Profile(bool activate)
    {
        var managerClass = new Guid("33C53A50-F456-4884-B049-85FD643ECFED");
        var managerInterface = new Guid("71C6E74C-0F28-11D8-A82A-00065B84435C");
        void* manager;
        var answer = CoCreateInstance(&managerClass, 0, 1, &managerInterface, &manager);
        if (answer < 0) return $"no manager of profiles, 0x{answer:X8}";
        var table = *(void***)manager;
        var said = "";
        if (activate)
        {
            var service = new Guid("B115690A-EA02-48D5-A231-E3578D2FDF80");
            var profile = new Guid("B2F9C502-1742-11D4-9790-0080C882687E");
            // ActivateProfile: a text service, for the session, enabled, whatever the language is now.
            answer = ((delegate* unmanaged<void*, uint, ushort, Guid*, Guid*, nint, uint, int>)table[3])(manager, 1, 0x0404, &service, &profile, 0, 0x20000000 | 0x1 | 0x4);
            said = $"ActivateProfile 0x{answer:X8}, ";
        }
        // GetActiveProfile of GUID_TFCAT_TIP_KEYBOARD, into a TF_INPUTPROCESSORPROFILE of 88 bytes.
        var keyboard = new Guid("34745C63-B2F0-4784-8B67-5E12C8701A31");
        var active = stackalloc byte[88];
        new Span<byte>(active, 88).Clear();
        answer = ((delegate* unmanaged<void*, Guid*, byte*, int>)table[10])(manager, &keyboard, active);
        ((delegate* unmanaged<void*, uint>)table[2])(manager);
        return $"{said}active profile 0x{answer:X8}: type {*(uint*)active}, language 0x{*(ushort*)(active + 4):X4}, service {*(Guid*)(active + 8):B}, profile {*(Guid*)(active + 24):B}";
    }

    /// <summary>INPUT of Windows on 64 bits: 40 bytes, with the keyboard and the mouse in the same place.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint Flags;
        [FieldOffset(20)] public uint MouseFlags;
    }

    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint W, L;
        public uint Time;
        public int X, Y;
    }

    [LibraryImport("ole32")] private static partial int CoCreateInstance(Guid* classId, nint outer, uint context, Guid* interfaceId, void** result);
    [LibraryImport("user32")] private static partial nint GetKeyboardLayout(uint thread);
    [LibraryImport("imm32")] private static partial int ImmIsIME(nint layout);
    [LibraryImport("imm32")] private static partial nint ImmGetContext(nint window);
    [LibraryImport("imm32")] private static partial int ImmReleaseContext(nint window, nint context);
    [LibraryImport("imm32")] private static partial int ImmGetOpenStatus(nint context);
    [LibraryImport("imm32")] private static partial int ImmSetOpenStatus(nint context, int open);
    [LibraryImport("imm32")] private static partial int ImmGetConversionStatus(nint context, uint* conversion, uint* sentence);
    [LibraryImport("user32")] private static partial nint LoadKeyboardLayoutW(char* id, uint flags);
    [LibraryImport("user32")] private static partial int SystemParametersInfoW(uint action, uint number, void* value, uint flags);
    [LibraryImport("imm32")] private static partial nint ImmInstallIMEW(char* file, char* text);
    [LibraryImport("user32", SetLastError = true)] private static partial uint SendInput(uint count, Input* inputs, int size);
    [LibraryImport("user32")] private static partial uint MapVirtualKeyW(uint code, uint kind);
    [LibraryImport("user32")] private static partial int SetCursorPos(int x, int y);
    [LibraryImport("user32")] private static partial nint CreateWindowExW(uint extended, char* windowClass, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] private static partial int GetMessageW(Message* message, nint window, uint first, uint last);
    [LibraryImport("user32")] private static partial int TranslateMessage(Message* message);
    [LibraryImport("user32")] private static partial nint DispatchMessageW(Message* message);
    [LibraryImport("user32")] private static partial int PostThreadMessageW(uint thread, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial int SetWindowTextW(nint window, char* text);
    [LibraryImport("user32")] private static partial nint SendMessageW(nint window, uint message, nint w, nint l);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32", SetLastError = true)] private static partial int GetProcessMitigationPolicy(nint process, int policy, void* value, nuint size);
}
