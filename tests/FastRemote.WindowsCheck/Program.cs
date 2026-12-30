using FastRemote.Core;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FastRemote.Rdp;
using FastRemote.WindowsCheck;

if (args is ["--record-pair" or "--verify-pair", var artifacts, var commit, var run])
{
    ReleasePair.Check(artifacts, commit, run, record: args[0] == "--record-pair", log: Console.WriteLine);
    return 0;
}

// Started by these checks as a connection process is, to try from the inside what one may do, see Probe.cs.
if (args is ["--probe", .. var targets]) return Probe.Run(targets);
// Runs the program against this computer itself. Arguments: the program, and a folder for pictures and measurements.
// The sign-in for the tests is made by tools/prepare-loopback.ps1 and comes in as environment variables.
var program = Path.GetFullPath(args[0]);
var results = Directory.CreateDirectory(args[1]).FullName;
// A host without Network Level Authentication is measured after all other checks, see NoNla.cs.
if (args is [_, _, "--no-nla", var setting, var demand]) return NoNla.Run(program, results, setting, demand);
// Typing with an input method is a check of its own, see Ime.cs.
if (args is [_, _, "--ime"]) return Ime.Run(program, results);
if (args is [_, _, "--low-sign-in", ..]) return LowSignIn.Run(program, results, isChanged: args is [.., "--changed"]);
if (args is [_, _, "--standard-user", ..]) return LowSignIn.RunAsStandardUser(program, results, isChanged: args is [.., "--changed"]);
var host = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_HOST") ?? "127.0.0.2";
var user = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_USER") ?? "";
var password = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD") ?? "";
var failed = new List<string>();
var pictures = 0;
var facts = new List<string>();
var ran = new List<string>();

ConnectionSettings Settings(string secret, string account = "test account") => new()
{
    Host = host, User = user, Domain = Environment.MachineName, AccountId = account, ProtectedPassword = Secrets.Protect(secret, account),
};

void Fact(string text)
{
    facts.Add(text);
    Console.WriteLine($"  = {text}");
}

void Check(string name, Action check)
{
    Console.WriteLine($"{name}");
    try
    {
        check();
        ran.Add(name);
        Console.WriteLine($"  passed");
    }
    catch (Exception problem)
    {
        failed.Add($"{name}: {problem.Message}");
        Console.WriteLine($"  FAILED: {problem}");
        try { Screen.Save(Screen.Take(0, 0, 1024, 768), $"{results}/failed-{failed.Count}.png"); }
        catch (Exception) { }
    }
}

static void Require(bool good, string otherwise)
{
    if (!good) throw new InvalidOperationException(otherwise);
}

SessionEvent SignIn(Session session, double seconds = 90, SessionCommand? then = null)
{
    session.Send(new SessionCommand("connect") { Settings = Settings(password) });
    if (then is not null) session.Send(then);
    var end = session.Wait(seconds, "signed in", "disconnected", "problem", "fatal", "dialog shown");
    if (end.Kind == "dialog shown")
    {
        // A dialog that nobody answers is a failure here, and the picture says what it wanted.
        end = session.TryWait(6, "signed in", "disconnected", "problem", "fatal") ?? end;
        if (end.Kind == "dialog shown") Screen.Save(Screen.Take(0, 0, 1024, 768), $"{results}/dialog-{++pictures}.png");
    }
    if (end.Kind == "disconnected")
    {
        Thread.Sleep(4000);
        FailedSignIns(DateTime.Now.AddSeconds(-30), show: true);
    }
    var dialogs = session.Seen.Where(e => e.Kind.StartsWith("dialog", StringComparison.Ordinal)).ToArray();
    if (dialogs.Length > 0) Fact($"dialogs during the sign-in: {string.Join(", ", dialogs.Select(d => $"{d.Kind} at {d.At}"))}");
    Require(end.Kind == "signed in", $"The sign-in ended with \"{end.Kind}\" {end.Code}/{end.Extended}: {end.Text}");
    return end;
}

