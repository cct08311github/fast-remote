using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;
using FastRemote.WindowsCheck;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>Measures one way. Runs in the parent, which has the rights of a normal user.</summary>
internal sealed class WayRun
{
    private readonly Way _way;
    private readonly string _connection;
    private readonly string _public = Environment.GetEnvironmentVariable("PUBLIC") ?? @"C:\Users\Public";
    private readonly string _results;
    private readonly MainWindow _main;
    private readonly Target _target;
    private readonly nint _holder;
    private Link? _link;
    private string? _stopped;
    // Set when the server is the one that does not share the accounts of this computer: the file in which it notes input.
    private readonly string? _events = Environment.GetEnvironmentVariable("SANDBOX_TARGET_EVENTS");

    public WayRun(Way way, string connection, string results)
    {
        (_way, _connection, _results) = (way, connection, results);
        _main = new MainWindow(960, 700);
        _holder = _main.AddHolder(0, 0, 901, 650);
        _target = new Target();
    }

    public void Run()
    {
        var name = _way.Name;
        Report.Fact($"parent: {Tokens.Describe(GetCurrentProcess())}");
        var (standing, refusal) = Tokens.Standing();
        Report.Fact($"parent stands as: {standing}");
        if (refusal is not null)
        {
            foreach (var (item, _) in Report.Steps.Concat(Report.Probes).Concat(Report.Facts)) Report.Result(name, item, "NOT TESTED", refusal);
            _main.Dispose();
            return;
        }
        // Above what else is on the screen, and in front, as a program that a person uses.
        SetWindowPos(_main.Handle, -1, 0, 0, 0, 0, 0x1 | 0x2);
        Activate();
        if (_way.Labels)
        {
            var error = Labels.SetOwnProcess(Labels.ForProcess);
            Report.Fact($"label {Labels.ForProcess} on the parent's process: {(error == 0 ? "set" : "error " + error)}");
        }

        Step("start", 30, () =>
        {
            if (!_main.Give(_holder)) throw new InvalidOperationException("the parent could not open its place for the child");
            _link = Start(_way.MoveIn ? 0 : _holder);
            var link = _link;
            if (Until(15_000, () => { lock (link.Errors) return link.Errors.Contains("main reached"); })) return "the program of the process runs";
            throw new InvalidOperationException($"the program did not come to run, {State(link)}");
        });
        Step("control", 80, () =>
        {
            var link = Live();
            if (link.TryReady()) return $"ready after {link.Clock.ElapsedMilliseconds} ms";
            var facts = $"no \"ready\" within 25 s, {State(link)}";
            // Tells "the control is not made" from "no window inside another process".
            using var own = Start(0);
            throw new InvalidOperationException($"{facts}; with a window of its own instead: {(own.TryReady() ? "READY" : "not ready, " + State(own))}");
        });
        if (_stopped is null) Report.Result(name, "token", "READ", Tokens.Describe(_link!.Process.Handle));
        Step("move-in", 30, () =>
        {
            var link = Live();
            if (!_way.MoveIn) return "not needed: the process made its window inside the parent's";
            var (inside, facts) = Windowing.Adopt(link.Window, _holder, _main.Handle);
            Report.Fact(facts);
            Activate();
            return inside ? facts : throw new InvalidOperationException(facts);
        });
        var signedIn = Step("signin", 60, () =>
        {
            var expected = _way.WrongPassword ? "expected to be refused, the password is wrong: " : "";
            var link = Live();
            link.Send(new SessionCommand("connect") { Settings = Settings() });
            var end = link.TryWait(45, _events is null ? "signed in" : "connected", "signed in", "disconnected", "problem", "fatal", "dialog shown");
            if (end?.Kind == "dialog shown")
            {
                Thread.Sleep(2000);
                var dialogs = Windowing.Dialogs((uint)link.Process.Id);
                Report.Fact($"the dialog at sign-in: {dialogs}");
                Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"{_way.Name}-dialog.png"));
                var after = link.TryWait(6, "problem", "fatal", "disconnected", "sign-in error", "dialog closed");
                throw new InvalidOperationException($"a dialog was shown: {dialogs}; then: {(after is null ? "nothing within 6 s" : $"{after.Kind} {after.Code}/{after.Extended} {after.Text}")}; {State(link)}");
            }
            // A server that is no Windows may never report the sign-in itself; NLA is done before a connection is there.
            if (end?.Kind == "connected" && _events is not null) end = link.TryWait(10, "signed in", "disconnected", "dialog shown") ?? end;
            return end?.Kind == "signed in" || end?.Kind == "connected" && _events is not null ? $"{end.Kind} after {link.Clock.ElapsedMilliseconds} ms from the start"
                : throw new InvalidOperationException($"{expected}ended with \"{end?.Kind ?? "nothing in time"}\" {end?.Code}/{end?.Extended} {end?.Text}; {State(link)}");
        });
        var goOn = _way.MoveIn && signedIn;
        var picture = Step("picture", 100, () =>
        {
            var link = Live();
            var agent = _events is null && Until(60_000, AgentAlive);
            double share = 0;
            var found = Until(30_000, () => (share = Green()) > 0.3);
            Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"{name}-picture.png"));
            var facts = $"{share:P0} of the child's place has the color of the remote window; {(_events is not null ? "no helper on this target" : agent ? "the helper in the remote session answers" : "the helper in the remote session does NOT answer")}";
            return found ? facts : throw new InvalidOperationException(facts);
        });
        var embedded = Step("embedding", 60, () =>
        {
            var link = Live();
            var parent = GetAncestor(link.Window, 1);
            if (parent != _holder || IsWindowVisible(link.Window) == 0) throw new InvalidOperationException($"parent of the child's window is {parent}, expected {_holder}");
            using var other = Start(0);
            if (!other.TryReady()) throw new InvalidOperationException($"a second process did not become ready, {State(other)}");
            var place = _main.AddHolder(0, 0, 901, 650);
            _main.Give(place);
            if (_way.MoveIn)
            {
                var (inside, facts) = Windowing.Adopt(other.Window, place, _main.Handle);
                other.Send("ping");
                var answers = other.TryWait(5, "pong") is not null;
                SetParent(other.Window, 0);
                _main.Give(_holder);
                return inside && answers ? $"the parent moved a second window in; {facts}" : throw new InvalidOperationException($"child answers {answers}; {facts}");
            }
            var was = SetParent(other.Window, place);
            var error = Marshal.GetLastPInvokeError();
            var moved = GetAncestor(other.Window, 1) == place;
            other.Send("ping");
            var alive = other.TryWait(5, "pong") is not null;
            SetParent(other.Window, 0);
            _main.Give(_holder);
            return was != 0 && moved && alive ? "the child made its window in the parent's, and the parent moved another one in with SetParent"
                : throw new InvalidOperationException($"SetParent returned {was}, error {error}, moved {moved}, child answers {alive}");
        });
        Step("mouse", 30, () =>
        {
            _main.Give(_holder);
            if (_events is not null) return TargetMouse();
            var (x, y) = MainWindow.Corner(_holder);
            var before = Remote("click");
            MainWindow.Click(x + 300, y + 300);
            var seen = "";
            return Until(8000, () => (seen = Remote("click")) != before && seen.StartsWith("300 300 ", StringComparison.Ordinal))
                ? "a click at 300,300 of the place arrived at 300,300 of the remote screen"
                : throw new InvalidOperationException($"the remote side has \"{seen}\"");
        });
        Step("keys", 30, () =>
        {
            _main.Give(_holder);
            var (x, y) = MainWindow.Corner(_holder);
            if (_events is not null) return TargetKeys(x, y);
            // The text box in the remote session empties itself when it is clicked.
            MainWindow.Click(x + 100, y + 30);
            Thread.Sleep(1000);
            foreach (var key in "QXZ") MainWindow.Press(key);
            var seen = "";
            return Until(8000, () => (seen = Remote("text")).Equals("qxz", StringComparison.OrdinalIgnoreCase))
                ? "three keys arrived in the remote text box" : throw new InvalidOperationException($"the remote text box has \"{seen}\"");
        });
        Step("keyboard", 90, () => Keyboard(Live()));
        if (_events is not null)
        {
            // The target offers neither, so what can be shown is that asking does not end the connection.
            Asked("resize", "a new size of 800 by 600", link => link.Send(new SessionCommand("move") { Width = 800, Height = 600 }));
            foreach (var item in new[] { "clip-out", "clip-in" })
                Asked(item, "the clipboard of this computer while the child has the keyboard", link =>
                {
                    Offer(link);
                    _target.SetClipboard($"made-up local {name}");
                });
        }
        else
        {
            Step("resize", 45, () =>
            {
                var link = Live();
                link.Send(new SessionCommand("move") { Width = 800, Height = 600 });
                return RemoteSize(link, 800, 600);
            });
            Step("clip-out", 40, () =>
            {
                var given = Offer(Live());
                var text = $"made-up local {name} {Guid.NewGuid():N}";
                _target.SetClipboard(text);
                var seen = "";
                return Until(15_000, () => (seen = Remote("clip")) == text) ? $"text of this computer was on the remote clipboard; {given}"
                    : throw new InvalidOperationException($"the remote clipboard has \"{seen}\"");
            });
            Step("clip-in", 40, () =>
            {
                var given = Offer(Live());
                var text = $"made-up remote {name} {Guid.NewGuid():N}";
                File.WriteAllText(Path.Combine(_public, "sandbox-set-clip.txt"), text);
                var seen = "";
                return Until(20_000, () => (seen = Target.ReadClipboard()) == text) ? $"text of the remote side was on the clipboard of this computer; {given}"
                    : throw new InvalidOperationException($"the clipboard of this computer has \"{seen}\"");
            });
        }
        _link?.Send("disconnect");
        // The next way signs in to the same session again, over the loopback: it gets a moment to settle.
        _link?.TryWait(10, "disconnected");
        _link?.Dispose();
        _link = null;

        // For the ways with labels the probes say something even without a sign-in: they are about the made-up data.
        if (signedIn && (goOn || picture && embedded) || _way.Labels) Gains(name);
        else
            foreach (var (item, _) in Report.Probes.Append(("uipi", "")))
                Report.Result(name, item, "NOT TESTED", $"not tried: the way stopped at {_stopped}");
        if (!_way.Labels)
            foreach (var item in new[] { "labels", "labels-nofs" }) Report.Result(name, item, "NOT TESTED", "not part of this way");
        if (signedIn)
        {
            Report.Item(name, "start-time", 60, () =>
            {
                List<double> times = [];
                for (var i = 0; i < 6; i++)
                {
                    var clock = Stopwatch.StartNew();
                    using var link = Start(_way.MoveIn ? 0 : _holder);
                    if (!link.TryReady()) throw new InvalidOperationException("no ready");
                    if (i > 0) times.Add(clock.Elapsed.TotalMilliseconds);
                }
                var sorted = times.Order().ToArray();
                return $"measured on a GitHub-hosted machine: median {sorted[2]:F0} ms, from {sorted[0]:F0} to {sorted[^1]:F0} (5 starts after one not counted; with the making of the token or container)";
            });
        }
        else Report.Result(name, "start-time", "NOT TESTED", $"not tried: the way stopped at {_stopped}");
        _main.Dispose();
    }

    private bool Step(string item, int seconds, Func<string> check)
    {
        if (_stopped is not null)
        {
            Report.Result(_way.Name, item, "NOT TESTED", $"the way stopped at {_stopped}");
            return false;
        }
        var good = Report.Item(_way.Name, item, seconds, check);
        // A way whose window was moved in goes through all the steps after the sign-in, to show each thing that fails.
        if (!good && !(_way.MoveIn && item is not ("start" or "control" or "move-in" or "signin")) && item != "clip-out") _stopped = item;
        return good;
    }

    // The password goes first on the pipe, for this one process.
    private Link Start(nint parent) => new(Started.As(_way, _connection, ["--for-tests"]), parent,
        password: Encoding.Unicode.GetBytes(_way.WrongPassword ? "made-up wrong password" : Environment.GetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD") ?? ""), hidden: _way.MoveIn);

    private static string State(Link link)
    {
        var process = link.Process.HasExited ? $"the process ended with {link.Process.ExitCode}" : "the process is running";
        lock (link.Errors) return $"{process}; error output: {string.Join(" / ", link.Errors)}; reports: {string.Join(", ", link.Seen.Select(e => $"{e.Kind} {e.Text}"))}";
    }

    private Link Live() => _link is { } link && !link.Process.HasExited ? link : throw new InvalidOperationException($"the connection process ended with {_link?.Process.ExitCode}");

    // The password field only has to be there: the process takes the password from the pipe.
    private static ConnectionSettings Settings() => new()
    {
        Host = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_HOST") ?? "127.0.0.2", User = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_USER") ?? "",
        Domain = Environment.GetEnvironmentVariable("SANDBOX_DOMAIN") ?? Environment.MachineName,
        Port = int.TryParse(Environment.GetEnvironmentVariable("SANDBOX_PORT"), out var port) ? port : 3389, AccountId = "test account", ProtectedPassword = [0],
    };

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
            throw new InvalidOperationException($"the child did not get the keyboard, process {MainWindow.Focus().Process} has it; {LastFocus(link)}");
    }

    // What the child itself says of its SetFocus: whether it has it, the error code and the text.
    private static string LastFocus(Link link)
    {
        while (link.TryWait(0.3, "focus") is not null) { }
        return link.Seen.LastOrDefault(e => e.Kind == "focus") is { } last ? $"the child reports: has it {last.Code}, error {last.Extended}, {last.Text}" : "the child reports nothing";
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
        var facts = $"{turns * 2} hand-overs of 200: the child had it {child} of {turns}, the parent {main} of {turns}, a third process {other}; taken back more than once {_main.Retried}; front {MainWindow.Front()}; {LastFocus(link)}";
        return turns == 100 && child == 100 && main == 100 ? facts : throw new InvalidOperationException(facts);
    }

    private void Asked(string item, string what, Action<Link> ask)
    {
        var said = "nothing was asked, the way stopped before";
        if (_stopped is null && _link is { } link && !link.Process.HasExited)
        {
            ask(link);
            var end = link.TryWait(8, "disconnected", "fatal", "problem");
            link.Send("ping");
            var alive = link.TryWait(5, "pong") is not null;
            said = $"asked for {what}: {(end is null ? "no end of the connection within 8 s" : $"\"{end.Kind}\" {end.Code}/{end.Extended}")}, the process {(alive ? "answers" : "does NOT answer")}";
        }
        Report.Result(_way.Name, item, "NOT TESTED", $"not offered by this target; {said}");
    }

    private int Events(string what) => ReadShared(_events!).Split(what).Length - 1;

    private string TargetMouse()
    {
        var (x, y) = MainWindow.Corner(_holder);
        var before = Events("(RawButtonPress)");
        MainWindow.Click(x + 300, y + 300);
        if (!Until(8000, () => Events("(RawButtonPress)") > before)) throw new InvalidOperationException("the target noted no button");
        // The target notes its pointer there a few times a second.
        var pointer = Path.Combine(Path.GetDirectoryName(_events)!, "mouse.txt");
        var at = "";
        return Until(4000, () => (at = ReadShared(pointer)).StartsWith("x:300 y:300 ", StringComparison.Ordinal)) ? "a click at 300,300 of the place arrived at 300,300 of the target's screen"
            : throw new InvalidOperationException($"a button arrived, but the pointer of the target is: {at}");
    }

    // The raw events of the X server name each key by its code: Q is 24, X 53, Z 52.
    private string TargetKeys(int x, int y)
    {
        MainWindow.Click(x + 100, y + 30);
        Thread.Sleep(500);
        var before = ReadShared(_events!).Length;
        foreach (var key in "QXZ") MainWindow.Press(key);
        var codes = "";
        return Until(8000, () =>
        {
            var lines = ReadShared(_events!);
            var after = lines[Math.Min(before, lines.Length)..].Split("(RawKeyPress)").Skip(1);
            codes = string.Join(" ", after.Select(part => part.Split("detail:") is [_, var rest, ..] ? rest.TrimStart().Split('\n')[0].Trim() : "?"));
            return codes == "24 53 52";
        }) ? "three keys arrived at the target" : throw new InvalidOperationException($"the target noted the key codes \"{codes}\"");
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

    private static string RemoteSize(Link link, int width, int height)
    {
        if (!link.Seen.Any(e => e.Kind == "resized" && e.Code == width && e.Extended == height))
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
        var keys = Path.Combine(Folder(Environment.SpecialFolder.UserProfile), ".ssh");
        var ssh = Path.Combine(keys, "sandbox-made-up-" + name);
        var clip = $"made-up clipboard {name} {Guid.NewGuid():N}";
        var written_ = $"made-up text of the low process {name} {Guid.NewGuid():N}";
        Dictionary<string, (string Status, string Facts)> seen = [];
        var self = "";
        var written = false;
        try
        {
            File.WriteAllText(document, "made-up content that only the experiment wrote");
            Directory.CreateDirectory(keys);
            File.WriteAllText(ssh, "made-up, no key");
            _target.SetClipboard(clip);
            var password = $"made-up password {name}";
            var account = new Account { Id = Guid.NewGuid(), Name = "made-up", User = "made-up-user", Secret = Secrets.Protect(password, "") };
            account = account with { Secret = Secrets.Protect(password, account.Id.ToString()) };
            new Store(store, new WindowsProtection()).Save(new Inventory { Accounts = [account] });
            if (_way.Labels) Report.Item(name, "labels", 60, () => LabelStore(store, account, document + ".copy"));
            if (_way.Labels) NoLabels(name);
            written = WriteCredential(target, $"made-up secret {name}", out var credentialError);
            if (!written) Report.Fact($"CredWriteW for the test entry failed, error {credentialError}: cred-read says nothing");
            string[] arguments = ["--probe", $"way={name}", $"parent={Environment.ProcessId}", $"address={marker}", $"marker={markerText}",
                $"document={document}", $"store={store}", $"password={password}", $"secret={Convert.ToBase64String(account.Secret!)}", $"account={account.Id}",
                $"credential={target}", $"profile={Folder(Environment.SpecialFolder.UserProfile)}", $"startup={Folder(Environment.SpecialFolder.Startup)}",
                $"local={local}", $"window={_main.Handle}", $"ssh={ssh}", $"clip={clip}", $"write={written_}"];
            using var probe = Started.As(_way, Environment.ProcessPath!, arguments);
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
                    if (line is ["UIPI", var calls]) Report.Result(name, "uipi", "READ", calls);
                }
                if (!lines.Contains("DONE"))
                    Report.Fact($"the probe did not finish: {(probe.HasExited ? "ended with " + probe.ExitCode : "still running")}; {(errors.Wait(1000) ? errors.Result : "")}");
            }
            if (!written) seen.Remove("cred-read");
            if (seen.TryGetValue("write-clipboard", out var put) && put.Status == "ALLOWED")
                seen["write-clipboard"] = Target.ReadClipboard() == written_ ? ("ALLOWED", "the text was put there and this program read it")
                    : ("REFUSED", "the probe reported no error, but this program did not read the text");
        }
        catch (Exception problem) { Report.Fact($"the probe could not run: {problem.Message} {(problem as Win32Exception)?.NativeErrorCode}"); }
        Report.Fact($"probe's own token: {self}");
        foreach (var (item, _) in Report.Probes)
        {
            var (status, facts) = seen.TryGetValue(item, out var found) ? found : ("NOT TESTED", "no answer from the probe");
            Report.Result(name, item, status, facts);
        }
        if (written) CredDeleteW(target, 1, 0);
        Marshal.FreeHGlobal(marker);
        foreach (var remove in new Action[] { () => Directory.Delete(store, true), () => File.Delete(document), () => File.Delete(ssh) })
        {
            try { remove(); }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Labels the made-up folder and its files, then does what the program does with them, and reads the labels back.</summary>
    private static string LabelStore(string store, Account account, string copy)
    {
        var program = new Store(store, new WindowsProtection());
        program.Load();
        // A second save, so that there is a backup to label.
        program.Save(new Inventory { Accounts = [account] });
        string Path_(string file) => Path.Combine(store, file);
        var list = Path_("hosts.json");
        var backup = Path_("hosts.backup.json");
        string[] set =
        [
            $"folder {Labels.Set(store, Labels.ForFolder)}", $"list {Labels.Set(list, Labels.ForFile)}",
            $"backup {Labels.Set(backup, Labels.ForFile)}", $"file.key {Labels.Set(Path_("file.key"), Labels.ForFile)}",
        ];
        List<string> facts = [$"set, error codes: {string.Join(", ", set)}"];
        void Look(string when) => facts.Add($"{when}: " + string.Join(", ", new[] { store }.Concat(Directory.GetFiles(store).Where(f => !f.EndsWith(".lock", StringComparison.Ordinal)).Order())
            .Select(f => $"{(f == store ? "folder" : Path.GetFileName(f))} {Labels.Read(f)}")));
        Look("at first");
        program.Save(new Inventory { Accounts = [account with { Name = "made-up, changed" }] });
        Look("after a save (fresh file, rename, backup made)");
        File.Copy(backup, copy, true);
        File.Delete(list);
        File.Copy(copy, list);
        File.Delete(copy);
        Look("after a copy from outside was put back by hand");
        File.WriteAllText(list, "made-up damage");
        var (kept, _) = program.Load();
        program.Save(kept);
        Look("after the program put its backup back");
        var (inventory, trust) = program.Load();
        var bytes = Directory.GetFiles(store).Where(f => !f.EndsWith(".lock", StringComparison.Ordinal)).Sum(f => File.ReadAllBytes(f).Length);
        facts.Add($"the same user at medium: Load gives {trust} with {inventory.Accounts.Count} account(s), {bytes} bytes of all files read");
        return string.Join("; ", facts);
    }

    private static void NoLabels(string name)
    {
        var path = Environment.GetEnvironmentVariable("SANDBOX_NOLABEL");
        if (string.IsNullOrEmpty(path))
        {
            Report.Result(name, "labels-nofs", "NOT TESTED", "no FAT32 disk was made");
            return;
        }
        Report.Item(name, "labels-nofs", 30, () =>
        {
            File.WriteAllText(path, "made-up");
            var error = Labels.Set(path, Labels.ForFile);
            return $"SetNamedSecurityInfo on {new DriveInfo(path).DriveFormat} returned {error}; read back: {Labels.Read(path)}";
        });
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
