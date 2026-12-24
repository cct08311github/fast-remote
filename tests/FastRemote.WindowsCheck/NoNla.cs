using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>
/// What the program does with a host that has no Network Level Authentication, measured on the Remote Desktop server of the
/// computer itself. tools/measure-no-nla.ps1 sets that server up and calls this once for each setting.
/// </summary>
internal static class NoNla
{
    /// <summary>Whether the bytes hold the text in a readable form.</summary>
    public static bool Holds(byte[] bytes, string text) =>
        bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(text)) >= 0 || bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)) >= 0;

    /// <param name="program">The program.</param>
    /// <param name="results">The folder for the facts and the pictures.</param>
    /// <param name="setting">How the server is set, for the output.</param>
    /// <param name="demand">
    /// "require" for the setting in which nothing of the sign-in may happen. "control" with the server as it was, where the
    /// failed sign-in must be found in the Security log, or a count of zero elsewhere says nothing. Else it only prints.
    /// </param>
    public static int Run(string program, string results, string setting, string demand)
    {
        var (isRequired, isControl) = (demand == "require", demand == "control");
        var host = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_HOST") ?? "127.0.0.2";
        var wrong = new List<string>();
        void Fact(string text)
        {
            Console.WriteLine($"  = {setting}: {text}");
            File.AppendAllText($"{results}/facts-no-nla.txt", $"{setting}: {text}{Environment.NewLine}");
        }
        try
        {
            // Such a server answers and then the control stays silent, so only the program itself can end these.
            if (isRequired) Silent();
            else Connect(1);
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            Console.WriteLine($"::error::NOT TESTED {setting}: {problem.GetType().Name}: {problem.Message}");
            Console.WriteLine(problem);
            return 2;
        }
        Fact("this looks at what goes to the server as it is on the wire, at the windows, and at the Security log. It cannot see inside encrypted data.");
        if (wrong.Count == 0) return 0;
        Console.WriteLine($"::error::{setting}: {string.Join(". ", wrong)}.");
        return 1;

        void Silent()
        {
            var address = Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork);
            // Three at once, each with its own made-up sign-in.
            var turns = Enumerable.Range(1, 3).Select(i => (Turn: i, Name: "u" + Guid.NewGuid().ToString("N")[..7], Secret: "Made-up-" + Guid.NewGuid().ToString("N"), Relay: new Relay(address))).ToArray();
            try
            {
                var since = DateTime.Now;
                wrong.AddRange(SilentHosts.Run(program, results, [.. turns.Select(t => new SilentHosts.Target(host, t.Relay.Port, Environment.MachineName, t.Name, t.Secret))], Fact, out var appeared, signsIn: true));
                var sent = turns.Select(t => t.Relay.Stop()).ToArray();
                // Windows writes its log a little later.
                Thread.Sleep(4000);
                foreach (var (t, (bytes, answered)) in turns.Zip(sent))
                    Judge(t.Turn, since, t.Name, t.Secret, bytes, answered, appeared, "none");
            }
            finally
            {
                foreach (var t in turns) t.Relay.Dispose();
            }
        }

        // What was sent and what the Security log says, the same for both ways of connecting.
        (int Entries, int Failures) Judge(int turn, DateTime since, string name, string secret, byte[] sent, byte[] answered, bool asked, string dialogs)
        {
            var (entries, failures) = SignIns(since, name, line => Fact($"{turn}: {line}"));
            var (hasName, hasSecret) = (Holds(sent, name), Holds(sent, secret));
            Fact($"{turn}: {sent.Length} bytes to the server{First(sent)}, {answered.Length} from it{First(answered)}; the user name {(hasName ? "WAS" : "was not")} readable in what was sent, the password {(hasSecret ? "WAS" : "was not")}");
            Fact($"{turn}: {entries} entries 4624 or 4625 for the made-up name; a window of CredentialUIBroker {(asked ? "APPEARED" : "never appeared")}; dialogs of the control: {dialogs}");
            if (answered.Length == 0) Fact($"{turn}: the server answered NOTHING");
            if (sent.Length == 0) throw new InvalidOperationException("Nothing was sent to the server, so nothing was measured.");
            if (hasName || hasSecret) wrong.Add($"{turn}: the user name or the password was readable");
            if (isRequired && entries > 0) wrong.Add($"{turn}: there was a sign-in attempt");
            return (entries, failures);
        }

        void Connect(int turn)
        {
            // Made up, and short enough to be there as a whole if the control puts the user name into its first request.
            var name = "u" + Guid.NewGuid().ToString("N")[..7];
            var secret = "Made-up-" + Guid.NewGuid().ToString("N");
            var address = Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork);
            using var relay = new Relay(address);
            var since = DateTime.Now;
            DialogWatch.Result result;
            using (var main = new MainWindow(960, 700))
            {
                var place = main.AddHolder(0, 0, 900, 650);
                if (!main.Give(place)) throw new InvalidOperationException("The change of the keyboard was not carried out.");
                using var session = new Session(program, $"no NLA {turn}", place, 0, 0, 900, 650, signsIn: true);
                session.Ready();
                var settings = new ConnectionSettings
                {
                    Host = host, Port = relay.Port, User = name, Domain = Environment.MachineName,
                    AccountId = "test account", ProtectedPassword = Secrets.Protect(secret, "test account"),
                };
                var label = $"nla-{(isControl ? "control" : new string([.. setting.Where(char.IsAsciiDigit)]))}-{turn}";
                result = DialogWatch.Follow(session, main, () => session.Send(new SessionCommand("connect") { Settings = settings }), label, results, line => Fact($"{turn}: {line}"));
            }
            var (sent, answered) = relay.Stop();
            // Windows writes its log a little later.
            Thread.Sleep(4000);
            var (_, failures) = Judge(turn, since, name, secret, sent, answered, result.Asked, result.Dialogs.Length == 0 ? "none" : result.Dialogs);
            if (isControl && failures == 0) throw new InvalidOperationException("The failed sign-in of the made-up user was not found in the Security log, so finding none says nothing.");
        }
    }

    private static string First(byte[] bytes) => bytes.Length == 0 ? "" : $" (from {Convert.ToHexString(bytes, 0, Math.Min(bytes.Length, 32))})";

    /// <summary>Successful and failed sign-ins in the Security log that name this user, and how many of them failed.</summary>
    private static (int All, int Failed) SignIns(DateTime since, string name, Action<string> show)
    {
        var milliseconds = ((int)(DateTime.Now - since).TotalSeconds + 1) * 1000;
        using var query = Process.Start(new ProcessStartInfo("wevtutil",
            ["qe", "Security", $"/q:*[System[(EventID=4624 or EventID=4625) and TimeCreated[timediff(@SystemTime) <= {milliseconds}]]]", "/f:text"])
            { RedirectStandardOutput = true })!;
        var text = query.StandardOutput.ReadToEnd();
        query.WaitForExit();
        if (query.ExitCode != 0) throw new InvalidOperationException($"The Security log cannot be read, wevtutil ended with {query.ExitCode}.");
        var entries = text.Split("Event[").Skip(1).ToArray();
        var named = entries.Where(entry => entry.Contains(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        show($"the Security log has {entries.Length} entries 4624 or 4625 in this time, {named.Length} of them name the made-up user");
        foreach (var line in named.SelectMany(e => e.Split('\n')).Where(l => l.Contains("Event ID") || l.Contains("tatus:") || l.Contains("Reason:") || l.Contains("Account Name:") || l.Contains("Logon Type") || l.Contains("Package")))
            show($"  log: {line.Trim()}");
        return (named.Length, named.Count(entry => entry.Contains("Event ID: 4625")));
    }

    /// <summary>Passes what comes to a port on loopback on to the Remote Desktop server, and keeps the bytes of both sides.</summary>
    private sealed class Relay : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _done = new();
        private readonly MemoryStream _sent = new(), _answered = new();
        private readonly Task _serving;

        public Relay(IPAddress server)
        {
            _listener = new TcpListener(server, 0);
            _listener.Start();
            _serving = Serve(server);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        private async Task Serve(IPAddress server)
        {
            var passing = new List<Task>();
            try
            {
                while (true) passing.Add(Pass(await _listener.AcceptTcpClientAsync(_done.Token), server));
            }
            catch (OperationCanceledException) { }
            await Task.WhenAll(passing);
        }

        private async Task Pass(TcpClient from, IPAddress server)
        {
            using var client = from;
            using var to = new TcpClient();
            try
            {
                await to.ConnectAsync(server, 3389, _done.Token);
                async Task Copy(TcpClient a, TcpClient b, MemoryStream kept)
                {
                    var buffer = new byte[4096];
                    while (await a.GetStream().ReadAsync(buffer, _done.Token) is > 0 and var count)
                    {
                        lock (kept) kept.Write(buffer, 0, count);
                        await b.GetStream().WriteAsync(buffer.AsMemory(0, count), _done.Token);
                    }
                    b.Client.Shutdown(SocketShutdown.Send);
                }
                await Task.WhenAll(Copy(client, to, _sent), Copy(to, client, _answered));
            }
            catch (Exception problem) when (problem is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        }

        public (byte[] Sent, byte[] Answered) Stop()
        {
            _done.Cancel();
            _serving.Wait(5000);
            lock (_sent) lock (_answered) return (_sent.ToArray(), _answered.ToArray());
        }

        public void Dispose()
        {
            _done.Cancel();
            _listener.Stop();
            _done.Dispose();
        }
    }
}
