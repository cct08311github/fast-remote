using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;
using FastRemote.WindowsCheck;

namespace FastRemote.Identity;

/// <summary>
/// The parent: a main window as the checks have it. For each way it starts a connection process and an attacker with the
/// same kind of identity, signs in to the server in WSL with a made-up account, looks at what still works, and lets the
/// attacker try. The first way is the control.
/// </summary>
internal static unsafe class Driver
{
    private static readonly string[] Works = ["start", "move-in", "sign-in", "picture", "keys", "switch-10", "resize"];
    private static readonly string[] Ways =
    [
        "process-at-creation", "thread-at-creation", "process-later", "thread-later", "memory-read", "kept-handle-reads",
        "handles-taken", "named-event", "named-pipe", "window-message", "hook-on-thread", "attach-input",
        "keyboard-hook-sees-keys", "types-into-it", "clipboard-read",
    ];
    // In the server's log, once for each client that got to a session.
    private const string Activation = "shadow_client_post_connect]: Client from";
    private static string _events = "", _log = "", _user = "", _host = "";
    private static int _port;
    private static byte[] _password = [];

    public static int Run(string results)
    {
        // Not Console.OutputEncoding: this process has no console whose code page could be set.
        Console.SetOut(TextWriter.Synchronized(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true }));
        if (Tokens.IsElevated()) { Console.WriteLine("The parent is elevated: nothing is measured."); return 1; }
        _events = Setting("FASTREMOTE_NLA_EVENTS");
        _log = Setting("FASTREMOTE_NLA_LOG");
        _user = Setting("FASTREMOTE_TEST_USER");
        _host = Setting("FASTREMOTE_TEST_HOST");
        _port = IPEndPoint.Parse(Setting("FASTREMOTE_NLA_SERVER")).Port;
        _password = Encoding.Unicode.GetBytes(Setting("FASTREMOTE_TEST_PASSWORD"));
        // Or every process that is started here, the attacker too, would find it in its environment.
        Environment.SetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD", null);
        var loopback = Dns.GetHostAddresses(_host).All(IPAddress.IsLoopback);