void WrongPassword(bool forTests)
{
    using var session = new Session(program, "wrong password", signsIn: true, forTests: forTests);
    session.Ready();
    var since = DateTime.Now;
    session.Send(new SessionCommand("connect") { Settings = Settings("Wrong-" + Guid.NewGuid()) });
    var end = session.Wait(40, "disconnected", "signed in");
    // Windows writes its log a little later.
    Thread.Sleep(4000);
    var attempts = FailedSignIns(since);
    Fact($"a wrong password ended with \"{end.Kind}\" {end.Code}/{end.Extended} \"{end.Text}\", {attempts} failed sign-ins in the Windows log");
    Require(attempts == 1, $"{attempts} attempts instead of 1.");
    Require(end.Kind == "disconnected", $"Ended with \"{end.Kind}\".");
}

if (args is [_, _, "--release", var checks])
{
    // Only the disposable runner and its existing sign-in fixture. No connection to a workstation.
    ReleaseCheck.RequireFixture(host, user.Length != 0 && password.Length != 0);
    ReleaseCheck.Verify(program, Path.GetFullPath(checks), results, Fact);
    // Windows does not accept its own low-integrity client for a sign-in to itself.
    using (var session = new Session(program, "release sign-in", signsIn: true, forTests: false))
    {
        session.Ready();
        SignIn(session);
        session.Send("disconnect");
        session.Wait(15, "disconnected");
    }
    Fact("Release signed in to the runner and disconnected at ordinary integrity.");
    WrongPassword(forTests: false);
    Fact("Release reported the single rejected sign-in at ordinary integrity.");
    File.WriteAllLines($"{results}/release.txt", facts);
    return 0;
}

var driveSlotsChecked = false;
Check("The members of the control are where this program expects them", () =>
{
    var slots = TypeLibrary.Slots("mstscax.dll", RdpControl.NonScriptable);
    Require(slots["put_ClearTextPassword"] == RdpControl.PutPassword && slots["put_UIParentWindowHandle"] == RdpControl.PutParentWindow && slots["put_PromptForCredentials"] == RdpControl.PutPromptForCredentials
        && slots["SendKeys"] == RdpControl.SendKeys && slots["put_NegotiateSecurityLayer"] == RdpControl.PutNegotiateSecurity && slots["put_AllowPromptingForCredentials"] == RdpControl.PutAllowPrompting
        && TypeLibrary.Slots("mstscax.dll", RdpControl.Extended)["put_Property"] == RdpControl.PutProperty, "A member is somewhere else.");
    var drives = TypeLibrary.Slots("mstscax.dll", RdpDrives.CollectionId);
    var drive = TypeLibrary.Slots("mstscax.dll", RdpDrives.DriveId);
    Require(slots["put_RedirectDynamicDrives"] == RdpDrives.PutDynamic && slots["get_RedirectDynamicDrives"] == RdpDrives.GetDynamic
        && slots["get_DriveCollection"] == RdpDrives.GetCollection && drives["RescanDrives"] == RdpDrives.Rescan
        && drives["get_DriveByIndex"] == RdpDrives.ByIndex && drives["get_DriveCount"] == RdpDrives.GetCount
        && drive["get_Name"] == RdpDrives.GetName && drive["put_RedirectionState"] == RdpDrives.PutState
        && drive["get_RedirectionState"] == RdpDrives.GetState, "A drive member is somewhere else.");
    driveSlotsChecked = true;
});

Check("The published program asks for version 6 of the common controls", () =>
    // Without it the control crashes its process at its first task dialog.
    Require(NoNla.Holds(File.ReadAllBytes(program), "Microsoft.Windows.Common-Controls"), "The manifest of the program does not name them."));

// Through the published program's own Main at low integrity, as the program starts it: what fails at the start shows here,
// with what the process wrote to its standard error above.
Check("The published program starts as a connection process at low integrity, loads the control of Windows and answers", () =>
{
    using var session = new Session(program, "load");
    var ready = session.Ready();
    Fact($"control version {ready.Text}, ready {session.Clock.ElapsedMilliseconds} ms after the start of the process");
    session.Send("ping");
    session.Wait(5, "pong");
});

Check("A connection process gets no handle of this program but its pipes", () => Isolation.Handles(program, Fact));

Check("A connection process cannot start a process", () => Isolation.NoChildren(program, Fact));

Check("Each connection has a Job of its own, and ending one leaves the other", () => Isolation.Jobs(program, Fact));

Check("A connection process runs at low integrity, without administrator rights", () => Isolation.Level(program, Fact));

Check("A connection process is refused the list, the key, the program's memory and the person's folders", () => Probe.Check(program, results, Fact));

