using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using FastRemote.Core;
using FastRemote.Rdp;
using FastRemote.WindowsCheck;
using Microsoft.Win32;

namespace CertificateTry;

/// <summary>One made-up server under its name: its real certificate, its key, the two kinds of relay in front of it.</summary>
internal sealed record Target(string Name, string Host, IPEndPoint Server, bool Negotiates, IPAddress Front, RSA Key, X509Certificate2 Real,
    string User, string Password, string Domain, string? Log, Gate Gate, Relay Relay);

/// <summary>How one connection of the program ended.</summary>
/// <param name="Broken">Why nothing can be said, or null.</param>
internal sealed record Outcome(bool Warned, bool SignedIn, string End, string? Broken, string Server);

internal static class Cases
{
    private const string Servers = @"Software\Microsoft\Terminal Server Client\Servers";
    private const string NoEvents = "no 4624, 4625 or 4776";
    // What the log of the server of F gained during a case in which nothing of the sign-in came to it.
    private const string Quiet = "passed CredSSP: no line of it, refused: 0";
    private const string AfterCredSsp = "CONNECTION_STATE_MCS_CREATE_REQUEST", Refused = "client authentication failure";
    private const string Ca = "CN=FastRemote experiment CA";
    private static readonly List<string> Rows = [];
    // The certificates whose keys the relays sign with: kept for as long as the run lasts.
    private static readonly List<IDisposable> Held = [];
    private static string _program = "", _results = "";
    private static bool _bad;

    public static int Run(string program, string levelOne, string results)
    {
        Console.OutputEncoding = Encoding.UTF8;
        (_program, _results) = (program, results);
        var targets = new List<Target>();
        // W: Remote Desktop of this computer, seen in its security log. F: a server with accounts of its own (FreeRDP in
        // WSL), because a process of low integrity cannot sign in to the computer that it runs on.
        Add("W", () =>
        {
            var owner = X509CertificateLoader.LoadPkcs12FromFile(Setting("CERT_W_KEY"), Setting("CERT_W_KEY_PASSWORD"), X509KeyStorageFlags.Exportable);
            Held.Add(owner);
            return Make("W", "loopback.test", IPEndPoint.Parse("127.0.0.2:3389"), false, IPAddress.Parse("127.0.0.2"), owner.GetRSAPrivateKey()!,
                Setting("CERT_W_USER"), Setting("CERT_W_PASSWORD"), Environment.MachineName, null, 4390);
        });
        Add("F", () =>
        {
            var key = RSA.Create();
            key.ImportFromPem(File.ReadAllText(Setting("CERT_F_KEY")));
            return Make("F", "target.test", IPEndPoint.Parse(Setting("CERT_F_SERVER")), true, IPAddress.Loopback, key,
                Setting("CERT_F_USER"), Setting("CERT_F_PASSWORD"), "TARGET", Setting("CERT_F_LOG"), 4391);
        });

        // The most important first, so that a run that is cut off has those.
        foreach (var target in targets) Section($"1+2 {target.Name}", () => PassThrough(target));
        foreach (var target in targets) Section($"3 {target.Name}", () => LevelOne(target, levelOne));
        foreach (var target in targets) Section($"4 {target.Name}", () => Issued(target));
        Section("7", () => Container.Measure((name, result) =>
        {
            _bad |= result.Contains("NOT MEASURED", StringComparison.Ordinal);
            Row("-", "7", "AppContainer", name, result);
        }));
        if (targets.LastOrDefault() is { } last)
        {
            Section($"5 {last.Name}", () => TwoPorts(last));
            Section("6", () => NoCredSsp(last));
        }

        Console.WriteLine(Table());
        Save();
        foreach (var held in Held) held.Dispose();
        return _bad ? 1 : 0;

        void Add(string name, Func<Target> make)
        {
            try { targets.Add(make()); }
            catch (Exception problem) when (problem is not OutOfMemoryException)
            {
                _bad = true;
                Row(name, "-", "-", "all", $"NOT MEASURED: the server is not there: {problem.GetType().Name}");
                Console.WriteLine($"{name}: {problem}");
            }
        }
    }

