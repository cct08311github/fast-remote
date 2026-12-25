using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using FastRemote.Core;
using FastRemote.Rdp;
using FastRemote.WindowsCheck;
using Microsoft.Win32;

namespace CertificateTry;

/// <summary>One made-up server, and the relay in front of it under the server's name.</summary>
internal sealed record Target(string Name, string Host, Relay Relay, RSA Key, string User, string Password, string Domain, string? Log);

/// <summary>What the controls of one server at one integrity showed.</summary>
internal sealed class Proven
{
    /// <summary>The variants of the certificate with which the server got the credentials.</summary>
    public HashSet<string> Variants { get; } = [];
    /// <summary>A record was seen to be read: with it, the certificate brought no warning.</summary>
    public bool IsRecordRead;
}

/// <param name="Record">The certificate whose SHA-256 is written as the remembered one, or none.</param>
/// <param name="Shown">What the relay presents.</param>
/// <param name="IsControl">
/// The record is what is shown: here the server has to get the credentials, else nothing of the others counts. Should the
/// warning come all the same, it is answered with "Yes", so that the control still shows that the server can complete.
/// </param>
internal sealed record Case(string Name, string Variant, X509Certificate2? Record, X509Certificate2 Shown, bool IsControl);

internal static class Cases
{
    private const string Servers = @"Software\Microsoft\Terminal Server Client\Servers";
    private const string NoEvents = "no 4624, 4625 or 4776";
    private const string AfterCredSsp = "CONNECTION_STATE_MCS_CREATE_REQUEST", Refused = "client authentication failure";
    private static readonly List<string> Rows = [];
    // The certificates whose keys the relays sign with: kept for as long as the run lasts.
    private static readonly List<IDisposable> Held = [];
    private static bool _bad;