Check("What a connection process can open of another is told", () => Probe.Siblings(program, Fact));

// The same in a container as the program starts each connection: under a new name of the product, made and removed as the
// product does it. The keys, hooks and other attacks that are not measured are left out.
var containers = new Containers(Path.Combine(results, "check-containers"));

Check("One drive can be selected and cleared in a contained control before any connection", () =>
{
    Require(driveSlotsChecked, "Drive member positions were not confirmed.");
    using var session = new Session(program, "drive selection", container: AppContainer.Create(containers, Containers.NewName()));
    session.Ready();
    session.Send("check-drives");
    var answer = session.Wait(15, "drives checked", "problem", "fatal", "asked");
    Require(answer.Kind == "drives checked", "The selection did not match the request.");
});

Check("In a container, a connection process gets no handle of this program but its pipes", () => Isolation.Handles(program, Fact, containers));

Check("In a container, a connection process cannot start a process", () => Isolation.NoChildren(program, Fact, containers));

Check("In a container, a connection process is refused the list, the key, the program's memory and the person's folders", () => Probe.Check(program, results, Fact, containers));

Check("A low process does not see the keys of the main window", () => KeysCheck.Run(Fact));

Check("A low process gets no hook into a program of ordinary rights", () => KeysCheck.Reach(Fact));

Check("A disk without labels is told apart and nothing is lost", () => Probe.NoLabels(results, Fact));

Check("Signs in and shows the desktop", () =>
{
    using var session = new Session(program, "sign-in", width: 900, height: 650, signsIn: true);
    session.Ready();
    var before = session.Clock.ElapsedMilliseconds;
    SignIn(session);
    Fact($"first sign-in {session.Clock.ElapsedMilliseconds - before} ms");
    // The first sign-in makes the profile. The desktop has more than a few colors.
    var picture = Screen.Take(0, 0, 1024, 768);
    for (var i = 0; i < 60 && picture.Colors < 40; i++)
    {
        Thread.Sleep(1000);
        picture = Screen.Take(0, 0, 1024, 768);
    }
    Fact($"{picture.Colors} colors on the screen");
    Fact($"memory with one connection {session.Process.PrivateMemorySize64 / 1048576} MB");
    Screen.Save(picture, $"{results}/desktop.png");
    session.Send("disconnect");
    session.Wait(15, "disconnected");
});

// What happened on a slow network: a place that is still small when the connection starts, and gets its size while the
// sign-in is under way.
Check("A small start gets the size of the window after a slow sign-in", () =>
{
    using var main = new MainWindow(960, 700);
    // A window of its own inside the main window, open to input, as for the tab in front.
    var place = main.AddHolder(0, 0, 901, 650);
    Require(main.Give(place), "The change of the keyboard was not carried out.");
    using var session = new Session(program, "small start", place, 0, 0, 100, 100, signsIn: true);
    session.Ready();
    session.Send(new SessionCommand("late") { Width = 1000 });
    SignIn(session, then: new SessionCommand("move") { Width = 901, Height = 650 });
    // The width of a remote desktop is even.
    Require(session.Resized(15, 900, 650), "The remote desktop does not get the size of the window.");
    var sizeFile = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_SIZE_FILE") ?? "";
    var seen = "";
    Require(Until(60_000, () =>
    {
        try { seen = DateTime.UtcNow - File.GetLastWriteTimeUtc(sizeFile) < TimeSpan.FromSeconds(3) ? File.ReadAllText(sizeFile).Trim() : ""; }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or ArgumentException) { seen = ""; }
        return seen == "900 650";
    }), $"Inside the remote session the screen is \"{seen}\" instead of 900 650.");
    Fact($"a small start: window 901x650, the screen in the remote session {seen}");
    session.Send("disconnect");
    session.Wait(15, "disconnected");
});

Check("A wrong password is sent once and reported", () => WrongPassword(forTests: true));

