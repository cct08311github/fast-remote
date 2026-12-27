using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using FastRemote.Core;
using Microsoft.Win32;

namespace FastRemote.WindowsCheck;

/// <summary>
/// The sign-in at low integrity: the published program with its whole main window, started as a person who is no
/// administrator, against the server that tools/prepare-nla-server.ps1 sets up, which does not share the
/// accounts of this computer. To be run before every release, by the workflow low-sign-in. The program drives its main
/// window (src/FastRemote.App/LowSignInTest.cs); from here come the mouse and the keys, and what can be seen from outside:
/// the server's log and its keys, the integrity, label and privileges of the connection process, and the screen.
///
/// It is not all as a person gets it: the program reaches the server through a relay on this computer, so its containers
/// have the fixed names of the self-tests and a loopback exemption. The product's own names, without an exemption and
/// straight to the server, are what the step of an ordinary user checks, when the changed build runs there.
///
/// First the unchanged product, with a relay that does the X.224 negotiation. Exit 3, only for the one limit of the server
/// that LowSignInVerdict recognises: the product has to be published again with tests/FastRemote.WindowsCheck/
/// LowSignIn.targets and given here with --changed. Exit 4: the server refused the sign-in and the reason is not known;
/// the server's lines of the attempt are then in server-attempt.txt. Every other failure is 1, a crash among them.
/// </summary>
internal static unsafe partial class LowSignIn
{
    // Each of these has to be there, and passed.
    private static readonly string[] Required =
    [
        "question", "signin", "integrity", "up", "picture", "keys-reach", "keys-main", "keys-search", "keys-box", "switches",
        "keys-after", "up-after-resize", "close", "again", "wrong", "crash", "low-as-the-person", "nothing-left",
        "certificate", "container",
    ];
    private const string Servers = @"Software\Microsoft\Terminal Server Client\Servers";
    private const string Note = "note this program differs from the product in one value";