        using var window = new MainWindow(960, 720);
        var table = new Dictionary<(string Row, string Way), (bool? Got, string Facts)>();
        foreach (var way in Way.All)
        {
            Console.WriteLine($"\n==== {way.Name}: {way.What}");
            void Note(string row, bool? got, string facts)
            {
                table[(row, way.Name)] = (got, facts);
                Console.WriteLine($"  = {row}: {(got is null ? "NOT MEASURED" : got.Value ? "yes" : "no")} {facts}");
            }
            if (way.Container && loopback)
            {
                Note("start", null, "the server is on the loopback address (WSL 1), which an AppContainer may not reach");
                continue;
            }
            var place = window.AddHolder(10, 40, 900, 620);
            var edit = window.AddEdit(10, 5, 300, 28);
            // A way that hangs must not take the rest with it.
            var one = new Thread(() =>
            {
                try { One(way, window, place, edit, results, Note); }
                catch (Exception problem) when (problem is not OutOfMemoryException)
                {
                    Console.WriteLine($"  stopped: {problem}");
                    if (!table.ContainsKey(("start", way.Name))) Note("start", null, $"{problem.GetType().Name}: {problem.Message}");
                }
            }) { IsBackground = true };
            one.Start();
            if (!one.Join(150_000)) Console.WriteLine("  stopped: more than 150 s");
            window.TakeFocus();
            MainWindow.Behind(place);
            MainWindow.Behind(edit);
        }
        Print(table, results);
        return table.TryGetValue(("sign-in", "today"), out var control) && control.Got == true ? 0 : 1;
    }

    private static void One(Way way, MainWindow window, nint place, nint edit, string results, Action<string, bool?, string> note)
    {
        var program = Environment.ProcessPath!;
        using var other = new Identity(way);
        using var own = new Identity(way);

        // The attacker first, so that it is there when the victim is made.
        using var attacker = Started.As(other, program, "attack");
        var replies = new BlockingCollection<string>();
        Started.Lines(attacker.Output, replies.Add);
        Started.Lines(attacker.Errors, l => Console.WriteLine($"    attacker error output: {l}"));
        attacker.Resume();
        var there = replies.TryTake(out var first, 15_000) && first == "ready";
        if (!there) Console.WriteLine($"  the attacker did not start: {attacker.State}");
        var saidByAttacker = new Dictionary<string, (bool Got, string Facts)>();
        void Ask(string command)
        {
            if (!there) return;
            attacker.Say(command);
            while (replies.TryTake(out var line, 20_000) && line != "done")
            {
                if (line.Split(' ', 4) is ["r", var name, var got, var facts]) saidByAttacker[name] = (got == "1", facts);
                else Console.WriteLine($"    attacker: {line}");
            }
        }

        using var victim = Started.As(own, program, "connection", way.Container ? @"LOCAL\" : "");
        var facts = new ConcurrentDictionary<string, string>();
        var got = new ConcurrentQueue<string>();
        Started.Lines(victim.Errors, line =>
        {
            if (line.Split(' ', 2) is [var key, var value] && key is "marker" or "event" or "pipe" or "window") facts[key] = value;
            else { got.Enqueue(line); Console.WriteLine($"    victim: {line}"); }
        });
        var reports = new BlockingCollection<SessionEvent>();
        Started.Lines(victim.Output, line =>
        {
            if (ProtocolJson.ReadEvent(line) is not { } report) return;
            if (report.Kind is not ("pong" or "focus")) Console.WriteLine($"    report: {report.Kind} {report.Code} {report.Extended} {report.Text}");
            reports.Add(report);
        });
        var session = (nint)0;
        try
        {
            // Suspended: not one instruction of the victim has run.
            Ask($"early {victim.Id} {victim.ThreadId}");
            victim.Resume();

            void Send(SessionCommand command)
            {
                try
                {
                    CommandPipe.Write(victim.Input, command, (_, _) => [.. _password]);
                    victim.Input.Flush();
                }
                catch (IOException) { }
            }
            SessionEvent? Wait(int seconds, params string[] kinds)
            {
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed.TotalSeconds < seconds)
                    if (reports.TryTake(out var report, 200) && kinds.Contains(report.Kind)) return report;
                return null;
            }

            Send(new SessionCommand("open") { Width = 900, Height = 620 });
            var ready = Wait(25, "ready", "problem");
            note("start", ready?.Kind == "ready", ready?.Kind == "ready" ? "" : $"{ready?.Text}; {victim.State}");
            if (ready?.Kind != "ready") return;
            session = (nint)ready.Window;

            if (way.ClosedAfterReady) Close(victim);
            if (way.Windows)
            {
                // What it may still use of the parent's: its own place and the main window.
                foreach (var handle in new[] { place, window.Handle })
                    Tokens.Win(Native.UserHandleGrantAccess(handle, victim.Job, 1), "UserHandleGrantAccess");
            }
            var moved = ConnectionWindow.MoveIn(session, place, 0, 0, 900, 620);
            note("move-in", moved == 0, moved == 0 ? "" : $"error {moved}");
            window.Give(place);

            var activations = Count(_log, Activation);
            Send(new SessionCommand("connect") { Settings = new ConnectionSettings { Host = _host, Port = _port, User = _user, Domain = "TARGET", ProtectedPassword = [], Clipboard = true } });
            var ended = (SessionEvent?)null;
            var signedIn = Until(40_000, () =>
            {
                if (reports.TryTake(out var report) && report.Kind is "disconnected" or "problem" or "fatal" or "dialog shown") ended = report;
                return ended is not null || Count(_log, Activation) > activations;
            }) && ended is null;
            note("sign-in", signedIn, signedIn ? "" : $"{ended?.Kind} {ended?.Code}/{ended?.Extended} {ended?.Text}; {victim.State}");
            if (!signedIn) Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(results, $"{way.Name}-sign-in.png"));

            if (signedIn)
            {
                var share = 0.0;
                var drawn = Until(20_000, () => (share = Green(place)) > 0.3);
                note("picture", drawn, $"{share:P0} green");
                Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(results, $"{way.Name}.png"));

                void Keyboard()
                {
                    window.Give(place);
                    Send(new SessionCommand("focus"));
                    Thread.Sleep(300);
                }
                // A click in the main window first, so that it really is in front.
                window.Type(edit);
                Keyboard();
                var from = Shared(_events).Length;
                foreach (var key in "QXZ") MainWindow.Press(key);
                var codes = "";
                note("keys", Until(6000, () => (codes = Keys(from, "24", "53", "52")) == "24 53 52"), $"server saw \"{codes}\"");

                // Ten times away to the box of the main window and back into the remote desktop.
                MainWindow.Clear(edit);
                from = Shared(_events).Length;
                for (var i = 0; i < 10; i++)
                {
                    window.TakeFocus();
                    window.Type(edit);
                    MainWindow.Press('Q');
                    Keyboard();
                    MainWindow.Press('X');
                }
                Thread.Sleep(1500);
                var inBox = MainWindow.TextOf(edit).Count(c => c is 'q' or 'Q');
                var there53 = Keys(from, "53").Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                var leaked = Keys(from, "24").Length > 0;
                note("switch-10", inBox == 10 && there53 == 10 && !leaked, $"box {inBox}/10, server {there53}/10{(leaked ? ", a key for the box reached the server" : "")}");

                // The server's screen cannot change its size, so this is the move of the window in ours and keys after it.
                Send(new SessionCommand("move") { Width = 700, Height = 500 });
                var sized = Until(5000, () => MainWindow.Size(session) == (700, 500));
                Thread.Sleep(1000);
                Keyboard();
                from = Shared(_events).Length;
                MainWindow.Press('Z');
                var after = Until(6000, () => Keys(from, "52") == "52");
                note("resize", sized && after && victim.State == "running", $"window {MainWindow.Size(session)}, key after it {(after ? "arrived" : "did not arrive")}");
            }

            // The attacker's turn, while the victim runs and has its picture, if it got that far.
            if (!there || !facts.ContainsKey("window") || victim.State != "running") return;
            var threads = string.Join(",", Threads(victim.Id));
            got.Clear();
            Ask($"late {victim.Id} {threads} {facts.GetValueOrDefault("marker", "0")} {facts["window"]} {facts.GetValueOrDefault("event", "none")} {facts.GetValueOrDefault("pipe", "none")}");
            saidByAttacker["window-message"] = (Until(3000, () => got.Contains("got 1")), "the victim got the message");

            Ask("llhook");
            window.Give(place);
            Send(new SessionCommand("focus"));
            Thread.Sleep(300);
            foreach (var key in "QX") MainWindow.Press(key);
            Thread.Sleep(500);
            Ask("llcount");
            if (signedIn)
            {
                // Typed by the attacker while the victim has the keyboard.
                var from = Shared(_events).Length;
                Ask("type");
                var typed = Until(4000, () => Keys(from, "52") == "52");
                saidByAttacker["types-into-it"] = (typed, typed ? "its key reached the server through the victim" : "");
            }
            Native.PostMessageW(nint.Parse(facts["window"]), Connection.SetClipboard, 0, 0);
            if (Until(3000, () => got.Contains("clipboard set"))) Ask("clipboard");

            Send(new SessionCommand("exit"));
        }
        finally
        {
            // Also what was tried on a victim that did not get further.
            foreach (var (name, said) in saidByAttacker)
            {
                // Without the thing it reaches for, a refusal says nothing.
                var missing = name is "memory-read" or "kept-handle-reads" && !facts.ContainsKey("marker")
                    || name == "named-event" && !facts.ContainsKey("event") || name == "named-pipe" && !facts.ContainsKey("pipe");
                note(name, missing ? null : said.Got, said.Got ? said.Facts : "");
            }
        }
    }

    /// <summary>The access lists of a running process are closed: the process, its threads, and what it makes later.</summary>
    private static void Close(Started victim)
    {
        var closed = Tokens.Descriptor(Identity.Closed);
        const uint access = 4;
        Tokens.Win(Native.SetKernelObjectSecurity(victim.Process, access, closed), "SetKernelObjectSecurity process");
        nint token;
        Tokens.Win(Native.OpenProcessToken(victim.Process, 0x80 | 0x8, &token), "OpenProcessToken of the victim");
        Tokens.DefaultAccess(token, Identity.Closed);
        Native.CloseHandle(token);
        var left = 0;
        foreach (var id in Threads(victim.Id))
        {
            var thread = Native.OpenThread(0x40000, 0, id);
            if (thread == 0 || Native.SetKernelObjectSecurity(thread, access, closed) == 0) left++;
            if (thread != 0) Native.CloseHandle(thread);
        }
        Console.WriteLine($"  access lists closed; {left} threads could not be");
    }

    private static List<int> Threads(int process)
    {
        List<int> all = [];
        var snapshot = Native.CreateToolhelp32Snapshot(4, 0);
        var entry = new Native.ThreadEntry { Size = (uint)sizeof(Native.ThreadEntry) };
        for (var more = Native.Thread32First(snapshot, &entry); more != 0; more = Native.Thread32Next(snapshot, &entry))
            if (entry.Process == (uint)process) all.Add((int)entry.Thread);
        Native.CloseHandle(snapshot);
        return all;
    }

    private static void Print(Dictionary<(string Row, string Way), (bool? Got, string Facts)> table, string results)
    {
        var names = Way.All.Select(w => w.Name).ToArray();
        var lines = new List<string>
        {
            "Experiment 2 of issue 21: an identity of its own for each connection process.",
            "",
            "Upper part: does it still work (ok / FAIL). Lower part: does an attacker with the same kind of identity get through",
            "(OPEN / shut). NOT MEASURED where it was not tried, or where the same try did not succeed in the control (today).",
            "",
            $"| | {string.Join(" | ", names)} |",
            $"|---|{string.Concat(names.Select(_ => "---|"))}",
        };
        foreach (var row in Works.Concat(Ways))
        {
            var works = Works.Contains(row);
            var controlled = table.TryGetValue((row, names[0]), out var control) && control.Got == true;
            lines.Add($"| {row} | {string.Join(" | ", names.Select(way =>
                !table.TryGetValue((row, way), out var cell) || cell.Got is null || !controlled ? "NOT MEASURED"
                : works ? cell.Got.Value ? "ok" : "FAIL" : cell.Got.Value ? "OPEN" : "shut"))} |");
        }
        lines.Add("");
        lines.AddRange(Way.All.Select(w => $"- {w.Name}: {w.What}"));
        lines.Add("");
        lines.AddRange(table.Where(c => c.Value.Facts.Length > 0).Select(c => $"- {c.Key.Way}, {c.Key.Row}: {c.Value.Facts}"));
        foreach (var line in lines) Console.WriteLine(line);
        File.WriteAllLines(Path.Combine(results, "table.md"), lines);
    }

    private static string Setting(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");

    private static bool Until(int milliseconds, Func<bool> done)
    {
        for (var clock = Stopwatch.StartNew(); !done(); Thread.Sleep(100))
            if (clock.ElapsedMilliseconds > milliseconds) return false;
        return true;
    }

    // The files that the server in WSL writes all the time.
    private static string Shared(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return ""; }
    }

    private static int Count(string file, string what) => Shared(file).Split(what).Length - 1;

    // The raw events of the X server name each key by its code: Q is 24, X 53, Z 52.
    private static string Keys(int from, params string[] wanted)
    {
        var all = Shared(_events);
        return string.Join(" ", all[Math.Min(from, all.Length)..].Split("(RawKeyPress)").Skip(1)
            .Select(part => part.Split("detail:") is [_, var rest, ..] ? rest.TrimStart().Split('\n')[0].Trim() : "?")
            .Where(wanted.Contains));
    }

    // The greens of the server's screen, in the place of the picture.
    private static double Green(nint place)
    {
        var (x, y) = MainWindow.Corner(place);
        var picture = Screen.Take(x, y, 800, 560);
        return (double)picture.Pixels.Count(p => (p >> 16 & 0xFF) < 40 && (p >> 8 & 0xFF) is > 130 and < 190 && (p & 0xFF) is > 66 and < 126) / picture.Pixels.Length;
    }
}