Check("A server cannot talk the control out of CredSSP when there is a saved password", () =>
{
    using var session = new Session(program, "downgrade");
    session.Ready();
    using var fake = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    fake.Start();
    session.Send(new SessionCommand("connect") { Settings = Settings(password) with { Host = "127.0.0.1", Port = ((System.Net.IPEndPoint)fake.LocalEndpoint).Port } });
    var accept = fake.AcceptTcpClientAsync();
    Require(accept.Wait(20000), "The control did not connect.");
    using var client = accept.Result;
    client.ReceiveTimeout = 20000;
    var first = client.GetStream().ReadByte();
    Fact($"the first byte to a server is 0x{first:X2}");
    // 0x16 starts TLS. 0x03 would start the old question that a server answers with the security it likes.
    Require(first == 0x16, "The control asked the server which security it wants.");
});

// The control starts with TLS at once. This server answers that with bytes that are no TLS: the answers that a server
// without Network Level Authentication gives to a connection request (MS-RDPBCGR 2.2.1.2). So this is not a measurement of
// what such a host does; tools/measure-no-nla.ps1 is. First an ordinary connection, to compare the windows with.
// The others go through the program itself, all at once, and its time limit has to end them. The control reports
// "dialog shown" for them, which alone is no failure: the windows that are really visible are what counts. No window may
// ask for a password. A dialog of the control about the server may appear: it is written down, closed like a "no", and
// the connection has to end with a clear message, its process still running until then.
Check("A server that answers TLS with something else gets neither the user name nor the password in readable form, and no window opens", () =>
{
    var wrong = new List<string>();
    using (var main = new MainWindow(960, 700))
    {
        var place = main.AddHolder(0, 0, 900, 650);
        Require(main.Give(place), "The change of the keyboard was not carried out.");
        using var session = new Session(program, "ordinary", place, 0, 0, 900, 650, signsIn: true);
        session.Ready();
        var ordinary = DialogWatch.Follow(session, main, () => session.Send(new SessionCommand("connect") { Settings = Settings(password) }),
            "ordinary", results, line => Fact($"ordinary: {line}"));
        if (ordinary.End?.Kind != "signed in") wrong.Add("the ordinary connection to compare with did not sign in");
    }

    var fakes = new[] { (What: "SSL_NOT_ALLOWED_BY_SERVER", Type: (byte)3, Value: (byte)2), (What: "PROTOCOL_RDP", Type: (byte)2, Value: (byte)0), (What: "PROTOCOL_SSL", Type: (byte)2, Value: (byte)1) }
        .Select(f => (f.What, Server: new FakeServer([3, 0, 0, 19, 14, 0xD0, 0, 0, 0x12, 0x34, 0, f.Type, 0, 8, 0, f.Value, 0, 0, 0]),
            // Made up, and short enough to be there as a whole if the control puts the user name into its first request.
            Name: "u" + Guid.NewGuid().ToString("N")[..7], Secret: "Made-up-" + Guid.NewGuid().ToString("N"))).ToArray();
    try
    {
        // Without --signs-in these are in containers.
        using var containment = new Containment(Fact);
        wrong.AddRange(SilentHosts.Run(program, results, [.. fakes.Select(f => new SilentHosts.Target("127.0.0.1", f.Server.Port, "", f.Name, f.Secret))], Fact, out _, mayAsk: true, containment: containment));
        wrong.AddRange(containment.Problems);
        ran.Add("silent hosts");
        foreach (var (what, server, name, secret) in fakes)
        {
            var connections = server.Stop();
            var (hasName, hasSecret) = (connections.Any(b => NoNla.Holds(b, name)), connections.Any(b => NoNla.Holds(b, secret)));
            // 0x16 is the start of TLS, 0x03 the start of an X.224 connection request.
            Fact($"{what}: {connections.Length} connections, {string.Join(" and ", connections.Select(b => b.Length == 0 ? "nothing" : $"{b.Length} bytes from 0x{b[0]:X2}"))}; "
                + $"the user name {(hasName ? "WAS" : "was not")} in them, the password {(hasSecret ? "WAS" : "was not")}");
            if (connections.All(b => b.Length == 0)) wrong.Add($"{what}: nothing was sent to the server, so nothing was measured");
            if (hasName || hasSecret) wrong.Add($"{what}: the server got the user name or the password");
        }
    }
    finally
    {
        foreach (var fake in fakes) fake.Server.Dispose();
    }
    Require(wrong.Count == 0, string.Join(". ", wrong) + ".");
});

Check("A password of another account does not open", () =>
{
    using var session = new Session(program, "moved password");
    session.Ready();
    session.Send(new SessionCommand("connect") { Settings = Settings(password) with { AccountId = "another account" } });
    Require(session.Wait(10, "problem", "connecting").Kind == "problem", "The password opened.");
});

