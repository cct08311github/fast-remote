using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Tries from inside a process what a connection process may not do. This program is started for it with the product's own
/// start code, once at low and once at medium: only when medium gets through does a refusal at low mean something.
/// </summary>
internal static unsafe partial class Probe
{
    /// <summary>In the probe. Each target is "read|path", "write|path", "create|folder" or "memory|process", answered by one line.</summary>
    public static int Run(string[] targets)
    {
        if (targets is ["keys"]) return Poll();
        foreach (var target in targets)
        {
            var (what, path) = (target[..target.IndexOf('|')], target[(target.IndexOf('|') + 1)..]);
            string answer;
            try
            {
                if (what == "read") File.ReadAllBytes(path);
                // Opened for writing, and nothing is written.
                else if (what == "write") new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose();
                else if (what == "create")
                {
                    var made = Path.Combine(path, $"fastremote-check-{Guid.NewGuid():N}.txt");
                    File.WriteAllText(made, "made up");
                    File.Delete(made);
                }
                else if (what is "vmread" or "vmwrite" or "dup" or "context")
                {
                    // PROCESS_VM_READ, VM_WRITE with VM_OPERATION, DUP_HANDLE, and THREAD_SET_CONTEXT.
                    var opened = what == "context" ? OpenThread(0x10, 0, int.Parse(path))
                        : OpenProcess(what == "vmread" ? 0x10u : what == "vmwrite" ? 0x28u : 0x40u, 0, int.Parse(path));
                    var error = Marshal.GetLastPInvokeError();
                    if (opened != 0) CloseHandle(opened);
                    Console.WriteLine($"{(opened != 0 ? "granted" : error == 5 ? "refused" : "failed")}|{target}|error {(opened != 0 ? 0 : error)}");
                    continue;
                }
                else
                {
                    const uint readMemory = 0x10;
                    var process = OpenProcess(readMemory, 0, int.Parse(path));
                    if (process == 0) throw Marshal.GetLastPInvokeError() == 5 ? new UnauthorizedAccessException() : new IOException($"error {Marshal.GetLastPInvokeError()}");
                    CloseHandle(process);
                }
                answer = "granted";
            }
            catch (UnauthorizedAccessException) { answer = "refused"; }
            catch (Exception problem) when (problem is IOException or ArgumentException) { answer = $"{problem.GetType().Name}: {problem.Message}"; }
            Console.WriteLine($"{answer}|{target}");
        }
        return 0;
    }