    public static int Run(string program, string results, bool isChanged)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            Console.WriteLine("This presses keys and clicks, and signs in to a server that only a throwaway computer has. It only runs on GitHub.");
            return 2;
        }
        Console.OutputEncoding = Encoding.UTF8;
        if (LowSignInVerdict.Test() is { Count: > 0 } wrong)
        {
            Console.WriteLine($"The table of answers is wrong:\n  {string.Join("\n  ", wrong)}");
            return 1;
        }
        var target = IPEndPoint.Parse(Setting("FASTREMOTE_NLA_SERVER"));
        var events = Setting("FASTREMOTE_NLA_EVENTS");
        var serverLog = Setting("FASTREMOTE_NLA_LOG");
        var relay = new LowSignInRelay(target, negotiates: !isChanged);
        Environment.SetEnvironmentVariable("FASTREMOTE_TEST_PORT", relay.Port.ToString());
        Console.WriteLine(isChanged
            ? "The program here differs from the product in one value: PutNegotiateSecurity is true, so that it does the X.224 negotiation itself. It runs behind a relay on this computer, so its containers have test names and a loopback exemption, unlike the product's."
            : "The unchanged product; the relay does the X.224 negotiation with the server. Behind the relay its containers have test names and a loopback exemption, unlike a person's.");

        var said = new Dictionary<string, List<(bool Passed, string Facts)>>();
        var notTested = new List<(string Item, string Why)>
        {
            ("clipboard", "freerdp-shadow 3.33.1 opens no clipboard channel (server/shadow/shadow_channels.c)"),
        };
        var appId = 0;
        var lastClick = ((int X, int Y)?)null;
        void Set(string item, bool passed, string facts)
        {
            if (!said.TryGetValue(item, out var list)) said[item] = list = [];
            list.Add((passed, facts));
            Console.WriteLine($"  = {item}: {(passed ? "pass" : "FAIL")}: {facts}");
            if (!passed && list.Count(s => !s.Passed) == 1) Scene(results, item, appId, lastClick);
        }

        // So that a certificate found there afterwards was written by this run.
        Registry.CurrentUser.DeleteSubKeyTree($@"{Servers}\{Setting("FASTREMOTE_TEST_HOST")}", throwOnMissingSubKey: false);
        // Looks at each connection process when the program says that it made a container for it.
        using var containment = new Containment(text => Console.WriteLine($"  = {text}"));
        // The server starts CredSSP as soon as TLS is up. The program's look at the certificate closes there without
        // sending any of it, so the server notes this line for each look too, not only for a wrong password.
        const string refusal = "client authentication failure";
        // The server writes one log for every run of this job.
        var activations = Count(serverLog, Activation);
        var (mark, neverTold) = (activations, false);
        var (activationsAtStart, wrongSecretsAtStart) = (activations, Count(serverLog, WrongSecret));
        var (sawContainer, watches) = (false, 0);
        WarningWatch? warnings = null;
        // What the second finalization of the wrong password counted.
        (int Connections, int Refusals, int WrongSecrets)? wrongEnd = null;
        void EndWatch()
        {
            if (warnings is null) return;
            var (passed, facts) = warnings.Stop();
            warnings = null;
            Set("certificate", passed, facts);
        }
        var sawNote = false;
        var (connectionsBefore, refusalsBefore, wrongSecretsBefore) = (0, 0, 0);
        (int Width, int Height) screenBefore = default;
        Process? watched = null;
        var folder = Directory.CreateDirectory($"{results}/app").FullName;
        using var loopback = Loopback.Allow();
        using var app = new MainProgram(program, "--selftest-low", folder, Loopback.Argument);
        appId = app.Id;
        using var process = Process.GetProcessById(app.Id);
        _ = process.SafeHandle;
        using var tooLong = new Timer(_ => { try { process.Kill(true); } catch (Exception) { } }, null, 480_000, Timeout.Infinite);
        var logBefore = Shared(serverLog).Length;
        app.Run();
        using var lines = new StreamReader(app.Output, Encoding.UTF8);
        var clock = Stopwatch.StartNew();
        while (lines.ReadLine() is { } line)
        {
            Console.WriteLine($"    {clock.ElapsedMilliseconds,6} ms: {line}");
            if (line.StartsWith(Note, StringComparison.Ordinal)) sawNote = true;
            if (line.StartsWith(NeverTold, StringComparison.Ordinal)) neverTold = true;
            containment.Line(line);
            if (ContainerVerdict.Made(line) is var (_, _, made))
            {
                EndWatch();
                (warnings, sawContainer) = (new WarningWatch(made), true);
                watches++;
            }
            if (line.Split('\t') is ["result", var item, var verdict, var facts]) Set(item, verdict == "pass", facts);
            if (!line.StartsWith("stage ", StringComparison.Ordinal)) continue;
            var stage = line.Split(' ');
            var answer = "ok";
            if (stage is ["stage", "activated" or "wrong-once", ..]) EndWatch();
            try
            {
                if (CommonStage(stage, serverLog, results, app.Id, lastClick, ref mark) is { } told) answer = told;
                else Stage(stage);
            }
            catch (Exception problem) when (problem is not OutOfMemoryException) { Set($"stage {stage[1]}", false, $"{problem.GetType().Name}: {problem.Message}"); }
            app.Input.Write(Encoding.UTF8.GetBytes(answer + "\n"));
            app.Input.Flush();
        }
        var exit = process.WaitForExit(20_000) ? process.ExitCode : -1;
        EndWatch();
        if (watches == 0) Set("certificate", false, "no connection process was watched for a warning");
        if (containment.Problems.Length > 0) Set("container", false, string.Join("; ", containment.Problems));

        void Stage(string[] stage)
        {
            switch (stage)
            {
                case ["stage", "click", var x, var y]:
                    lastClick = (int.Parse(x), int.Parse(y));
                    MainWindow.Click(lastClick.Value.X, lastClick.Value.Y);
                    break;
                case ["stage", "activated", var item]:
                    var seen = Until(15_000, () => Count(serverLog, Activation) > activations);
                    activations = Count(serverLog, Activation);
                    Set(item == "signin" ? "signin" : "again", seen, seen ? "the server's log says that the client is activated" : "the server's log says nothing of an activated client");
                    break;
                case ["stage", "integrity", var item, var id]:
                    var connection = int.Parse(id);
                    var (integrity, label, privileges) = Look(connection);
                    // A connection process gets no label of its own now, so what it has is only told.
                    Set(item, integrity == 0x1000 && Isolation.OnlyEveryonesPrivilege(privileges),
                        $"the connection process {connection} has integrity 0x{integrity:X}, the label \"{label}\" and the privileges {string.Join(" ", privileges)}");
                    var inside = containment.Of(connection);
                    var (isAsMeant, facts) = JudgeContainer(containment, connection, isDirect: false);
                    Set("container", isAsMeant, facts);
                    break;
                case ["stage", "certificate-record", var host]:
                    Record(host);
                    break;
                case ["stage", "picture", var handle]:
                    var holder = (nint)long.Parse(handle);
                    var share = 0.0;
                    var drawn = Until(30_000, () => (share = Green(holder)) > 0.3);
                    Screen.Save(Screen.Take(0, 0, 1024, 768), $"{results}/signed-in.png");
                    Set("picture", drawn, $"{share:P0} of the place of the remote desktop has the colour of the server's screen");
                    break;
                case ["stage", "keys-reach", var item]:
                    Thread.Sleep(700);
                    var before = Shared(events).Length;
                    Type();
                    var codes = "";
                    var arrived = Until(8000, () => (codes = Keys(events, before)) == "24 53 52");
                    Set(item, arrived, $"Q X Z typed into the remote desktop; the server noted the key codes \"{codes}\"");
                    break;
                case ["stage", "keys-stay", var item]:
                    var mark = Shared(events).Length;
                    Type();
                    Thread.Sleep(4000);
                    var leaked = Keys(events, mark);
                    Set(item, leaked == "", leaked == "" ? "Q X Z typed here did not reach the server" : $"Q X Z typed here reached the server: \"{leaked}\"");
                    break;
                case ["stage", "size-before"]:
                    screenBefore = ServerScreen();
                    break;
                case ["stage", "size-after", var width, var height]:
                    var after = ServerScreen();
                    if (after != default && after != screenBefore)
                        Set("resize", true, $"the server's screen went from {screenBefore} to {after}");
                    else notTested.Add(("resize", $"freerdp-shadow keeps its screen: {screenBefore} before, {after} with a place of {width}x{height}"));
                    break;
                case ["stage", "watch", var id]:
                    watched = Process.GetProcessById(int.Parse(id));
                    _ = watched.SafeHandle;
                    break;
                case ["stage", "gone", var item]:
                    var time = Stopwatch.StartNew();
                    var ended = watched!.WaitForExit(10_000);
                    // The program gives it 3 s to end by itself, then ends it.
                    Set(item, ended && time.ElapsedMilliseconds < 4000,
                        ended ? $"the process ended {time.ElapsedMilliseconds} ms after the tab was closed, with 0x{watched.ExitCode:X}" : "the process is still there after 10 s");
                    watched.Dispose();
                    break;
                case ["stage", "wrong-mark"]:
                    Thread.Sleep(1000);
                    (connectionsBefore, refusalsBefore, wrongSecretsBefore) = (relay.Connections, Count(serverLog, refusal), Count(serverLog, WrongSecret));
                    break;
                case ["stage", "wrong-once", var checks]:
                    // One connection for each look at the certificate, and one that carries the password, once.
                    var expected = int.Parse(checks) + 1;
                    // The server writes a little later. Read once more after that, so that a line too many is seen.
                    Until(5000, () => Count(serverLog, refusal) - refusalsBefore >= expected);
                    Thread.Sleep(1000);
                    var (connections, refusals, wrongSecrets) =
                        (relay.Connections - connectionsBefore, Count(serverLog, refusal) - refusalsBefore, Count(serverLog, WrongSecret) - wrongSecretsBefore);
                    wrongEnd = (connections, refusals, wrongSecrets);
                    Set("wrong", connections == expected && refusals == expected && wrongSecrets == 1,
                        $"the wrong password and {checks} look(s) at the certificate made {connections} connection(s), "
                        + $"{refusals} line(s) of a failed authentication and {wrongSecrets} of a password that does not fit");
                    break;
                case ["stage", "checked"]:
                    // What the server says about the look at the certificate is no part of the sign-in that is judged below.
                    if (!Until(5000, () => Shared(serverLog) is var all && all[Math.Min(logBefore, all.Length)..].Contains(refusal, StringComparison.Ordinal)))
                        Console.WriteLine("    the server has noted nothing of the look at the certificate");
                    Thread.Sleep(500);
                    logBefore = Shared(serverLog).Length;
                    NothingSentYet(relay.Connections, null, sawContainer, Count(serverLog, Activation) - activationsAtStart,
                        Count(serverLog, WrongSecret) - wrongSecretsAtStart, facts => Set("question", false, facts));
                    break;
                case ["stage", "kill", var id]:
                    using (var dying = Process.GetProcessById(int.Parse(id))) dying.Kill();
                    break;
            }
        }

        if (!isChanged && exit == 3)
        {
            string Log() => Shared(serverLog) is var all ? all[Math.Min(logBefore, all.Length)..] : "";
            var (isSilent, isInside) = (false, false);
            var isKnown = Passed("question") && Until(5000, () =>
                (isSilent = LowSignInVerdict.IsNotNegotiated(Log(), relay.ServerClosedAfterNegotiating))
                | (isInside = LowSignInVerdict.IsRequestInsideTls(Log(), relay.ServerSelectedCredSsp)));
            var reason = string.Join("; ", said.GetValueOrDefault("signin", []).Select(s => s.Facts));
            var errors = ShownErrors(Log());
            foreach (var error in errors) Console.WriteLine($"    server: {error.Trim()}");
            var line = !isKnown ? $"UNCHANGED PRODUCT did not sign in, reason not known: {reason}"
                : isInside ? "UNCHANGED PRODUCT | not possible with this server: after CredSSP the program sends its X.224 connection request inside TLS, which FreeRDP does not expect there. "
                    + "Shown by the server's own line: its state CONNECTION_STATE_MCS_CREATE_REQUEST is reached only after CredSSP was passed, so it took the credentials of the unchanged product at low integrity. "
                    + $"Not shown: a session, a picture, keys, or anything after that. Seen: {reason}"
                : isSilent ? $"UNCHANGED PRODUCT | not possible with this server: it refuses a client whose serverSelectedProtocol is not the negotiated protocol, and this client did not negotiate. Seen: {reason}"
                : reason;
            Console.WriteLine(line);
            // The changed build may stand in only when nothing but the sign-in failed.
            Record(Setting("FASTREMOTE_TEST_HOST"));
            List<string> lacking = [.. said.Where(s => s.Key != "signin" && s.Value.Any(v => !v.Passed)).Select(s => $"{s.Key} failed: {string.Join("; ", s.Value.Where(v => !v.Passed).Select(v => v.Facts))}")];
            if (containment.Confirmed == 0) lacking.Add("no connection process was confirmed in a container");
            var rest = lacking.Count == 0 ? "" : $"NOT EVERYTHING ELSE HELD | {string.Join(" | ", lacking)}";
            if (rest.Length > 0) Console.WriteLine(rest);
            File.WriteAllText($"{results}/unchanged.txt", line + "\n" + (rest.Length > 0 ? rest + "\n" : "") + string.Concat(errors.Select(e => e.Trim() + "\n")));
            if (lacking.Count > 0) return 1;
            if (isKnown) return 3;
            File.WriteAllLines($"{results}/server-attempt.txt", LowSignInVerdict.Shown(Log(), ServerPassword));
            return 4;
        }

        // Once more, with the program ended: nothing that carries a password has come since the second finalization.
        if (wrongEnd is var (connectionsThen, refusalsThen, wrongSecretsThen))
        {
            var (connections, refusals, wrongSecrets) =
                (relay.Connections - connectionsBefore, Count(serverLog, refusal) - refusalsBefore, Count(serverLog, WrongSecret) - wrongSecretsBefore);
            Set("wrong", connections <= connectionsThen && refusals <= refusalsThen && wrongSecrets == wrongSecretsThen,
                $"after the program had ended: {connections} connection(s), {refusals} line(s) of a failed authentication and {wrongSecrets} of a password that does not fit");
        }

        Set("nothing-left", exit == 0 && Until(5000, () => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(program)).Length == 0),
            $"the program ended with {exit}, and processes of it that stayed: {Process.GetProcessesByName(Path.GetFileNameWithoutExtension(program)).Length}");
        if (sawNote != isChanged) Set("low-as-the-person", false, isChanged ? "--changed was given, and the program does not say that it is changed" : "the program says that it is changed");

        var table = new List<string> { isChanged ? "THE PRODUCT WITH ONE VALUE CHANGED: PutNegotiateSecurity is true, false in the product" : "THE UNCHANGED PRODUCT, the relay negotiating" };
        foreach (var item in Required.Concat(said.Keys).Distinct())
            table.Add($"{(Passed(item) ? "PASS" : "FAIL")} | {item} | {(said.TryGetValue(item, out var list) ? string.Join("; ", list.Select(s => s.Facts)) : "not reached")}");
        if (neverTold) table.Add("NOTE | signin | this server never tells the client that the sign-in is complete; the server's own lines stand for that report, and everything after it is the program's own");
        table.AddRange(notTested.Select(n => $"NOT TESTED | {n.Item} | {n.Why}"));
        Console.WriteLine();
        foreach (var row in table) Console.WriteLine(row);
        File.WriteAllLines($"{results}/table.txt", table);
        return Required.Concat(said.Keys).All(Passed) ? 0 : 1;

        bool Passed(string item) => said.TryGetValue(item, out var list) && list.All(s => s.Passed);

        // What was written for the control, compared from outside.
        void Record(string host)
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{Servers}\{host}");
            using var accepted = X509CertificateLoader.LoadCertificateFromFile(Setting("FASTREMOTE_NLA_CERTIFICATE"));
            var isSame = key?.GetValue("CertHash") is byte[] stored && stored.AsSpan().SequenceEqual(SHA256.HashData(accepted.RawData));
            Set("certificate", isSame, $"CertHash for {host} {(isSame ? "is" : "is NOT")} the SHA-256 of the server's certificate");
        }
    }

    // One line of the server for each connection that it takes.
    private const string Accepted = "[freerdp_peer_set_local_and_hostname]: Accepting client from";

    // Noted only for a password that does not fit.
    private const string WrongSecret = "Message Integrity Check (MIC) verification failed!";

    private static string ServerPassword => Environment.GetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD") ?? "";

    /// <summary>The last errors of the server, filtered as everything of its log that is shown.</summary>
    private static string[] ShownErrors(string log) =>
        [.. LowSignInVerdict.Shown(string.Join('\n', log.Split('\n').Where(l => l.Contains("[ERROR]", StringComparison.Ordinal))), ServerPassword).Skip(1).TakeLast(8)];

    /// <summary>
    /// When the question about the saved password is there: only the look at the certificate has happened. No connection
    /// process is made yet, and the server has seen no sign-in.
    /// </summary>
    /// <param name="relayed">The connections at the relay, or null without a relay.</param>
    /// <param name="accepted">The connections that the server says it has accepted, or null where the relay counts them.</param>
    private static void NothingSentYet(int? relayed, int? accepted, bool sawContainer, int activations, int wrongSecrets, Action<string> fail)
    {
        var facts = $"at the question: {(relayed is { } count ? $"{count} connection(s) at the relay, " : "")}{(accepted is { } at ? $"{at} connection(s) accepted by the server, " : "")}{(sawContainer ? "A" : "no")} container made, "
            + $"{activations} new activation(s) and {wrongSecrets} password(s) that do not fit at the server";
        // Exactly the one of the look at the certificate: with none seen, the lines of the server would say nothing.
        if (relayed is null or 1 && accepted is null or 1 && !sawContainer && activations == 0 && wrongSecrets == 0) Console.WriteLine($"  = {facts}");
        else fail(facts);
    }

    /// <summary>
    /// Whether a connection process that was looked at from outside is in the container that is meant: behind the relay one
    /// of the fixed test names, with its loopback exemption; straight to the server a new name of the product, without one.
    /// </summary>
    private static (bool Passed, string Facts) JudgeContainer(Containment containment, int process, bool isDirect)
    {
        if (containment.Of(process) is not { } seen || containment.Problems.Length > 0)
            return (false, $"the connection process {process} was not found in a container as it has to be: {string.Join("; ", containment.Problems)}");
        var isProduct = new Containers(Path.GetTempPath()).IsName(seen.Name);
        var isTest = !isProduct && new Containers(Path.GetTempPath(), isSelfTest: true).IsName(seen.Name);
        var isExempt = Loopback.IsExempt(seen.Sid);
        return (isDirect ? isProduct && !isExempt : isTest && isExempt,
            $"the connection process {process} is in the AppContainer {seen.Name}, {(isProduct ? "a name of the product" : isTest ? "a test name" : "a name of neither kind")}, "
            + $"integrity 0x1000, with the two capabilities, {(isExempt ? "WITH" : "without")} a loopback exemption");
    }

    private static string Setting(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set; tools/prepare-nla-server.ps1 sets it.");

    private static bool Until(int milliseconds, Func<bool> done)
    {
        for (var clock = Stopwatch.StartNew(); !done(); Thread.Sleep(100))
            if (clock.ElapsedMilliseconds > milliseconds) return false;
        return true;
    }

    private static void Type()
    {
        foreach (var key in "QXZ") MainWindow.Press(key);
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
    private static string Keys(string events, int from)
    {
        var all = Shared(events);
        var presses = all[Math.Min(from, all.Length)..].Split("(RawKeyPress)").Skip(1)
            .Select(part => part.Split("detail:") is [_, var rest, ..] ? rest.TrimStart().Split('\n')[0].Trim() : "?");
        return string.Join(" ", presses.Where(code => code is "24" or "53" or "52"));
    }

    // The greens of the server's screen, in the place of the picture, which may be larger than that screen of 900x650.
    private static double Green(nint holder)
    {
        var (x, y) = MainWindow.Corner(holder);
        var (width, height) = MainWindow.Size(holder);
        if (width < 100 || height < 100) return 0;
        var picture = Screen.Take(x, y, Math.Min(width, 900), Math.Min(height, 650));
        var green = picture.Pixels.Count(p => (p >> 16 & 0xFF) < 40 && (p >> 8 & 0xFF) is > 130 and < 190 && (p & 0xFF) is > 66 and < 126);
        return (double)green / picture.Pixels.Length;
    }

    private static (int Width, int Height) ServerScreen()
    {
        using var asked = Process.Start(new ProcessStartInfo("wsl", ["-d", "target", "-u", "root", "--exec", "bash", "-c", "DISPLAY=:10 xrandr"]) { RedirectStandardOutput = true })!;
        var text = asked.StandardOutput.ReadToEnd();
        asked.WaitForExit(10_000);
        return Regex.Match(text, @"current (\d+) x (\d+)") is { Success: true } size ? (int.Parse(size.Groups[1].Value), int.Parse(size.Groups[2].Value)) : default;
    }

    /// <summary>The integrity of a process, its mandatory label as SDDL, and the privileges of its token.</summary>
    private static (int Integrity, string Label, string[] Privileges) Look(int id)
    {
        const uint queryLimited = 0x1000, readControl = 0x20000, query = 0x8, labelOnly = 0x10;
        nint process = OpenProcess(queryLimited | readControl, 0, id), token = 0;
        try
        {
            Require(process != 0, "OpenProcess");
            Require(OpenProcessToken(process, query, &token) != 0, "OpenProcessToken");
            var told = stackalloc byte[256];
            uint needed;
            Require(GetTokenInformation(token, 25, told, 256, &needed) != 0, "GetTokenInformation");
            var sid = *(byte**)told;
            var integrity = *(int*)(sid + 8 + 4 * (sid[1] - 1));
            var data = stackalloc byte[512];
            Require(GetKernelObjectSecurity(process, labelOnly, data, 512, &needed) != 0, "GetKernelObjectSecurity");
            char* text;
            Require(ConvertSecurityDescriptorToStringSecurityDescriptorW(data, 1, labelOnly, &text, 0) != 0, "ConvertSecurityDescriptorToString");
            var label = new string(text);
            LocalFree((nint)text);
            return (integrity, label, Isolation.Privileges(token));
        }
        finally
        {
            if (token != 0) CloseHandle(token);
            if (process != 0) CloseHandle(process);
        }

        static void Require(bool done, string step)
        {
            if (!done) throw new InvalidOperationException($"The connection process could not be looked at ({step}, error {Marshal.GetLastPInvokeError()}).");
        }
    }

    [LibraryImport("kernel32", SetLastError = true)] private static partial nint OpenProcess(uint access, int inherit, int process);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int OpenProcessToken(nint process, uint access, nint* token);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int GetTokenInformation(nint token, int kind, void* data, uint size, uint* needed);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int GetKernelObjectSecurity(nint handle, uint information, void* descriptor, uint size, uint* needed);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int ConvertSecurityDescriptorToStringSecurityDescriptorW(void* descriptor, uint revision, uint information, char** text, nint size);
}
