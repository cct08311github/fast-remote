using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;
using FastRemote.WindowsCheck;
using Microsoft.Win32;

namespace PopupTry;

/// <summary>A run that did not get to its expected end. It says nothing about windows that did not come.</summary>
internal sealed class NotReached(string why) : Exception(why);

/// <summary>One planned run and what came of it. Until it ran, it is not measured.</summary>
internal sealed class Row
{
    public required string Scene, Name;
    public required int Repetition;
    public Action<Row>? Body;
    public string Ended = "", Dialogs = "";
    public string? NotMeasured = "not reached";
    public long Mark;
    /// <summary>What else was seen of the run, such as what was in front.</summary>
    public string Note = "";
    /// <summary>The connection processes of the run, and all windows that the recorder has of it.</summary>
    public readonly List<int> Processes = [];
    public Window[] Windows = [];
    public readonly List<Session> Sessions = [];
    public MainWindow? Main;
    public readonly List<nint> Places = [];

    public IEnumerable<Window> Own => Windows.Where(w => Processes.Contains(w.Process) && !w.IsConnectionWindow);
    public Window[] Visible => [.. Own.Where(w => w.Plain)];
    public Window[] Unsure => [.. Own.Where(w => w.Unread && !w.Plain && w.Shown is not null)];
    public int NeverVisible => Own.Count(w => !w.Plain && !(w.Unread && w.Shown is not null));
    public Window[] Others => [.. Windows.Where(w => w.Plain && !Processes.Contains(w.Process))];
}

internal static partial class Scenes
{
    private const string Servers = @"Software\Microsoft\Terminal Server Client\Servers";
    private const string Policies = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string Account = "popup experiment";
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(45);
    private static readonly List<Row> Rows = [];
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly Lock Writing = new();
    private static Recorder _recorder = null!;
    private static string _program = "", _results = "", _host = "", _user = "", _password = "";
    private static string _hash = "";
    private static Forwarder? _forwarder;
    private static bool _controlPassed;
    private static string _controlSays = "not run";

    public static int Run(string program, string results, string[]? only, bool ime)
    {
        (_program, _results, _isIme) = (program, results, ime);
        // With --ime only the controls of the recorder and the scenes of ImeScene.cs.
        Plan(ime ? ["control"] : only);
        if (ime) PlanIme();
        Save();
        // Also when something hangs where no wait has a limit: what is there is written and told.
        using var tooLong = new Timer(_ =>
        {
            Console.WriteLine("The time limit of the whole run is over.");
            Publish();
            Environment.Exit(1);
        }, null, Limit + TimeSpan.FromMinutes(7), Timeout.InfiniteTimeSpan);
        try
        {
            using var recorder = _recorder = new Recorder(results);
            try
            {
                _host = Setting("FASTREMOTE_TEST_HOST");
                _user = Setting("FASTREMOTE_TEST_USER");
                _password = Setting("FASTREMOTE_TEST_PASSWORD");
                _hash = ServerCertificate();
                using var forwarder = _forwarder = new Forwarder(IPEndPoint.Parse("127.0.0.2:4490"), IPEndPoint.Parse("127.0.0.2:3389"));
                foreach (var row in Rows) Do(row);
            }
            catch (Exception problem) when (problem is not OutOfMemoryException) { Console.WriteLine($"The scenes stopped: {problem}"); }
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Console.WriteLine($"The recorder failed: {problem}"); }
        return Publish() && _controlPassed && (!_isIme || _method is not null) ? 0 : 1;
    }

    // ---- what is run ----

