using System.Diagnostics;
using System.Net;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>Exercise only the public program and its real child command, using the packaged executables.</summary>
internal static class ReleaseCheck
{
    public static void RequireFixture(string host, bool hasSignIn)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
            || Environment.GetEnvironmentVariable("FASTREMOTE_RELEASE_RUNNER") != "github-hosted"
            || !hasSignIn || !host.EndsWith(".test", StringComparison.OrdinalIgnoreCase)
            || Dns.GetHostAddresses(host) is not { Length: > 0 } addresses || !addresses.All(IPAddress.IsLoopback))
            throw new InvalidOperationException("This check requires the disposable Windows runner and its loopback fixture.");
    }

    public static void Verify(string program, string checks, string results, Action<string> fact)
    {
        if (ReleaseVerdict.Wrong(File.ReadAllBytes(program), File.ReadAllBytes(checks)) is { } problem)
            throw new InvalidOperationException(problem);
        fact("The test switches are in the checks build only.");

        var unused = Path.Combine(results, "unused-" + Guid.NewGuid().ToString("N"));
        foreach (var name in new[] { "--selftest", "--selftest-ime", "--selftest-low", "--selftest-silent", "--selftest-bin" })
            Run(program, [name, unused]);
        Run(program, ["--for-tests"]);
        Run(program, ["--rdp-session", "--for-tests"]);
        Run(program, [Loopback.Argument]);
        if (Path.Exists(unused)) throw new InvalidOperationException("A rejected argument created a test folder.");
        fact("Release rejected the test commands with exit code 2 and created no test folder.");
        Run(program, []);
        fact("Release opened its main window and closed normally.");

        // The connection process owns the container from Start on. No fixed names or loopback exemption.
        var container = AppContainer.Create(new Containers(results), Containers.NewName());
        using var session = new Session(program, "release child", container: container, forTests: false);
        session.Ready();
        using var containment = new Containment(fact);
        containment.Observe(container.Name, session.Process.Id);
        if (containment.Confirmed != 1 || containment.Problems.Length != 0)
            throw new InvalidOperationException($"Release child not confirmed: {string.Join(", ", containment.Problems)}");
        session.Send("ping");
        session.Wait(5, "pong");
        fact("Release child answered at low integrity in its own AppContainer.");
    }

    private static void Run(string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardInput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Remove("FASTREMOTE_TEST_PASSWORD");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The release did not start.");
        try
        {
            process.StandardInput.Close();
            if (arguments.Length == 0)
            {
                var clock = Stopwatch.StartNew();
                while (!process.WaitForExit(100) && clock.Elapsed < TimeSpan.FromSeconds(30))
                {
                    process.Refresh();
                    if (process.MainWindowHandle != 0 && process.MainWindowTitle == "FastRemote") break;
                }
                if (process.HasExited || process.MainWindowHandle == 0 || process.MainWindowTitle != "FastRemote"
                    || !process.CloseMainWindow())
                    throw new InvalidOperationException("The main window was not available to close.");
            }
            var expected = arguments.Length == 0 ? 0 : 2;
            if (!process.WaitForExit(30000) || process.ExitCode != expected)
                throw new InvalidOperationException($"Release did not exit with {expected} for {string.Join(" ", arguments)}.");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }
}