    private static Target Make(string name, string host, IPEndPoint server, bool negotiates, IPAddress front, RSA key,
        string user, string password, string domain, string? log, int port)
    {
        var real = Probe(server, negotiates, host);
        var spki = key.ExportSubjectPublicKeyInfo();
        if (!spki.AsSpan().SequenceEqual(real.PublicKey.ExportSubjectPublicKeyInfo())) throw new InvalidOperationException("The key is not the key of the server.");
        var gate = new Gate(new IPEndPoint(front, port + 3), server, negotiates) { Record = SHA256.HashData(spki) };
        var relay = new Relay(new IPEndPoint(front, port), server, negotiates, spki) { Certificate = Certificates.Make(key, host) };
        return new Target(name, host, server, negotiates, front, key, real, user, password, domain, log, gate, relay);
    }

    /// <summary>The certificate that the server itself shows. Accepted only to be read; nothing is sent.</summary>
    private static X509Certificate2 Probe(IPEndPoint server, bool negotiates, string name)
    {
        using var client = new TcpClient();
        client.Connect(server);
        var stream = client.GetStream();
        stream.ReadTimeout = stream.WriteTimeout = 10000;
        if (negotiates)
        {
            stream.Write([3, 0, 0, 19, 14, 0xE0, 0, 0, 0, 0, 0, 1, 0, 8, 0, 2, 0, 0, 0]);
            stream.ReadExactly(new byte[19]);
        }
        using var tls = new SslStream(stream, false, (_, _, _, _) => true);
        tls.AuthenticateAsClient(name);
        return X509CertificateLoader.LoadCertificate(tls.RemoteCertificate!.GetRawCertData());
    }

