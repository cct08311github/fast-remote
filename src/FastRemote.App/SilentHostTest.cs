using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia.Controls.ApplicationLifetimes;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>
/// The part of the self-test for hosts that never answer: each gets a tab of its own, all at the same time, through the
/// same path as a host of the person. The program that started this watches the windows and the processes from outside.
/// Each line of its input is one made-up host, "address|port|domain|user|password", and an empty line ends them.
/// With --containers it is the part for the containers of the connections instead, see CertificateLiveTest.Containers.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SilentHostTest
{
    public static void Run(MainWindow window, IClassicDesktopStyleApplicationLifetime desktop) => window.Opened += async (_, _) =>
    {
        try
        {
            // The texts are Chinese, and the other side reads UTF-8. Without this they arrive as question marks.
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
            // For the check that relays to this computer itself, see NoNla in the Windows checks. The list is made up.
            RdpProcess.SignsInHere = Environment.GetCommandLineArgs().Contains("--signs-in");
            // So that the connection processes name a function that they could not load, and it is passed on here.
            RdpProcess.ForTests = true;
            // Those connections are to hosts that answer, with the check of the certificate, in containers.
            if (Environment.GetCommandLineArgs().Contains("--containers"))
            {
                await CertificateLiveTest.Containers(window);
                desktop.Shutdown(0);
                return;
            }
            // Silent hosts are for the time limit of a connection, which the check of the certificate would not let start.
            RdpTab.SkipsCertificateForTests = true;
            // What happened to the keyboard, also whether the program counted a click on a dialog. Without names of hosts.
            var trace = new List<string>();
            Keyboard.Trace = trace;
            var traced = 0;
            void WriteTrace()
            {
                for (; traced < trace.Count; traced++) Console.WriteLine($"trace {trace[traced]}");
            }
            var tabs = new List<RdpTab>();
            while (await Task.Run(Console.ReadLine) is { Length: > 0 } line)
            {
                var part = line.Split('|');
                var id = Guid.NewGuid();
                var account = new Account { Id = id, Name = $"測試 {tabs.Count}", User = part[3], Domain = part[2], Secret = Secrets.Protect(part[4], id.ToString()) };
                var host = new Host { Id = Guid.NewGuid(), Name = $"沒有回應 {tabs.Count}", Address = part[0], Port = int.Parse(part[1]), Account = id };
                window.Book.Change(i => i with { Accounts = [.. i.Accounts, account], Hosts = [.. i.Hosts, host] });
                window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => h.Id == host.Id ? h with { Allowed = i.AllowanceFor(h) } : h)] });
                window.Open(window.Book.Now.Hosts.Single(h => h.Id == host.Id));
                var tab = (RdpTab)window.Current!;
                // Every report, so that an end that nobody expects can be explained. No report has a user name or password.
                // None can have arrived yet: they are posted to this thread.
                var number = tabs.Count;
                tab.Reported = report => Console.WriteLine($"report {number} at {report.At} ms: {report.Kind} {report.Code}/{report.Extended}"
                    + (report.Kind is "problem" or "disconnected" or "ended" ? $" {report.Text?.ReplaceLineEndings(" ")}" : ""));
                // The next one only after this one has its picture, which a tab behind does not get.
                var made = Stopwatch.StartNew();
                while (tab.ProcessId == 0 && tab.State != TabState.Ended && made.Elapsed.TotalSeconds < 20) await Task.Delay(50);
                Console.WriteLine($"connection {tabs.Count} {tab.ProcessId}");
                tabs.Add(tab);
            }
            var clock = Stopwatch.StartNew();
            var told = new bool[tabs.Count];
            var asks = new bool[tabs.Count];
            // Long enough also for a dialog that the other side leaves open for longer than the time limit.
            while (told.Contains(false) && clock.ElapsedMilliseconds < 3 * ConnectLimit.Milliseconds + 30_000)
            {
                for (var i = 0; i < tabs.Count; i++)
                    // Whether the program takes a window of this connection for a prompt.
                    if (tabs[i].ProcessId != 0 && Keyboard.ShowsPrompt(tabs[i].ProcessId) != asks[i])
                        Console.WriteLine($"prompt {i} {((asks[i] = !asks[i]) ? "yes" : "no")}");
                for (var i = 0; i < tabs.Count; i++)
                    if (!told[i] && tabs[i].State != TabState.Connecting)
                    {
                        told[i] = true;
                        Console.WriteLine($"card {i} {tabs[i].CardText.ReplaceLineEndings(" | ")}");
                        Console.WriteLine($"ended {i} {tabs[i].Detail}");
                        Console.WriteLine($"listed {i} {(window.Book.Now.Hosts.Any(h => h.Id == tabs[i].Host.Id) ? "yes" : "no")}");
                    }
                WriteTrace();
                await Task.Delay(100);
            }
            // What was noted during the last wait. Written and read on the thread of the main window only.
            WriteTrace();
            // The program stays open while the other side looks whether the processes are gone.
            Console.WriteLine("done");
            await Task.Run(Console.ReadLine);
            desktop.Shutdown(0);
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            Console.WriteLine($"failed {problem.GetType().Name}: {problem.Message}");
            desktop.Shutdown(1);
        }
    };
}
