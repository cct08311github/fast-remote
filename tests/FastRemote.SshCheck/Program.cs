using System.Text;
using FastRemote.Ssh;

// Connects to real OpenSSH servers that tools/ssh-check.sh has started. Arguments: the folder with the keys and the
// port. The next port has the same server with another key, and the one after that a server with only outdated methods.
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

static async Task<SshProblem> Refused(Task<SshTerminal> opening)
{
    try { (await opening).Dispose(); }
    catch (SshFailure failure) { return failure.Problem; }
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
    var problem = await Refused(SshTerminal.Open(To(port) with { Password = "wrong"u8.ToArray() }, trusted, _ => false));
    await Task.Delay(3000);
    Require(problem == SshProblem.WrongSignIn, $"The problem is {problem}.");
    Require(Failures() - before == 1, $"The server counted {Failures() - before} failed sign-ins.");
});

await Check("sends nothing to a server that was not accepted", async () =>
{
    var before = Attempts();
    Require(await Refused(SshTerminal.Open(To(port) with { Password = password }, new HostKeys([]), _ => false)) == SshProblem.ServerNotAccepted, "Another problem.");
    await Task.Delay(500);
    Require(Attempts() == before, "The server saw a sign-in.");
});

await Check("stops when the key of a server has changed, without asking", async () =>
{
    var first = trusted.Find("127.0.0.1", port)!;
    var before = Attempts();
    var problem = await Refused(SshTerminal.Open(To(port + 1) with { Password = password }, new HostKeys([first with { Port = port + 1 }]),
        _ => throw new InvalidOperationException("Asked.")));
    await Task.Delay(500);
    Require(problem == SshProblem.ServerChanged, $"The problem is {problem}.");
    Require(Attempts() == before, "The server saw a sign-in.");
});

await Check("refuses a server that only has outdated encryption", async () =>
{
    var problem = await Refused(SshTerminal.Open(To(port + 2) with { Password = password }, new HostKeys([]), _ => true));
    Require(problem == SshProblem.NoCommonSecurity, $"The problem is {problem}.");
});

await Check("says so when nobody answers", async () =>
    Require(await Refused(SshTerminal.Open(To(port + 7) with { Password = password }, trusted, _ => true)) == SshProblem.Unreachable, "Another problem."));

return failed;

int Failures() => Log().Count(line => line.Contains("Failed password") || line.Contains("Failed keyboard-interactive") || line.Contains("authentication failure"));
int Attempts() => Log().Count(line => line.Contains("Accepted ") || line.Contains("Failed "));
string[] Log() => Directory.GetFiles(folder, "sshd*.log").SelectMany(File.ReadAllLines).ToArray();