    private static void Plan(string[]? only)
    {
        void Add(string scene, string name, int times, Action<Row> body)
        {
            if (scene != "control" && only is not null && !only.Contains(scene)) return;
            for (var i = 1; i <= times; i++)
                Rows.Add(new Row { Scene = scene, Name = name, Repetition = i, Body = body });
        }
        Add("control", "control: prompt shown, then closed", 1, row => Control(row, quickly: false));
        Add("control", "control: prompt shown and closed at once", 1, row => Control(row, quickly: true));
        Add("signin", "1 sign-in", 10, row => SignInAndHold(row, Settings(), 5));
        Add("shared", "2 sign-in with everything shared", 3, row => SignInAndHold(row, Settings() with { Clipboard = true, Printers = true, SmartCards = true, SerialPorts = true }, 10));
        Add("password", "3a wrong password", 5, row => Refused(row, Settings(secret: "Wrong-" + Guid.NewGuid().ToString("N"))));
        Add("password", "3b expired password", 3, row => Refused(row, Settings("EXPIRED_")));
        Add("password", "3c disabled user", 3, row => Refused(row, Settings("DISABLED_")));
        Add("certificate", "4a certificate differs from the record", 3, Differs);
        Add("certificate", "4b certificate changed after the look", 5, Changed);
        Dropped("5a session logged off by the server", "dropped", 3, (_, session) => ServerSession(session, logOff: true));
        Dropped("5b session disconnected by the server", "dropped", 3, (_, session) => ServerSession(session, logOff: false));
        Dropped("5c taken over by a second connection", "dropped", 3, (row, _) => SignIn(Start(row, "second"), Settings()));
        Dropped("5d TCP cut with a reset", "dropped", 3, (_, _) => Require(_forwarder!.Cut() > 0, "no connection at the forwarder"), forwarded: true);
        Dropped("5e TCP frozen 90 s, then cut", "dropped", 1, Freeze, forwarded: true);
        Add("notice", "6 legal notice before the sign-in", 3, Notice);
        Add("hosts", "7a closed port", 3, ClosedPort);
        Add("hosts", "7b server that accepts and closes", 3, Closes);
        Add("hosts", "7c server that answers TLS with X.224", 3, Answers);
        Add("hosts", "7d name that does not resolve", 3, row => NoHost(row, Settings() with { Host = "nosuchhost.invalid" }));
        Add("long", "8 one long session", 1, Long);
        Add("print", "9 printing to the redirected printer", 2, Print);
        // Last of the scenes with the real host: it ends every session there.
        Dropped("5f Remote Desktop service restarted", "dropped", 2, (_, _) => Restart());

        void Dropped(string name, string scene, int times, Action<Row, Session> drop, bool forwarded = false)
        {
            if (only is not null && !only.Contains(scene)) return;
            for (var i = 1; i <= times; i++)
            {
                var settings = () => forwarded ? Settings() with { Port = 4490 } : Settings();
                Rows.Add(new Row { Scene = scene, Name = name, Repetition = i, Body = row => Drop(row, settings(), drop) });
                Rows.Add(new Row { Scene = scene, Name = $"{name}: the reconnect", Repetition = i, Body = row => SignInAndHold(row, settings(), 5) });
            }
        }
    }

