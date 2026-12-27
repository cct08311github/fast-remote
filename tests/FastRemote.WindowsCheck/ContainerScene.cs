using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;
using Microsoft.Win32;

namespace FastRemote.WindowsCheck;

/// <summary>
/// The containers of the connections, proved from outside with two starts of the program on one folder. The first holds
/// three connections up against a server of the program's own self-test on this computer, closes them, makes one more and
/// is ended hard. The second, started without the loopback argument, has to clean away what was left, and to refuse an
/// address of this computer.
/// </summary>
internal static class ContainerScene
{
    public const string EachOwn = "each connection is in a container of its own";
    public const string NothingStays = "nothing of a container stays";
    public const string LeftCleaned = "containers left behind are cleaned away";
    public const string Refused = "an address of this computer is refused";
    public const string Changed = "a changed record stops the connection";

    private const string Server = "127.0.0.2";
    private const string Servers = @"Software\Microsoft\Terminal Server Client\Servers";
    private const int AtOnce = 3;

    /// <summary>A connection that is up, with all that Windows keeps of its container.</summary>
    private sealed record Up(int Process, string Name, string Sid);

    /// <returns>What is wrong, or nothing. Each proof that holds goes to <paramref name="passed"/>.</returns>
    public static List<string> Run(string program, string results, Action<string> fact, Action<string> passed)
    {
        var folder = Directory.CreateDirectory($"{results}/containers-scene").FullName;
        List<string> wrong = [];
        Registry.CurrentUser.DeleteSubKeyTree($@"{Servers}\{Server}", throwOnMissingSubKey: false);
        using var containment = new Containment(fact);
        try
        {
            Up? left = null;
            using (var loopback = Loopback.Allow())
            using (var app = new App(program, containment, "--selftest-silent", folder, "--containers", Loopback.Argument))
            {
                var all = Open(app, containment, AtOnce);
                wrong.AddRange(containment.Problems);
                if (all.Length == AtOnce && containment.MostAtOnce >= AtOnce && all.Select(u => u.Sid).Distinct().Count() == AtOnce && containment.Problems.Length == 0)
                    passed(EachOwn);
                else wrong.Add($"{EachOwn}: {all.Length} of {AtOnce} connections were up and looked at");

                var before = wrong.Count;
                // While they are up with an accepted certificate, so that not finding it afterwards means something.
                foreach (var up in all)
                {
                    var entry = EntriesOf(up.Sid);
                    var isProfile = Loopback.IsProfile(up.Name, up.Sid);
                    var isRecord = File.Exists(Record(folder, up.Name));
                    fact($"connection {up.Process} while up: record {(isRecord ? "there" : "MISSING")}, profile {(isProfile ? "there" : "MISSING")}, entries {(entry.Length == 0 ? "NONE" : string.Join("; ", entry.Select(e => e.Text)))}");
                    if (!isRecord || !isProfile) wrong.Add($"{NothingStays}: the record or the profile of {up.Name} was not there while connected, so its absence would say nothing");
                    if (entry is not [{ Key: Server, IsAsWritten: true }]) wrong.Add($"{NothingStays}: the entry of {up.Name} is not one entry on the key of the server, ReadKey, allowed, not inherited, without inheritance");
                }
                app.Send("close");
                app.Expect("closed", 15);
                var still = Gone(folder, all, 10_000);
                if (still.Length > 0) wrong.Add($"{NothingStays}: 10 s after the tabs were closed there is still {still}");
                else if (wrong.Count == before && all.Length > 0)
                {
                    fact($"10 s after closing at most, no record, profile or entry of {all.Length} containers is left");
                    passed(NothingStays);
                }

                if (Open(app, containment, 1) is [var one])
                {
                    left = one;
                    app.Kill();
                    Require(Wait(10_000, () => !IsRunning(one.Process)), "The connection process did not end with its main program.");
                    var isRecord = File.Exists(Record(folder, one.Name));
                    var (entries, isProfile) = (EntriesOf(one.Sid).Length, Loopback.IsProfile(one.Name, one.Sid));
                    fact($"after the main program was ended hard: record {(isRecord ? "there" : "MISSING")}, profile {(isProfile ? "there" : "MISSING")}, {entries} entries");
                    if (!isRecord || !isProfile || entries == 0)
                    {
                        wrong.Add($"{LeftCleaned}: nothing was left behind to clean away");
                        left = null;
                    }
                }
                else wrong.Add($"{LeftCleaned}: no connection to leave behind");
            }

            // Without the loopback argument, as the person has it.
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var again = new App(program, containment, "--selftest-silent", folder);
            if (left is not null)
            {
                var still = Gone(folder, [left], 15_000);
                if (still.Length > 0) wrong.Add($"{LeftCleaned}: 15 s after the next start there is still {still}");
                else
                {
                    fact($"at most 15 s after the next start the record, profile and entry of {left.Name} are gone");
                    passed(LeftCleaned);
                }
            }

            again.Send($"127.0.0.1|{((IPEndPoint)listener.LocalEndpoint).Port}|TEST|made-up|Made-up-{Guid.NewGuid():N}");
            again.Send("");
            var connection = again.Expect("connection 0 ", 30);
            var card = again.Expect("card 0 ", 30);
            var listed = again.Expect("listed 0 ", 30);
            again.Expect("done", 30);
            var came = listener.Pending();
            fact($"an address of this computer without the argument: {connection}, {card}, {listed}, {(came ? "a connection CAME" : "no connection")} at the listener");
            if (connection == "connection 0 0" && card.StartsWith("card 0 連不到這台電腦上的位址", StringComparison.Ordinal) && listed == "listed 0 yes" && !came && !again.Lines.Any(l => ContainerVerdict.Made(l) is not null))
                passed(Refused);
            else wrong.Add($"{Refused}: not refused as it has to be");
            again.Send("");
            // Also those of the connection that was made last.
            wrong.AddRange(containment.Problems.Except(wrong));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree($@"{Servers}\{Server}", throwOnMissingSubKey: false); }
        return wrong;
    }

