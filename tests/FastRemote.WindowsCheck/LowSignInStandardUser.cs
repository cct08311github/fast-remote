using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FastRemote.WindowsCheck;

/// <summary>
/// The published product started by an ordinary user, whose token is the one Windows makes at a sign-in, with its usual
/// privileges: not one that these checks or the program cut down, as in the check above. So ConnectionToken takes its way
/// for a program that is not elevated, and starts the connection process without the right to assign primary tokens. The
/// user is made and removed by the step of the workflow low-sign-in, and comes in as environment variables. Short: the
/// question, the connection process, the sign-in, closing the tab.
///
/// With the changed build it goes straight to the server, at an address that is not of this computer, without a relay, the
/// loopback argument or an exemption: the product's own containers connect. With the unchanged product it goes through the
/// relay, as that one cannot sign in to this server either way.
/// </summary>
internal static unsafe partial class LowSignIn
{
    private static readonly string[] ForAUser = ["token", "certificate", "question", "control", "connecting", "connection", "container", "signin", "close", "nothing-left"];
    private const string Prefix = "standard-user ";

    public static int RunAsStandardUser(string program, string results, bool isChanged)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            Console.WriteLine("This clicks, starts the program as another user and changes who may use the desktop. It only runs on GitHub.");
            return 2;
        }
        Console.OutputEncoding = Encoding.UTF8;
        var said = new Dictionary<string, List<(bool Passed, string Facts)>>();
        void Set(string item, bool passed, string facts)
        {
            if (!said.TryGetValue(item, out var list)) said[item] = list = [];
            list.Add((passed, facts));
            Console.WriteLine($"  = {Prefix}{item}: {(passed ? "pass" : "FAIL")}: {facts}");
        }
        bool Passed(string item) => said.TryGetValue(item, out var list) && list.All(s => s.Passed);
        try { AsStandardUser(program, results, isChanged, Set); }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Set("steps", false, $"{problem.GetType().Name}: {problem.Message}"); }

        var table = new List<string> { isChanged ? "AN ORDINARY USER, THE PRODUCT WITH ONE VALUE CHANGED: PutNegotiateSecurity is true; straight to the server" : "AN ORDINARY USER, THE UNCHANGED PRODUCT; through a relay, with a test container name and a loopback exemption" };
        foreach (var item in ForAUser.Concat(said.Keys).Distinct())
            table.Add($"{(Passed(item) ? "PASS" : "FAIL")} | {Prefix}{item} | {(said.TryGetValue(item, out var list) ? string.Join("; ", list.Select(s => s.Facts)) : "not measured")}");
        Console.WriteLine();
        foreach (var row in table) Console.WriteLine(row);
        File.WriteAllLines($"{results}/table.txt", table);
        return ForAUser.Concat(said.Keys).All(Passed) ? 0 : 1;
    }

    private static void AsStandardUser(string program, string results, bool isChanged, Action<string, bool, string> set)
    {
        var name = Setting("FASTREMOTE_STD_USER");
        var secret = Setting("FASTREMOTE_STD_PASSWORD");
        var user = (SecurityIdentifier)new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier));
        var serverLog = Setting("FASTREMOTE_NLA_LOG");
        var (host, port) = (Setting("FASTREMOTE_TEST_HOST"), 0);
        LowSignInRelay? relay = null;
        if (isChanged)
        {
            host = Environment.GetEnvironmentVariable("FASTREMOTE_NLA_DIRECT_HOST") ?? "";
            if (host.Length == 0 || !int.TryParse(Environment.GetEnvironmentVariable("FASTREMOTE_NLA_DIRECT_PORT"), out port))
            {
                set("container", false, "NOT TESTED: the server has no address that is not of this computer (WSL 1), so the product's own container never connected");
                return;
            }
        }
        else
        {
            relay = new LowSignInRelay(IPEndPoint.Parse(Setting("FASTREMOTE_NLA_SERVER")), negotiates: true);
            port = relay.Port;
        }

        // The user's own token, to look at that user's processes where an administrator may not.
        if (LogonUserW(name, ".", secret, 2, 0, out var asUser) == 0) throw new InvalidOperationException($"LogonUser failed, error {Marshal.GetLastPInvokeError()}.");
        using var held = asUser;
        T Seen<T>(Func<T> look)
        {
            try { return look(); }
            catch (InvalidOperationException) { return WindowsIdentity.RunImpersonated(asUser, look); }
        }

        var already = ProcessesOf(program);
        var activations = Count(serverLog, Activation);
        var wrongSecrets = Count(serverLog, WrongSecret);
        var logAtStart = Shared(serverLog).Length;
        // Whether the question about the saved password has been there, and how long the server's log was when it was clicked.
        var isAsked = false;
        int? logAtClick = null;
        var (sawContainer, watches) = (false, 0);
        WarningWatch? warnings = null;
        void EndWatch()
        {
            if (warnings is null) return;
            var (passed, facts) = warnings.Stop();
            warnings = null;
            set("certificate", passed, facts);
        }
        // Looks at each connection process when the program says that it made a container for it.
        using var containment = new Containment(text => Console.WriteLine($"  = {text}"), asUser);
        var (mark, lastClick) = (activations, ((int X, int Y)?)null);
        var folder = $"{results}/app";
        var start = new ProcessStartInfo(program)
        {
            UserName = name, Domain = ".", PasswordInClearText = secret, LoadUserProfile = true, UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(program)!, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "--selftest-low", Path.GetFullPath(folder), "--standard-user" }) start.ArgumentList.Add(argument);
        if (relay is not null) start.ArgumentList.Add(Loopback.Argument);

        // Windows does not let another user onto this desktop by itself. Only this user, and taken back below.
        using var desktop = DesktopAccess.Give(user);
        using var loopback = relay is null ? null : Loopback.Allow();
        using var app = Process.Start(start)!;
        using var tooLong = new Timer(_ => { try { app.Kill(); } catch (Exception) { } }, null, 150_000, Timeout.Infinite);
        nint connection = 0;
        try
        {
            var (integrity, elevated, ownUser, owner, privileges) = Seen(() => TokenOf(app.SafeHandle.DangerousGetHandle()));
            set("token", integrity == 0x2000 && !elevated && ownUser == user && owner == user && privileges.Any(p => p != "SeChangeNotifyPrivilege"),
                $"the main program {app.Id} has integrity 0x{integrity:X}, elevated {elevated}, user {(ownUser == user ? "the made one" : ownUser.Value)}, owner {(owner == user ? "the made one" : owner.Value)}, privileges {string.Join(" ", privileges)}");

            // Not on a command line or in a file: the settings, with the server's password, over its input.
            app.StandardInput.WriteLine(string.Join('|', Setting("FASTREMOTE_TEST_USER"), host, port, Setting("FASTREMOTE_TEST_PASSWORD")));
            var isFirstClick = true;
            var clock = Stopwatch.StartNew();
            var hasScene = new HashSet<string>();
            void Result(string item, bool passed, string facts)
            {
                set(item, passed, facts);
                if (!passed && hasScene.Add(item)) Scene(results, item, app.Id, lastClick);
            }
            while (app.StandardOutput.ReadLine() is { } line)
            {
                Console.WriteLine($"    {clock.ElapsedMilliseconds,6} ms: {line}");
                containment.Line(line);
                if (ContainerVerdict.Made(line) is var (_, _, inContainer))
                {
                    EndWatch();
                    (warnings, sawContainer) = (new WarningWatch(inContainer, asUser), true);
                    watches++;
                }
                if (line.StartsWith(NeverTold, StringComparison.Ordinal)) set("note", true, "this server never tells the client that the sign-in is complete; the server's own lines stand for it");
                if (line.StartsWith(FirstClick, StringComparison.Ordinal)) File.WriteAllText($"{results}/first-click-not-answered.txt", line);
                if (line.Split('\t') is ["result", var item, var verdict, var facts]) Result(item, verdict == "pass", facts);
                if (!line.StartsWith("stage ", StringComparison.Ordinal)) continue;
                var stage = line.Split(' ');
                var answer = "ok";
                if (stage is ["stage", "activated", ..]) EndWatch();
                try
                {
                    if (CommonStage(stage, serverLog, results, app.Id, lastClick, ref mark) is { } told) answer = told;
                    else switch (stage)
                    {
                        case ["stage", "click", var x, var y]:
                            // A window of a process that was not started from the window in front can come up behind.
                            // Raised, and not left above all others: the question must be able to come up above it.
                            if (isFirstClick) foreach (var window in MainWindow.ShownOfProcess(app.Id)) { MainWindow.Raise(window); Lower(window); }
                            isFirstClick = false;
                            lastClick = (int.Parse(x), int.Parse(y));
                            if (isAsked) logAtClick ??= Shared(serverLog).Length;
                            MainWindow.Click(lastClick.Value.X, lastClick.Value.Y);
                            break;
                        case ["stage", "connection", var id]:
                            var made = int.Parse(id);
                            var (level, label, has) = Seen(() => Look(made));
                            var whose = Seen(() =>
                            {
                                const uint synchronize = 0x100000, queryLimited = 0x1000;
                                connection = OpenProcess(synchronize | queryLimited, 0, made);
                                return connection != 0 ? TokenOf(connection).User : throw new InvalidOperationException($"OpenProcess, error {Marshal.GetLastPInvokeError()}");
                            });
                            Result("connection", level == 0x1000 && whose == user && has is ["SeChangeNotifyPrivilege"],
                                $"the connection process {made} has integrity 0x{level:X}, user {(whose == user ? "the made one" : whose.Value)}, the label \"{label}\" and the privileges {string.Join(" ", has)}");
                            var (isAsMeant, inside) = JudgeContainer(containment, made, isDirect: relay is null);
                            Result("container", isAsMeant, inside);
                            break;
                        case ["stage", "checked"]:
                            // The server writes a little later. Read once more after that, so that a connection too many is seen.
                            Until(5000, () => LowSignInVerdict.NewConnections(Shared(serverLog), logAtStart) > 0);
                            Thread.Sleep(500);
                            isAsked = true;
                            NothingSentYet(relay?.Connections, relay is null ? LowSignInVerdict.NewConnections(Shared(serverLog), logAtStart) : null, sawContainer, Count(serverLog, Activation) - activations,
                                Count(serverLog, WrongSecret) - wrongSecrets, facts => Result("question", false, facts));
                            break;
                        case ["stage", "activated", _]:
                            var isSeen = Until(15_000, () => Count(serverLog, Activation) > activations);
                            Result("signin", isSeen, isSeen ? "the server's log says that the client is activated" : "the server's log says nothing of an activated client");
                            break;
                        case ["stage", "gone"]:
                            var time = Stopwatch.StartNew();
                            var ended = connection != 0 && WaitForSingleObject(connection, 10_000) == 0;
                            Result("close", ended && time.ElapsedMilliseconds < 4000,
                                ended ? $"the process ended {time.ElapsedMilliseconds} ms after the tab was closed" : "the connection process was not seen to end");
                            break;
                    }
                }
                catch (Exception problem) when (problem is not OutOfMemoryException) { Result(stage[1], false, $"{problem.GetType().Name}: {problem.Message}"); }
                app.StandardInput.WriteLine(answer);
            }
            EndWatch();
            if (watches == 0) set("certificate", false, "no connection process was watched for a warning");
            if (containment.Problems.Length > 0) set("container", false, string.Join("; ", containment.Problems));
            // The first is the look at the certificate; one more has to come from the connection itself.
            if (relay is not null) set("connecting", relay.Connections > 1, $"{relay.Connections} connection(s) of the program arrived at the relay");
            else
            {
                // Without a relay only the server can say it, and only what it accepts from the click on counts.
                var after = logAtClick is { } from ? LowSignInVerdict.NewConnections(Shared(serverLog), from) : 0;
                set("connecting", after > 0, logAtClick is null ? "the question about the saved password was not clicked"
                    : after == 0 ? "NO connection at all can be counted in the server's log since the click on the question"
                    : $"{after} new connection(s) in the server's log since the click on the question");
            }
            var exit = app.WaitForExit(20_000) ? app.ExitCode : -1;
            var left = () => ProcessesOf(program).Except(already).Count();
            // Its exit code tells of the sign-in, which has a line of its own; -1 says that the program itself did not end.
            set("nothing-left", Until(5000, () => left() == 0) && exit != -1, $"the program ended with {exit}, and processes of it that stayed: {left()}");
        }
        finally
        {
            if (!app.HasExited) app.Kill();
            warnings?.Stop();
            if (connection != 0) CloseHandle(connection);
        }
    }

    private const string FirstClick = "TOLD: the first real click";

    private static void Lower(nint window)
    {
        const nint notTopmost = -2;
        const uint noSize = 0x1, noMove = 0x2, noActivate = 0x10;
        SetWindowPos(window, notTopmost, 0, 0, 0, 0, noSize | noMove | noActivate);
    }

    private static int[] ProcessesOf(string program) => [.. Process.GetProcessesByName(Path.GetFileNameWithoutExtension(program)).Select(p => p.Id)];

    private static (int Integrity, bool Elevated, SecurityIdentifier User, SecurityIdentifier Owner, string[] Privileges) TokenOf(nint process)
    {
        const uint query = 0x8;
        nint opened = 0;
        if (OpenProcessToken(process, query, &opened) == 0) throw new InvalidOperationException($"OpenProcessToken, error {Marshal.GetLastPInvokeError()}");
        var token = opened;
        try
        {
            var data = stackalloc byte[256];
            // The classes of a fixed size take only that size; TokenElevation (20) is one of 4 bytes.
            byte* Read(int kind, uint size = 256)
            {
                uint needed;
                return GetTokenInformation(token, kind, data, size, &needed) != 0 ? data : throw new InvalidOperationException($"GetTokenInformation {kind}, error {Marshal.GetLastPInvokeError()}");
            }
            var sid = *(byte**)Read(25);
            var integrity = *(int*)(sid + 8 + 4 * (sid[1] - 1));
            var elevated = *(uint*)Read(20, sizeof(uint)) != 0;
            var user = new SecurityIdentifier(*(nint*)Read(1));
            var owner = new SecurityIdentifier(*(nint*)Read(4));
            return (integrity, elevated, user, owner, Isolation.Privileges(token));
        }
        finally { CloseHandle(token); }
    }

    /// <summary>Lets one user onto the window station and the desktop of this process, and puts back what was there.</summary>
    private sealed class DesktopAccess : IDisposable
    {
        private readonly List<(nint Handle, byte[] Before)> _changed = [];

        public static DesktopAccess Give(SecurityIdentifier user)
        {
            var access = new DesktopAccess();
            // Every right of a window station (WINSTA_ALL_ACCESS) and of a desktop, each with READ_CONTROL.
            access.Add(GetProcessWindowStation(), 0x2037F, user);
            access.Add(GetThreadDesktop(GetCurrentThreadId()), 0x201FF, user);
            return access;
        }

        private void Add(nint handle, int rights, SecurityIdentifier user)
        {
            uint dacl = 4, needed = 0;
            GetUserObjectSecurity(handle, &dacl, null, 0, &needed);
            var before = new byte[needed];
            fixed (byte* at = before)
                if (needed == 0 || GetUserObjectSecurity(handle, &dacl, at, needed, &needed) == 0) throw new InvalidOperationException($"GetUserObjectSecurity, error {Marshal.GetLastPInvokeError()}");
            var descriptor = new RawSecurityDescriptor(before, 0);
            var list = descriptor.DiscretionaryAcl ?? throw new InvalidOperationException("The desktop has no list of who may use it.");
            list.InsertAce(list.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, rights, user, false, null));
            var after = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(after, 0);
            Write(handle, after);
            _changed.Add((handle, before));
        }

        private static void Write(nint handle, byte[] descriptor)
        {
            uint dacl = 4;
            fixed (byte* at = descriptor)
                if (SetUserObjectSecurity(handle, &dacl, at) == 0) throw new InvalidOperationException($"SetUserObjectSecurity, error {Marshal.GetLastPInvokeError()}");
        }

        public void Dispose()
        {
            foreach (var (handle, before) in _changed) Write(handle, before);
            _changed.Clear();
        }
    }

    [LibraryImport("advapi32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int LogonUserW(string name, string domain, string password, int type, int provider, out SafeAccessTokenHandle token);
    [LibraryImport("user32")] private static partial int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("kernel32")] private static partial int WaitForSingleObject(nint handle, uint milliseconds);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32", SetLastError = true)] private static partial nint GetProcessWindowStation();
    [LibraryImport("user32", SetLastError = true)] private static partial nint GetThreadDesktop(uint thread);
    [LibraryImport("user32", SetLastError = true)] private static partial int GetUserObjectSecurity(nint handle, uint* information, void* descriptor, uint size, uint* needed);
    [LibraryImport("user32", SetLastError = true)] private static partial int SetUserObjectSecurity(nint handle, uint* information, void* descriptor);
}
