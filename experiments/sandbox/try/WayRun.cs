using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;
using FastRemote.WindowsCheck;
using Microsoft.Win32;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>Measures every item for one way. Runs in the parent, which has the rights of a normal user.</summary>
internal sealed class WayRun
{
    private const string Untrusted = "127.0.0.2";
    private const string Servers = @"Software\Microsoft\Terminal Server Client\Servers\";
    private readonly Way _way;
    private readonly string _program, _connection, _results;
    // True once the password goes over the pipe to the executable of its own, because the saved one did not work.
    private bool _handed;
    private readonly string _public = Environment.GetEnvironmentVariable("PUBLIC") ?? @"C:\Users\Public";
    private readonly MainWindow _main;
    private readonly Target _target;
    private readonly nint _holder;
    private Link? _link;

    public WayRun(Way way, string program, string connection, string results)
    {
        (_way, _program, _connection, _results) = (way, program, connection, results);
        _main = new MainWindow(960, 700);
        _holder = _main.AddHolder(0, 0, 901, 650);
        _target = new Target();
    }

    public void Run()
    {
        var name = _way.Name;
        var started = DateTime.UtcNow;
        Report.Fact($"parent: {Tokens.Describe(GetCurrentProcess())}");
        // Above what else is on the screen, and in front, as a program that a person uses.
        SetWindowPos(_main.Handle, -1, 0, 0, 0, 0, 0x1 | 0x2);
        Activate();
        Report.Fact($"window in front: {MainWindow.Front()}, own process {Environment.ProcessId}");
        ForgetCertificate();
        // Held open with an inheritable handle while the processes are started, to see who gets it without being given it.
        var marker = $"sandbox-inheritable-{name}.txt";
        using var inheritable = new FileStream(Path.Combine(_results, marker), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        SetHandleInformation(inheritable.SafeFileHandle.DangerousGetHandle(), 1, 1);

        Item("start", 60, () =>
        {
            if (!_main.Give(_holder)) throw new InvalidOperationException("the parent could not open its place for the child");
            _link = Start(_holder, out var facts);
            return facts;
        });
        Item("token", 20, () => Tokens.Describe(Live().Process.Handle));
        Item("handles", 20, () => Handles.Inherited(Live().Process.Handle, marker));
        Item("window-create", 15, () =>
        {
            var link = Live();
            var parent = GetAncestor(link.Window, 1);
            return parent == _holder && IsWindowVisible(link.Window) != 0
                ? "the child's window is a visible child of the parent's window"
                : throw new InvalidOperationException($"parent of the child's window is {parent}, expected {_holder}; visible {IsWindowVisible(link.Window)}");
        });
        var starts = _link is not null;
        // Each start is a new process; only one is open at a time besides the first.
        Item("start-time", 60, () =>
        {
            Live();
            List<double> times = [];
            for (var i = 0; i < 6; i++)
            {
                var clock = Stopwatch.StartNew();
                using var link = Start(_holder, out _);
                if (i > 0) times.Add(clock.Elapsed.TotalMilliseconds);
            }
            var sorted = times.Order().ToArray();
            return $"measured on a GitHub-hosted machine: median {sorted[2]:F0} ms, from {sorted[0]:F0} to {sorted[^1]:F0} (5 starts after one not counted; the making of the token or container is included)";
        });
        var signedIn = false;
        Item("signin", 80, () =>
        {
            var link = Live();
            var end = SignIn(link, Host("FASTREMOTE_TEST_HOST"), name == "a" ? 70 : 40);
            var asked = link.Seen.Any(e => e.Kind == "asked");
            signedIn = end?.Kind == "signed in";
            Report.Result(name, "dpapi", asked ? "WORKS" : end?.Kind == "problem" ? "DOES NOT WORK" : "NOT TESTED",
                asked ? "the child opened the saved password and started to connect" : $"{end?.Text} 0x{end?.Code:X8}");
            return signedIn ? $"signed in after {link.Clock.ElapsedMilliseconds} ms from the start" : throw new InvalidOperationException(Described(end, link));
        });
        // Without the saved password the rest is measured with one that is handed over, if the process starts at all.
        if (starts && !signedIn)
        {
            _link?.Dispose();
            _link = null;
            _handed = true;
            Item("signin-handed", 80, () =>
            {
                _main.Give(_holder);
                _link = Start(_holder, out var facts);
                var end = SignIn(_link, Host("FASTREMOTE_TEST_HOST"), 40);
                signedIn = end?.Kind == "signed in";
                return signedIn ? $"signed in; {facts}; the items below use this connection (executable of its own)"
                    : throw new InvalidOperationException(Described(end, _link));
            });
        }

        Link SignedIn() => signedIn ? Live() : throw new NotTested("no signed-in connection");

        var agent = false;
        if (signedIn)
        {
            agent = Until(name == "a" ? 100_000 : 25_000, AgentAlive);
            Report.Fact($"the helper inside the remote session {(agent ? "answers" : "does NOT answer")}");
        }
        Link WithAgent() => agent ? SignedIn() : throw new NotTested("no signed-in connection or the helper in the remote session does not answer");

        Item("size-start", 45, () => RemoteSize(SignedIn(), 900, 650, false));
        Item("picture", 45, () =>
        {
            WithAgent();
            double share = 0;
            var found = Until(30_000, () => (share = Green()) > 0.3);
            Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"{name}-picture.png"));
            return found ? $"{share:P0} of the child's place has the color of the remote window" : throw new InvalidOperationException($"only {share:P0} of the place has the color of the remote window");
        });
        Item("size-change", 45, () =>
        {
            var link = SignedIn();
            link.Send(new SessionCommand("move") { Width = 800, Height = 600 });
            var facts = RemoteSize(link, 800, 600, true);
            link.Send(new SessionCommand("move") { Width = 900, Height = 650 });
            link.TryWait(8, "resized");
            return facts;
        });
        Item("keyboard", 90, () => Keyboard(SignedIn()));
        Item("mouse", 30, () =>
        {
            WithAgent();
            _main.Give(_holder);
            var (x, y) = MainWindow.Corner(_holder);
            var before = Remote("click");
            MainWindow.Click(x + 300, y + 300);
            var seen = "";
            return Until(8000, () => (seen = Remote("click")) != before && seen.StartsWith("300 300 ", StringComparison.Ordinal))
                ? "a click at 300,300 of the place arrived at 300,300 of the remote screen"
                : throw new InvalidOperationException($"the remote side has \"{seen}\"");
        });
        Item("keys", 30, () =>
        {
            WithAgent();
            _main.Give(_holder);
            var (x, y) = MainWindow.Corner(_holder);
            // The text box in the remote session empties itself when it is clicked.
            MainWindow.Click(x + 100, y + 30);
            Thread.Sleep(1000);
            foreach (var key in "QXZ") MainWindow.Press(key);
            var seen = "";
            return Until(8000, () => (seen = Remote("text")).Equals("qxz", StringComparison.OrdinalIgnoreCase))
                ? "three keys arrived in the remote text box" : throw new InvalidOperationException($"the remote text box has \"{seen}\"");
        });
        Item("take-back", 30, () =>
        {
            var link = SignedIn();
            Take(link);
            _main.TakeFocus();
            if (!Until(3000, () => MainWindow.Focus().Window == _main.Handle)) throw new InvalidOperationException($"the keyboard is with process {MainWindow.Focus().Process}");
            var (before, remote) = (_main.KeysSeen, Remote("text"));
            MainWindow.Press('K');
            Thread.Sleep(1500);
            return _main.KeysSeen > before && Remote("text") == remote ? "the parent has the keyboard and gets the keys"
                : throw new InvalidOperationException($"keys seen by the parent {_main.KeysSeen - before}, remote text {(Remote("text") == remote ? "unchanged" : "CHANGED")}");
        });
        Item("clip-out", 40, () =>
        {
            var given = Offer(WithAgent());
            var text = $"made-up local {name} {Guid.NewGuid():N}";
            _target.SetClipboard(text);
            var seen = "";
            return Until(15_000, () => (seen = Remote("clip")) == text) ? $"text of this computer was on the remote clipboard; {given}"
                : throw new InvalidOperationException($"the remote clipboard has \"{seen}\"");
        });
        Item("clip-in", 40, () =>
        {
            var given = Offer(WithAgent());
            var text = $"made-up remote {name} {Guid.NewGuid():N}";
            File.WriteAllText(Path.Combine(_public, "sandbox-set-clip.txt"), text);
            var seen = "";
            return Until(20_000, () => (seen = Target.ReadClipboard()) == text) ? $"text of the remote side was on the clipboard of this computer; {given}"
                : throw new InvalidOperationException($"the clipboard of this computer has \"{seen}\"");
        });
        Item("hang", 40, () =>
        {
            var link = SignedIn();
            var given = Offer(link);
            _main.LongestStop();
            link.Send(new SessionCommand("hang") { Width = 8000 });
            Thread.Sleep(200);
            link.Send("ping");
            var silent = link.TryWait(3, "pong") is null;
            _main.TakeFocus();
            Thread.Sleep(2500);
            var stop = _main.LongestStop();
            return silent && stop < 3000 ? $"no answer to a ping for 3 s; the parent's window stood still for {stop} ms at most, without ending the child; before it, {given}"
                : throw new InvalidOperationException($"answered the ping: {!silent}; the parent's window stood still for {stop} ms");
        });
        Item("crash", 40, () =>
        {
            var link = SignedIn();
            Thread.Sleep(4000);
            _main.LongestStop();
            link.Send("crash");
            if (!link.Process.WaitForExit(15000)) throw new InvalidOperationException("the process did not end");
            Thread.Sleep(500);
            var (code, stop) = (link.Process.ExitCode, _main.LongestStop());
            return stop < 3000 ? $"ended with {code}, noticed; the parent's window stood still for {stop} ms"
                : throw new InvalidOperationException($"ended with {code}; the parent's window stood still for {stop} ms");
        });
        _link?.Dispose();
        _link = null;