    private static void Do(Row row)
    {
        if (Clock.Elapsed > Limit)
        {
            row.NotMeasured = "not reached: the time limit of 45 min";
            Save();
            return;
        }
        Console.WriteLine($"\n==== {row.Name}, repetition {row.Repetition}, at {Clock.Elapsed:mm\\:ss}");
        row.Mark = _recorder.Mark();
        try
        {
            row.Body!(row);
            row.NotMeasured = null;
        }
        catch (NotReached problem) { row.NotMeasured = problem.Message; }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            row.NotMeasured = $"{problem.GetType().Name}: {problem.Message}";
            Console.WriteLine(problem);
        }
        try
        {
            var dialogs = new List<string>();
            foreach (var session in row.Sessions)
            {
                // What has come and was not asked for.
                session.TryWait(0.5);
                dialogs.AddRange(session.Seen.Where(e => e.Kind.StartsWith("dialog", StringComparison.Ordinal)).Select(e => $"{e.Kind} at {e.At} ms"));
            }
            row.Dialogs = string.Join(", ", dialogs);
            if (row.Sessions.FirstOrDefault()?.Seen.LastOrDefault(e => e.Kind is not ("pong" or "dialog shown" or "dialog closed" or "resized")) is { } last)
                row.Ended = _recorder.Redact($"{last.Kind} {last.Code}/{last.Extended} {last.Text}".Trim());
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { row.NotMeasured ??= $"the reports could not be read: {problem.Message}"; }
        for (var i = row.Sessions.Count - 1; i >= 0; i--)
        {
            try { row.Sessions[i].Dispose(); }
            catch (Exception problem) when (problem is not OutOfMemoryException) { Console.WriteLine($"  closing: {problem.Message}"); }
        }
        row.Sessions.Clear();
        row.Main?.Dispose();
        row.Main = null;
        // Only now, so that signing out does not count as the end of the run.
        if (row.Scene is "notice" or "print") SignOut();
        Thread.Sleep(700);
        _recorder.Settle();
        row.Windows = _recorder.Since(row.Mark);
        if (row.Note.Length > 0) Console.WriteLine($"  NOTE {row.Note}");
        if (_isIme)
            foreach (var window in row.Windows.Where(w => w.Plain)) Console.WriteLine($"  WINDOW {Seen(row, window)}");
        Console.WriteLine($"  RESULT {(row.NotMeasured is { } why ? $"NOT MEASURED: {why}" : "measured")}; end: {row.Ended}; dialog reports: {(row.Dialogs.Length == 0 ? "none" : row.Dialogs)}; "
            + $"visible windows of the connection process: {(row.Visible.Length == 0 ? "none" : string.Join(", ", row.Visible.Select(w => $"[{w.Class}] \"{w.Title}\" {w.VisibleFor} ms")))}; "
            + $"never visible: {row.NeverVisible}; shown but gone before read: {row.Unsure.Length}; other processes: {(row.Others.Length == 0 ? "none" : string.Join(", ", row.Others.Select(w => $"{w.Name} [{w.Class}] \"{w.Title}\"")))}");
        if (row.Scene == "control") Judge(row);
        Save();
    }

    // ---- the parts of the scenes ----

    private static ConnectionSettings Settings(string other = "", string? secret = null) => new()
    {
        Host = _host, User = other.Length == 0 ? _user : Setting($"FASTREMOTE_TEST_{other}USER"), Domain = Environment.MachineName, AccountId = Account,
        ProtectedPassword = Secrets.Protect(secret ?? (other.Length == 0 ? _password : Setting($"FASTREMOTE_TEST_{other}PASSWORD")), Account),
        Certificate = _hash,
    };

    /// <summary>As the program writes it before each start, see ControlRecord.</summary>
    private static void Record(string host, string hash)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"{Servers}\{host}");
        key.SetValue("CertHash", Convert.FromHexString(hash), RegistryValueKind.Binary);
    }

    /// <summary>A connection process inside a window of its own in a main window, started as the product starts it.</summary>
    private static Session Start(Row row, string label, bool forTests = false)
    {
        row.Main ??= new MainWindow(960, 700);
        var place = row.Main.AddHolder(0, 0, 900, 650);
        row.Places.Add(place);
        if (!row.Main.Give(place)) throw new NotReached("the main window did not carry out the change of the keyboard");
        var session = new Session(_program, $"{row.Scene} {row.Repetition} {label}", place, 0, 0, 900, 650, signsIn: true, forTests: forTests);
        row.Sessions.Add(session);
        row.Processes.Add(session.Process.Id);
        session.Ready();
        return session;
    }

    private static void Connect(Session session, ConnectionSettings settings)
    {
        // What the program would have written; 4a and 4b write their own.
        if (settings.Certificate is { } hash) Record(settings.Host, hash);
        session.Send(new SessionCommand("connect") { Settings = settings });
    }

    private static SessionEvent WaitFor(Session session, double seconds, params string[] kinds)
    {
        var end = session.TryWait(seconds, kinds)
            ?? throw new NotReached($"no \"{string.Join("\" or \"", kinds)}\" within {seconds} s{(session.Process.HasExited ? ", the process ended" : "")}");
        return end;
    }

    private static void Require(bool good, string otherwise)
    {
        if (!good) throw new NotReached(otherwise);
    }

    private static void SignIn(Session session, ConnectionSettings settings)
    {
        Connect(session, settings);
        var end = WaitFor(session, 90, "signed in", "disconnected", "problem", "fatal", "certificate differs");
        Require(end.Kind == "signed in", $"the sign-in ended with \"{end.Kind}\" {end.Code}/{end.Extended} {end.Text}");
    }

    /// <summary>Stays for this long, in which the connection has to go on.</summary>
    private static void Hold(Session session, double seconds)
    {
        var clock = Stopwatch.StartNew();
        var end = session.TryWait(seconds, "disconnected", "problem", "fatal");
        Require(end is null && !session.Process.HasExited, $"the connection ended after {clock.ElapsedMilliseconds} ms of the hold: {end?.Kind} {end?.Code}/{end?.Extended} {end?.Text}");
    }

    private static void Disconnect(Session session)
    {
        session.Send("disconnect");
        WaitFor(session, 20, "disconnected", "problem", "fatal");
    }

    private static void Control(Row row, bool quickly)
    {
        var session = Start(row, "control", forTests: true);
        session.Send("prompt");
        if (!quickly)
        {
            WaitFor(session, 15, "prompt shown");
            Thread.Sleep(1500);
        }
        session.Send("close-prompt");
        WaitFor(session, 15, "prompt closed");
    }

    private static void Judge(Row row)
    {
        var quickly = row.Name.EndsWith("at once", StringComparison.Ordinal);
        var prompts = row.Own.Where(w => w.Shown is not null && (w.Class == "FastRemote.Prompt" || quickly && w.Unread)).ToArray();
        // The one that is closed at once may be gone before anything about it can be read: then only that it came is asked.
        var connection = row.Windows.Any(w => w.Process == row.Processes.FirstOrDefault() && w.Connection);
        var passed = row.NotMeasured is null && connection && prompts.Length > 0 && (quickly || prompts.Any(w => w.Plain));
        var says = $"{(quickly ? "at once" : "shown")}: {(passed ? "seen" : "NOT SEEN")}"
            + (prompts.Length == 0 ? "" : $" ({string.Join(", ", prompts.Select(w => w.Plain ? "plainly visible" : w.Unread ? "gone before it could be read" : "not plainly visible"))})")
            + (connection ? "" : ", not known as a connection process");
        _controlSays = quickly ? $"{_controlSays}; {says}" : says;
        _controlPassed = (!quickly || _controlPassed) && passed;
        Console.WriteLine($"  CONTROL {says}");
    }

    private static void SignInAndHold(Row row, ConnectionSettings settings, double seconds)
    {
        var session = Start(row, "sign-in");
        SignIn(session, settings);
        Hold(session, seconds);
        Disconnect(session);
    }

    private static void Refused(Row row, ConnectionSettings settings)
    {
        var session = Start(row, "refused");
        Connect(session, settings);
        var end = WaitFor(session, 45, "disconnected", "signed in", "problem", "fatal", "certificate differs");
        Require(end.Kind == "disconnected", $"ended with \"{end.Kind}\" instead of \"disconnected\"");
        session.TryWait(3);
    }

    /// <summary>The SHA-256 of another certificate than the server's.</summary>
    private static string OtherCertificate()
    {
        using var key = RSA.Create(2048);
        using var other = new CertificateRequest("CN=loopback.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
        return Convert.ToHexString(SHA256.HashData(other.RawData));
    }

    private static void Differs(Row row)
    {
        var session = Start(row, "differs");
        Record(_host, _hash);
        session.Send(new SessionCommand("connect") { Settings = Settings() with { Certificate = OtherCertificate() } });
        var end = WaitFor(session, 20, "certificate differs", "asked", "connecting", "signed in", "disconnected", "problem", "fatal");
        Require(end.Kind == "certificate differs", $"\"{end.Kind}\" instead of \"certificate differs\"");
        var more = session.TryWait(5, "asked", "connecting", "connected", "signed in");
        Require(more is null, $"it connected all the same: \"{more?.Kind}\"");
    }

    private static void Changed(Row row)
    {
        var session = Start(row, "changed");
        Connect(session, Settings() with { Certificate = OtherCertificate() });
        SessionEvent? last = null;
        bool Warned() => _recorder.Since(row.Mark).Any(w => w.Process == session.Process.Id && w.Plain && !w.IsConnectionWindow);
        for (var clock = Stopwatch.StartNew(); !Warned() && clock.Elapsed.TotalSeconds < 30;)
        {
            last = session.TryWait(0.2, "signed in", "disconnected", "problem", "fatal", "certificate differs") ?? last;
            if (last is not null) break;
        }
        // The window, if there is one, is left alone.
        Thread.Sleep(5000);
        Require(Warned(), $"no warning window; {(last is null ? "no end within 30 s" : $"ended with \"{last.Kind}\" {last.Code}/{last.Extended} {last.Text}")}");
    }

    private static void Drop(Row row, ConnectionSettings settings, Action<Row, Session> drop)
    {
        var session = Start(row, "dropped");
        SignIn(session, settings);
        Hold(session, 5);
        drop(row, session);
        // The freeze has watched already, and may have taken the report.
        var end = session.Seen.LastOrDefault(e => e.Kind is "disconnected" or "fatal" or "problem") ?? WaitFor(session, 90, "disconnected", "fatal", "problem");
        Require(end.Kind == "disconnected", $"ended with \"{end.Kind}\" instead of \"disconnected\"");
        session.TryWait(10);
    }

    private static void Freeze(Row row, Session session)
    {
        Require(_forwarder!.Freeze() > 0, "no connection at the forwarder");
        var clock = Stopwatch.StartNew();
        session.TryWait(90, "disconnected", "fatal", "problem");
        while (clock.Elapsed.TotalSeconds < 90) Thread.Sleep(200);
        _forwarder.Cut();
    }

    private static void Notice(Row row)
    {
        // A session that is there already shows no notice.
        SignOut();
        using var key = Registry.LocalMachine.OpenSubKey(Policies, writable: true) ?? throw new NotReached("no key of the policies");
        string[] names = ["legalnoticecaption", "legalnoticetext"];
        var old = names.Select(n => key.GetValue(n)).ToArray();
        try
        {
            key.SetValue(names[0], "Made-up notice", RegistryValueKind.String);
            key.SetValue(names[1], "A made-up text before the sign-in.", RegistryValueKind.String);
            var session = Start(row, "notice");
            Connect(session, Settings());
            var end = WaitFor(session, 90, "connected", "disconnected", "problem", "fatal", "certificate differs");
            Require(end.Kind == "connected", $"ended with \"{end.Kind}\" {end.Code}/{end.Extended} {end.Text}");
            var ended = session.TryWait(15, "disconnected", "problem", "fatal");
            Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"notice-{row.Repetition}.png"));
            Require(ended is null, $"the connection ended during the watch: {ended?.Code}/{ended?.Extended} {ended?.Text}");
        }
        finally
        {
            for (var i = 0; i < names.Length; i++)
            {
                if (old[i] is { } value) key.SetValue(names[i], value);
                else key.DeleteValue(names[i], throwOnMissingValue: false);
            }
        }
    }

    /// <summary>Watches until an end or 30 s. A window is left alone.</summary>
    private static void NoHost(Row row, ConnectionSettings settings)
    {
        var session = Start(row, "no host");
        Connect(session, settings);
        var end = session.TryWait(30, "disconnected", "signed in", "problem", "fatal", "certificate differs");
        Require(end?.Kind != "signed in" && end?.Kind != "certificate differs", $"ended with \"{end?.Kind}\"");
        session.TryWait(2);
        Require(end is not null || _recorder.Since(row.Mark).Any(w => w.Process == session.Process.Id && w.Plain && !w.IsConnectionWindow), "no end within 30 s and no window");
    }

    private static void ClosedPort(Row row)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        NoHost(row, Settings() with { Host = "127.0.0.1", Port = port });
    }

    private static void Closes(Row row)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepted = 0;
        var serving = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref accepted);
                }
            }
            catch (Exception problem) when (problem is SocketException or ObjectDisposedException or InvalidOperationException) { }
        });
        try
        {
            NoHost(row, Settings() with { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port });
            Require(accepted > 0, "nothing reached the server");
        }
        finally
        {
            listener.Stop();
            serving.Wait(5000);
        }
    }

    private static void Answers(Row row)
    {
        // The three answers of a server without Network Level Authentication (MS-RDPBCGR 2.2.1.2), one in each repetition.
        (byte Type, byte Value)[] answers = [(3, 2), (2, 0), (2, 1)];
        var (type, value) = answers[(row.Repetition - 1) % answers.Length];
        using var server = new FakeServer([3, 0, 0, 19, 14, 0xD0, 0, 0, 0x12, 0x34, 0, type, 0, 8, 0, value, 0, 0, 0]);
        NoHost(row, Settings() with { Host = "127.0.0.1", Port = server.Port });
        Require(server.Stop().Any(b => b.Length > 0), "nothing reached the server");
    }

    private static void Long(Row row)
    {
        var session = Start(row, "long");
        SignIn(session, Settings());
        (int Width, int Height)[] sizes = [(900, 650), (600, 400), (800, 600), (500, 500)];
        var clock = Stopwatch.StartNew();
        for (var i = 0; clock.Elapsed.TotalSeconds < 180; i++)
        {
            Hold(session, 10);
            session.Send("hide");
            Thread.Sleep(500);
            session.Send("show");
            session.Send("focus");
            var (width, height) = sizes[i % sizes.Length];
            session.Send(new SessionCommand("move") { X = 0, Y = 0, Width = width, Height = height });
        }
        Hold(session, 5);
        Disconnect(session);
    }

    private static void Print(Row row)
    {
        var folder = Environment.GetEnvironmentVariable("PUBLIC") ?? throw new NotReached("no PUBLIC folder");
        var (flag, answer) = (Path.Combine(folder, "fastremote-print.flag"), Path.Combine(folder, "fastremote-print.txt"));
        // The script starts at a sign-in.
        SignOut();
        File.Delete(flag);
        File.Delete(answer);
        var session = Start(row, "print");
        try
        {
            SignIn(session, Settings() with { Printers = true });
            var id = Guid.NewGuid().ToString("N");
            File.WriteAllText(flag, id);
            var said = "";
            for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 150; Thread.Sleep(500))
            {
                try { said = File.Exists(answer) ? File.ReadAllText(answer) : ""; }
                catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
                if (said.Contains(id, StringComparison.Ordinal) && said.Contains("done:", StringComparison.Ordinal)) break;
                // The script may wait for the printing itself while a window stands.
                if (said.Contains(id, StringComparison.Ordinal) && clock.Elapsed.TotalSeconds > 90) break;
            }
            said = said.ReplaceLineEndings(" / ");
            Console.WriteLine($"  inside the session: {said}");
            Require(said.Contains("printers:", StringComparison.Ordinal), "the script inside the session did not answer");
            Require(said.Contains("done: printed to", StringComparison.Ordinal), $"nothing was printed: {said}");
            session.TryWait(30, "disconnected", "fatal");
            Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"print-{row.Repetition}.png"));
        }
        finally
        {
            File.Delete(flag);
            // After the watching: a dialog that stays would hold back the next job, which would then look like no window.
            foreach (var window in _recorder.Since(row.Mark).Where(w => w.Plain && w.Class == "#32770"))
                MainWindow.PostMessageW(window.Handle, 0x10, 0, 0);
        }
    }

    // ---- the server side ----

    // WTS_SESSION_INFOW: filled by Windows.
