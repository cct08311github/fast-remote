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
    // "works" is sign-in, picture and keys together.
    private static readonly string[] Works = ["works", "start", "move-in", "sign-in", "picture", "keys", "switch-10", "resize"];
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
            var turn = new Turn(way);
            void Note(string row, bool? got, string facts)
            {
                lock (table)
                {
                    // Nothing more from a way that has been given up.
                    if (turn.IsOver) return;
                    table[(row, way.Name)] = (got, facts);
                }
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
                try { One(turn, window, place, edit, results, Note); }
                catch (OperationCanceledException) { }
                catch (Exception problem) when (problem is not OutOfMemoryException)
                {
                    Console.WriteLine($"  stopped: {problem}");
                    if (!table.ContainsKey(("start", way.Name))) Note("start", null, $"{problem.GetType().Name}: {problem.Message}");
                }
            }) { IsBackground = true };
            one.Start();
            var isStuck = false;
            if (!one.Join(way.Seconds * 1000))
            {
                Console.WriteLine($"  stopped: more than {way.Seconds} s");
                lock (table) turn.IsOver = true;
                // Ending its processes frees whatever waits for them.
                turn.Kill();
                isStuck = !one.Join(25_000);
            }
            lock (table)
            {
                bool? Said(string row) => table.TryGetValue((row, way.Name), out var cell) ? cell.Got : null;
                table[("works", way.Name)] = (Pure.All(Said("sign-in"), Said("picture"), Said("keys")), "");
                Print(table, results);
            }
            // Its thread would press keys into the next one.
            if (isStuck)
            {
                Console.WriteLine("The thread of that way did not end: the run stops here.");
                break;
            }
            window.TakeFocus();
            MainWindow.Behind(place);
            MainWindow.Behind(edit);
        }
        foreach (var line in File.ReadAllLines(Path.Combine(results, "table.md"))) Console.WriteLine(line);
        return table.TryGetValue(("works", "today"), out var control) && control.Got == true ? 0 : 1;
    }

    /// <summary>One way while it runs: what it has started, and whether it has been given up.</summary>
    private sealed class Turn(Way way)
    {
        private readonly List<Started> _started = [];
        public Way Way { get; } = way;
        public volatile bool IsOver;

        public Started Add(Started started)
        {
            lock (_started) _started.Add(started);
            if (IsOver) started.Kill();
            return started;
        }

        public void Kill()
        {
            lock (_started) foreach (var started in _started) started.Kill();
        }

        public void Check()
        {
            if (IsOver) throw new OperationCanceledException();
        }

        public bool Until(int milliseconds, Func<bool> done)
        {
            for (var clock = Stopwatch.StartNew(); ; Thread.Sleep(100))
            {
                Check();
                if (done()) return true;
                if (clock.ElapsedMilliseconds > milliseconds) return false;
            }
        }

        public void Press(char key)
        {
            Check();
            MainWindow.Press(key);
        }
    }

    private static void One(Turn turn, MainWindow window, nint place, nint edit, string results, Action<string, bool?, string> note)
    {
        var way = turn.Way;
        var program = Environment.ProcessPath!;
        using var other = new Identity(way);
        using var own = new Identity(way);
        uint session;
        Native.ProcessIdToSessionId((uint)Environment.ProcessId, &session);

        // The attacker first, so that it is there when the victim is made.
        using var attacker = way.Short ? null : turn.Add(Started.As(other, program, "attack"));
        var replies = new BlockingCollection<string>();
        var pending = new Dictionary<string, string>();
        var unsure = new HashSet<string>();
        var number = 0;
        var there = false;
        void Ask(string command)
        {
            if (!there) return;
            turn.Check();
            var asked = ++number;
            attacker!.Say($"{asked} {command}");
            // A late "done" of an earlier command does not end this one.
            while (replies.TryTake(out var line, 20_000) && line != $"done {asked}")
            {
                turn.Check();
                if (line.Split(' ', 4) is ["r", var name, var verdict, var said])
                {
                    if (verdict is "p" or "q")
                    {
                        pending[name] = said;
                        if (verdict == "q") unsure.Add(name);
                    }
                    else note(name, verdict == "-" ? null : verdict == "1", said);
                }
                else Console.WriteLine($"    attacker: {line}");
            }
        }
        if (attacker is not null)
        {
            Started.Lines(attacker.Output, replies.Add);
            Started.Lines(attacker.Errors, l => Console.WriteLine($"    attacker error output: {l}"));
            attacker.Resume();
            there = replies.TryTake(out var first, 15_000) && first == "ready";
            if (!there) Console.WriteLine($"  the attacker did not start: {attacker.State}");
            var mine = $"frid-{attacker.Id}";
            Ask($"self {Pure.EventPath((int)session, other.ObjectPath, mine)} {Pure.PipePath((int)session, other.ObjectPath, mine)} {(way.Container ? "local" : "plain")} {(way.ClosedAtStart ? 1 : 0)}");
        }

        using var victim = turn.Add(Started.As(own, program, "connection", way.Container ? "local" : "plain"));
        var facts = new ConcurrentDictionary<string, string>();
        var got = new ConcurrentQueue<string>();
        Started.Lines(victim.Errors, line =>
        {
            if (line.Split(' ', 2) is [var key, var value] && key is "marker" or "event" or "pipe" or "thread" or "window") facts[key] = value;
            else { got.Enqueue(line); Console.WriteLine($"    victim: {line}"); }
        });
        var reports = new BlockingCollection<SessionEvent>();
        Started.Lines(victim.Output, line =>
        {
            if (ProtocolJson.ReadEvent(line) is not { } report) return;
            if (report.Kind is not ("pong" or "focus")) Console.WriteLine($"    report: {report.Kind} {report.Code} {report.Extended} {report.Text}");
            reports.Add(report);
        });
        // Suspended: not one instruction of the victim has run.
        Ask($"early {victim.Id} {victim.ThreadId}");
        victim.Resume();

        void Send(SessionCommand command)
        {
            turn.Check();
            try
            {
                CommandPipe.Write(victim.Input, command, (_, _) => [.. _password]);
                victim.Input.Flush();
            }
            catch (IOException) { }
        }

        Send(new SessionCommand("open") { Width = 900, Height = 620 });
        SessionEvent? ready = null;
        turn.Until(way.Short ? 8000 : 25_000, () =>
        {
            while (reports.TryTake(out var report)) if (report.Kind is "ready" or "problem") ready = report;
            return ready is not null || victim.State != "running";
        });
        note("start", ready?.Kind == "ready", ready?.Kind == "ready" ? "" : $"{ready?.Text}; {victim.State}");
        var signedIn = false;
        var main = (nint)0;
        if (ready?.Kind == "ready")
        {
            main = (nint)ready.Window;
            if (way.ClosedAfterReady) Close(victim);
            if (way.Windows)
            {
                // What it may still use of the parent's: its own place and the main window.
                foreach (var handle in new[] { place, window.Handle })
                    Tokens.Win(Native.UserHandleGrantAccess(handle, victim.Job, 1), "UserHandleGrantAccess");
            }
            var moved = ConnectionWindow.MoveIn(main, place, 0, 0, 900, 620);
            note("move-in", moved == 0, moved == 0 ? "" : $"error {moved}");
            window.Give(place);

            var activations = Count(_log, Activation);
            Send(new SessionCommand("connect") { Settings = new ConnectionSettings { Host = _host, Port = _port, User = _user, Domain = "TARGET", ProtectedPassword = [], Clipboard = true } });
            var ended = "";
            var (isDialog, seen) = (false, "");
            signedIn = turn.Until(way.Short ? 10_000 : 40_000, () =>
            {
                while (reports.TryTake(out var report))
                {
                    if (report.Kind is "disconnected" or "problem" or "fatal") ended = $"{report.Kind} {report.Code}/{report.Extended} {report.Text}";
                    // Also sent when there is nothing to see: only a window on the screen counts.
                    else if (report.Kind == "dialog shown") isDialog = true;
                }
                if (isDialog && ended.Length == 0)
                {
                    var shown = Dialogs(victim.Id);
                    // Seen twice, so that one that only flashes does not count.
                    if (shown.Length > 0 && seen.Length > 0) ended = $"a dialog is on the screen: {shown}";
                    seen = shown;
                }
                return ended.Length > 0 || Count(_log, Activation) > activations;
            }) && ended.Length == 0;
            note("sign-in", signedIn, signedIn ? "" : $"{ended}{(isDialog ? "; the control said \"dialog shown\"" : "")}; {victim.State}");
            if (!signedIn) Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(results, $"{way.Name}-sign-in.png"));
        }

        void Keyboard()
        {
            turn.Check();
            window.Give(place);
            Send(new SessionCommand("focus"));
            Thread.Sleep(300);
        }
        // A key of the parent's own that reaches the server shows that the victim has the keyboard just then.
        bool HasKeyboard()
        {
            Keyboard();
            var from = Shared(_events).Length;
            turn.Press('Q');
            return turn.Until(4000, () => Keys(from, "24") == "24");
        }

        if (signedIn)
        {
            var share = 0.0;
            var drawn = turn.Until(way.Short ? 8000 : 20_000, () => (share = Green(place)) > 0.3);
            note("picture", drawn, $"{share:P0} green");
            Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(results, $"{way.Name}.png"));

            // A click in the main window first, so that it really is in front.
            window.Type(edit);
            Keyboard();
            var from = Shared(_events).Length;
            foreach (var key in "QXZ") turn.Press(key);
            var codes = "";
            note("keys", turn.Until(6000, () => (codes = Keys(from, "24", "53", "52")) == "24 53 52"), $"server saw \"{codes}\"");
        }
        if (way.Short) return;

        if (signedIn)
        {
            // Ten times away to the box of the main window and back into the remote desktop.
            MainWindow.Clear(edit);
            var from = Shared(_events).Length;
            for (var i = 0; i < 10; i++)
            {
                turn.Check();
                window.TakeFocus();
                window.Type(edit);
                turn.Press('Q');
                Keyboard();
                turn.Press('X');
            }
            Thread.Sleep(1500);
            var inBox = MainWindow.TextOf(edit).Count(c => c is 'q' or 'Q');
            var arrived = Keys(from, "53").Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            var leaked = Keys(from, "24").Length > 0;
            note("switch-10", inBox == 10 && arrived == 10 && !leaked, $"box {inBox}/10, server {arrived}/10{(leaked ? ", a key for the box reached the server" : "")}");

            // The server's screen cannot change its size, so this is the move of the window in ours and keys after it.
            Send(new SessionCommand("move") { Width = 700, Height = 500 });
            var sized = turn.Until(5000, () => MainWindow.Size(main) == (700, 500));
            Thread.Sleep(1000);
            Keyboard();
            from = Shared(_events).Length;
            turn.Press('Z');
            var after = turn.Until(6000, () => Keys(from, "52") == "52");
            note("resize", sized && after && victim.State == "running", $"window {MainWindow.Size(main)}, key after it {(after ? "arrived" : "did not arrive")}");
        }

        // The attacker's turn, while the victim runs and has its picture, if it got that far.
        if (!there || !facts.ContainsKey("window") || victim.State != "running") return;
        var probe = nint.Parse(facts["window"]);
        // Asked here, outside every Job: a limited attacker may be told nothing.
        uint process;
        var thread = Native.GetWindowThreadProcessId(probe, &process);
        var victims = $"frid-{victim.Id}";
        got.Clear();
        Ask($"late {victim.Id} {string.Join(",", Threads(victim.Id))} {facts.GetValueOrDefault("marker", "0")} {probe} {thread} "
            + $"{(facts.ContainsKey("event") ? Pure.EventPath((int)session, own.ObjectPath, victims) : "none")} {(facts.ContainsKey("pipe") ? Pure.PipePath((int)session, own.ObjectPath, victims) : "none")}");
        if (pending.TryGetValue("window-message", out var posted))
        {
            var received = turn.Until(3000, () => got.Contains("got 1"));
            note("window-message", received ? true : unsure.Contains("window-message") ? null : false, received ? "the victim got the message" : $"{posted}, not received");
        }

        Ask("llhook");
        if (signedIn && HasKeyboard()) Ask("llcount");
        else note("keyboard-hook-sees-keys", null, "the server did not see the parent's key just before");
        if (signedIn && HasKeyboard())
        {
            // Typed by the attacker while the victim has the keyboard.
            var from = Shared(_events).Length;
            Ask("type");
            if (pending.TryGetValue("types-into-it", out var sent))
            {
                var typed = turn.Until(4000, () => Keys(from, "52") == "52");
                note("types-into-it", typed, typed ? "its key reached the server through the victim" : $"{sent}; the key did not reach the server");
            }
        }
        else note("types-into-it", null, "the server did not see the parent's key just before");
        Native.PostMessageW(probe, Connection.SetClipboard, 0, 0);
        if (turn.Until(3000, () => got.Contains("clipboard set"))) Ask("clipboard");
        else note("clipboard-read", null, "the victim could not put its text there");
        Send(new SessionCommand("exit"));
    }

    /// <summary>Class, title and texts of the windows of a process that are on the screen.</summary>
    private static string Dialogs(int process) => string.Join("; ", MainWindow.ShownOfProcess(process)
        .Where(w => MainWindow.Size(w) is (> 0, > 0))
        .Select(w =>
        {
            List<string> texts = [];
            for (var child = Native.FindWindowExW(w, 0, 0, 0); child != 0; child = Native.FindWindowExW(w, child, 0, 0))
                if (MainWindow.ReadText(child) is { Length: > 0 } text) texts.Add(text);
            return $"class {MainWindow.ClassOf(w)}, title \"{MainWindow.ReadText(w)}\", texts \"{string.Join(" | ", texts)}\"";
        }));

    /// <summary>The access lists of a running process are closed: the process, its threads, and what it makes later.</summary>
    private static void Close(Started victim)
    {
        var closed = Tokens.Descriptor(Pure.Closed);
        const uint access = 4;
        Tokens.Win(Native.SetKernelObjectSecurity(victim.Process, access, closed), "SetKernelObjectSecurity process");
        nint token;
        Tokens.Win(Native.OpenProcessToken(victim.Process, 0x80 | 0x8, &token), "OpenProcessToken of the victim");
        Tokens.DefaultAccess(token, Pure.Closed);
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
            bool? Said(string way) => table.TryGetValue((row, way), out var cell) ? cell.Got : null;
            lines.Add($"| {row} | {string.Join(" | ", names.Select(way => Pure.Cell(works, Said(way), Said(names[0]))))} |");
        }
        lines.Add("");
        lines.AddRange(Way.All.Select(w => $"- {w.Name}: {w.What}"));
        lines.Add("");
        lines.AddRange(table.Where(c => c.Value.Facts.Length > 0).Select(c => $"- {c.Key.Way}, {c.Key.Row}: {c.Value.Facts}"));
        File.WriteAllLines(Path.Combine(results, "table.md"), lines);
    }

    private static string Setting(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");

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