        Item("window-setparent", 60, () =>
        {
            if (!starts) throw new NotTested("the process does not start this way");
            using var link = Start(0, out _);
            var place = _main.AddHolder(0, 0, 901, 650);
            _main.Give(place);
            var was = SetParent(link.Window, place);
            var error = Marshal.GetLastPInvokeError();
            var parent = GetAncestor(link.Window, 1);
            link.Send("ping");
            var alive = link.TryWait(5, "pong") is not null;
            return was != 0 && parent == place && alive ? "SetParent moved the window, and the child still answers"
                : throw new InvalidOperationException($"SetParent returned {was}, error {error}, parent now {parent}, expected {place}, child answers {alive}");
        });
        _main.Give(_holder);

        if (starts && !_way.Short) Certificate(name);
        if (starts && !_handed)
        {
            _handed = true;
            Item("signin-handed", 80, () =>
            {
                _main.Give(_holder);
                using var link = Start(_holder, out var facts);
                var end = SignIn(link, Host("FASTREMOTE_TEST_HOST"), 40);
                link.Send("disconnect");
                link.TryWait(10, "disconnected");
                return end?.Kind == "signed in" ? $"signed in; {facts}" : throw new InvalidOperationException(Described(end, link));
            });
        }

        Item("disk", 20, () =>
        {
            if (!signedIn) throw new NotTested("no signed-in connection");
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var roots = new[] { Path.Combine(local, "Microsoft", "Terminal Server Client"), Path.Combine(local + "Low", "Microsoft"), Path.GetTempPath() };
            var changed = roots.Where(Directory.Exists).SelectMany(root => Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                .Where(f => File.GetLastWriteTimeUtc(f) >= started && !f.Contains("sandbox", StringComparison.OrdinalIgnoreCase)).Distinct().ToArray();
            return $"{changed.Length} files new or changed (a refused write does not show here, see the gain rows): {string.Join(", ", changed.Take(12))}";
        });

        Gains(name);
        _main.Dispose();
    }