#pragma warning disable CS0649
    private struct SessionInfo
    {
        public uint Id;
        public nint Station;
        public int State;
    }
#pragma warning restore CS0649

    /// <summary>The sessions of the test user, the active ones first.</summary>
    private static unsafe List<uint> Sessions()
    {
        SessionInfo* all;
        uint count;
        if (WTSEnumerateSessionsW(0, 0, 1, &all, &count) == 0) throw new NotReached($"WTSEnumerateSessions, error {Marshal.GetLastPInvokeError()}");
        var found = new List<(int State, uint Id)>();
        for (var i = 0; i < count; i++)
        {
            char* name;
            uint bytes;
            if (WTSQuerySessionInformationW(0, all[i].Id, 5, &name, &bytes) == 0) continue;
            if (new string(name).Equals(_user, StringComparison.OrdinalIgnoreCase)) found.Add((all[i].State, all[i].Id));
            WTSFreeMemory((nint)name);
        }
        WTSFreeMemory((nint)all);
        return [.. found.OrderBy(f => f.State).Select(f => f.Id)];
    }

    private static void ServerSession(Session session, bool logOff)
    {
        var all = Sessions();
        Require(all.Count > 0, "no session of the test user was found");
        var done = logOff ? WTSLogoffSession(0, all[0], 0) : WTSDisconnectSession(0, all[0], 0);
        Require(done != 0, $"the server could not {(logOff ? "log off" : "disconnect")} the session, error {Marshal.GetLastPInvokeError()}");
    }

    private static void SignOut()
    {
        try
        {
            foreach (var id in Sessions()) WTSLogoffSession(0, id, 1);
        }
        catch (NotReached problem) { Console.WriteLine($"  signing out: {problem.Message}"); }
    }

    private static void Restart()
    {
        using var shell = Process.Start(new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference='Stop'; Restart-Service TermService -Force"]))!;
        if (!shell.WaitForExit(120_000))
        {
            shell.Kill();
            throw new NotReached("the service was not restarted within 120 s");
        }
        Require(shell.ExitCode == 0, $"restarting the service ended with {shell.ExitCode}");
        for (var clock = Stopwatch.StartNew(); ; Thread.Sleep(2000))
        {
            try
            {
                ServerCertificate();
                return;
            }
            catch (Exception problem) when (problem is IOException or SocketException or System.Security.Authentication.AuthenticationException)
            {
                Require(clock.Elapsed.TotalSeconds < 120, "port 3389 does not answer 120 s after the restart");
            }
        }
    }

    /// <summary>The SHA-256 of the certificate that Remote Desktop shows. Accepted only to be read; nothing is sent.</summary>
    private static string ServerCertificate()
    {
        using var client = new TcpClient();
        client.Connect(IPEndPoint.Parse("127.0.0.2:3389"));
        var stream = client.GetStream();
        stream.ReadTimeout = stream.WriteTimeout = 10_000;
        using var tls = new SslStream(stream, false, (_, _, _, _) => true);
        tls.AuthenticateAsClient(_host);
        return Convert.ToHexString(SHA256.HashData(tls.RemoteCertificate!.GetRawCertData()));
    }

    private static string Setting(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");

    // ---- what is written ----

    private static string Table()
    {
        var text = new StringBuilder("## Windows that the connection process opens by itself\n\n"
            + "Against this computer's own Remote Desktop, with an untrusted certificate written down as the program does it. "
            + "Limit: the connection process runs at medium integrity and in no container, unlike the product's, because this computer cannot be signed in to from one. "
            + "Its own ConnectionWindow is left out. A run that did not reach its expected end is NOT MEASURED and says nothing about windows that did not come.\n\n"
            + $"Control: {(_controlPassed ? "passed" : "NOT PASSED")} ({_controlSays})\n\n"
            + (_isIme ? ImeText() : "")
            + "| scene | measured | dialog shown | with a visible window of the connection process | [class] title: first text | visible ms, shortest to longest | shown but gone before read | visible windows of other processes | not measured, but had a visible window |\n"
            + "|---|---|---|---|---|---|---|---|---|\n");
        foreach (var scene in Rows.GroupBy(r => r.Name))
        {
            var measured = scene.Where(r => r.NotMeasured is null).ToArray();
            var visible = scene.SelectMany(r => r.Visible).ToArray();
            var kinds = visible.Select(w => $"[{w.Class}] {w.Title}: {w.FirstText}").Distinct();
            var others = scene.SelectMany(r => r.Others.Select(w => $"{w.Name} [{w.Class}] {w.Title}").Distinct()).GroupBy(s => s).Select(g => $"{g.Key} ({g.Count()} runs)");
            text.Append($"| {scene.Key} | {measured.Length} of {scene.Count()} | {measured.Count(r => r.Dialogs.Contains("dialog shown", StringComparison.Ordinal))} "
                + $"| {(measured.Length == 0 ? "NOT MEASURED" : measured.Count(r => r.Visible.Length > 0).ToString())} | {Report.Cell(string.Join("; ", kinds))} "
                + $"| {(visible.Length == 0 ? "" : $"{visible.Min(w => w.VisibleFor)} to {visible.Max(w => w.VisibleFor)}")} | {scene.Sum(r => r.Unsure.Length)} "
                + $"| {Report.Cell(string.Join("; ", others))} | {scene.Count(r => r.NotMeasured is not null && r.Visible.Length > 0)} |\n");
        }
        var missing = Rows.Where(r => r.NotMeasured is not null).GroupBy(r => (r.Name, r.NotMeasured)).ToArray();
        if (missing.Length > 0) text.Append("\n### Not measured\n\n" + string.Concat(missing.Select(g => $"- {g.Key.Name}, repetition {string.Join(", ", g.Select(r => r.Repetition))}: {Report.Cell(g.Key.NotMeasured!)}\n")));
        var notes = Rows.Where(r => r.Note.Length > 0).ToArray();
        if (notes.Length > 0) text.Append("\n### Notes\n\n" + string.Concat(notes.Select(r => $"- {r.Name}, repetition {r.Repetition}: {Report.Cell(r.Note)}\n")));
        if (_isIme)
            text.Append("\n### Plainly visible windows that appeared while typing\n\n" + string.Concat(Rows.SelectMany(r => r.Windows.Where(w => w.Plain)
                .Select(w => $"- {r.Name}, repetition {r.Repetition}: {Report.Cell(Seen(r, w))}\n"))));
        return text.ToString();
    }

    private static string Seen(Row row, Window w) =>
        $"{(row.Processes.Contains(w.Process) ? row.Scene == "ime-control" ? "the edit box's process" : "connection process" : "other process")} {w.Name} ({w.Process}), [{w.Class}] \"{w.Title}\", "
        + $"owner {(w.OwnerClass.Length == 0 ? "none" : $"[{w.OwnerClass}] of {w.OwnerProcess}")}, {(w.Appeared is { } at ? $"after {at - row.Mark} ms" : "was there")}, visible {w.VisibleFor} ms";

    /// <summary>After every run, so that a run that is cut off has what it came to.</summary>
    private static void Save()
    {
        lock (Writing)
        {
            File.WriteAllText(Path.Combine(_results, "summary.md"), Table());
            File.WriteAllLines(Path.Combine(_results, "runs.tsv"),
            [
                "scene\trepetition\tmeasured\twhy not\tended\tdialog reports\tvisible windows of the connection process\tnever visible\tshown but gone before read\tvisible windows of other processes\tnote",
                .. Rows.Select(r => string.Join('\t', Report.Cell(r.Name), r.Repetition, r.NotMeasured is null, Report.Cell(r.NotMeasured ?? ""), Report.Cell(r.Ended), r.Dialogs,
                    r.Visible.Length, r.NeverVisible, r.Unsure.Length, r.Others.Length, Report.Cell(r.Note))),
            ]);
            File.WriteAllLines(Path.Combine(_results, "windows.tsv"),
            [
                "scene\trepetition\t" + Report.Columns,
                .. Rows.SelectMany(r => r.Windows.Where(w => w.Plain || r.Processes.Contains(w.Process)).Select(w => $"{Report.Cell(r.Name)}\t{r.Repetition}\t{Report.Row(w, r.Mark)}")),
            ]);
        }
    }

    private static bool Publish()
    {
        try
        {
            Save();
            var table = Table();
            Console.WriteLine($"\n{table}");
            if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary) File.AppendAllText(summary, table);
            return true;
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            Console.WriteLine($"The table could not be written: {problem}");
            return false;
        }
    }

    [LibraryImport("wtsapi32", SetLastError = true)] private static unsafe partial int WTSEnumerateSessionsW(nint server, uint reserved, uint version, SessionInfo** sessions, uint* count);
    [LibraryImport("wtsapi32", SetLastError = true)] private static unsafe partial int WTSQuerySessionInformationW(nint server, uint session, int kind, char** buffer, uint* bytes);
    [LibraryImport("wtsapi32", SetLastError = true)] private static partial int WTSLogoffSession(nint server, uint session, int wait);
    [LibraryImport("wtsapi32", SetLastError = true)] private static partial int WTSDisconnectSession(nint server, uint session, int wait);
    [LibraryImport("wtsapi32")] private static partial void WTSFreeMemory(nint memory);
}