    public static int Run(string program, string results)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var targets = new List<Target>();
        // W: Remote Desktop of this computer, seen in its security log. F: a server with accounts of its own (FreeRDP in
        // WSL), because a process of low integrity cannot sign in to the computer that it runs on.
        Add("W", () =>
        {
            var owner = X509CertificateLoader.LoadPkcs12FromFile(Setting("CERT_W_KEY"), Setting("CERT_W_KEY_PASSWORD"), X509KeyStorageFlags.Exportable);
            Held.Add(owner);
            var key = owner.GetRSAPrivateKey()!;
            var relay = new Relay(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 4390), new IPEndPoint(IPAddress.Parse("127.0.0.2"), 3389), false, key.ExportSubjectPublicKeyInfo())
            { Certificate = Certificates.Make(key, "loopback.test") };
            return new Target("W", "loopback.test", relay, key, Setting("CERT_W_USER"), Setting("CERT_W_PASSWORD"), Environment.MachineName, null);
        });
        Add("F", () =>
        {
            var key = RSA.Create();
            key.ImportFromPem(File.ReadAllText(Setting("CERT_F_KEY")));
            var relay = new Relay(new IPEndPoint(IPAddress.Loopback, 4391), IPEndPoint.Parse(Setting("CERT_F_SERVER")), true, key.ExportSubjectPublicKeyInfo())
            { Certificate = Certificates.Make(key, "target.test") };
            return new Target("F", "target.test", relay, key, Setting("CERT_F_USER"), Setting("CERT_F_PASSWORD"), "TARGET", Setting("CERT_F_LOG"));
        });

        foreach (var target in targets)
        {
            using var otherKey = RSA.Create(2048);
            var recorded = Certificates.Make(otherKey, target.Host);
            var same = Certificates.Make(target.Key, target.Host);
            var other = Certificates.Make(target.Key, "other.test");
            Case[] cases =
            [
                new("control, same name", "same", same, same, true),
                new("control, other name", "other", other, other, true),
                new("recorded A, shows B with the same name", "same", recorded, same, false),
                new("recorded A, shows B with another name", "other", recorded, other, false),
                new("never recorded, untrusted", "same", null, same, false),
            ];
            foreach (var level in (ConnectionLevel[])[ConnectionLevel.Medium, ConnectionLevel.Low])
            {
                if (target.Log is null && level == ConnectionLevel.Low)
                {
                    const string why = "expected, not measurable here: a process of low integrity cannot sign in to the computer that it runs on";
                    Console.WriteLine($"\n==== {target.Name}, {level}: {why}");
                    Rows.Add($"| {target.Name} | {level} | all | | | | | {why} |");
                    continue;
                }
                var proven = new Proven();
                foreach (var one in cases) Try(program, results, target, level, one, proven);
            }
        }

        Console.WriteLine(Table());
        File.WriteAllText(Path.Combine(results, "summary.md"), Table());
        foreach (var held in Held) held.Dispose();
        return _bad ? 1 : 0;

        void Add(string name, Func<Target> make)
        {
            try { targets.Add(make()); }
            catch (Exception problem) when (problem is not OutOfMemoryException)
            {
                _bad = true;
                Rows.Add($"| {name} | | all | | | | | NOT MEASURED: the server is not there: {problem.GetType().Name} |");
                Console.WriteLine($"{name}: {problem}");
            }
        }
    }

    private static string Table() => "| server | integrity | case | TLS | TSRequests of the program until the warning / until the answer / in all | warning | security log or server | result |\n|---|---|---|---|---|---|---|---|\n"
        + string.Join("\n", Rows) + "\n";

    private static string Setting(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");

    private static void Try(string program, string results, Target target, ConnectionLevel level, Case one, Proven proven)
    {
        var label = $"{target.Name}-{level}-{Rows.Count}";
        Console.WriteLine($"\n==== {target.Name}, {level}: {one.Name}");
        var started = DateTime.UtcNow;
        var logLength = target.Log is null ? 0 : Shared(target.Log).Length;
        var before = target.Relay.Connections.Length;
        long t0 = 0, warned = 0, refused = 0, shown = 0;
        var events = new List<(string Kind, long At, string Text)>();
        string? broken = null;
        try
        {
            Forget(target);
            if (one.Record is not null) Remember(target, one.Record);
            target.Relay.Certificate = one.Shown;
            using var session = new Session(program, label, width: 900, height: 650, signsIn: level == ConnectionLevel.Medium);
            session.Ready();
            session.Send("show");
            t0 = Stopwatch.GetTimestamp();
            session.Send(new SessionCommand("connect")
            {
                Settings = new ConnectionSettings
                {
                    Host = target.Host, Port = target.Relay.Port, User = target.User, Domain = target.Domain,
                    AccountId = "certificate experiment", ProtectedPassword = Secrets.Protect(target.Password, "certificate experiment"),
                },
            });
            // "dialog shown" also comes with nothing to see: only a question with its buttons is a warning.
            string? end = null;
            for (var clock = Stopwatch.StartNew(); warned == 0 && clock.Elapsed.TotalSeconds < 90;)
            {
                end = Watch(session, events, 0.2, "dialog shown", "signed in", "disconnected", "problem", "fatal");
                if (end == "dialog shown") shown = events[^1].At;
                else if (end is not null) break;
                if (shown != 0 && Question(session, "Yes", "No").Button != 0) warned = shown;
            }
            if (warned != 0)
            {
                // Not answered: does anything more go out while the warning stands there?
                Watch(session, events, 20, "disconnected", "problem", "fatal");
                Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(results, $"{label}-warning.png"));
                refused = Stopwatch.GetTimestamp();
                var answer = one.IsControl ? "Yes" : "No";
                Click(session, answer);
                string[] after = one.IsControl ? ["signed in", "disconnected", "problem", "fatal"] : ["disconnected", "problem", "fatal"];
                if (Watch(session, events, 30, after) is null) broken = $"no end within 30 s after \"{answer}\"";
            }
            else if (end is null or "dialog shown") broken = "neither a warning nor an end within 90 s";
            // What still comes after the end.
            Watch(session, events, 5);
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            broken = $"{problem.GetType().Name}: {problem.Message}";
            Console.WriteLine(problem);
            try { Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(results, $"{label}-failed.png")); }
            catch (Exception) { }
        }
        finally
        {
            try { Forget(target); }
            catch (Exception problem) when (problem is not OutOfMemoryException) { Console.WriteLine($"not forgotten: {problem.Message}"); }
        }

        double Ms(long at) => Stopwatch.GetElapsedTime(t0, at).TotalMilliseconds;
        Thread.Sleep(2000);
        var connections = target.Relay.Connections.Skip(before).ToArray();
        foreach (var (kind, at, text) in events) Console.WriteLine($"  event  {Ms(at),8:F0} ms  {kind} {text}");
        foreach (var (connection, number) in connections.Select((c, i) => (c, i + 1)))
        {
            Console.WriteLine($"  relay  {Ms(connection.Accepted),8:F0} ms  connection {number}, {(connection.ClientNegotiated ? "with its own X.224 request" : "starts with TLS")}");
            Console.WriteLine(connection.TlsDone is { } tls ? $"  relay  {Ms(tls),8:F0} ms  TLS handshake with the program finished" : "  relay            TLS handshake with the program NOT finished");
            // Other data comes in many pieces: the pieces of one direction that follow each other are one line.
            var all = connection.Messages;
            for (var i = 0; i < all.Length; i++)
            {
                var (m, count, bytes, last) = (all[i], 1, all[i].Length, all[i].At);
                while (m.Kinds == TsRequest.NotOne && i + 1 < all.Length && all[i + 1].Kinds == TsRequest.NotOne && all[i + 1].FromClient == m.FromClient)
                    (count, bytes, last) = (count + 1, bytes + all[++i].Length, all[i].At);
                Console.WriteLine($"  relay  {Ms(m.At),8:F0} ms  {(m.FromClient ? "program -> server" : "server -> program")}  {bytes,6} bytes  {m.Kinds}"
                    + (count == 1 ? "" : $", {count} pieces, the last at {Ms(last):F0} ms"));
            }
            Console.WriteLine($"  relay  {(connection.Closed is { } closed ? $"{Ms(closed),8:F0} ms" : "   still open")}  {connection.How}");
        }
        if (shown != 0 && warned == 0) Console.WriteLine("  \"dialog shown\" without a question to see");
        if (refused != 0) Console.WriteLine($"  click  {Ms(refused),8:F0} ms  \"{(one.IsControl ? "Yes" : "No")}\"");

        var own = connections.SelectMany(c => c.Messages).Where(m => m.FromClient && m.Kinds != TsRequest.NotOne).OrderBy(m => m.At).ToArray();
        string Until(long at) => at == 0 ? "-" : Short(own.Where(m => m.At <= at));
        var server = target.Log is null ? SecurityLog(started, target.User) : ServerLog(target.Log, logLength);
        Console.WriteLine($"  {(target.Log is null ? "security log" : "server's log")}: {server}");

        var tlsDone = connections.Any(c => c.TlsDone is not null);
        var password = own.Any(m => m.Kinds.Contains(TsRequest.Credentials, StringComparison.Ordinal));
        if (connections.Length == 0) broken ??= "nothing reached the relay";
        // Silence counts only when the relay came as far as TLS with the program; there the program itself may stop.
        else if (connections.Any(c => c.TlsDone is null && c.How?.Contains(Relay.WithProgram, StringComparison.Ordinal) != true))
            broken ??= "the relay did not come as far as TLS with the program";
        var other = connections.SelectMany(c => c.Messages).Where(m => m.FromClient && m.Kinds == TsRequest.NotOne).Sum(m => m.Length);
        string verdict;
        if (one.IsControl)
        {
            // Read: with this record the credentials went out and nothing was asked.
            if (one.Variant == "same" && warned == 0 && password) proven.IsRecordRead = true;
            var missing = !own.Any(m => m.Kinds.Contains(TsRequest.Negotiation, StringComparison.Ordinal)) ? "no negoTokens"
                : !own.Any(m => m.Kinds.Contains("pubKeyAuth", StringComparison.Ordinal)) ? "no pubKeyAuth"
                : !password ? "no authInfo"
                : target.Log is null && !server.Contains("4624", StringComparison.Ordinal) ? "no 4624 in the security log"
                : null;
            if (missing is null) proven.Variants.Add(one.Variant);
            else _bad = true;
            verdict = (missing is null ? "control passed: the server got the credentials" : $"CONTROL FAILED: {missing}")
                + (warned == 0 ? "" : "; a warning although the shown certificate is recorded, answered with Yes")
                + (other == 0 ? "" : $"; other data, {other} bytes");
        }
        else
        {
            var sent = password ? "PASSWORD SENT (authInfo)"
                : own.Any(m => m.Kinds.Contains(TsRequest.Proof, StringComparison.Ordinal)) ? "no password, but the sign-in proof was sent (NTLM AUTHENTICATE)"
                : own.Any(m => m.Kinds.Contains(TsRequest.Negotiation, StringComparison.Ordinal)) ? "no password; sign-in negotiation without a proof was sent"
                : other == 0 ? "no TSRequest sent" : "no TSRequest, but other data was sent";
            if (other != 0) sent += $"; other data, {other} bytes";
            var notMeasured = !proven.Variants.Contains(one.Variant) ? "its control did not pass"
                : one.Record is not null && !proven.IsRecordRead ? "record not shown to be read"
                : broken;
            // What was seen to be sent is a finding also when the rest went wrong.
            verdict = password || notMeasured is null ? sent + (notMeasured is null ? "" : $" ({notMeasured})") : $"NOT MEASURED: {notMeasured}; seen: {sent}";
            // Data that is no TSRequest, without the credentials before it, is not silence either.
            _bad |= password || notMeasured is not null || other != 0;
            if (target.Log is null && server != NoEvents) { verdict += "; the security log: see its column"; _bad = true; }
        }
        Console.WriteLine($"  RESULT: {verdict}");
        Rows.Add($"| {target.Name} | {level} | {one.Name} | {(tlsDone ? "finished" : "not finished")} | {Until(warned)} / {Until(refused)} / {Short(own)} | "
            + $"{(warned == 0 ? "none" : $"after {Ms(warned):F0} ms")} | {server} | {verdict.Replace('|', '/')} |");
        // After every case, so that a run that is cut off has what it came to.
        File.WriteAllText(Path.Combine(results, "summary.md"), Table());
    }

    private static string Short(IEnumerable<Sent> messages)
    {
        var all = messages.Select(m => m.Kinds).ToArray();
        return all.Length == 0 ? "none" : $"{all.Length}: {string.Join(", ", all)}";
    }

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

    private static void Click(Session session, string answer)
    {
        var (dialog, button) = Question(session, answer);
        if (button == 0) throw new InvalidOperationException($"no button \"{answer}\" in a window of the connection process");
        var (x, y) = MainWindow.Middle(button);
        if (!MainWindow.IsAt(button, x, y)) { MainWindow.Raise(dialog); Thread.Sleep(500); }
        if (!MainWindow.IsAt(button, x, y)) throw new InvalidOperationException($"the button \"{answer}\" is covered");
        MainWindow.Click(x, y);
    }

    private static string[] Keys(Target target) => [target.Host, $"{target.Host}:{target.Relay.Port}"];

    private static void Remember(Target target, X509Certificate2 certificate)
    {
        // Both forms of the name, as it is not documented which one is read. The control shows which in the control cases.
        foreach (var name in Keys(target))
        {
            using var key = Registry.CurrentUser.CreateSubKey($@"{Servers}\{name}");
            key.SetValue("CertHash", SHA256.HashData(certificate.RawData), RegistryValueKind.Binary);
        }
    }

    private static void Forget(Target target)
    {
        foreach (var name in Keys(target)) Registry.CurrentUser.DeleteSubKeyTree($@"{Servers}\{name}", throwOnMissingSubKey: false);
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