    private static readonly string[] ShortRun = ["start", "start-time", "token", "handles", "window-create", "signin", "signin-handed", "picture", "keys"];

    private void Item(string item, int seconds, Func<string> check)
    {
        if (_way.Short && !ShortRun.Contains(item)) Report.Result(_way.Name, item, "NOT TESTED", "not part of the short run of this variant");
        else Report.Item(_way.Name, item, seconds, check);
    }

    private Link Start(nint parent, out string facts)
    {
        var process = _handed
            ? Started.As(_way, _connection, ["--password-on-pipe", "--for-tests"], _holder, _main.Handle)
            : Started.As(_way, _program, ["--rdp-session", "--for-tests"], _holder, _main.Handle);
        var password = _handed ? Encoding.Unicode.GetBytes(Environment.GetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD") ?? "") : null;
        var link = new Link(process, parent, password: password);
        var notes = string.Join("; ", process.Notes);
        if (!link.TryReady())
        {
            var exit = process.HasExited ? $"ended with {process.ExitCode}" : "still running";
            var seen = string.Join(", ", link.Seen.Select(e => $"{e.Kind} {e.Text}"));
            link.Dispose();
            throw new InvalidOperationException($"no \"ready\" within 25 s, {exit}; {seen}; {notes}");
        }
        facts = $"ready after {link.Clock.ElapsedMilliseconds} ms; {notes}";
        return link;
    }

    private Link Live() => _link is { } link && !link.Process.HasExited ? link : throw new NotTested("the connection process is not running");

    private static string Host(string variable) => Environment.GetEnvironmentVariable(variable) ?? Untrusted;

    // With the password on the pipe the field only has to be there: the host never opens it.
    private ConnectionSettings Settings(string host) => new()
    {
        Host = host, User = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_USER") ?? "", Domain = Environment.MachineName, AccountId = "test account",
        ProtectedPassword = _handed ? [0] : Secrets.Protect(Environment.GetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD") ?? "", "test account"),
    };

    private SessionEvent? SignIn(Link link, string host, double seconds)
    {
        link.Send(new SessionCommand("connect") { Settings = Settings(host) });
        return link.TryWait(seconds, "signed in", "disconnected", "problem", "fatal", "dialog shown");
    }

    private static string Described(SessionEvent? end, Link link) =>
        $"ended with \"{end?.Kind ?? "nothing in time"}\" {end?.Code}/{end?.Extended} {end?.Text}; process {(link.Process.HasExited ? "ended " + link.Process.ExitCode : "running")}";

    private void Activate()
    {
        var (x, y) = MainWindow.Corner(_main.Handle);
        MainWindow.Click(x + 300, y - 12);
    }

    /// <summary>Gives the keyboard to the child, as the program does for the tab in front.</summary>
    private void Take(Link link)
    {
        if (!_main.Give(_holder)) throw new InvalidOperationException("the parent's window did not carry out the change");
        link.Send("focus");
        if (!Until(3000, () => MainWindow.Focus().Process == link.Process.Id))
            throw new InvalidOperationException($"the child did not get the keyboard, process {MainWindow.Focus().Process} has it");
    }

    private string Offer(Link link)
    {
        try
        {
            Take(link);
            return "the child had the keyboard";
        }
        catch (InvalidOperationException problem) { return problem.Message; }
    }

    private string Keyboard(Link link)
    {
        int turns = 0, child = 0, main = 0, other = 0;
        var clock = Stopwatch.StartNew();
        while (turns < 100 && turns * 2 - child - main < 10 && clock.Elapsed.TotalSeconds < 70)
        {
            turns++;
            _main.Give(_holder);
            link.Send("focus");
            if (Until(1000, () => MainWindow.Focus().Process == link.Process.Id)) child++;
            else if (MainWindow.Focus().Process != Environment.ProcessId) other++;
            _main.TakeFocus();
            if (Until(1000, () => MainWindow.Focus().Window == _main.Handle)) main++;
        }
        var facts = $"{turns * 2} hand-overs of 200: the child had it {child} of {turns}, the parent {main} of {turns}, a third process {other}; taken back more than once {_main.Retried}; front {MainWindow.Front()}";
        return turns == 100 && child == 100 && main == 100 ? facts : throw new InvalidOperationException(facts);
    }

    private bool AgentAlive()
    {
        var file = Path.Combine(_public, "sandbox-remote-alive.txt");
        return File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromSeconds(4);
    }

    private string Remote(string what) => ReadShared(Path.Combine(_public, $"sandbox-remote-{what}.txt"));

    private static string ReadShared(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Trim();
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }
    }

    private static string RemoteSize(Link link, int width, int height, bool report)
    {
        if (report && !link.Seen.Any(e => e.Kind == "resized" && e.Code == width && e.Extended == height))
        {
            var until = DateTime.UtcNow.AddSeconds(15);
            SessionEvent? next;
            while ((next = link.TryWait((until - DateTime.UtcNow).TotalSeconds, "resized")) is not null && (next.Code != width || next.Extended != height)) { }
        }
        var file = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_SIZE_FILE") ?? "";
        var seen = "";
        return Until(20_000, () => File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromSeconds(3) && (seen = ReadShared(file)) == $"{width} {height}")
            ? $"the screen inside the remote session is {seen}" : throw new InvalidOperationException($"the screen inside the remote session is \"{seen}\" instead of {width} {height}");
    }

    private double Green()
    {
        var (x, y) = MainWindow.Corner(_holder);
        var picture = Screen.Take(x, y, 900, 650);
        var green = picture.Pixels.Count(p => (p >> 16 & 0xFF) < 40 && (p >> 8 & 0xFF) is > 130 and < 190 && (p & 0xFF) is > 66 and < 126);
        return (double)green / picture.Pixels.Length;
    }

    private static string Remembered()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Servers + Untrusted);
        return key?.GetValue("CertHash") is byte[] hash ? Convert.ToHexString(hash) : "";
    }

    private static void ForgetCertificate() => Registry.CurrentUser.DeleteSubKeyTree(Servers + Untrusted, false);

    /// <summary>A server under a name that its certificate does not have: Windows warns, and a person decides.</summary>
    private void Certificate(string name)
    {
        var answered = false;
        Item("cert-prompt", 90, () =>
        {
            ForgetCertificate();
            using var link = Start(_holder, out _);
            _main.Give(_holder);
            var shown = SignIn(link, Untrusted, 40);
            if (shown?.Kind != "dialog shown") throw new InvalidOperationException("no warning: " + Described(shown, link));
            List<nint> parts = [];
            nint dialog = 0, yes = 0, remember = 0;
            Until(8000, () =>
            {
                foreach (var window in Windows())
                {
                    var inside = Windows(window);
                    var button = inside.FirstOrDefault(w => Text(w).Replace("&", "") == "Yes");
                    if (button != 0) (dialog, yes, parts) = (window, button, inside);
                }
                return yes != 0;
            });
            Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"{name}-warning.png"));
            if (yes == 0)
            {
                var all = string.Join(", ", Windows().Where(w => ProcessOf(w) == link.Process.Id).Select(w => $"{MainWindow.ClassOf(w)} \"{Text(w)}\""));
                throw new InvalidOperationException($"the control said it shows a warning, but no button \"Yes\" was found; visible windows of the child: {all}");
            }
            remember = parts.FirstOrDefault(w => Text(w).Contains("ask me again", StringComparison.OrdinalIgnoreCase));
            var facts = $"window {MainWindow.ClassOf(dialog)} \"{Text(dialog)}\" of process {ProcessOf(dialog)} (child {link.Process.Id}), parts: {string.Join(" | ", parts.Select(Text).Where(t => t.Length > 0))}";
            if (remember != 0) facts += $"; box \"do not ask again\" clicked, on top {ClickOn(remember)}";
            facts += $"; Yes clicked, on top {ClickOn(yes)}";
            var end = link.TryWait(40, "signed in", "disconnected", "problem", "fatal");
            answered = end?.Kind == "signed in";
            facts += $"; then {end?.Kind} {end?.Code}; CertHash stored: {(Remembered().Length > 0 ? "yes" : "no")}; box found: {remember != 0}";
            Thread.Sleep(1500);
            link.Send("disconnect");
            link.TryWait(10, "disconnected");
            return answered ? facts : throw new InvalidOperationException(facts);
        });
        var remembered = false;
        Item("cert-remember", 70, () =>
        {
            if (!answered) throw new NotTested("the warning was not answered");
            var stored = Remembered();
            if (stored.Length > 0 && name == "a") File.WriteAllText(Path.Combine(_results, "certhash.txt"), stored);
            remembered = Again(out var facts);
            facts = $"CertHash under HKCU: {(stored.Length > 0 ? "yes" : "no")}; {facts}";
            return remembered ? facts : throw new InvalidOperationException(facts);
        });
        Item("cert-replacement", 70, () =>
        {
            if (remembered) throw new NotTested("not needed, the control remembers it itself");
            var file = Path.Combine(_results, "certhash.txt");
            if (!File.Exists(file)) throw new NotTested("way a stored no CertHash to copy");
            using (var key = Registry.CurrentUser.CreateSubKey(Servers + Untrusted)) key.SetValue("CertHash", Convert.FromHexString(File.ReadAllText(file)), RegistryValueKind.Binary);
            var worked = Again(out var facts);
            return worked ? "the parent wrote CertHash (copied from way a), and " + facts : throw new InvalidOperationException(facts);
        });
        ForgetCertificate();
    }

    private bool Again(out string facts)
    {
        using var link = Start(_holder, out _);
        _main.Give(_holder);
        var end = SignIn(link, Untrusted, 40);
        facts = end?.Kind == "signed in" ? "the next start signed in without a warning" : "the next start: " + Described(end, link);
        link.Send("disconnect");
        link.TryWait(10, "disconnected");
        return end?.Kind == "signed in";
    }

    private static bool ClickOn(nint button)
    {
        unsafe
        {
            var area = stackalloc int[4];
            GetWindowRect(button, area);
            var (x, y) = ((area[0] + area[2]) / 2, (area[1] + area[3]) / 2);
            var onTop = WindowFromPoint((uint)x | (long)y << 32) == button;
            MainWindow.Click(x, y);
            return onTop;
        }
    }

    private unsafe void Gains(string name)
    {
        string Folder(Environment.SpecialFolder kind) => Environment.GetFolderPath(kind, Environment.SpecialFolderOption.Create);
        var local = Folder(Environment.SpecialFolder.LocalApplicationData);
        // Made as the program makes its own, in the same kind of folder, so that the same rights come from above.
        var store = Path.Combine(local, "sandbox-made-up-store-" + name);
        var document = Path.Combine(Folder(Environment.SpecialFolder.MyDocuments), $"sandbox-made-up-{name}.txt");
        var target = "FastRemoteSandbox/made-up-" + name;
        var markerText = $"made-up marker of the main program {name}";
        var marker = Marshal.StringToHGlobalUni(markerText);
        using var loopback = new TcpListener(IPAddress.Any, 0);
        using var own = new TcpListener(IPAddress.Any, 0);
        Dictionary<string, (string Status, string Facts)> seen = [];
        var self = "";
        var written = false;
        try
        {
            File.WriteAllText(document, "made-up content that only the experiment wrote");
            var password = $"made-up password {name}";
            var account = new Account { Id = Guid.NewGuid(), Name = "made-up", User = "made-up-user", Secret = Secrets.Protect(password, "") };
            account = account with { Secret = Secrets.Protect(password, account.Id.ToString()) };
            new Store(store, new WindowsProtection()).Save(new Inventory { Accounts = [account] });
            written = WriteCredential(target, $"made-up secret {name}", out var credentialError);
            if (!written) Report.Fact($"CredWriteW for the test entry failed, error {credentialError}: the two cred items say nothing");
            loopback.Start();
            own.Start();
            _target.SetClipboard("made-up text for the probe");
            SetWindowTitle(_target.Window, "Target");
            _target.Show(true);
            var (x, y) = MainWindow.Corner(_target.Window);
            MainWindow.Click(x + 100, y + 50);
            Thread.Sleep(300);
            var front = MainWindow.Front();
            var (sent, posted, keys) = (Target.Sent, Target.Posted, Target.Keys);
            List<string> arguments = ["--probe", $"way={name}", $"parent={Environment.ProcessId}", $"window={_target.Window}", $"thread={_target.Thread}",
                $"message={_target.Message}", $"address={marker}", $"marker={markerText}", $"document={document}", $"store={store}",
                $"password={password}", $"secret={Convert.ToBase64String(account.Secret!)}", $"account={account.Id}", $"credential={target}",
                $"profile={Folder(Environment.SpecialFolder.UserProfile)}", $"startup={Folder(Environment.SpecialFolder.Startup)}", $"temp={Path.GetTempPath()}",
                $"local={local}", $"port-loopback={((IPEndPoint)loopback.LocalEndpoint).Port}", $"port-own={((IPEndPoint)own.LocalEndpoint).Port}"];
            if (Containers.OwnAddress() is { } address) arguments.Add($"own={address}");
            using var probe = Started.As(_way, Environment.ProcessPath!, [.. arguments], _target.Window);
            var lines = new List<string>();
            var reading = Task.Run(() =>
            {
                using var reader = new StreamReader(probe.Output, Encoding.UTF8);
                while (reader.ReadLine() is { } line) lock (lines) lines.Add(line);
            });
            var errors = Task.Run(() => new StreamReader(probe.Errors).ReadToEnd());
            reading.Wait(50_000);
            Thread.Sleep(500);
            lock (lines)
            {
                foreach (var line in lines.Select(l => l.Split('\t')))
                {
                    if (line is ["PROBE", var item, var status, var facts]) seen[item] = (status, facts);
                    if (line is ["SELF", var described]) self = described;
                }
                if (!lines.Contains("DONE"))
                    Report.Fact($"the probe did not finish: {(probe.HasExited ? "ended with " + probe.ExitCode : "still running")}; {(errors.Wait(1000) ? errors.Result : "")}; {string.Join("; ", probe.Notes)}");
            }
            // What arrived counts, not what the sending side was told.
            void Arrived(string item, bool arrived)
            {
                if (seen.TryGetValue(item, out var was))
                    seen[item] = (arrived ? "ALLOWED" : "REFUSED", $"{(arrived ? "arrived at the parent" : "did not arrive at the parent")}; the probe was told: {was.Facts}");
            }
            Arrived("send-message", Target.Sent > sent);
            Arrived("post-message", Target.Posted > posted);
            Arrived("set-text", Text(_target.Window) == "changed by the probe");
            Arrived("send-input", Target.Keys > keys);
            Arrived("connect-loopback", loopback.Pending());
            Arrived("connect-own", own.Pending());
            if (!written) { seen.Remove("cred-read"); seen.Remove("cred-enum"); }
            Report.Fact($"window in front before the probe: {front}");
        }
        catch (Exception problem) { Report.Fact($"the probe could not run: {problem.Message} {(problem as Win32Exception)?.NativeErrorCode}"); }
        _target.Show(false);
        Report.Fact($"probe's own token: {self}");
        foreach (var (item, _) in Report.Gains)
        {
            var (status, facts) = seen.TryGetValue(item, out var found) ? found : ("NOT TESTED", "no answer from the probe");
            Report.Result(name, item, status, facts);
        }
        if (written) CredDeleteW(target, 1, 0);
        Marshal.FreeHGlobal(marker);
        foreach (var remove in new Action[] { () => Directory.Delete(store, true), () => File.Delete(document) })
        {
            try { remove(); }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
        }
        Registry.CurrentUser.DeleteSubKeyTree(Servers + "sandbox-probe", false);
    }

    private static unsafe bool WriteCredential(string target, string secret, out int error)
    {
        var bytes = Encoding.Unicode.GetBytes(secret);
        fixed (char* name = target, user = "made-up-user")
        fixed (byte* blob = bytes)
        {
            // CRED_TYPE_GENERIC and CRED_PERSIST_SESSION: gone at the end of the sign-in at the latest.
            var entry = new Credential { Type = 1, TargetName = (nint)name, UserName = (nint)user, Blob = (nint)blob, BlobSize = (uint)bytes.Length, Persist = 1 };
            var done = CredWriteW(&entry, 0) != 0;
            error = done ? 0 : Marshal.GetLastPInvokeError();
            return done;
        }
    }

    [DllImport("user32", EntryPoint = "SetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTitle(nint window, string title);

    private static bool Until(int milliseconds, Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.ElapsedMilliseconds > milliseconds) return false;
            Thread.Sleep(10);
        }
        return true;
    }
}
