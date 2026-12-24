using System.Diagnostics;
using FastRemote.Rdp;

namespace SandboxTry;

/// <summary>Sizes and start times of the two executables, both started as the program starts a connection today.</summary>
internal static class Timing
{
    public static void Run(string program, string connection)
    {
        Report.Fact($"parent of the timing: {Tokens.Describe(Native.GetCurrentProcess())}");
        foreach (var file in new[] { program, connection })
        {
            var folder = Path.GetDirectoryName(file)!;
            var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)).ToArray();
            Console.WriteLine($"TIMING\tsize of {Path.GetFileName(file)}: {new FileInfo(file).Length:N0} bytes; its folder without symbols: {files.Length} files, {files.Sum(f => new FileInfo(f).Length):N0} bytes ({string.Join(", ", files.Select(Path.GetFileName))})");
        }
        List<double> today = [], own = [];
        // One start of each first that does not count: the first start of a file is checked by Windows.
        var first = (Ready(program), Ready(connection));
        for (var i = 0; i < 10; i++)
        {
            today.Add(Ready(program));
            own.Add(Ready(connection));
        }
        Console.WriteLine($"TIMING\tFastRemote.exe --rdp-session until \"ready\", ms: first {first.Item1:F0}; then {Summary(today)}");
        Console.WriteLine($"TIMING\tFastRemote.Connection.exe until \"ready\", ms: first {first.Item2:F0}; then {Summary(own)}");
        List<double> window = [];
        for (var i = 0; i < 10; i++) window.Add(MainProgram(program));
        Console.WriteLine($"TIMING\tFastRemote.exe (main program) until a window of it is visible, ms: {Summary(window)}");
        Report.Item("own-exe", "signin", 90, () =>
        {
            using var link = new Link(Started.Plain(connection, "--for-tests"));
            if (!link.TryReady()) throw new InvalidOperationException("no ready");
            link.Send(new SessionCommand("connect") { Settings = WayRunSettings() });
            var end = link.TryWait(60, "signed in", "disconnected", "problem", "fatal", "dialog shown");
            link.Send("disconnect");
            link.TryWait(10, "disconnected");
            return end?.Kind == "signed in" ? "the executable of its own signs in" : throw new InvalidOperationException($"{end?.Kind} {end?.Code} {end?.Text}");
        });
    }

    private static FastRemote.Rdp.ConnectionSettings WayRunSettings() => new()
    {
        Host = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_HOST") ?? "127.0.0.2", Domain = Environment.MachineName, AccountId = "test account",
        User = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_USER") ?? "",
        ProtectedPassword = FastRemote.Core.Secrets.Protect(Environment.GetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD") ?? "", "test account"),
    };

    private static string Summary(List<double> times)
    {
        var sorted = times.Order().ToArray();
        return $"median {(sorted[4] + sorted[5]) / 2:F0}, from {sorted[0]:F0} to {sorted[^1]:F0} (10 starts: {string.Join(" ", times.Select(t => t.ToString("F0")))})";
    }

    private static double Ready(string program)
    {
        var clock = Stopwatch.StartNew();
        using var link = new Link(Started.Plain(program, "--rdp-session"));
        var good = link.TryReady();
        var time = clock.Elapsed.TotalMilliseconds;
        return good ? time : throw new InvalidOperationException($"{program}: no ready");
    }

    private static double MainProgram(string program)
    {
        var clock = Stopwatch.StartNew();
        using var process = Process.Start(new ProcessStartInfo(program) { UseShellExecute = false })!;
        try
        {
            while (!Native.Windows().Any(w => Native.ProcessOf(w) == process.Id))
            {
                if (clock.Elapsed.TotalSeconds > 20 || process.HasExited) throw new InvalidOperationException("the main program showed no window");
                Thread.Sleep(2);
            }
            return clock.Elapsed.TotalMilliseconds;
        }
        finally
        {
            process.Kill(true);
            process.WaitForExit(5000);
        }
    }
}