Check("Two connections inside one window: focus, size, crash and hang", () =>
{
    using var main = new MainWindow(960, 640);
    // Each connection lives in a window of its own, as in the program, so that one that should not have the keyboard cannot take it.
    var (leftPlace, rightPlace) = (main.AddHolder(0, 40, 460, 540), main.AddHolder(470, 40, 460, 540));
    using var left = new Session(program, "left", leftPlace, 0, 0, 460, 540, signsIn: true);
    using var right = new Session(program, "right", rightPlace, 0, 0, 460, 540);
    left.Ready();
    right.Ready();
    SignIn(left);
    Thread.Sleep(3000);
    Screen.Save(Screen.Take(0, 0, 1024, 768), $"{results}/inside.png");

    int wrongHad = 0, nobodyHad = 0;
    var turn = 0;
    void Expect(string who, Func<bool> has)
    {
        turn++;
        var clock = Stopwatch.StartNew();
        if (Until(1000, has)) return;
        // Late is one thing. In the hands of another window for good is another.
        var now = MainWindow.Focus();
        // A connection that has it in another's turn is the fault that matters. The other is that the one meant never got it.
        if (now.Process == right.Process.Id || now.Process == left.Process.Id && who != "the connection") wrongHad++;
        else nobodyHad++;
        var places = $"the window of the left one {(MainWindow.IsOpen(leftPlace) ? "enabled" : "disabled")}, of the right one {(MainWindow.IsOpen(rightPlace) ? "enabled" : "disabled")}";
        var later = Until(4000, has);
        Fact($"turn {turn}: {who} did not have the keyboard after a second, {(later ? $"but after {clock.ElapsedMilliseconds} ms" : "and never got it")}; it was with process {now.Process} (left {left.Process.Id}, right {right.Process.Id}, main {Environment.ProcessId}), window {MainWindow.ClassOf(now.Window)}, in front {MainWindow.Front()}, {places}; at the last change, {main.LastTake}");
    }
    for (var i = 0; i < 100; i++)
    {
        // Without waiting after TakeFocus below, so that one change can be asked for while the other runs.
        var given = main.Give(leftPlace);
        if (!given) Fact($"turn {turn + 1}: the change was not carried out within 5 s");
        left.Send("focus");
        Expect("the connection", () => given && MainWindow.Focus().Process == left.Process.Id);
        main.TakeFocus();
        Expect("the main window", () => MainWindow.Focus().Window == main.Handle);
    }
    Fact($"a wrong connection had the keyboard {wrongHad} of 200 times");
    Fact($"nobody had the keyboard who should, {nobodyHad} of 200 times");
    // Nothing here asks a connection a second time, so this is not hidden.
    Fact($"a connection said that it did not get the keyboard {left.NotGot + right.NotGot} times");
    // So that trying again does not hide how often it is needed.
    Fact($"the keyboard had to be taken back more than once at {main.Retried} changes of 200 turns");

    // A new size reaches the remote desktop without a new sign-in.
    var clock = Stopwatch.StartNew();
    left.Send(new SessionCommand("move") { X = 0, Y = 0, Width = 440, Height = 500 });
    var resized = left.Resized(10, 440, 500);
    Fact($"new size: {(resized ? "there" : "not there")} after {clock.ElapsedMilliseconds} ms");

    main.LongestStop();
    right.Send("crash");
    Require(right.Process.WaitForExit(15000), "The crash did not end the process.");
    Thread.Sleep(500);
    var stop = main.LongestStop();
    Fact($"the main window stood still for {stop} ms when a connection crashed");
    left.Send("ping");
    left.Wait(5, "pong");
    Require(!left.Process.HasExited, "The other connection went down too.");

    // A connection that has the keyboard and stops answering is the worst case.
    Require(main.Give(leftPlace), "The change of the keyboard was not carried out.");
    left.Send("focus");
    Thread.Sleep(500);
    main.LongestStop();
    left.Send(new SessionCommand("hang") { Width = 8000 });
    Thread.Sleep(200);
    main.TakeFocus();
    Thread.Sleep(6000);
    Fact($"the main window stood still for {main.LongestStop()} ms while a connection hung for 8000 ms, without a watchdog");
    // The control can take it late. Nothing takes it back here, so this is what the closed windows prevent by themselves.
    Require(wrongHad == 0, "A wrong connection had the keyboard.");
    Require(nobodyHad == 0, "The focus did not follow.");
    Require(resized, "The new size did not reach the remote desktop.");
});

