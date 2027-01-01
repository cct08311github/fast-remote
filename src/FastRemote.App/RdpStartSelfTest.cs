using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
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
            var sizing = tab.WaitForSize();
            if (sizing.IsCompleted) throw new InvalidOperationException("A new tab already claimed a size.");
            window.Add(tab);
            if (await sizing != RdpTab.SizeResult.Sized || !tab.WaitForSize().IsCompletedSuccessfully)
                throw new InvalidOperationException("The first layout did not wake the tab or a second wait was needed.");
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

        // These tabs never enter the window or start a process. A small space is not a desktop.
        var hidden = new RdpTab(window, hosts[0]);
        var pending = hidden.WaitForSize();
        hidden.Content.Measure(new Avalonia.Size(1, 1));
        hidden.Content.Arrange(new Avalonia.Rect(0, 0, 1, 1));
        if (pending.IsCompleted) throw new InvalidOperationException("A tiny space counted as a desktop.");
        hidden.CheckWindowOnly();
        var renewed = hidden.WaitForSize();
        if (await pending.WaitAsync(TimeSpan.FromSeconds(1)) != RdpTab.SizeResult.Cancelled || renewed.IsCompleted)
            throw new InvalidOperationException("A replacement did not cancel just the earlier wait.");
        hidden.Close();
        if (await renewed.WaitAsync(TimeSpan.FromSeconds(1)) != RdpTab.SizeResult.Cancelled || hidden.ProcessId != 0)
            throw new InvalidOperationException("A closed tab did not cancel the sizing wait.");
        var minimized = new RdpTab(window, hosts[1]);
        if (await minimized.WaitForSize().WaitAsync(limit) != RdpTab.SizeResult.TimedOut)
            throw new InvalidOperationException("An invisible tab did not use the timeout.");
        minimized.Close();
        Console.WriteLine("fact RDP sizing: tiny space, replacement, close and timeout passed");

        standby.Want(true);
        var spare = await Spare();
        var id = spare.Id;
        var a = await Add(0);
        var b = await Add(1);
        var focused = window.FocusManager?.GetFocusedElement();
        window.Returned(a);
        if (window.Current != b || window.FocusManager?.GetFocusedElement() != focused)
            throw new InvalidOperationException("A return notice moved the selection or took the keyboard.");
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
        var replaced = d.CheckWindowOnly(Guid.NewGuid().ToString("N"));
        var again = Ready(d);
        var user = Guid.NewGuid().ToString("N");
        var current = d.CheckWindowOnly(user, "EXAMPLE");
        await again.WaitAsync(limit);
        if (replaced.ProcessId is not null || current.ProcessId != d.ProcessId || d.ProcessId == 0)
            throw new InvalidOperationException("A replaced attempt got a process.");
        if (window.LineOf(d).User != $@"EXAMPLE\{user}")
            throw new InvalidOperationException("The pane used the listed or replaced account instead of this attempt.");
        window.Close(d);
        if (d.SignedInUser is not null || window.LineOf(d).User.Length != 0)
            throw new InvalidOperationException("The closed RDP tab kept a user or picked one from the list.");
        var e = await Add(1);
        await Spare();
        var closed = e.CheckWindowOnly();
        window.Close(e);
        await Spare();
        if (closed.ProcessId is not null || e.ProcessId != 0)
            throw new InvalidOperationException("An attempt outlived its closed tab.");
        await Waiting(window);
        await Queued(window);
        Kept(window);
        Console.WriteLine("fact RDP standby: hit, separate processes, replacement after exit, reconnect and close passed, exiting with a spare");
    }

    private static void Kept(MainWindow window)
    {
        var original = window.Book.Now;
        foreach (var existing in new[] { false, true })
        {
            var account = new Account { Id = Guid.NewGuid(), Name = "儲存測試", User = "sample" };
            var host = new Host { Id = Guid.NewGuid(), Name = "等候儲存測試", Address = "waiting.invalid", Account = existing ? account.Id : null };
            RdpTab? tab = null;
            try
            {
                window.Book.Change(i => i with { Accounts = [.. i.Accounts, account], Hosts = [.. i.Hosts, host] });
                tab = new RdpTab(window, host);
                window.Add(tab);
                var id = Guid.NewGuid();
                var secret = Secrets.Protect("Made-up-" + Guid.NewGuid().ToString("N"), id.ToString());
                if (!tab.CheckKeptOnly(new TypedSignIn(account.User, "", id, secret, Keep: true))
                    || window.Book.Now.AccountOf(tab.Host)?.Id != (existing ? account.Id : id))
                    throw new InvalidOperationException("Saving the answer cancelled its own wait.");
                window.Book.Put(tab.Host with { Port = 3391 });
                if (tab.Detail != "已停止等待" || tab.ProcessId != 0 || !tab.NothingSent)
                    throw new InvalidOperationException("Saving the answer let a wait follow another edit.");
            }
            finally
            {
                if (tab is not null) window.Close(tab);
                window.Book.Change(_ => original);
            }
        }
    }

    private sealed record First(string HostName) : ISigningIn;

    private static async Task Queued(MainWindow window)
    {
        var original = window.Book.Now;
        foreach (var edit in new[] { "address", "port", "account", "disabled" })
        {
            var account = new Account { Id = Guid.NewGuid(), Name = "輪次", User = "sample", Secret = [1] };
            var host = new Host { Id = Guid.NewGuid(), Name = "等候測試", Address = "waiting.invalid", Account = account.Id, Options = new() { Reconnect = true } };
            var first = new First("第一台");
            RdpTab? tab = null;
            try
            {
                window.Book.Change(i => i with { Accounts = [.. i.Accounts, account], Hosts = [.. i.Hosts, host] });
                host = host with { Allowed = window.Book.Now.AllowanceFor(host) };
                window.Book.Put(host);
                tab = new RdpTab(window, host);
                window.Add(tab);
                if (window.SignIns.Before(account.Id, first) is not null) throw new InvalidOperationException("Another first turn is left over.");
                var queued = tab.CheckReturnTurnOnly(account);
                if (queued.IsCompleted || tab.Detail != "等待中") throw new InvalidOperationException("The returning tab skipped the queue.");
                window.Book.Put(edit switch
                {
                    "address" => host with { Address = "changed.invalid" },
                    "port" => host with { Port = 3391 },
                    "account" => host with { Account = null },
                    _ => host with { Options = new() { Reconnect = false } },
                });
                if (tab.State != TabState.Ended) throw new InvalidOperationException($"A queued return survived {edit}.");
                window.SignIns.Worked(account.Id);
                if (await queued.WaitAsync(TimeSpan.FromSeconds(2)) || tab.State != TabState.Ended || tab.ProcessId != 0 || !tab.NothingSent)
                    throw new InvalidOperationException($"The queued return restarted after {edit}.");
            }
            finally
            {
                window.SignIns.Over(first, true);
                if (tab is not null) window.Close(tab);
                window.Book.Change(_ => original);
            }
        }
        Console.WriteLine("fact RDP return: changes while queued for another sign-in cancelled the wait before sending");
    }

    private static async Task Waiting(MainWindow window)
    {
        var original = window.Book.Now;
        var host = new Host { Id = Guid.NewGuid(), Name = "等候測試", Address = "waiting.invalid" };
        var tab = new RdpTab(window, host);
        try
        {
            window.Book.Change(i => i with { Hosts = [.. i.Hosts, host] });
            window.Add(tab);
            var first = tab.CheckWaitOnly();
            if (first.IsCompleted) throw new InvalidOperationException("The tab did not wait.");
            var stop = tab.Content.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "停止等待");
            stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var soon = TimeSpan.FromSeconds(1);
            if (await first.WaitAsync(soon) || tab.State != TabState.Ended) throw new InvalidOperationException("Stop did not end the wait.");

            var second = tab.CheckWaitOnly();
            if (second.IsCompleted) throw new InvalidOperationException("The next wait did not start.");
            window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => h.Id == host.Id ? h with { Port = 3390 } : h)] });
            if (await second.WaitAsync(soon) || tab.State != TabState.Ended) throw new InvalidOperationException("A wait followed an edit.");
            window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => h.Id == host.Id ? host : h)] });
            var third = tab.CheckWaitOnly();
            if (third.IsCompleted) throw new InvalidOperationException("The last wait did not start.");
            window.Close(tab);
            if (await third.WaitAsync(soon) || tab.ProcessId != 0 || !tab.NothingSent) throw new InvalidOperationException("Closing the tab did not end its wait.");
            Console.WriteLine("fact RDP return: stop, changed destination, close and background notice passed without a connection");
        }
        finally
        {
            window.Close(tab);
            window.Book.Change(_ => original);
        }
    }
}
