using System.Diagnostics;
using System.Runtime.InteropServices;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Types Chinese with the Bopomofo input method of Windows, with real keys, into a plain edit box of Windows and into the
/// program. The edit box says whether the input method works on this computer at all: where it does not, the answer is
/// "cannot be decided", see ImeVerdict.cs. The language is set by tools/prepare-ime.ps1.
///
/// The computers of GitHub are such a computer. In run 51571997308 the Bopomofo profile was active and IMTCTIP and
/// IMTCCORE were loaded, Language.Basic for zh-TW stayed "Staged" after about 20 minutes of installing, and a plain edit
/// box still got only letters. So nothing is installed here any more.
/// </summary>
internal static unsafe partial class Ime
{
    private const string Expected = "\u4E2D\u6587";
    // The same keys on the US keyboard, to see that keys arrive at all.
    private const string Letters = "5j/ jp6";
    // 5 j / space is zhong, j p 6 is wen, on the standard Bopomofo keyboard.
    private static readonly byte[] Keys = [0x35, 0x4A, 0xBF, 0x20, 0x4A, 0x50, 0x36];
    private static readonly string[] Fields = ["name", "note", "search", "terminal"];

    public static int Run(string program, string results)
    {
        var wrong = ImeVerdict.Test();
        Console.WriteLine(wrong.Count == 0 ? "The table of answers is as meant." : $"The table of answers is wrong:\n  {string.Join("\n  ", wrong)}");
        if (wrong.Count > 0) return 1;
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            Console.WriteLine("This presses keys and changes input settings. It only runs on GitHub.");
            return 2;
        }
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var facts = new List<string>();
        var failed = new List<string>();
        void Fact(string text)
        {
            facts.Add(text);
            Console.WriteLine($"  = {text}");
        }

        var feature = Environment.GetEnvironmentVariable("IME_FEATURE") is { Length: > 0 } state ? state : "not reported";
        Fact($"language feature {feature}");
        // The layout for Traditional Chinese, also as the one that new windows start with.
        nint layout;
        fixed (char* id = "00000404") layout = LoadKeyboardLayoutW(id, 0x1 | 0x2);
        var chosen = layout;
        var isDefault = SystemParametersInfoW(0x5A, 0, &chosen, 0x2) != 0;
        Fact($"keyboard layout 0x{layout:X}, set as default {isDefault}, ctfmon running {Process.GetProcessesByName("ctfmon").Length > 0}");

        var (box, profile, arrived, libraries) = (Box.Broken, "not asked", "nothing", "none");
        try { (box, profile, arrived, libraries) = PlainBox(layout, results, Fact); }
        catch (Exception problem) { failed.Add($"The plain edit box: {problem.Message}"); }

        var typed = Typed.Broken;
        var said = new Dictionary<string, string>();
        try
        {
            (said, var flags) = Program(program, results, layout, Fact);
            Fact($"policy 6 (extension points) of the main process 0x{flags:X}");
            typed = ImeVerdict.Program(said, Fields);
            if ((flags & 1) != 0)
            {
                failed.Add("The main process blocks extension points, which input methods need.");
                typed = Typed.Broken;
            }
        }
        catch (Exception problem) { failed.Add($"The program: {problem.Message}"); }
        var fields = string.Join("; ", Fields.Select(field => $"{field}: {(said.TryGetValue(field, out var what) ? what : "not reached")}"));
        Fact($"program: {fields}");

        try
        {
            using var session = new Session(program, "policy");
            session.Ready();
            var flags = Policy(session.Process);
            Fact($"connection process: policy 6 (extension points) 0x{flags:X}");
            if ((flags & 1) == 0)
            {
                failed.Add("The connection process does not block extension points.");
                typed = Typed.Broken;
            }
        }
        catch (Exception problem)
        {
            failed.Add($"The connection process: {problem.Message}");
            typed = Typed.Broken;
        }

