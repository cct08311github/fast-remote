using System.Diagnostics;
using System.Runtime.Versioning;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>Real Jobs and windows, without an address or a connect command in any child.</summary>
[SupportedOSPlatform("windows")]
internal static class RdpStartSelfTest
{
    public static void ReportModules()
    {
        // Just the names of the modules in this check runner's main process, no paths.
        using var own = Process.GetCurrentProcess();
        var modules = own.Modules.Cast<ProcessModule>().Select(m => Path.GetFileName(m.ModuleName))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        Console.WriteLine($"fact main at startup: before Main {Trial.BeforeMain:0} ms, {modules.Length} modules: {string.Join(", ", modules)}");
    }

    // Last in this instance of the checks. The parent checks for leftovers as soon as the program ends.
    public static async Task Run(MainWindow window)
    {
        foreach (var name in new[] { "FASTREMOTE_TEST_HOST", "FASTREMOTE_TEST_USER", "FASTREMOTE_TEST_PASSWORD" })
            Environment.SetEnvironmentVariable(name, null);
        foreach (var tab in window.Tabs.ToArray()) window.Close(tab);
        (RdpProcess.ForTests, RdpProcess.SignsInHere, RdpProcess.AlsoSend, RdpProcess.ShowsErrors) = (false, false, null, true);
        var hosts = window.Book.Now.Hosts.Where(h => h.Protocol == Protocol.Rdp).Take(2).ToArray();
        var standby = window.Standby;
        var limit = TimeSpan.FromSeconds(20);

        static async Task WaitFor(Func<bool> done, string message)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed.TotalSeconds > 15) throw new InvalidOperationException(message);
                await Task.Delay(20);
            }
        }

        async Task<RdpProcess.Start> Spare()
        {
            await standby.Work.WaitAsync(limit);
            if (standby.Ready is not { Alive: true, PreparedAfter: not null } spare || Watchdog.Has(spare.Id))
                throw new InvalidOperationException("No unused spare or the watchdog has it too early.");
            return spare;
        }

        async Task<RdpTab> Add(int index)
        {
            var tab = new RdpTab(window, hosts[index]);
            window.Add(tab);
            await WaitFor(() => tab.Holder != 0, "No place for the RDP control.");
            return tab;
        }

        static Task Ready(RdpTab tab)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.Reported = report =>
            {
                if (report.Kind == "ready") done.TrySetResult();
                if (report.Kind is "asked" or "ended" or "misbehaved" or "problem") done.TrySetException(new InvalidOperationException(report.Kind));
            };
            return done.Task;
        }

        standby.Want(true);
        var spare = await Spare();
        var id = spare.Id;
        var a = await Add(0);
        var b = await Add(1);
        var both = Task.WhenAll(Ready(a), Ready(b));
        var clock = Stopwatch.StartNew();
        var first = a.CheckWindowOnly();
        var second = b.CheckWindowOnly();
        await both.WaitAsync(limit);
        if (a.ProcessId != id || first.PreparedAfter is null || second.ProcessId is null || a.ProcessId == b.ProcessId
            || !Watchdog.Has(id) || !Watchdog.Has(b.ProcessId))
            throw new InvalidOperationException("The two tabs did not get their own processes.");
        Console.WriteLine($"fact RDP standby ready after {first.PreparedAfter} ms, two controls ready in {clock.ElapsedMilliseconds} ms");
        window.Close(b);
        window.Close(a);

        var gone = await Spare();
        gone.EndForCheck();
        await WaitFor(() => !gone.Alive, "The spare did not end.");
        var c = await Add(0);
        var ready = Ready(c);
        var replacement = c.CheckWindowOnly();
        await ready.WaitAsync(limit);
        if (replacement.PreparedAfter is not null || c.ProcessId == 0)
            throw new InvalidOperationException("The tab did not start cold after its spare ended.");
        window.Close(c);

        // Give up the first attempt in the same turn, once by reconnecting and once by closing.
        var d = await Add(0);
        await Spare();
        var replaced = d.CheckWindowOnly();
        var again = Ready(d);
        var current = d.CheckWindowOnly();
        await again.WaitAsync(limit);
        if (replaced.ProcessId is not null || current.ProcessId != d.ProcessId || d.ProcessId == 0)
            throw new InvalidOperationException("A replaced attempt got a process.");
        window.Close(d);
        var e = await Add(1);
        await Spare();
        var closed = e.CheckWindowOnly();
        window.Close(e);
        await Spare();
        if (closed.ProcessId is not null || e.ProcessId != 0)
            throw new InvalidOperationException("An attempt outlived its closed tab.");
        Console.WriteLine("fact RDP standby: hit, separate processes, replacement after exit, reconnect and close passed, exiting with a spare");
    }
}
