using System.Net;
using System.Net.Sockets;
using System.Text;
using FastRemote.Ssh;

// Connects to real OpenSSH servers that tools/ssh-check.sh has started. Arguments: the folder with the keys and the
// port. The next port has the same server with another key, the one after that a server with only outdated methods, and
// the last one a server that takes keys only.
var folder = args[0];
var port = int.Parse(args[1]);
var user = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_USER")!;
var password = Encoding.UTF8.GetBytes(Environment.GetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD")!);
var failed = 0;

SshSettings To(int port) => new() { Host = "127.0.0.1", Port = port, User = user };

async Task Check(string name, Func<Task> check)
{
    try
    {
        await check();
        Console.WriteLine($"passed: {name}");
    }
    catch (Exception problem)
    {
        failed++;
        Console.WriteLine($"FAILED: {name}\n{problem}");
    }
}

static void Require(bool good, string otherwise)
{
    if (!good) throw new InvalidOperationException(otherwise);
}

static async Task<SshFailure> Refused(Task<SshTerminal> opening)
{
    try { (await opening).Dispose(); }
    catch (SshFailure failure) { return failure; }
    throw new InvalidOperationException("It connected.");
}

static string Ask(SshTerminal terminal, string command, string until)
{
    terminal.Write(Encoding.UTF8.GetBytes(command + "\n"));
    var seen = new MemoryStream();
    var buffer = new byte[4096];
    var reading = Task.Run(() =>
    {
        while (terminal.Read(buffer) is > 0 and var count)
        {
            seen.Write(buffer, 0, count);
            if (Encoding.UTF8.GetString(seen.ToArray()).Contains(until)) return;
        }
    });
    Require(reading.Wait(TimeSpan.FromSeconds(10)), $"No \"{until}\".");
    return Encoding.UTF8.GetString(seen.ToArray());
}

var trusted = new HostKeys([]);

await Check("signs in with a password, and has a terminal with Chinese text", async () =>
{
    HostKey? asked = null;
    using var terminal = await SshTerminal.Open(To(port) with { Password = password }, trusted, key => { asked = key; return true; });
    Require(asked is not null && asked.Fingerprint == File.ReadAllText($"{folder}/fingerprint").Trim(), $"The fingerprint is {asked?.Fingerprint}.");
    Console.WriteLine($"  {terminal.Security}, {asked!.Kind}");
    Ask(terminal, "echo 主機-$((40+2))", "主機-42");
    terminal.Resize(133, 41);
    Ask(terminal, "stty size", "41 133");
});

await Check("does not ask again about a server that was accepted", async () =>
{
    using var terminal = await SshTerminal.Open(To(port) with { Password = password }, trusted, _ => throw new InvalidOperationException("Asked."));
});

foreach (var kind in new[] { "ed25519", "rsa", "ecdsa" })
    await Check($"signs in with a key file, {kind}", async () =>
    {
        using var terminal = await SshTerminal.Open(To(port) with { KeyFile = $"{folder}/user_{kind}" }, trusted, _ => false);
        Ask(terminal, "echo $((6*7))", "42");
    });

await Check("signs in with a key file that has a passphrase", async () =>
{
    using var terminal = await SshTerminal.Open(To(port) with { KeyFile = $"{folder}/user_locked", KeyPassphrase = "a passphrase" }, trusted, _ => false);
});

await Check("sends a wrong password once", async () =>
{
    var before = Failures();
    var failure = await Refused(SshTerminal.Open(To(port) with { Password = "wrong"u8.ToArray() }, trusted, _ => false));
    await Task.Delay(3000);
    Require(failure.Problem == SshProblem.WrongSignIn, $"The problem is {failure.Problem}.");
    Require(failure.SignInBegan && failure.PasswordSent, "It says that no password was sent.");
    Require(Failures() - before == 1, $"The server counted {Failures() - before} failed sign-ins.");
});

await Check("says that no password was sent to a server that takes keys only", async () =>
{
    var before = Failures();
    var to = To(port + 3) with { KeyFile = $"{folder}/stranger", Password = password };
    var failure = await Refused(SshTerminal.Open(to, new HostKeys([]), _ => true));
    await Task.Delay(500);
    Require(failure.Problem == SshProblem.WrongSignIn, $"The problem is {failure.Problem}.");
    Require(!failure.PasswordSent, "It says that the password was sent.");
    Require(Failures() == before, "The server saw a password.");
});

await Check("sends nothing to a server that was not accepted", async () =>
{
    var before = Attempts();
    var failure = await Refused(SshTerminal.Open(To(port) with { Password = password }, new HostKeys([]), _ => false));
    Require(failure.Problem == SshProblem.ServerNotAccepted, "Another problem.");
    Require(!failure.SignInBegan, "It says that the password may have been sent.");
    await Task.Delay(500);
    Require(Attempts() == before, "The server saw a sign-in.");
});

await Check("stops when the key of a server has changed, without asking", async () =>
{
    var first = trusted.Find("127.0.0.1", port)!;
    var before = Attempts();
    var failure = await Refused(SshTerminal.Open(To(port + 1) with { Password = password }, new HostKeys([first with { Port = port + 1 }]),
        _ => throw new InvalidOperationException("Asked.")));
    await Task.Delay(500);
    Require(failure.Problem == SshProblem.ServerChanged, $"The problem is {failure.Problem}.");
    Require(!failure.SignInBegan, "It says that the password may have been sent.");
    Require(Attempts() == before, "The server saw a sign-in.");
});

await Check("refuses a server that only has outdated encryption", async () =>
{
    var failure = await Refused(SshTerminal.Open(To(port + 2) with { Password = password }, new HostKeys([]), _ => true));
    Require(failure.Problem == SshProblem.NoCommonSecurity, $"The problem is {failure.Problem}.");
    Require(!failure.SignInBegan, "It says that the password may have been sent.");
});

await Check("says so when nobody answers", async () =>
{
    var failure = await Refused(SshTerminal.Open(To(port + 7) with { Password = password }, trusted, _ => true));
    Require(failure.Problem == SshProblem.Unreachable, "Another problem.");
    Require(!failure.SignInBegan, "It says that the password may have been sent.");
});

await Check("says that a sign-in has begun when the server falls silent after it was accepted", async () =>
{
    // Passes everything on to the real server, until the server has been accepted. From then on nothing arrives.
    using var relay = new TcpListener(IPAddress.Loopback, 0);
    relay.Start();
    using var lost = new ManualResetEventSlim();
    async Task Pass(Stream from, Stream to)
    {
        var buffer = new byte[4096];
        while (await from.ReadAsync(buffer) is > 0 and var count)
            if (!lost.IsSet) await to.WriteAsync(buffer.AsMemory(0, count));
    }
    var passing = Task.Run(async () =>
    {
        using var near = await relay.AcceptTcpClientAsync();
        using var far = new TcpClient();
        await far.ConnectAsync(IPAddress.Loopback, port);
        await Task.WhenAny(Pass(near.GetStream(), far.GetStream()), Pass(far.GetStream(), near.GetStream()));
    });
    var to = To(((IPEndPoint)relay.LocalEndpoint).Port) with { Password = password, Patience = TimeSpan.FromSeconds(3) };
    var failure = await Refused(SshTerminal.Open(to, new HostKeys([]), _ => { lost.Set(); return true; }));
    Require(lost.IsSet, $"It failed before the server was accepted: {failure.Message}");
    Require(failure.SignInBegan, "It says that no password was sent.");
    await passing.WaitAsync(TimeSpan.FromSeconds(10));
});

await Check("says that nothing was sent when the line closes at once", async () =>
{
    using var closing = new TcpListener(IPAddress.Loopback, 0);
    closing.Start();
    var closed = Task.Run(async () => (await closing.AcceptTcpClientAsync()).Dispose());
    var failure = await Refused(SshTerminal.Open(To(((IPEndPoint)closing.LocalEndpoint).Port) with { Password = password }, new HostKeys([]), _ => true));
    Require(!failure.SignInBegan, "It says that the password may have been sent.");
    await closed.WaitAsync(TimeSpan.FromSeconds(10));
});

await VncChecks.Run(Check, To(port) with { Password = password }, trusted,
    () => Log().Count(line => line.Contains("direct-tcpip", StringComparison.OrdinalIgnoreCase)));
await FileChecks.Run(Check, folder, port, user, password, Attempts);
await CommandChecks.Run(Check, folder, port, user, password, Attempts, Failures);

return failed;

int Failures() => Log().Count(line => line.Contains("Failed password") || line.Contains("Failed keyboard-interactive") || line.Contains("authentication failure"));
int Attempts() => Log().Count(line => line.Contains("Accepted ") || line.Contains("Failed "));
string[] Log() => Directory.GetFiles(folder, "sshd*.log").SelectMany(File.ReadAllLines).ToArray();
