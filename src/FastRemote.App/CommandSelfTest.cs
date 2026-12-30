using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>The window of a command with made-up results. Nothing is connected.</summary>
internal static class CommandSelfTest
{
    private static async Task WaitFor(Func<bool> done, Func<int, Task> settle, int limit = 1500)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && watch.ElapsedMilliseconds < limit) await settle(40);
    }

    private sealed class Link(string name, TaskCompletionSource held) : ICommandLink
    {
        public async Task<CommandOutput> Run(string command, TimeSpan limit, CancellationToken stop)
        {
            const string Disk = "檔案系統        容量  已用  可用 已用% 掛載點\n/dev/sda1        40G   12G   26G   32% /\n/dev/sdb1       200G   88G  103G   47% /var\n";
            // The last one is held, so that there is a picture with one still running.
            if (name.EndsWith("05", StringComparison.Ordinal)) await held.Task.WaitAsync(stop);
            return name[^2..] switch
            {
                "03" => new(CommandEnd.Finished, 0, Output: Disk.Replace("88G  103G   47%", "188G    3G   99%")),
                "04" => new(CommandEnd.Finished, 1, Error: "df: /var: \e[31m沒有此一檔案或目錄\e[0m\n\u202e假的\a\n"),
                _ => new(CommandEnd.Finished, 0, Output: Disk),
            };
        }

        public void Dispose() { }
    }

    /// <summary>A refusal in a run marks the account and ends the run; one from a tab ends a run too.</summary>
    private static async Task Refusals(MainWindow window, Account account, Guid[] hosts, Action<bool, string> require, Func<int, Task> settle, Func<Window, string, Button> find, Action<Button> press)
    {
        var good = window.Book.Now;
        foreach (var (fromTab, changed) in new[] { (true, true), (false, false), (true, false) })
        {
            window.Book.Change(_ => good);
            window.SignIns.NewPassword(account.Id);
            await window.RunCommands(hosts);
            var commands = window.Commands!;
            var connected = 0;
            var answer = new TaskCompletionSource<ICommandLink>(TaskCreationOptions.RunContinuationsAsynchronously);
            commands.Connector = (_, stop) => { connected++; return answer.Task.WaitAsync(stop); };
            commands.CommandBox.Text = "true";
            await settle(200);
            press(find(commands, "下一步"));
            await settle(900);
            press(find(commands.OwnedWindows.OfType<Ask>().First(), "在 3 台執行"));
            await settle(200);
            if (changed)
                window.Book.Change(i => i with { Accounts = [.. i.Accounts.Select(a => a.Id == account.Id ? a with { Secret = [2] } : a)] });
            if (fromTab) window.RefuseEverywhere(account, null);
            else answer.SetException(new CommandConnectFailure(CommandProblem.WrongSignIn, signInBegan: true));
            await WaitFor(() => commands.Run is { IsOver: true }, settle);
            var saved = window.Book.Now.Accounts.First(a => a.Id == account.Id);
            require(commands.Run is { IsOver: true } && connected == 1 && saved.Refused == !changed && window.SignIns.IsRefused(account.Id) == !changed
                && (!changed || saved.Secret is [2]),
                $"A refusal {(fromTab ? "from a tab" : "in a run")} does not end the run after one attempt: {connected}.");
            commands.Close();
            await settle(200);
        }
        window.SignIns.NewPassword(account.Id);
    }

    /// <summary>The first step with a large list: how long it takes to open, to click, to choose all and to scroll.</summary>
    private static async Task<string> Large(MainWindow window, Action<bool, string> require, Action<Window, string> save, Func<int, Task> settle)
    {
        var before = window.Book.Now;
        var account = new Account { Id = Guid.NewGuid(), Name = "大量", User = "ops", Protocol = Protocol.Ssh, Secret = [1] };
        var groups = Enumerable.Range(0, 50).Select(i => new Group { Id = Guid.NewGuid(), Name = $"群組 {i:00}", Account = account.Id, Place = i % 10 == 0 ? Place.Production : Place.Test }).ToArray();
        var hosts = Enumerable.Range(0, 1000).Select(i => new Host { Id = Guid.NewGuid(), Name = $"node {i:0000}", Address = $"198.18.{i / 250}.{i % 250 + 1}", Protocol = Protocol.Ssh, Group = groups[i % 50].Id }).ToArray();
        window.Book.Change(_ => new Inventory { Accounts = [account], Groups = groups, Hosts = hosts, Servers = [.. hosts.Take(300).Select(h => new KnownServer(h.Address, 22, "ssh-ed25519", "f"))] });
        window.Book.Change(n => n with { Hosts = [.. n.Hosts.Select(h => h with { Allowed = n.AllowanceFor(h) })] });
        await settle(500);

        async Task<double> Time(Func<Task> act)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await act();
            // What the change asks of the layout is part of the wait.
            window.Commands?.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            return clock.Elapsed.TotalMilliseconds;
        }
        Task<double> Do(Action act) => Time(() => { act(); return Task.CompletedTask; });
        var shown = 0;
        var open = await Time(async () =>
        {
            await window.RunCommands([.. hosts.Select(h => h.Id)]);
            window.Commands!.UpdateLayout();
            shown = window.Commands.GetVisualDescendants().OfType<CheckBox>().Count();
        });
        require(shown > 0, "The rows are not there when the window has opened.");
        var commands = window.Commands!;
        await settle(500);
        var list = commands.GetVisualDescendants().OfType<ItemsControl>().First(c => c.ItemsPanelRoot is VirtualizingStackPanel);
        var scroll = list.FindAncestorOfType<ScrollViewer>()!;
        List<CheckBox> Boxes() => [.. list.GetVisualDescendants().OfType<CheckBox>()];
        Button Find(string start) => commands.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && b.Content is string text && text.StartsWith(start, StringComparison.Ordinal));
        void Press(string start) => Find(start).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        require(Boxes().Count is > 0 and < 60, $"A list of 1000 hosts makes {Boxes().Count} rows.");
        // 300 have a key; those of them in a production group are not checked.
        var usual = hosts.Take(300).Count(h => window.Book.Now.PlaceOf(h) != Place.Production);
        require(commands.Checked.Count == usual, $"Checked at first: {commands.Checked.Count} of {usual}.");
        var first = Boxes().First(b => b.IsEnabled && b.IsChecked == true);
        var click = await Do(() => first.IsChecked = false);
        require(commands.Checked.Count == usual - 1, "A click is not kept.");
        click = Math.Max(click, await Do(() => first.IsChecked = true));
        Press("全不選");
        await settle(100);
        var all = await Do(() => Press("全選"));
        require(commands.Checked.Count == usual && Boxes().Where(b => b.IsEnabled && Avalonia.Automation.AutomationProperties.GetName(b) != "node 0000").Any(b => b.IsChecked == true), "Choosing all is not shown.");
        save(commands, "command-large");

        var longest = 0.0;
        for (var at = 0.0; at < scroll.Extent.Height; at += scroll.Viewport.Height)
            longest = Math.Max(longest, await Do(() => scroll.Offset = new Vector(0, at)));
        longest = Math.Max(longest, await Do(() => scroll.Offset = new Vector(0, 0)));
        longest = Math.Max(longest, await Do(() => scroll.ScrollToEnd()));
        require(Boxes().Any(b => Avalonia.Automation.AutomationProperties.GetName(b) == "node 0999") && Boxes().Count < 60, "The end of the list is not reached.");

        // A change of the list leaves the place, also when a row goes.
        scroll.Offset = new Vector(0, scroll.Extent.Height / 2);
        await settle(300);
        string Top() => Boxes().Where(b => b.IsVisible && b.TranslatePoint(default, scroll) is { Y: >= 0 }).OrderBy(b => b.TranslatePoint(default, scroll)!.Value.Y).Select(b => Avalonia.Automation.AutomationProperties.GetName(b)!).First();
        var (top, offset) = (Top(), scroll.Offset.Y);
        window.Book.Change(n => n with { Hosts = [.. n.Hosts.Where(h => h.Id != hosts[900].Id).Select(h => h.Id == hosts[5].Id ? h with { Name = "renamed" } : h)] });
        await settle(300);
        require(Top() == top && Math.Abs(scroll.Offset.Y - offset) < 100, $"The list moved from {top} to {Top()} when a host was removed.");

        commands.Close();
        await settle(200);
        window.Book.Change(_ => before);
        await settle(300);
        var measured = $"1000 SSH hosts in the window of a command: open {open:0} ms, one click {click:0} ms, choose all {all:0} ms, longest frame while scrolling {longest:0} ms";
        Console.WriteLine(measured);
        require(open < 200 && click < 50 && all < 50 && longest <= 100, $"Too slow: {measured}");
        return measured;
    }

    public static async Task<string> Run(MainWindow window, string folder, Action<bool, string> require, Action<Window, string> save, Func<int, Task> settle)
    {
        var before = window.Book.Now;
        var account = new Account { Id = Guid.NewGuid(), Name = "指令測試", User = "ops", Protocol = Protocol.Ssh, Secret = [1] };
        var production = new Group { Id = Guid.NewGuid(), Name = "正式環境", Place = Place.Production, Account = account.Id };
        var test = new Group { Id = Guid.NewGuid(), Name = "測試環境", Place = Place.Test, Account = account.Id };
        var hosts = Enumerable.Range(1, 9).Select(i => new Host { Id = Guid.NewGuid(), Name = $"web {i:00}", Address = $"192.0.2.{i + 200}", Protocol = Protocol.Ssh, Group = i > 6 ? production.Id : test.Id }).ToArray();
        window.Book.Change(n => n with { Accounts = [.. n.Accounts, account], Groups = [.. n.Groups, production, test], Hosts = [.. n.Hosts, .. hosts] });
        // The sixth has no accepted server, so it is there and cannot be checked.
        window.Book.Change(n => n with
        {
            Servers = [.. n.Servers, .. hosts.Where((_, i) => i != 5).Select(h => new KnownServer(h.Address, 22, "ssh-ed25519", "f"))],
            Hosts = [.. n.Hosts.Select(h => hosts.Any(x => x.Id == h.Id) ? h with { Allowed = n.AllowanceFor(h) } : h)],
        });

        var none = window.RunCommands(null);
        await settle(300);
        require(none.IsCompleted && window.Commands is { Checked.Count: 0 }, "The window from the menu has hosts checked.");
        window.Commands!.Close();
        await settle(200);

        await window.RunCommands([.. hosts.Select(h => h.Id)]);
        await settle(300);
        var commands = window.Commands!;
        require(commands.Checked.Count == 5 && hosts.Skip(6).All(h => !commands.Checked.Contains(h.Id)), $"Checked at first: {commands.Checked.Count}, or a production host.");
        require(!window.HasOtherWindow, "The window of a command counts as a question while it asks none.");
        Button Find(Window from, string start) => from.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && b.Content is string text && text.StartsWith(start, StringComparison.Ordinal));
        void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        commands.CommandBox.Text = "df -h / /var";
        await settle(300);
        save(commands, "command-prepare");
        Press(Find(commands, "全選"));
        require(commands.Checked.Count == 5, "Choosing all takes a production host.");
        Press(Find(commands, "加入正式環境 3 台"));
        require(commands.Checked.Count == 8, "The production hosts were not added.");
        commands.CommandBox.Text = "df -h / /var\u202e\u200b";
        await settle(100);
        require(commands.CommandBox.Text == "df -h / /var", "What cannot be seen stays in the box.");
        commands.CommandBox.Text = "df -h / /var";
        await settle(200);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connected = 0;
        commands.Connector = (target, _) =>
        {
            connected++;
            return Task.FromResult<ICommandLink>(new Link(target.Host.Name, held));
        };
        Press(Find(commands, "下一步"));
        await settle(400);
        var ask = commands.OwnedWindows.OfType<Ask>().FirstOrDefault();
        require(ask is not null && window.HasOtherWindow, "There is no question before the command runs.");
        if (ask is null) return "";
        await settle(500);
        save(ask, "command-ask");
        require(Find(ask, "在 8 台執行，含正式環境 3 台").IsEnabled && ask.FocusManager?.GetFocusedElement() is Button { Content: "取消" }, "The keyboard is not on the button that does nothing.");
        // Enter presses the button with the keyboard, which is the one that does nothing.
        var focused = (Button)ask.FocusManager!.GetFocusedElement()!;
        focused.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = focused });
        await settle(300);
        require(!ask.IsVisible && commands.Run is null && connected == 0, "Enter confirmed the command.");

        Press(Find(commands, "下一步"));
        await settle(900);
        Press(Find(commands.OwnedWindows.OfType<Ask>().First(), "在 8 台執行"));
        await settle(200);
        require(commands.Run is { IsOver: false }, "The command does not run.");
        // Two connections a second.
        require(connected <= 2, $"{connected} connections began at once.");
        for (var i = 0; i < 60 && commands.Run!.Hosts.Count(h => h.State == CommandState.Done) < 7; i++) await settle(100);
        require(commands.Run!.Hosts.Count(h => h.State == CommandState.Done) == 7 && commands.Unfinished == 1, "The others did not finish.");
        await settle(200);
        save(commands, "command-running");
        // Neither window goes away without a word while something runs.
        foreach (var (closing, title) in new (Window, string)[] { (commands, "中斷指令並關閉？"), (window, "連線") })
        {
            closing.Close();
            await settle(400);
            // A second close while the question is open asks no second one.
            if (closing == window)
            {
                window.Close();
                await settle(400);
                require(window.OwnedWindows.OfType<Ask>().Count(w => w.IsVisible) == 1, "A second close asks a second time.");
            }
            var sure = closing.OwnedWindows.OfType<Ask>().FirstOrDefault();
            require(sure is not null && commands.IsVisible && commands.Unfinished == 1 && sure.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains(title) == true), $"Closing did not ask: {title}");
            if (sure is null) return "";
            Press(Find(sure, "取消"));
            await settle(300);
            require(window.IsVisible && commands.IsVisible, "A no closed a window.");
        }
        held.SetResult();
        for (var i = 0; i < 20 && !commands.Run.IsOver; i++) await settle(100);
        await settle(300);
        require(commands.Run.IsOver, "The run is not over.");
        var shown = string.Join('\n', commands.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        require(shown.Contains("6 台結果相同") && shown.Contains("和多數不同的地方") && !shown.Contains('\u202e') && !shown.Contains('\e') && shown.Contains("⟨U+202E⟩"), "The results are not grouped, or output is shown as it came.");
        save(commands, "command-results");

        Press(Find(commands, "再執行一次：失敗的 1 台"));
        await settle(300);
        require(commands.Run is null && commands.Checked.Count == 1 && commands.CommandBox.Text == "df -h / /var", "Running again does not start from the failed hosts and the same command.");
        require(!commands.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && b.Content is string text && text.StartsWith("加入正式環境", StringComparison.Ordinal)),
            "Running the failed ones again offers to add production hosts that did not run.");
        // The window is asked for again: without hosts it only comes up, with hosts they are added.
        await window.RunCommands(null);
        require(commands.Checked.Count == 1 && commands.CommandBox.Text == "df -h / /var", "Bringing the window up changes what is in it.");
        await window.RunCommands([hosts[1].Id, hosts[7].Id]);
        require(commands.Checked.Count == 2 && commands.Checked.Contains(hosts[1].Id) && !commands.Checked.Contains(hosts[7].Id) && commands.CommandBox.Text == "df -h / /var",
            "Hosts that are asked for are not added, or a production host is checked by it.");
        commands.Close();
        await settle(200);
        require(window.Commands is null, "The window is kept after it closed.");
        await Refusals(window, account, [.. hosts.Take(3).Select(h => h.Id)], require, settle, Find, Press);

        // A key file that was fine when the window opened and is not at the question: the host is not left out without a word.
        var key = Path.Combine(folder, "commands-key");
        using (var made = System.Security.Cryptography.RSA.Create(2048)) File.WriteAllText(key, made.ExportRSAPrivateKeyPem());
        var keyed = window.Book.Now with
        {
            // The check of the refusals has left the account marked.
            Accounts = [.. window.Book.Now.Accounts.Select(a => a.Id == account.Id ? a with { Refused = false } : a)],
            Hosts = [.. window.Book.Now.Hosts.Select(h => h.Id == hosts[0].Id ? h with { KeyFile = key } : h)],
        };
        window.Book.Change(_ => keyed with { Hosts = [.. keyed.Hosts.Select(h => h.Id == hosts[0].Id ? h with { Allowed = keyed.AllowanceFor(h) } : h)] });
        await window.RunCommands([hosts[0].Id, hosts[1].Id]);
        commands = window.Commands!;
        await WaitFor(() => commands.Checked.Count == 2 && !commands.CheckingKeys, settle);
        require(commands.Checked.Count == 2, $"With a key file {commands.Checked.Count} of 2 are checked.");
        File.WriteAllText(key, "made up");
        commands.CommandBox.Text = "true";
        await settle(200);
        Press(Find(commands, "下一步"));
        await settle(900);
        require(!commands.OwnedWindows.OfType<Ask>().Any() && commands.Checked.Count == 1
            && commands.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("有 1 台勾選的主機現在不能執行", StringComparison.Ordinal) == true), "A host with a key file that cannot be used is left out without a word.");
        // Put right, it can be checked again in the same window.
        using (var made = System.Security.Cryptography.RSA.Create(2048)) File.WriteAllText(key, made.ExportRSAPrivateKeyPem());
        await window.RunCommands(null);
        await WaitFor(() => !commands.CheckingKeys && commands.GetVisualDescendants().OfType<CheckBox>()
            .Any(b => b.IsEnabled && Avalonia.Automation.AutomationProperties.GetName(b) == hosts[0].Name), settle);
        var row = commands.GetVisualDescendants().OfType<CheckBox>().FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetName(b) == hosts[0].Name);
        require(row is { IsEnabled: true }, "A key file that was put right is not looked at again.");
        if (row is not null) row.IsChecked = true;
        require(commands.Checked.Count == 2, "A host whose key file was put right cannot be checked.");
        commands.Close();
        await settle(200);
        File.Delete(key);
        window.Book.Change(_ => before);
        await Dispatcher.UIThread.InvokeAsync(() => { });
        return await Large(window, require, save, settle);
    }
}