Check(ContainerScene.Changed, () => ContainerScene.ChangedRecord(program, Fact));

Check("The containers of the connections, from outside", () =>
{
    var wrong = ContainerScene.Run(program, results, Fact, ran.Add);
    Require(wrong.Count == 0, string.Join(". ", wrong) + ".");
});

// The whole program in parts, each a start of its own with its own time limit and its own result. The first keeps the
// folder "app", which the workflow takes its pictures from.
// Which parts there are and what they are called is what the program itself reads.
foreach (var (part, argument) in SelfTestArguments.Parts)
{
    var (at, name) = part switch
    {
        SelfTestPart.Connections => ("app", "The whole program: connects, switches, and survives a hang and a crash"),
        SelfTestPart.SignIns => ($"app-{argument}", "The whole program: certificate warnings and cards, and a host without an account"),
        SelfTestPart.Frames => ($"app-{argument}", "The whole program: full screen, windows of their own and the check of certificates"),
        _ => throw new InvalidOperationException($"The part {part} has no check."),
    };
    Check(name, () => WholeProgram(argument, at));
}

void WholeProgram(string part, string at)
{
    var folder = Directory.CreateDirectory($"{results}/{at}").FullName;
    using var loopback = Loopback.Allow();
    using var app = Process.Start(new ProcessStartInfo(program, ["--selftest", folder, "--part", part, Loopback.Argument]) { RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 })!;
    using var done = new CancellationTokenSource();
    var far = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
    var watching = Task.Run(() => { while (!done.IsCancellationRequested) { foreach (var address in Network.FarAddresses()) far[address] = true; Thread.Sleep(300); } });
    var clock = Stopwatch.StartNew();
    using var tooLong = new Timer(_ => { try { app.Kill(true); } catch (Exception) { } }, null, 480_000, Timeout.Infinite);
    IDisposable? other = null;
    var mark = DateTime.Now;
    var (wrongSignIns, isDone) = (false, false);
    using var containment = new Containment(Fact);
    // The connection processes of the two certificate scenes at low, see LiveTest.
    var (read, missing) = (0, 0);
    // The same watch for a warning as the low sign-in uses, on connections whose warning is certain: it has to see them.
    List<(WarningWatch Watch, nint Prompt)> warned = [];
    while (app.StandardOutput.ReadLine() is { } line)
    {
        Console.WriteLine($"    {clock.ElapsedMilliseconds,6} ms: {line}");
        containment.Line(line);
        if (line.Split(' ') is ["record-read", var withIt]) read = int.Parse(withIt);
        if (line.Split(' ') is ["record-missing", var without, var prompt]) warned.Add((new WarningWatch(missing = int.Parse(without)), (nint)long.Parse(prompt)));
        if (line.StartsWith("fact ", StringComparison.Ordinal)) Fact(line[5..]);
        // The names of the program, such as SignIns, not those of its argument.
        if (line.StartsWith("done ", StringComparison.Ordinal)) isDone = line[5..].Equals(part.Replace("-", ""), StringComparison.OrdinalIgnoreCase);
        if (line.StartsWith("ran: ", StringComparison.Ordinal)) ran.Add($"{part}: {line[5..]}");
        if (!line.StartsWith("stage ", StringComparison.Ordinal)) continue;
        if (line == "stage press-search")
        {
            var focus = MainWindow.Focus();
            Console.WriteLine($"    the keyboard is with process {focus.Process} of {string.Join(", ", Process.GetProcessesByName("FastRemote").Select(p => p.Id))}, window {MainWindow.ClassOf(focus.Window)}");
            MainWindow.PressSearch();
        }
        else if (line == "stage enter") MainWindow.PressEnter();
        else if (line == "stage type") MainWindow.Press('X');
        else if (line == "stage sign-ins-mark") { Thread.Sleep(2000); mark = DateTime.Now; }
        else if (line.Split(' ') is ["stage", "sign-ins-expect", var expected])
        {
            var failures = FailedSignIns(mark);
            Fact($"a wrong password typed into the program made {failures} failed sign-ins in the Windows log");
            if (failures != int.Parse(expected)) wrongSignIns = true;
            // Only when the sign-in took place: no failed one in the log does not show that a password went out once.
            else if (failures > 0) ran.Add($"{part}: a wrong password was sent once");
        }
        else if (line == "stage escape") MainWindow.Press(0x1B);
        else if (line == "stage next-tab") MainWindow.PressNextTab();
        else if (line.Split(' ') is ["stage", "full-search", var target])
        {
            if (part == "frames" && uint.TryParse(target, out var child) && child != 0 && MainWindow.Focus().Process == child)
            {
                MainWindow.PressFullSearch();
                ran.Add("frames: Ctrl+Alt+Space sent with RDP in front");
            }
        }
        else if (line == "stage press-break") MainWindow.PressBreak();
        else if (line == "stage other-program") other = MainWindow.ShowOther(600, 500);
        else if (line.Split(' ') is ["stage", "other-at", var fromLeft, var fromTop]) other = MainWindow.ShowOther(int.Parse(fromLeft), int.Parse(fromTop));
        else if (line == "stage other-gone") other?.Dispose();
        else if (line.Split(' ') is ["stage", "click", var x, var y]) MainWindow.Click(int.Parse(x), int.Parse(y));
        else if (line.Split(' ') is ["stage", "stacks", var id]) Stacks(id, app.Id, 480_000 - clock.ElapsedMilliseconds);
        else Screen.Save(Screen.Take(0, 0, 1024, 768), $"{results}/{at}-{line[6..]}.png");
        app.StandardInput.WriteLine();
    }
    app.WaitForExit();
    // Stopped first: a watch holds a handle to its process, which is let go before the look for what is left.
    var seen = warned.Select(one => (one.Watch.Stop().Facts, one.Watch, one.Prompt)).ToArray();
    foreach (var (facts, _, _) in seen) Fact(facts);
    // At once, before the rest here takes its time.
    var left = LeftProcesses.After(app, Fact);
    done.Cancel();
    watching.Wait();
    var report = File.Exists($"{folder}/selftest.txt") ? File.ReadAllText($"{folder}/selftest.txt") : "no report";
    Console.WriteLine(report);
    Fact($"addresses outside this computer: {(far.IsEmpty ? "none" : string.Join(", ", far.Keys))}");
    Require(isDone, $"The part did not get to its end{(clock.ElapsedMilliseconds >= 480_000 ? ", it was ended by the time limit" : "")}.");
    Require(app.ExitCode == 0, $"The program ended with {app.ExitCode}.");
    Require(!wrongSignIns, "A typed password was not sent exactly once.");
    Require(far.IsEmpty, "The program connected to somewhere else.");
    Require(left.Count == 0, $"A process stayed behind: {string.Join("; ", left)}.");
    Require(containment.Problems.Length == 0, string.Join(". ", containment.Problems) + ".");
    if (part != "sign-ins") return;
    // The control warns without a record and does not with one, both times in a container.
    Require(containment.Of(read) is not null, "The connection with the written certificate was not seen in a container without a warning.");
    Require(containment.Of(missing) is not null, "The connection without a written certificate was not seen in a container with a warning.");
    ran.Add("the control reads the certificate record in the container");
    Require(seen.Length > 0 && seen.All(s => s.Watch.IsComplete && s.Watch.Saw(s.Prompt)), "The watch from outside did not see the certificate warning of the control, so its seeing none elsewhere says nothing.");
    ran.Add("the watch from outside sees the certificate warning of the control");
}