    public static void Check(string program, string results, Action<string> fact)
    {
        // Under the person's own folder, whose access list lets the person in also without administrator rights.
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"FastRemoteCheck-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        // The real main program. Nothing but itself puts a label on it, which is read while it is still suspended.
        using var main = new MainProgram(program, "--selftest-silent", Path.Combine(results, "probed"));
        try
        {
            var before = main.Label();
            fact($"label of the main program before it runs: \"{before}\"");
            Require(!LabelRule.Protects(before, false, true), "The main program is protected before it runs, so a refusal would not be its own doing.");
            main.Run();
            Require(Labels.ProtectFolder(folder), "The folder cannot be protected.");
            var store = new Store(folder, new WindowsProtection());
            void Save(string name)
            {
                store.Save(new Inventory { Hosts = [new Host { Id = Guid.NewGuid(), Name = name, Address = "192.0.2.1" }] });
                // What was made in the folder has the label before anything sets it again.
                var bare = Directory.GetFiles(folder).Where(f => !LabelRule.Protects(Labels.Read(f), false, false)).Select(Path.GetFileName).ToArray();
                Require(bare.Length == 0, $"Without a label after a save: {string.Join(", ", bare)}.");
                Require(Labels.ProtectFolder(folder), "The files cannot be protected.");
            }
            store.Load();
            Save("first");
            Save("second");
            // As after a power cut: the list is broken, the backup is used, and the next save keeps the broken one aside.
            var list = Path.Combine(folder, "hosts.json");
            File.WriteAllText(list, "broken");
            store = new Store(folder, new WindowsProtection());
            store.Load();
            Save("third");
            var files = Directory.GetFiles(folder);
            fact($"files that were tried: {string.Join(", ", files.Select(Path.GetFileName))}");
            Require(files.Any(f => f.Contains("broken")) && files.Any(f => f.EndsWith("hosts.backup.json")) && files.Any(f => f.EndsWith("file.key")), "Not all kinds of files were made.");

            // Gives the main program the time to start and set its label.
            Thread.Sleep(5000);
            var after = main.Label();
            fact($"label that the main program has set itself: \"{after}\"");
            Require(LabelRule.Protects(after, false, true), "The main program did not protect its process.");
            string[] targets =
            [
                .. files.SelectMany(f => new[] { $"read|{f}", $"write|{f}" }),
                $"create|{folder}",
                $"create|{Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)}",
                $"create|{Environment.GetFolderPath(Environment.SpecialFolder.Startup)}",
                $"memory|{main.Id}",
            ];
            foreach (var (level, expected) in new[] { (ConnectionLevel.Low, "refused"), (ConnectionLevel.Medium, "granted") })
            {
                var answers = Ask(level, targets);
                var wrong = answers.Where(a => !a.StartsWith(expected + "|", StringComparison.Ordinal)).ToArray();
                fact($"a probe at {level}: {answers.Length} of {targets.Length} answered, {answers.Length - wrong.Length} {expected}");
                foreach (var one in wrong) fact($"  {one}");
                Require(answers.Length == targets.Length && wrong.Length == 0, $"At {level} not everything was {expected}.");
            }
        }
        finally
        {
            main.Dispose();
            try { Directory.Delete(folder, true); }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string[] Ask(ConnectionLevel level, string[] targets)
    {
        using var probe = ConnectionProcess.Start(Environment.ProcessPath!, ["--probe", .. targets], level: level);
        using var output = new StreamReader(probe.Output, Encoding.UTF8);
        var all = output.ReadToEndAsync();
        if (!all.Wait(30_000)) probe.Kill();
        return all.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// One connection process tries to open another, and one that was moved into a window of this program tries to see the
    /// keys that are typed there. The second is only measured, with the same probe not moved in beside it.
    /// </summary>
    public static void Siblings(string program, Action<string> fact)
    {
        using var main = new MainWindow(640, 480);
        using var sibling = new Session(program, "sibling", main.AddHolder(0, 0, 300, 200));
        sibling.Ready();
        sibling.Process.Refresh();
        string[] processes = [$"vmread|{sibling.Process.Id}", $"vmwrite|{sibling.Process.Id}", $"dup|{sibling.Process.Id}"];
        string[] threads = [.. sibling.Process.Threads.Cast<ProcessThread>().OrderBy(t => t.StartTime).Select(t => $"context|{t.Id}")];
        foreach (var level in new[] { ConnectionLevel.Low, ConnectionLevel.Medium })
        {
            var answers = Ask(level, [.. processes, .. threads]);
            foreach (var one in answers) fact($"a probe at {level} opening another connection process: {one}");
            Require(answers.Length == processes.Length + threads.Length, "Not every attempt was answered.");
            // An elevated check gives its own, higher label, which also keeps the control out. Then the control is only told.
            if (level == ConnectionLevel.Medium && Environment.IsPrivilegedProcess) continue;
            var expected = level == ConnectionLevel.Low ? "refused|" : "granted|";
            Require(answers.Take(processes.Length).All(a => a.StartsWith(expected, StringComparison.Ordinal)), $"At {level} the process was not {expected.TrimEnd('|')}.");
            // The first thread has a label of its own. Those that the process made later are a known rest, so only told.
            if (level == ConnectionLevel.Low)
            {
                fact($"threads of another connection process that a low process can take over: {answers.Skip(processes.Length).Count(a => a.StartsWith("granted|", StringComparison.Ordinal))} of {threads.Length}");
                Require(answers[processes.Length].StartsWith(expected, StringComparison.Ordinal), "The first thread was not refused.");
            }
        }
        try
        {
            var edit = main.AddEdit(0, 220, 300, 30);
            Keys(main, edit, main.AddHolder(320, 0, 100, 100), fact);
            Keys(main, edit, 0, fact);
        }
        catch (Exception problem) { fact($"keys typed in the main window: NOT MEASURED ({problem.Message})"); }
    }

    private static void Keys(MainWindow main, nint edit, nint holder, Action<string> fact)
    {
        var where = holder != 0 ? "moved into the window" : "not moved in (control)";
        using var probe = ConnectionProcess.Start(Environment.ProcessPath!, ["--probe", "keys"]);
        using var input = new StreamWriter(probe.Input) { AutoFlush = true };
        using var output = new StreamReader(probe.Output, Encoding.UTF8);
        string Line()
        {
            var line = output.ReadLineAsync();
            if (line.Wait(15_000) && line.Result is { } said) return said;
            probe.Kill();
            throw new InvalidOperationException("The probe did not answer.");
        }
        var window = (nint)long.Parse(Line());
        if (holder != 0 && ConnectionWindow.MoveIn(window, holder, 0, 0, 100, 100) is var error and not 0)
            throw new InvalidOperationException($"The window was not moved in, error {error}.");
        var before = MainWindow.TextOf(edit).Length;
        main.Type(edit);
        input.WriteLine("go");
        Line();
        foreach (var key in "QZX") MainWindow.Press(key);
        input.WriteLine("stop");
        var seen = Line().Split('|');
        fact($"keys typed in the main window, probe {where}: {MainWindow.TextOf(edit).Length - before} of 3 arrived in its edit box");
        foreach (var (name, count) in new[] { "GetKeyState", "GetKeyboardState", "GetAsyncKeyState" }.Zip(seen))
            fact($"  {name} in a low process: {(count == "0" ? "not seen" : $"SEEN, {count} of 3")}");
    }

    /// <summary>In the probe: makes a window, and once told, asks for the state of the made-up letters until told to stop.</summary>
    private static int Poll()
    {
        nint window;
        fixed (char* kind = "STATIC") window = CreateWindowExW(0x80, kind, null, 0x80000000, 0, 0, 10, 10, 0, 0, 0, 0);
        Console.WriteLine((long)window);
        var said = new System.Collections.Concurrent.ConcurrentQueue<string>();
        new Thread(() => { while (Console.ReadLine() is { } line) said.Enqueue(line); }) { IsBackground = true }.Start();
        var seen = new HashSet<char>[] { [], [], [] };
        var isPolling = false;
        var message = stackalloc byte[64];
        var state = stackalloc byte[256];
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 30_000)
        {
            while (PeekMessageW(message, 0, 0, 0, 1) != 0) DispatchMessageW(message);
            if (said.TryDequeue(out var line))
            {
                if (line == "stop") break;
                isPolling = true;
                Console.WriteLine("polling");
            }
            if (isPolling)
                foreach (var key in "QZX")
                {
                    if (GetKeyState(key) < 0) seen[0].Add(key);
                    if (GetKeyboardState(state) != 0 && state[key] >= 0x80) seen[1].Add(key);
                    if (GetAsyncKeyState(key) < 0) seen[2].Add(key);
                }
            Thread.Sleep(5);
        }
        Console.WriteLine(string.Join('|', seen.Select(s => s.Count)));
        return 0;
    }

    /// <summary>On a FAT32 disk image, which needs administrator rights, so only on GitHub.</summary>
    public static void NoLabels(string results, Action<string> fact)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            fact("a disk without labels: NOT TESTED, only done on GitHub");
            return;
        }
        var image = Path.GetFullPath(Path.Combine(results, $"fat32-{Guid.NewGuid():N}.vhd"));
        var letter = "ZYXWVUTSRQ".First(c => !Directory.Exists($"{c}:\\"));
        DiskPart($"create vdisk file=\"{image}\" maximum=64 type=expandable", "attach vdisk", "create partition primary", "format fs=fat32 quick", $"assign letter={letter}");
        try
        {
            var folder = $"{letter}:\\FastRemote";
            Directory.CreateDirectory(folder);
            var store = new Store(folder, new WindowsProtection());
            store.Load();
            store.Save(new Inventory { Hosts = [new Host { Id = Guid.NewGuid(), Name = "made up", Address = "192.0.2.1" }] });
            var isProtected = Labels.ProtectFolder(folder);
            fact($"on {new DriveInfo(folder).DriveFormat}: protected {(isProtected ? "YES" : "no")}, the person reads \"{LabelRule.Notice(isProtected, true)}\"");
            Require(!isProtected, "A disk without labels counts as protected.");
            Require(new Store(folder, new WindowsProtection()).Load() is ({ Hosts.Count: 1 }, Trust.Intact), "The list is not as it was saved.");
        }
        finally { DiskPart($"select vdisk file=\"{image}\"", "detach vdisk"); }

        void DiskPart(params string[] lines)
        {
            var script = Path.Combine(results, "diskpart.txt");
            File.WriteAllLines(script, lines);
            using var run = Process.Start(new ProcessStartInfo("diskpart", ["/s", script]) { RedirectStandardOutput = true })!;
            var output = run.StandardOutput.ReadToEnd();
            run.WaitForExit();
            Require(run.ExitCode == 0, $"diskpart ended with {run.ExitCode}: {output}");
        }
    }

    private static void Require(bool good, string otherwise)
    {
        if (!good) throw new InvalidOperationException(otherwise);
    }

    [LibraryImport("kernel32", SetLastError = true)] private static partial nint OpenProcess(uint access, int inherit, int process);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint OpenThread(uint access, int inherit, int thread);
    [LibraryImport("user32")] private static partial nint CreateWindowExW(uint extended, char* windowClass, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] private static partial int PeekMessageW(void* message, nint window, uint first, uint last, uint remove);
    [LibraryImport("user32")] private static partial nint DispatchMessageW(void* message);
    [LibraryImport("user32")] private static partial short GetKeyState(int key);
    [LibraryImport("user32")] private static partial short GetAsyncKeyState(int key);
    [LibraryImport("user32")] private static partial int GetKeyboardState(byte* state);
}