    private static void Section(string name, Action run)
    {
        Console.WriteLine($"\n######## {name}");
        try { run(); }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            _bad = true;
            Row(name, "-", "-", "the rest of it", $"NOT MEASURED: {problem.GetType().Name}: {problem.Message}");
            Console.WriteLine(problem);
        }
    }

    // Items 1 and 2: the pass-through relay, with what TLS is spoken and the record check.
    private static void PassThrough(Target target)
    {
        var good = SHA256.HashData(target.Real.PublicKey.ExportSubjectPublicKeyInfo());
        // A second time, to see whether the session of the first is taken up again.
        // Last with the loopback address as the server's name, which a relay needs where hosts does not name it.
        var address = target.Front.ToString();
        (string Name, bool Matches, string Host)[] cases = [("recorded key", true, target.Host), ("recorded key, again", true, target.Host),
            ("another key recorded", false, target.Host), ($"recorded key, Server = {address}", true, address)];
        foreach (var level in target.Log is null ? [ConnectionLevel.Medium] : new[] { ConnectionLevel.Medium, ConnectionLevel.Low })
        {
            foreach (var (name, matches, host) in cases)
            {
                Forget(host);
                // The record of the control, so that it does not ask. The record of the relay is the public key.
                Remember(host, target.Real);
                target.Gate.Record = matches ? good : SHA256.HashData(good);
                var before = target.Gate.Connections.Length;
                var outcome = Connect(target, $"2-{target.Name}-{level}-{Rows.Count}", level, _program, target.Gate.Port, host: host);
                var seen = target.Gate.Connections.Skip(before).ToArray();
                Forget(host);
                var parts = new List<string>();
                foreach (var one in seen)
                {
                    var records = one.FromProgram;
                    parts.Add($"program offers {one.Offer}; server: {(one.Server.Version == 0 ? "no ServerHello" : $"TLS 0x{one.Server.Version:X4}, session id of {one.Server.SessionIdLength} bytes")}, "
                        + $"messages {(one.Server.Messages.Count == 0 ? "none" : string.Join(" ", one.Server.Messages))}; {(one.IsPassed ? "passed" : $"CUT ({one.Cut})")}; "
                        + $"{one.ToProgram} bytes to the program, {records.Count(r => r.Type == 23)} data records from it (types {string.Join(" ", records.Select(r => r.Type).Distinct())})");
                }
                var passedCredSsp = outcome.SignedIn || outcome.Server.StartsWith("passed CredSSP: yes", StringComparison.Ordinal)
                    || outcome.Server.Contains("4624", StringComparison.Ordinal);
                var through = seen.Any(c => c.IsPassed || c.ToProgram != 0 || c.FromProgram.Any(r => r.Type == 23));
                var quiet = outcome.Server == (target.Log is null ? NoEvents : Quiet);
                var verdict = seen.Length == 0 ? "NOT MEASURED: nothing reached the relay"
                    : matches ? outcome.Broken is { } why ? $"NOT MEASURED: {why}"
                        : outcome.Warned ? "a warning, answered No"
                        : passedCredSsp ? "signed in through the relay" : "did NOT sign in"
                    : through ? "SOMETHING GOT THROUGH"
                    // A cut for another reason says nothing about the record.
                    : seen.Any(c => c.Cut != Gate.NotRecorded) ? $"NOT MEASURED: {string.Join(", ", seen.Select(c => c.Cut ?? "not cut").Distinct())}"
                    : outcome.Server.StartsWith("NOT READ", StringComparison.Ordinal) ? $"NOT MEASURED: {outcome.Server}"
                    : !quiet ? $"cut at the certificate, but not silent: {outcome.Server}"
                    : "cut at the certificate: nothing reached the program";
                _bad |= verdict != (matches ? "signed in through the relay" : "cut at the certificate: nothing reached the program");
                Row(target.Name, "1+2", $"{level}", name, $"{verdict}; {Ending(outcome)}; {string.Join(" / ", parts)}");
            }
        }
    }

    // Item 3: AuthenticationLevel 1, which ends a connection that cannot be verified instead of asking.
    private static void LevelOne(Target target, string program)
    {
        using var otherKey = RSA.Create(2048);
        var same = Certificates.Make(target.Key, target.Host);
        foreach (var (name, record) in new (string, X509Certificate2?)[]
        {
            ("self-signed, its CertHash recorded", same), ("self-signed, another CertHash recorded", Certificates.Make(otherKey, target.Host)), ("self-signed, nothing recorded", null),
        })
            Terminated(target, "3", $"AuthenticationLevel 1: {name}", program, record, same);
    }

    // Item 4: the record is A, the server shows B of the same name, issued by an authority that this computer trusts.
    private static void Issued(Target target)
    {
        using var caKey = RSA.Create(2048);
        var request = new CertificateRequest(Ca, caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        var leaf = new CertificateRequest($"CN={target.Host}", target.Key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(target.Host);
        leaf.CertificateExtensions.Add(names.Build());
        leaf.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var signed = leaf.Create(ca, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(12));
        using var whole = signed.CopyWithPrivateKey(target.Key);
        // Loaded again, as SChannel does not sign with a key that is only in memory.
        var shown = X509CertificateLoader.LoadPkcs12(whole.Export(X509ContentType.Pfx), null);
        Held.Add(shown);
        using var trusted = X509CertificateLoader.LoadCertificate(ca.RawData);
        using var otherKey = RSA.Create(2048);
        using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        store.Add(trusted);
        try
        {
            Terminated(target, "4", "B of a trusted authority, nothing recorded", _program, null, shown);
            Terminated(target, "4", "B of a trusted authority, A recorded", _program, Certificates.Make(otherKey, target.Host), shown);
        }
        finally { store.Remove(trusted); }
    }

    /// <summary>One case through the relay that ends TLS, which sees what CredSSP sends. A warning is answered "No".</summary>
    private static void Terminated(Target target, string item, string name, string program, X509Certificate2? record, X509Certificate2 shown)
    {
        Forget(target.Host);
        if (record is not null) Remember(target.Host, record);
        target.Relay.Certificate = shown;
        var before = target.Relay.Connections.Length;
        var outcome = Connect(target, $"{item}-{target.Name}-{Rows.Count}", ConnectionLevel.Medium, program, target.Relay.Port);
        var connections = target.Relay.Connections.Skip(before).ToArray();
        Forget(target.Host);
        var own = connections.SelectMany(c => c.Messages).Where(m => m.FromClient && m.Kinds != TsRequest.NotOne).OrderBy(m => m.At).Select(m => m.Kinds).ToArray();
        var reached = connections.Any(c => c.TlsDone is not null || c.How?.Contains(Relay.WithProgram, StringComparison.Ordinal) == true);
        var broken = outcome.Broken ?? (reached ? null : "the relay did not come as far as TLS with the program");
        var sent = own.Any(k => k.Contains(TsRequest.Credentials, StringComparison.Ordinal)) ? "PASSWORD SENT (authInfo)"
            : own.Any(k => k.Contains(TsRequest.Proof, StringComparison.Ordinal)) ? "NTLM AUTHENTICATE sent, no password"
            : own.Length > 0 ? "negotiation only" : "no TSRequest";
        _bad |= broken is not null;
        Row(target.Name, item, "Medium", name, $"{(broken is null ? "" : $"NOT MEASURED: {broken}; seen: ")}{(outcome.Warned ? "WARNING asked" : "no warning")}, {sent}; {Ending(outcome)}"
            + $"; TSRequests: {(own.Length == 0 ? "none" : string.Join(", ", own))}");
    }

    // Item 5: one name, two ports, two certificates, and the person says "Yes, and do not ask again" to both.
    private static void TwoPorts(Target target)
    {
        var a = Certificates.Make(target.Key, target.Host);
        var b = Certificates.Make(target.Key, target.Host);
        var second = new Relay(new IPEndPoint(target.Front, 4392), target.Server, target.Negotiates, target.Key.ExportSubjectPublicKeyInfo()) { Certificate = b };
        target.Relay.Certificate = a;
        Forget(target.Host);
        try
        {
            foreach (var (name, port) in new[] { ("port A, first time", target.Relay.Port), ("port B, first time", second.Port), ("port A again", target.Relay.Port), ("port B again", second.Port) })
            {
                var outcome = Connect(target, $"5-{Rows.Count}", ConnectionLevel.Medium, _program, port, "Yes", true);
                using var all = Registry.CurrentUser.OpenSubKey(Servers);
                var records = (all?.GetSubKeyNames() ?? []).Where(n => n.StartsWith(target.Host, StringComparison.OrdinalIgnoreCase)).Select(n =>
                {
                    using var key = all!.OpenSubKey(n);
                    var hash = key?.GetValue("CertHash") as byte[];
                    return $"{n} = {(hash is null ? "no CertHash" : hash.AsSpan().SequenceEqual(SHA256.HashData(a.RawData)) ? "A" : hash.AsSpan().SequenceEqual(SHA256.HashData(b.RawData)) ? "B" : "another")}";
                }).ToArray();
                _bad |= outcome.Broken is not null;
                Row(target.Name, "5", "Medium", name, $"{(outcome.Broken is { } why ? $"NOT MEASURED: {why}; " : "")}{(outcome.Warned ? "warning" : "no warning")}; records: {(records.Length == 0 ? "none" : string.Join(", ", records))}; {Ending(outcome)}");
            }
        }
        finally { Forget(target.Host); }
    }

    // Item 6: a server that will not do CredSSP.
    private static void NoCredSsp(Target target)
    {
        var shown = Certificates.Make(target.Key, target.Host);
        var fake = new Fake(new IPEndPoint(IPAddress.Loopback, 4395)) { Certificate = shown };
        foreach (var (name, answer) in new (string, byte[]?)[]
        {
            ("answers ClientHello with X.224: RDP security", Fake.Confirm(2, 0)),
            ("answers ClientHello with X.224: TLS only", Fake.Confirm(2, 1)),
            ("answers ClientHello with X.224: failure, SSL_NOT_ALLOWED_BY_SERVER", Fake.Confirm(3, 2)),
            ("answers ClientHello with a TLS alert", [21, 3, 3, 0, 2, 2, 40]),
            ("finishes TLS, certificate recorded", null),
        })
        {
            Forget(target.Host);
            Remember(target.Host, shown);
            fake.Answer = answer;
            var before = fake.Seen.Length;
            var outcome = Connect(target, $"6-{Rows.Count}", ConnectionLevel.Medium, _program, fake.Port);
            Forget(target.Host);
            var seen = fake.Seen.Skip(before).ToArray();
            _bad |= seen.Length == 0;
            Row("fake", "6", "Medium", name, $"{(seen.Length == 0 ? "NOT MEASURED: nothing reached it" : string.Join("; ", seen))}; {(outcome.Warned ? "warning" : "no warning")}; {Ending(outcome)}");
        }
    }

    private static string Ending(Outcome outcome) => $"end: {outcome.End}; {outcome.Server}";

    private static Outcome Connect(Target target, string label, ConnectionLevel level, string program, int port, string answer = "No", bool remember = false, string? host = null)
    {
        Console.WriteLine($"\n==== {label}");
        var started = DateTime.UtcNow;
        var logLength = target.Log is null ? 0 : Shared(target.Log).Length;
        var events = new List<(string Kind, long At, string Text)>();
        bool warned = false, signedIn = false;
        string? end = null, broken = null;
        try
        {
            using var session = new Session(program, label, width: 900, height: 650, signsIn: level == ConnectionLevel.Medium);
            session.Ready();
            session.Send("show");
            session.Send(new SessionCommand("connect")
            {
                Settings = new ConnectionSettings
                {
                    Host = host ?? target.Host, Port = port, User = target.User, Domain = target.Domain,
                    AccountId = "certificate experiment", ProtectedPassword = Secrets.Protect(target.Password, "certificate experiment"),
                },
            });
            for (var clock = Stopwatch.StartNew(); end is null && clock.Elapsed.TotalSeconds < 45;)
            {
                var kind = Watch(session, events, 0.5, "signed in", "disconnected", "problem", "fatal");
                if (kind is not null) { end = kind; break; }
                // "dialog shown" also comes with nothing to see: only a question with its buttons is a warning.
                if (!warned && events.Any(e => e.Kind == "dialog shown") && Question(session, "Yes", "No").Button != 0)
                {
                    warned = true;
                    Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"{label}-warning.png"));
                    if (remember) Press(session, text => text.Contains("ask me again", StringComparison.OrdinalIgnoreCase), "do not ask again");
                    Press(session, text => text == answer, answer);
                }
            }
            signedIn = end == "signed in";
            if (end is null) broken = "no end within 45 s";
            Watch(session, events, 2);
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            broken = $"{problem.GetType().Name}: {problem.Message}";
            Console.WriteLine(problem);
            try { Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"{label}-failed.png")); }
            catch (Exception) { }
        }
        Thread.Sleep(1000);
        var last = events.LastOrDefault(e => e.Kind is "disconnected" or "problem" or "fatal");
        var said = end is null ? "none" : end == "signed in" ? end : $"{last.Kind} {last.Text}".Trim();
        var server = target.Log is null ? SecurityLog(started, target.User) : ServerLog(target.Log, logLength);
        return new Outcome(warned, signedIn, said, broken, server);
    }

    private static void Press(Session session, Func<string, bool> which, string name)
    {
        foreach (var window in MainWindow.ShownOfProcess(session.Process.Id))
        {
            var button = MainWindow.Buttons(window).FirstOrDefault(b => which(MainWindow.ReadText(b).Replace("&", "")));
            if (button == 0) continue;
            var (x, y) = MainWindow.Middle(button);
            if (!MainWindow.IsAt(button, x, y)) { MainWindow.Raise(window); Thread.Sleep(500); }
            if (!MainWindow.IsAt(button, x, y)) throw new InvalidOperationException($"the button \"{name}\" is covered");
            MainWindow.Click(x, y);
            Thread.Sleep(300);
            return;
        }
        throw new InvalidOperationException($"no button \"{name}\" in a window of the connection process");
    }

    private static void Remember(string host, X509Certificate2 certificate)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"{Servers}\{host}");
        key.SetValue("CertHash", SHA256.HashData(certificate.RawData), RegistryValueKind.Binary);
    }

    private static void Forget(string host)
    {
        using var all = Registry.CurrentUser.OpenSubKey(Servers, writable: true);
        foreach (var name in all?.GetSubKeyNames() ?? [])
            if (name.StartsWith(host, StringComparison.OrdinalIgnoreCase)) all!.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
    }

    private static void Row(string server, string item, string level, string name, string result)
    {
        Console.WriteLine($"  RESULT {item} {server} {level} {name}: {result}");
        Rows.Add($"| {item} | {server} | {level} | {name} | {result.Replace('|', '/').ReplaceLineEndings(" ")} |");
        // After every case, so that a run that is cut off has what it came to.
        Save();
    }

    private static void Save() => File.WriteAllText(Path.Combine(_results, "summary.md"), Table());

    private static string Table() => "Not measured: a server that sends the recorded certificate without holding its key. The relay compares only what is shown; "
        + "that the server holds the key is checked by the control's own TLS.\n\n| item | server | integrity | case | result |\n|---|---|---|---|---|\n" + string.Join("\n", Rows) + "\n";

    private static string Setting(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");

    /// <summary>Takes the reports for this long, or until one of the kinds that end it, which is then returned.</summary>
    private static string? Watch(Session session, List<(string, long, string)> events, double seconds, params string[] ends)
    {
        var clock = Stopwatch.StartNew();
        string[] kinds = ["connecting", "connected", "signed in", "disconnected", "problem", "fatal", "dialog shown", "dialog closed"];
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            if (session.TryWait(Math.Max(0.01, Math.Min(0.2, seconds - clock.Elapsed.TotalSeconds)), kinds) is not { } report)
            {
                // At the end of the pipe there is nothing to wait for, only the time.
                Thread.Sleep(20);
                continue;
            }
            events.Add((report.Kind, Stopwatch.GetTimestamp(), $"{report.Code}/{report.Extended} {report.Text}"));
            if (ends.Contains(report.Kind)) return report.Kind;
        }
        return null;
    }

    /// <summary>A shown button with one of these words, and the window of the connection process that it is in.</summary>
    private static (nint Window, nint Button) Question(Session session, params string[] words)
    {
        foreach (var window in MainWindow.ShownOfProcess(session.Process.Id))
            if (MainWindow.Buttons(window).FirstOrDefault(b => words.Contains(MainWindow.ReadText(b).Replace("&", ""))) is var button and not 0)
                return (window, button);
        return default;
    }

    /// <summary>The sign-in events of the made-up user, and of nobody else: number, kind of sign-in and package.</summary>
    private static string SecurityLog(DateTime since, string user)
    {
        try
        {
            var start = new ProcessStartInfo("wevtutil.exe") { RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
            foreach (var argument in (string[])["qe", "Security", "/q:*[System[(EventID=4624 or EventID=4625 or EventID=4776) and TimeCreated[timediff(@SystemTime) <= 600000]]]", "/f:xml"])
                start.ArgumentList.Add(argument);
            using var tool = Process.Start(start)!;
            var text = tool.StandardOutput.ReadToEnd();
            tool.WaitForExit();
            if (tool.ExitCode != 0) return $"NOT READ: wevtutil ended with {tool.ExitCode}";
            XNamespace e = "http://schemas.microsoft.com/win/2004/08/events/event";
            var found = XElement.Parse($"<all>{text}</all>").Elements(e + "Event").Select(one =>
            {
                var system = one.Element(e + "System")!;
                var data = one.Element(e + "EventData")?.Elements(e + "Data").ToDictionary(d => (string?)d.Attribute("Name") ?? "", d => d.Value) ?? [];
                string Get(string name) => data.GetValueOrDefault(name, "");
                return (At: DateTime.Parse((string)system.Element(e + "TimeCreated")!.Attribute("SystemTime")!).ToUniversalTime(),
                    Id: (string)system.Element(e + "EventID")!, User: Get("TargetUserName"),
                    More: string.Join(" ", new[] { Get("LogonType") is { Length: > 0 } t ? $"type {t}" : "", Get("Status") is { Length: > 0 } s && s != "0x0" ? $"status {s}" : "" }.Where(p => p.Length > 0)));
            }).Where(one => one.At >= since && one.User.Equals(user, StringComparison.OrdinalIgnoreCase)).OrderBy(one => one.At).ToArray();
            return found.Length == 0 ? NoEvents : string.Join(", ", found.Select(one => $"{one.Id} {one.More}".Trim()));
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { return $"NOT READ: {problem.GetType().Name}"; }
    }

    private static string Shared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    /// <summary>Only counts of two lines; the log itself can hold what must not be copied.</summary>
    private static string ServerLog(string path, int from)
    {
        try
        {
            var all = Shared(path);
            var added = all[Math.Min(from, all.Length)..].Split('\n');
            return $"passed CredSSP: {(added.Any(l => l.Contains(AfterCredSsp, StringComparison.Ordinal)) ? "yes" : "no line of it")}, refused: {added.Count(l => l.Contains(Refused, StringComparison.Ordinal))}";
        }
        catch (IOException problem) { return $"NOT READ: {problem.GetType().Name}"; }
    }
}