// The names of the functions that the threads of a connection process are in, for one that does not go on. Only told:
// nothing here changes a result. No arguments and no memory are printed, and the symbols are kept out of the results.
void Stacks(string id, int main, long left)
{
    try
    {
        using var target = Process.GetProcessById(int.Parse(id));
        if (target.Id == main || target.ProcessName != Path.GetFileNameWithoutExtension(program))
        {
            Console.WriteLine($"    stacks: {id} is no connection process of this program");
            return;
        }
        var debugger = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Windows Kits\10\Debuggers\x64\cdb.exe");
        if (!File.Exists(debugger))
        {
            Console.WriteLine($"    stacks: there is no {debugger}");
            return;
        }
        // The 90 s of the debugger, and as much again and more for what the part still has to do.
        if (left < 210_000)
        {
            Console.WriteLine($"    stacks: not taken, only {left / 1000} s are left of the time of this part");
            return;
        }
        // -pvr: looks without suspending the target, so that a debugger which is ended by force does not leave it stopped.
        var symbols = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(results))!, "symbols");
        var start = new ProcessStartInfo(debugger, ["-p", id, "-pvr", "-y", $"srv*{symbols}*https://msdl.microsoft.com/download/symbols", "-c", "~*kc 40;qd"])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        using var debugging = Process.Start(start)!;
        debugging.StandardInput.Close();
        var output = debugging.StandardOutput.ReadToEndAsync();
        if (!debugging.WaitForExit(90_000))
        {
            Console.WriteLine("    stacks: the debugger was ended after 90 s");
            debugging.Kill(true);
        }
        if (!output.Wait(5000)) return;
        // A thread, the heading of its frames, and the frames.
        var lines = output.Result.Split('\n').Select(l => l.TrimEnd('\r'))
            .Where(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^([.#\s]*\d+\s+Id: |\s*#\s+Call Site|[0-9a-f]{2}\s)")).Take(200).ToArray();
        if (lines.Length == 0) Console.WriteLine("    stacks: the debugger showed none");
        foreach (var line in lines) Console.WriteLine($"    stack: {line}");
    }
    catch (Exception problem) when (problem is not OutOfMemoryException) { Console.WriteLine($"    stacks: {problem.GetType().Name}: {problem.Message}"); }
}

// Of every container of all the starts of the program above.
// Only the making of the container, timed by the program itself. It is not the time from the click to "ready".
Check("the time to make a container, as the program reports it", () =>
{
    int[] times = [.. Containment.Times];
    Require(times.Length > 0, "No container was made.");
    Fact($"containers made: {times.Length}, median {ContainerVerdict.Median(times)} ms, longest {times.Max()} ms");
    Require(ContainerVerdict.IsInTime(times), "Making a container takes longer than a median of 200 ms or a longest of 1000 ms.");
});

// Last, so that nothing that it does reaches another check.
Check("What a label on a connection process would do is told", () =>
    Probe.Labelled(program, new SessionCommand("connect") { Settings = Settings(password) }, Fact));

File.WriteAllLines($"{results}/facts.txt", facts);
Console.WriteLine();
Console.WriteLine("What ran to its end:");
foreach (var step in ran) Console.WriteLine($"  {step}");
// Does not fail the run: the runner has only one monitor. But it is not to be taken for checked.
if (ran.Contains(Necessary.OnOneMonitor)) Console.WriteLine("NOT VERIFIED: several monitors, negative coordinates, mixed scaling");
// A check that nobody starts fails nothing by itself, so what has to have run is written down.
var missing = Necessary.Missing(ran);
if (missing.Length > 0) failed.Add($"Necessary steps did not run: {string.Join("; ", missing)}");
Console.WriteLine();
Console.WriteLine(failed.Count == 0 ? "Everything passed." : $"{failed.Count} failed:\n  {string.Join("\n  ", failed)}");
Console.WriteLine(KeysCheck.Summary);
return failed.Count == 0 ? 0 : 1;

static bool Until(int milliseconds, Func<bool> done)
{
    var clock = Stopwatch.StartNew();
    while (!done())
    {
        if (clock.ElapsedMilliseconds > milliseconds) return false;
        Thread.Sleep(2);
    }
    return true;
}

// Event 4625 in the security log is one failed sign-in.
static int FailedSignIns(DateTime since, bool show = false)
{
    var seconds = (int)(DateTime.Now - since).TotalSeconds + 1;
    using var query = Process.Start(new ProcessStartInfo("wevtutil",
        ["qe", "Security", $"/q:*[System[(EventID=4625) and TimeCreated[timediff(@SystemTime) <= {seconds * 1000}]]]", "/f:text"])
        { RedirectStandardOutput = true })!;
    var text = query.StandardOutput.ReadToEnd();
    query.WaitForExit();
    if (show) foreach (var line in text.Split('\n').Where(l => l.Contains("tatus:") || l.Contains("Reason:") || l.Contains("Account Name:") || l.Contains("Process:") || l.Contains("Package"))) Console.WriteLine("    " + line.Trim());
    return text.Split("Event[").Length - 1;
}