        var verdict = ImeVerdict.Decide(box, typed);
        var answer = verdict switch
        {
            Verdict.Passed => "PASSED: Chinese arrives in a plain edit box of Windows and in every field of the program.",
            Verdict.Failed when box == Box.Broken => "FAILED: the check itself did not work in the plain edit box.",
            Verdict.Failed when typed == Typed.Broken => "FAILED: the program, or the check of it, failed for another reason than the input method.",
            Verdict.Failed => "FAILED: a plain edit box of Windows gets Chinese, the program does not.",
            _ => "INCONCLUSIVE (無法判定): the input method does not work on this computer, so the Chinese input of the program is NOT tested.",
        };
        string[] reasons =
        [
            $"language feature {feature}",
            $"plain edit box {profile}",
            $"input method libraries loaded: {libraries}",
            $"characters in the plain edit box: {arrived}",
            $"characters in the program: {fields}",
            .. failed,
        ];
        facts.Add($"CONCLUSION: {answer}");
        File.WriteAllLines($"{results}/facts.txt", facts);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
            File.AppendAllLines(summary, ["## Chinese input", "", answer, "", .. reasons.Select(reason => $"- {reason}")]);
        Console.WriteLine(string.Join("\n", reasons.Select(reason => $"  - {reason}")));
        // One line each, an annotation ends at the first line break.
        if (verdict != Verdict.Passed) Console.WriteLine($"::{(verdict == Verdict.Failed ? "error" : "warning")}::{answer} {string.Join(" | ", reasons)}".ReplaceLineEndings(" "));
        Console.WriteLine($"CONCLUSION: {answer}");
        return verdict == Verdict.Failed ? 1 : 0;
    }

    private static uint Policy(Process process)
    {
        uint flags = 0;
        if (GetProcessMitigationPolicy(process.Handle, 6, &flags, sizeof(uint)) == 0) throw new InvalidOperationException($"The policy cannot be read, error {Marshal.GetLastPInvokeError()}.");
        return flags;
    }

    /// <summary>Runs the program's test of its fields, and does what it asks for.</summary>
    private static (Dictionary<string, string> Results, uint Policy) Program(string program, string results, nint layout, Action<string> fact)
    {
        var folder = Directory.CreateDirectory($"{results}/program").FullName;
        using var app = Process.Start(new ProcessStartInfo(program, ["--selftest-ime", folder]) { RedirectStandardInput = true, RedirectStandardOutput = true })!;
        using var tooLong = new Timer(_ => { try { app.Kill(true); } catch (Exception) { } }, null, 90_000, Timeout.Infinite);
        var pictures = 0;
        var good = new Dictionary<string, string>();
        uint? policy = null;
        while (app.StandardOutput.ReadLine() is { } line)
        {
            Console.WriteLine($"    {line}");
            policy ??= Policy(app);
            var parts = line.Split(' ');
            if (parts[0] == "fact") fact($"program: {line[5..]}");
            if (parts[0] == "result") good[parts[1]] = string.Join(' ', parts[2..]);
            if (parts[0] != "stage") continue;
            switch (parts[1])
            {
                case "click": Click(int.Parse(parts[2]), int.Parse(parts[3])); break;
                case "layout": Use(MainWindow.Focus().Window, layout); break;
                case "search": Tap(0x11, down: true); Tap(0x4B); Tap(0x11, up: true); break;
                case "shift-type": Tap(0x10); Thread.Sleep(300); Type($"{results}/program-{parts[2]}-{++pictures}.png"); break;
                case "type": Type($"{results}/program-{parts[2]}-{++pictures}.png"); break;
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
        foreach (var key in Keys) Tap(key);
        Thread.Sleep(600);
        // Before Enter, so that the picture shows what the input method shows.
        Screen.Save(Screen.Take(0, 0, 1024, 768), picture);
        Tap(0x0D);
    }

    /// <summary>One key as a keyboard sends it, with its scan code.</summary>
    private static void Tap(byte key, bool down = false, bool up = false)
    {
        var input = new Input { Type = 1, Key = key, Scan = (ushort)MapVirtualKeyW(key, 0) };
        if (!up)
        {
            Send(input);
            Thread.Sleep(40);
        }
        if (!down)
        {
            input.Flags = 2;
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

    /// <summary>A window that is nothing but the edit box of Windows.</summary>
    private static (Box Got, string Profile, string Arrived, string Libraries) PlainBox(nint layout, string results, Action<string> fact)
    {
        nint box = 0;
        var thread = 0u;
        using var open = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        Action? job = null;
        Exception? fault = null;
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
                    catch (Exception problem) { fault = problem; }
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
            if (fault is not null) throw new InvalidOperationException($"On the thread of the edit box: {fault.Message}");
        }
        var profile = "not asked";
        void State(string moment, bool activate) => OnBox(() =>
        {
            profile = Profile(activate);
            fact($"plain edit box {moment}: {profile}");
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

        string TypeIntoBox(string picture)
        {
            fixed (char* nothing = "") SetWindowTextW(box, nothing);
            Thread.Sleep(300);
            Type($"{results}/{picture}.png");
            Thread.Sleep(700);
            var text = stackalloc char[100];
            return new string(text, 0, (int)SendMessageW(box, 0x0D, 100, (nint)text));
        }
        static string Codes(string text) => text.Length == 0 ? "nothing" : string.Join(' ', text.Select(c => $"U+{(int)c:X4}"));

        try
        {
            var (x, y) = MainWindow.Corner(box);
            Click(x + 50, y + 50);
            Thread.Sleep(500);
            Use(box, layout);
            State("as found", activate: false);
            State("after ActivateProfile", activate: true);
            var tries = new List<string>();
            var chinese = false;
            // As it is, and after Shift, which switches between Chinese and English.
            for (var attempt = 0; attempt < 2 && !chinese; attempt++)
            {
                if (attempt == 1) Tap(0x10);
                var got = TypeIntoBox($"plain-{attempt + 1}");
                chinese = got == Expected;
                tries.Add(Codes(got));
                fact($"plain edit box, try {attempt + 1}{(attempt == 1 ? " after Shift" : "")}: got {Codes(got)}, has the keyboard {MainWindow.Focus().Window == box}");
                if (attempt == 1) Tap(0x10);
            }
            using var process = Process.GetCurrentProcess();
            var libraries = string.Join(", ", process.Modules.Cast<ProcessModule>().Select(module => module.ModuleName)
                .Where(name => name.StartsWith("IMT", StringComparison.OrdinalIgnoreCase) || name.Contains("ime", StringComparison.OrdinalIgnoreCase)));
            if (libraries.Length == 0) libraries = "none";
            fact($"plain edit box, libraries: {libraries}");
            var answer = Box.Chinese;
            if (!chinese)
            {
                // With the US keyboard the same keys have to arrive as they are, else it is the check that is broken.
                nint english;
                fixed (char* id = "00000409") english = LoadKeyboardLayoutW(id, 0);
                Use(box, english);
                var got = TypeIntoBox("plain-us");
                fact($"plain edit box, US keyboard: got {Codes(got)}");
                answer = got == Letters ? Box.NoChinese : Box.Broken;
                Use(box, layout);
            }
            return (answer, profile, $"{string.Join(", ", tries)}", libraries);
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