    /// <summary>
    /// A connection process, started directly as Program.cs does it, that is told a certificate that is not the one
    /// written down, or that finds nothing written down, does not connect.
    /// </summary>
    public static void ChangedRecord(string program, Action<string> fact)
    {
        // Another address of this computer than the other checks use, so that nothing else wrote a key for it.
        const string host = "127.0.0.3";
        const string key = $@"{Servers}\{host}";
        var recorded = RandomNumberGenerator.GetBytes(32);
        var other = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var listener = new TcpListener(IPAddress.Parse(host), 0);
        listener.Start();
        SessionCommand Connect(string certificate) => new("connect")
        {
            Settings = new ConnectionSettings
            {
                Host = host, Port = ((IPEndPoint)listener.LocalEndpoint).Port, User = "made-up", Domain = "TEST", AccountId = "test account",
                ProtectedPassword = Secrets.Protect("Made-up-" + Guid.NewGuid().ToString("N"), "test account"), Certificate = certificate,
            },
        };
        void Write()
        {
            using var written = Registry.CurrentUser.CreateSubKey(key);
            written.SetValue("CertHash", recorded, RegistryValueKind.Binary);
        }
        using var session = new Session(program, "changed record");
        session.Ready();
        try
        {
            foreach (var (what, isWritten, sent) in new[] { ("another certificate than the one written down", true, other), ("nothing written down", false, Convert.ToHexString(recorded)) })
            {
                if (isWritten) Write();
                else Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
                session.Send(Connect(sent));
                var report = session.Wait(10, "certificate differs", "asked", "connecting", "disconnected", "problem", "fatal");
                Require(report.Kind == "certificate differs", $"With {what} the report was \"{report.Kind}\".");
                Thread.Sleep(1000);
                Require(!listener.Pending(), $"With {what} a connection came to the server.");
                session.Send("ping");
                session.Wait(5, "pong");
                fact($"with {what}: \"certificate differs\", no connection at the server, and the process still answers");
            }
            // To compare: with the right one it does come, so not coming above means something.
            Write();
            session.Send(Connect(Convert.ToHexString(recorded)));
            using var accepted = listener.AcceptTcpClientAsync() is var accept && accept.Wait(20_000) ? accept.Result
                : throw new InvalidOperationException("With the certificate that is written down no connection came either, so the refusals say nothing.");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false); }
    }

    /// <summary>Has the program open this many connections, each up with its certificate accepted, and says which were looked at.</summary>
    private static Up[] Open(App app, Containment containment, int count)
    {
        app.Send($"open {count}");
        List<Up> all = [];
        for (var i = 0; i < count; i++)
        {
            var line = app.Expect("up ", 45);
            var process = int.Parse(line.Split(' ')[1]);
            if (containment.Of(process) is { } seen) all.Add(new Up(process, seen.Name, seen.Sid));
        }
        return [.. all];
    }

    private static string Record(string folder, string name) => Path.Combine(folder, "containers", name);

    /// <summary>What is still there of these containers after at most this long, or nothing.</summary>
    private static string Gone(string folder, Up[] all, int milliseconds)
    {
        var still = "";
        Wait(milliseconds, () => (still = string.Join(", ", all.SelectMany(up => new[]
        {
            File.Exists(Record(folder, up.Name)) ? $"the record of {up.Name}" : null,
            Loopback.IsProfile(up.Name, up.Sid) ? $"the profile of {up.Name}" : null,
            EntriesOf(up.Sid).Length > 0 ? $"an entry of {up.Name}" : null,
        }).OfType<string>())).Length == 0);
        return still;
    }

    /// <summary>The access entries of this SID on the direct subkeys of the servers of the control.</summary>
    private static (string Key, bool IsAsWritten, string Text)[] EntriesOf(string sid)
    {
        using var servers = Registry.CurrentUser.OpenSubKey(Servers);
        if (servers is null) return [];
        var who = new SecurityIdentifier(sid);
        List<(string, bool, string)> found = [];
        foreach (var name in servers.GetSubKeyNames())
        {
            using var key = servers.OpenSubKey(name, RegistryKeyPermissionCheck.ReadSubTree, RegistryRights.ReadPermissions);
            if (key is null) continue;
            foreach (RegistryAccessRule rule in key.GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (who.Equals(rule.IdentityReference))
                    found.Add((name, rule is
                    {
                        AccessControlType: AccessControlType.Allow, RegistryRights: RegistryRights.ReadKey, IsInherited: false,
                        InheritanceFlags: InheritanceFlags.None, PropagationFlags: PropagationFlags.None,
                    }, $"{name}: {rule.AccessControlType} {rule.RegistryRights}, inherited {rule.IsInherited}, inheritance {rule.InheritanceFlags}"));
        }
        return [.. found];
    }

    private static bool IsRunning(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (Exception problem) when (problem is ArgumentException or InvalidOperationException) { return false; }
    }

    private static bool Wait(int milliseconds, Func<bool> done)
    {
        for (var clock = Stopwatch.StartNew(); !done(); Thread.Sleep(100))
            if (clock.ElapsedMilliseconds > milliseconds) return false;
        return true;
    }

    private static void Require(bool good, string otherwise)
    {
        if (!good) throw new InvalidOperationException(otherwise);
    }

    /// <summary>One start of the program, ended at the latest when this goes.</summary>
    private sealed class App : IDisposable
    {
        private readonly Process _process;
        private readonly BlockingCollection<string> _new = [];

        /// <summary>Everything that it has written.</summary>
        public ConcurrentQueue<string> Lines { get; } = new();

        public App(string program, Containment containment, params string[] arguments)
        {
            _process = Process.Start(new ProcessStartInfo(program, arguments)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
            })!;
            new Thread(() =>
            {
                while (_process.StandardOutput.ReadLine() is { } line)
                {
                    Console.WriteLine($"    {line}");
                    // At once: the process that the line names may not stay long.
                    containment.Line(line);
                    Lines.Enqueue(line);
                    _new.Add(line);
                }
                _new.CompleteAdding();
            }) { IsBackground = true }.Start();
        }

        public void Send(string line) => _process.StandardInput.WriteLine(line);

        /// <summary>The next line that starts so. Others before it are passed over.</summary>
        public string Expect(string start, int seconds)
        {
            for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < seconds;)
            {
                if (!_new.TryTake(out var line, 100))
                {
                    if (_new.IsCompleted) break;
                    continue;
                }
                if (line.StartsWith("failed ", StringComparison.Ordinal)) throw new InvalidOperationException($"The program says: {line}");
                if (line.StartsWith(start, StringComparison.Ordinal)) return line;
            }
            throw new InvalidOperationException($"The program did not write \"{start}\" within {seconds} s.");
        }

        /// <summary>Only the main program, as when it is ended in the task manager.</summary>
        public void Kill()
        {
            _process.Kill();
            _process.WaitForExit();
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.StandardInput.Close();
                    if (!_process.WaitForExit(10_000)) _process.Kill(true);
                }
            }
            catch (Exception problem) when (problem is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { }
            _process.Dispose();
        }
    }
}
