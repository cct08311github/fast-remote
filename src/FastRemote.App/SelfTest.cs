using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>Opens the windows with made-up hosts, uses them a little and saves pictures. No network, no files of the person.</summary>
internal static class SelfTest
{
    public static HostBook Book()
    {
        var accounts = new Account[] { new() { Id = Guid.NewGuid(), Name = "正式環境維運", User = "ops", Domain = "EXAMPLE", Secret = [1] }, new() { Id = Guid.NewGuid(), Name = "Linux 維運", User = "ops", Protocol = Protocol.Ssh } };
        var groups = new Group[]
        {
            new() { Id = Guid.NewGuid(), Name = "正式環境", Place = Place.Production, Account = accounts[0].Id }, new() { Id = Guid.NewGuid(), Name = "測試環境", Place = Place.Test },
            new() { Id = Guid.NewGuid(), Name = "開發環境", Place = Place.Development }, new() { Id = Guid.NewGuid(), Name = "網路與監控" },
        };
        string[] names = ["報表主機", "資料庫", "網站前端", "檔案伺服器", "排程主機"];
        var hosts = new List<Host>();
        for (var i = 0; i < 100; i++)
            hosts.Add(new Host
            {
                Id = Guid.NewGuid(), Name = $"{names[i % 5]} {i / 5 + 1:00}", Address = $"192.0.2.{i + 10}", Group = groups[i < 38 ? 0 : i < 65 ? 1 : i < 84 ? 2 : 3].Id,
                Protocol = i % 5 is 2 or 4 ? Protocol.Ssh : i % 17 == 16 ? Protocol.Vnc : Protocol.Rdp, Favorite = i is 0 or 1 or 2, Note = i == 7 ? "月底備份" : "",
            });
        return new HostBook(new Inventory { Hosts = hosts, Groups = groups, Accounts = accounts });
    }

    /// <summary>A tab that connects to nothing, to say what a connection would say.</summary>
    private sealed class Probe(MainWindow window, Host host) : Tab(window, host)
    {
        protected override Control Screen { get; } = new Panel();
        public int Connects { get; private set; }
        public int Cancels { get; private set; }
        protected override void CancelAttempt() => Cancels++;
        protected override void ConnectNow() => Connects++;
        public override void TakeKeyboard() { }
        public override void Close() { }
        public Task<bool> Try(Account account, bool waitingForProcess = false) => MayTry(account, () => true, waitingForProcess);
        public void Is(TabState state) => Set(state);
        public void IsRefusedWith(Account tried) => Refuse(tried);
        public bool May(Account account) => MayStillSend(account);
        public async Task<bool> Asks(Account account, Func<bool> isWanted)
        {
            while (!Window.MayAsk(this))
                if (!await WaitToAsk("測試。", account, false, isWanted)) return false;
            return true;
        }
    }

    /// <summary>The notice about an old file stays while it is held, and goes when it has been cleaned.</summary>
    private static void OldFiles(string folder, Action<bool, string> require)
    {
        var files = Directory.CreateDirectory(Path.Combine(folder, "old-files")).FullName;
        var account = new Account { Id = Guid.NewGuid(), Name = "a", User = "u", Secret = [1, 2, 3] };
        var store = new Store(files, new PlainProtection());
        store.Save(new Inventory { Accounts = [account] });
        var backup = Path.Combine(files, "hosts2.backup.json");
        var old = File.ReadAllBytes(backup);
        var book = new HostBook(new Inventory { Accounts = [account] }, store);
        book.Remove(account);
        require(book.Notice is null, "A notice after an ordinary removal.");
        // As a stop between the file and its backup leaves it, and then held by another program.
        File.WriteAllBytes(backup, old);
        using (new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            book.Clean();
            require(book.Notice is not null && book.MayCleanAgain, "No notice about the password that is left.");
        }
        book.Clean();
        require(book.Notice is null && !book.MayCleanAgain, "The notice stays after the old file was cleaned.");
        Directory.Delete(files, true);
    }

    /// <summary>F11 in a terminal, the bar over the picture, and the way back.</summary>
    private static async Task FullScreens(MainWindow window, SshTab tab, Action<bool, string> require, Action<Window, string> save, Func<int, Task> settle)
    {
        // Down twice and up once, as a key that is held a moment: it switches once.
        void F11()
        {
            foreach (var route in new[] { InputElement.KeyDownEvent, InputElement.KeyDownEvent, InputElement.KeyUpEvent })
                tab.View.RaiseEvent(new KeyEventArgs { RoutedEvent = route, Key = Key.F11 });
        }
        var (before, size) = (window.WindowState, tab.Content.Bounds.Size);
        F11();
        await settle(1500);
        save(window, "full-screen");
        tab.View.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Space, KeyModifiers = KeyModifiers.Control | KeyModifiers.Alt });
        require(!window.SearchBox.IsOpen, "AltGr+Space in a terminal opened search.");
        // What is shown anew, as at every report of a connection, keeps its buttons: a click on one can be under way.
        List<Button> Buttons() => [.. window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible)];
        var buttons = Buttons();
        window.Select(tab);
        await settle(100);
        require(buttons.Count > 0 && buttons.SequenceEqual(Buttons()), "A button of full screen was made anew.");
        require(window.FullScreen == FullScreenMode.OneMonitor && window.WindowState == WindowState.FullScreen, "F11 did not make the window full screen.");
        require(tab.Content.Bounds.Width > size.Width && tab.Content.Bounds.Width >= window.Bounds.Width - 1, "The picture does not take the whole width in full screen.");
        require(tab.Content.TranslatePoint(default, window) is { Y: >= FullScreenRule.BarHeight }, "The bar of full screen is not above the picture.");
        F11();
        await settle(1500);
        require(window.FullScreen == FullScreenMode.Off && window.WindowState == before, "F11 did not give the window back.");
        require(Math.Abs(tab.Content.Bounds.Width - size.Width) < 2 && Math.Abs(tab.Content.Bounds.Height - size.Height) < 2, "The picture does not have its size again after full screen.");
    }

    /// <summary>The places that the checks with a real connection click are found in the real window.</summary>
    private static void Places(MainWindow window, Tab[] tabs, Action<bool, string> require)
    {
        foreach (var tab in tabs)
            require(window.HeadOf(tab) is { Bounds.Width: > 30 } && CheckPlaces.IsOnHead(window, tab, CheckPlaces.OnHead(window, tab)), "The head of a tab is not where the checks click it.");
        require(CheckPlaces.Harmless(window).Any(place => CheckPlaces.IsHarmless(window, place)), "There is no harmless place in the window for the checks to click.");
    }

    /// <summary>A tab in a window of its own, and the two ways back.</summary>
    private static async Task OwnWindow(MainWindow window, SshTab tab, Tab other, Action<bool, string> require, Action<Window, string> save, Func<int, Task> settle)
    {
        TabWindow? Apart() => TopLevel.GetTopLevel(tab.Content) as TabWindow;
        var view = tab.View;
        foreach (var byClosing in new[] { false, true })
        {
            window.Detach(tab);
            await settle(600);
            var apart = Apart();
            require(apart is not null && window.Front == apart && window.Current == tab && ReferenceEquals(tab.View, view), "The tab is not in a window of its own, or was made anew.");
            require(other.Content.IsVisible && TopLevel.GetTopLevel(other.Content) == window, "The main window does not show another tab.");
            if (apart is null) return;
            if (!byClosing) save(apart, "own-window");
            // F11 there is for that window alone.
            foreach (var full in new[] { true, false })
            {
                tab.View.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F11 });
                tab.View.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.F11 });
                await settle(1500);
                require(apart.WindowState == WindowState.FullScreen == full && window.FullScreen == FullScreenMode.Off, "F11 in a window of one tab did not toggle the full screen of that window alone.");
            }
            window.Select(other);
            require(window.Current == other && window.Front == window && TopLevel.GetTopLevel(tab.Content) == apart, "Choosing a tab of the main window does not put it in front.");
            if (byClosing) apart.Close();
            else window.Return(tab);
            await settle(600);
            require(TopLevel.GetTopLevel(tab.Content) == window && window.Current == tab && tab.Content.IsVisible && !apart.IsVisible, "The tab did not come back into the main window.");
        }
    }

    /// <summary>The window over all monitors and back. A computer with one monitor is not offered it.</summary>
    private static async Task AllMonitors(MainWindow window, SshTab tab, Action<bool, string> require, Func<int, Task> settle)
    {
        var (state, size) = (window.WindowState, tab.Content.Bounds.Size);
        if (window.Screens.All.Count < 2)
        {
            window.SpreadOverAll();
            require(window.FullScreen == FullScreenMode.Off, "One monitor was spread over.");
        }
        window.SpreadForChecks();
        await settle(1500);
        require(window.FullScreen == FullScreenMode.AllMonitors && window.WindowState == WindowState.Normal && tab.Content.Bounds.Width > size.Width, "The window was not spread over the monitors.");
        window.ToggleFullScreen();
        await settle(1500);
        require(window.FullScreen == FullScreenMode.Off && window.WindowState == state && window.WindowDecorations == WindowDecorations.Full
            && Math.Abs(tab.Content.Bounds.Width - size.Width) < 2 && Math.Abs(tab.Content.Bounds.Height - size.Height) < 2, "The window does not have its old place again after all monitors.");
    }

    /// <summary>For made-up lists only.</summary>
    private sealed class PlainProtection : IProtection
    {
        public byte[] Protect(byte[] data, string purpose) => [.. data];
        public byte[] Open(byte[] secret, string purpose) => [.. secret];
    }

    /// <summary>A refused password stops the other attempts that are under way with it, and no others.</summary>
    private static void Refusal(MainWindow window, Action<bool, string> require)
    {
        var (before, front) = (window.Book.Now, window.Current!);
        var accounts = Enumerable.Range(0, 2).Select(i => new Account { Id = Guid.NewGuid(), Name = $"拒絕 {i}", User = "ops", Protocol = Protocol.Ssh, Secret = [1] }).ToArray();
        var hosts = Enumerable.Range(0, 5).Select(i => new Host { Id = Guid.NewGuid(), Name = $"拒絕 {i}", Address = "192.0.2.1", Protocol = Protocol.Ssh, Account = accounts[i == 4 ? 1 : 0].Id }).ToArray();
        window.Book.Change(n => n with { Accounts = [.. n.Accounts, .. accounts], Hosts = [.. n.Hosts, .. hosts] });
        window.Book.Change(n => n with { Hosts = [.. n.Hosts.Select(h => hosts.Any(x => x.Id == h.Id) ? h with { Allowed = n.AllowanceFor(h) } : h)] });
        var tabs = hosts.Select(h => new Probe(window, window.Book.Now.Hosts.Single(n => n.Id == h.Id))).ToArray();
        foreach (var tab in tabs) window.Add(tab);
        // Within the time in which a password that has worked counts as good, so all of them start together.
        window.SignIns.Worked(accounts[0].Id);
        window.SignIns.Worked(accounts[1].Id);
        foreach (var (tab, i) in tabs.Select((tab, i) => (tab, i)))
        {
            require(tab.Try(accounts[i == 4 ? 1 : 0]) is { IsCompletedSuccessfully: true, Result: true }, "A password that has worked is waited for.");
            tab.Is(i == 1 ? TabState.Connected : TabState.Connecting);
        }
        tabs[0].IsRefusedWith(accounts[0]);
        require(tabs[2] is { State: TabState.Ended, Cancels: 1, NothingSent: false } && tabs[3] is { State: TabState.Ended, Cancels: 1 }, "Attempts with a refused password go on.");
        require(tabs[2].CardText.Contains("可能已經送出", StringComparison.Ordinal), "The card claims that nothing was sent.");
        require(tabs[0] is { State: TabState.Connecting, Cancels: 0 } && tabs[1] is { State: TabState.Connected, Cancels: 0 } && tabs[4] is { State: TabState.Connecting, Cancels: 0 }, "A tab is stopped that the refusal says nothing about.");

        // A password typed since is another one.
        var next = accounts[0] with { Secret = [2] };
        window.Book.Put(next);
        window.SignIns.NewPassword(next.Id);
        window.SignIns.Worked(next.Id);
        require(tabs[3].Try(next) is { IsCompletedSuccessfully: true, Result: true }, "The new password may not be tried.");
        tabs[3].Is(TabState.Connecting);
        tabs[0].IsRefusedWith(accounts[0]);
        require(tabs[3] is { State: TabState.Connecting, Cancels: 1 }, "A refusal of the old password stops an attempt with the new one.");

        foreach (var tab in tabs) window.Close(tab);
        window.Select(front);
        window.Book.Change(_ => before);
    }

    /// <summary>A question in a window of its own only comes for the tab in front, when nothing else is open.</summary>
    private static async Task Questions(MainWindow window, Action<bool, string> require)
    {
        var (before, front) = (window.Book.Now, window.Current!);
        var account = new Account { Id = Guid.NewGuid(), Name = "詢問", User = "ops", Protocol = Protocol.Ssh, Secret = [1] };
        var hosts = Enumerable.Range(0, 2).Select(i => new Host { Id = Guid.NewGuid(), Name = $"詢問 {i}", Address = "192.0.2.1", Protocol = Protocol.Ssh, Account = account.Id }).ToArray();
        window.Book.Change(n => n with { Accounts = [.. n.Accounts, account], Hosts = [.. n.Hosts, .. hosts] });
        window.Book.Change(n => n with { Hosts = [.. n.Hosts.Select(h => h.Account == account.Id ? h with { Allowed = n.AllowanceFor(h) } : h)] });
        var tabs = hosts.Select(h => new Probe(window, window.Book.Now.Hosts.Single(n => n.Id == h.Id))).ToArray();
        foreach (var tab in tabs) window.Add(tab);
        window.Select(front);
        static async Task<bool> Ends(Task<bool> wait) => await Task.WhenAny(wait, Task.Delay(2000)) == wait;

        // It holds the first turn, as with the question about a new server.
        require(await tabs[0].Try(account), "The first tab may not sign in.");
        var other = tabs[1].Try(account);
        var asks = tabs[0].Asks(account, () => true);
        require(!asks.IsCompleted && tabs[0].IsWaitingForAnswer && tabs[0].CardText.StartsWith("需要您回答", StringComparison.Ordinal) && window.Current == front, "A tab behind does not wait with its question.");
        require(await Ends(other) && other.Result, "The other tabs wait for a question that nobody sees.");
        window.Select(tabs[0]);
        require(await Ends(asks) && asks.Result, "The question does not come when its tab is chosen.");

        var dialog = new TrialWindow();
        dialog.Show(window);
        asks = tabs[0].Asks(account, () => true);
        await Task.Delay(250);
        require(!asks.IsCompleted, "A question comes on top of another window.");
        dialog.Close();
        require(await Ends(asks) && asks.Result, "The question does not come when the other window is closed.");
        window.Find();
        require(!window.MayAsk(tabs[0]), "A question may come while the person searches.");
        window.SearchBox.Hide();

        window.Select(front);
        var wanted = true;
        asks = tabs[0].Asks(account, () => wanted);
        wanted = false;
        require(await Ends(asks) && !asks.Result, "A cancelled attempt goes on waiting.");
        asks = tabs[0].Asks(account, () => true);
        window.Book.Remove(tabs[0].Host);
        require(await Ends(asks) && !asks.Result && tabs[0].State == TabState.Ended, "A deleted host goes on waiting.");
        asks = tabs[1].Asks(account, () => true);
        var connects = tabs[1].Connects;
        window.Book.Put(tabs[1].Host with { Address = "192.0.2.2" });
        // Signed in attempts are cancelled by the change itself, others start again.
        require(await Ends(asks) && !asks.Result && (tabs[1].State == TabState.Ended || tabs[1].Connects > connects), "A changed host is asked about as it was.");

        foreach (var tab in tabs) window.Close(tab);
        window.Book.Change(_ => before);
    }

    /// <summary>Which tab may send a saved password, and which results count for it.</summary>
    private static async Task FirstTurns(MainWindow window, Action<bool, string> require)
    {
        var before = window.Book.Now;
        // Each case has an account of its own, so that nothing is left over from the one before.
        (Account, Probe[]) Make(string? keyFile = null)
        {
            var account = new Account { Id = Guid.NewGuid(), Name = "先後", User = "ops", Protocol = Protocol.Ssh, Secret = [1] };
            var hosts = Enumerable.Range(0, 3).Select(i => new Host { Id = Guid.NewGuid(), Name = $"先後 {i}", Address = "192.0.2.1", Protocol = Protocol.Ssh, Account = account.Id, KeyFile = i == 0 ? keyFile : null }).ToArray();
            window.Book.Change(n => n with { Accounts = [.. n.Accounts, account], Hosts = [.. n.Hosts, .. hosts] });
            window.Book.Change(n => n with { Hosts = [.. n.Hosts.Select(h => h.Account == account.Id ? h with { Allowed = n.AllowanceFor(h) } : h)] });
            return (account, [.. hosts.Select(h => new Probe(window, window.Book.Now.Hosts.Single(n => n.Id == h.Id)))]);
        }
        // Every wait ends, so that a mistake fails instead of hanging.
        static async Task<bool> GoesOn(Task<bool> attempt) => await Task.WhenAny(attempt, Task.Delay(2000)) == attempt && await attempt;
        static async Task<bool> Waits(Task<bool> attempt) => await Task.WhenAny(attempt, Task.Delay(200)) != attempt;
        Account NewPassword(Account old)
        {
            var next = old with { Secret = [2] };
            window.Book.Put(next);
            window.SignIns.NewPassword(next.Id);
            return next;
        }

        var (account, tabs) = Make(keyFile: "key");
        require(await GoesOn(tabs[0].Try(account)), "The first tab may not sign in.");
        var (second, third) = (tabs[1].Try(account), tabs[2].Try(account));
        require(await Waits(second), "The second tab does not wait for the first.");
        tabs[0].Is(TabState.Connected);
        // Either of the two can get the next turn, but only one of them.
        var won = await Task.WhenAny(second, third, Task.Delay(2000)) == third ? 2 : 1;
        var (winner, other) = won == 1 ? (second, third) : (third, second);
        require(await GoesOn(winner), "After a sign-in with a key file the next tab does not get its turn.");
        require(await Waits(other), "A sign-in with a key file counts as proof of the password.");
        tabs[won].Is(TabState.Connected);
        require(await GoesOn(other), "The last tab does not go on.");

        (account, tabs) = Make();
        require(await GoesOn(tabs[0].Try(account)), "The first tab may not sign in.");
        (second, third) = (tabs[1].Try(account), tabs[2].Try(account));
        require(await Waits(second) && await Waits(third), "The other tabs do not wait for the first.");
        tabs[0].Is(TabState.Connected);
        require(await GoesOn(second) && await GoesOn(third), "After the password has worked the others do not go on.");

        // Closing while the process is being prepared releases the turn. The next tab still has to prove the password.
        (account, tabs) = Make();
        window.Add(tabs[0]);
        require(await GoesOn(tabs[0].Try(account, waitingForProcess: true)) && tabs[0].NothingSent,
            "An attempt waiting for its process is counted as sent.");
        second = tabs[1].Try(account);
        require(await Waits(second), "The second tab did not wait for the one preparing a process.");
        window.Close(tabs[0]);
        require(await GoesOn(second) && window.SignIns.IsFirst(account.Id, tabs[1]) && !tabs[1].NothingSent,
            "The next tab did not get the first turn after the close.");
        tabs[1].Is(TabState.Ended);

        // The person types a new password while a sign-in with the old one is under way.
        (account, tabs) = Make();
        require(await GoesOn(tabs[0].Try(account)), "The first tab may not sign in.");
        var changed = NewPassword(account);
        require(await GoesOn(tabs[1].Try(changed)), "A new password does not get a first tab of its own.");
        tabs[0].Is(TabState.Connected);
        third = tabs[2].Try(changed);
        require(await Waits(third), "Success with the old password counts for the new one.");
        tabs[1].Is(TabState.Ended);
        require(await Task.WhenAny(third, Task.Delay(2000)) == third && !await third, "A tab goes on although nobody knows about the password.");

        (account, tabs) = Make();
        require(await GoesOn(tabs[0].Try(account)), "The first tab may not sign in.");
        changed = NewPassword(account);
        tabs[0].IsRefusedWith(account);
        tabs[0].Is(TabState.Ended);
        require(!window.SignIns.IsRefused(account.Id) && !window.Book.Now.Accounts.Single(a => a.Id == account.Id).Refused, "A refusal of the old password counts for the new one.");
        require(await GoesOn(tabs[1].Try(changed)), "The new password may not be tried.");
        // The same password in a list that has been written again.
        window.Book.Put(changed with { Secret = [2] });
        tabs[1].IsRefusedWith(changed);
        tabs[1].Is(TabState.Ended);
        require(window.SignIns.IsRefused(account.Id) && window.Book.Now.Accounts.Single(a => a.Id == account.Id).Refused, "A refused password is not marked.");

        // Refused while no tab was first, for example while the question whether to send the password was open.
        (account, tabs) = Make();
        window.Refuse(account.Id);
        require(!await GoesOn(tabs[0].Try(account)) && tabs[0].State == TabState.Ended, "A refused password is sent.");
        var next = tabs[1].Try(account);
        require(await Task.WhenAny(next, Task.Delay(2000)) == next && !await next, "The tab after one with a refused password is left waiting.");

        // An address that was changed since the tab was made gets no saved password, also when no other tab is waited for.
        (account, tabs) = Make();
        window.Book.Put(tabs[0].Host with { Address = "192.0.2.3" });
        require(!await GoesOn(tabs[0].Try(account)), "A saved password goes to the address from before.");

        // A change while the attempt is under way cancels it.
        (account, tabs) = Make();
        require(await GoesOn(tabs[0].Try(account)), "The first tab may not sign in.");
        tabs[0].Is(TabState.Connecting);
        window.Book.Put(account with { User = "other" });
        tabs[0].ListChanged();
        require(tabs[0].State == TabState.Ended, "An attempt goes on although the user name of its account was changed.");

        // A sign-in ends without a clear answer. Only a really new password is tried without the person.
        foreach (var (what, change, connects) in new (string, Action<Account, Host>, int)[]
        {
            ("the account was saved again", (a, _) => window.Book.Put(a with { Name = "改名" }), 0),
            ("the address was edited", (_, h) => window.Book.Put(h with { Address = "192.0.2.2" }), 0),
            ("the password was changed", (a, _) => window.Book.Put(a with { Secret = [2] }), 1),
        })
        {
            (account, tabs) = Make();
            require(await GoesOn(tabs[0].Try(account)), "The first tab may not sign in.");
            second = tabs[1].Try(account);
            require(await Waits(second), "The second tab does not wait for the first.");
            change(account, tabs[1].Host);
            tabs[0].Is(TabState.Ended);
            require(await Task.WhenAny(second, Task.Delay(2000)) == second && !await second && tabs[1].Connects == connects, $"After an unclear sign-in, when {what}, the waiting tab connects {tabs[1].Connects} times.");
        }

        (account, tabs) = Make();
        require(tabs[0].May(account), "An unchanged password may not be sent.");
        window.Book.Put(account with { Secret = [2] });
        require(!tabs[1].May(account) && tabs[1] is { State: TabState.Ended, NothingSent: true }, "A password that was changed is still sent.");
        (account, tabs) = Make();
        window.Refuse(account.Id);
        require(!tabs[0].May(account) && tabs[0] is { State: TabState.Ended, NothingSent: true }, "A password that was refused is still sent.");

        window.Book.Change(_ => before);
    }

    /// <summary>A file that is never read to its end.</summary>
    private sealed class Endless : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    /// <summary>Many hosts from one paste and one file.</summary>
    private static async Task<string> Many(MainWindow window, Action<bool, string> require, Action<Window, string> save, Func<int, Task> settle)
    {
        var before = window.Book.Now;
        static T Named<T>(Window from, string name) where T : Control => from.GetVisualDescendants().OfType<T>().First(c => Avalonia.Automation.AutomationProperties.GetName(c) == name);
        static Button Labelled(Window from, string text) => from.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == text);
        static void Press(Button button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        static bool Says(Window from, string text) => from.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.Contains(text, StringComparison.Ordinal) == true);

        var into = before.Groups[3].Id;
        var many = new ManyWindow(window, into);
        many.Show(window);
        await settle(300);
        Named<TextBox>(many, "貼上清單").Text = string.Join("\n", Enumerable.Range(1, 18).Select(i => $"備援主機 {i:00}\t198.51.100.{i}")) + "\n報表主機 01\t192.0.2.10\n打錯的\t不是位址\n";
        await settle(600);
        save(many, "many-paste");
        require(Says(many, "將加入 18 台，略過 2 台") && Says(many, "清單裡已經有") && Says(many, "位址或連線方式讀不出來"), "The preview of the pasted lines is wrong.");
        var list = Named<ListBox>(many, "預覽清單，空白鍵選取或取消一列");
        // The two that are left out come first.
        list.SelectedIndex = 2;
        list.ContainerFromIndex(2)!.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Space });
        require(Says(many, "將加入 17 台，略過 3 台"), "Space does not leave a line out.");
        // While a newer preview is on its way, a row of the old one does not offer the button again.
        var pasted = Named<TextBox>(many, "貼上清單");
        var text = pasted.Text;
        pasted.Text = text + "再一台\t198.51.100.30\n";
        // The box says that its text changed only after this.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        list.ContainerFromIndex(2)!.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Space });
        require(!Labelled(many, "加入").IsEnabled, "A line that is toggled offers to add from a preview that is out of date.");
        pasted.Text = text;
        await settle(600);
        list.SelectedIndex = 2;
        list.ContainerFromIndex(2)!.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Space });
        Press(Labelled(many, "加入"));
        await settle(200);
        var added = window.Book.Now.Hosts.Where(h => before.Hosts.All(o => o.Id != h.Id)).ToList();
        require(!many.IsVisible && added.Count == 17 && added.All(h => h.Group == into && h.Allowed is null && !window.Book.Now.SettingsOf(h).Clipboard.Value), $"Saving added {added.Count} hosts, or not as hosts that share nothing.");

        // A long list stays quick to move through.
        many = new ManyWindow(window);
        many.Show(window);
        await settle(300);
        Named<TextBox>(many, "貼上清單").Text = string.Join("\n", Enumerable.Range(0, 1000).Select(i => $"主機 {i}\t198.18.{i / 250}.{i % 250 + 1}"));
        await settle(800);
        list = Named<ListBox>(many, "預覽清單，空白鍵選取或取消一列");
        require(Says(many, "將加入 1000 台") && list.GetRealizedContainers().Count() is > 0 and < 40, $"A list of 1000 lines makes {list.GetRealizedContainers().Count()} rows.");
        var longest = 0.0;
        for (var i = 0; i < 1000; i += 37)
        {
            var one = System.Diagnostics.Stopwatch.StartNew();
            list.ScrollIntoView(i);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            longest = Math.Max(longest, one.Elapsed.TotalMilliseconds);
        }
        require(longest < 250, $"A step through 1000 lines takes {longest:0} ms.");

        // One file, and one that is given up.
        const string rdg = "<RDCMan><file><properties><name>辦公室</name></properties><group><properties><name>資料庫</name></properties>"
            + "<server><properties><displayName>帳務資料庫</displayName><name>198.51.100.40</name></properties><logonCredentials inherit=\"None\"><userName>sa</userName><password>not-read</password></logonCredentials></server>"
            + "<server><properties><name>192.0.2.10</name></properties></server><server><properties><name>不是位址</name></properties></server></group>"
            + "<server><properties><name>files.example.local</name></properties></server></file></RDCMan>";
        Named<RadioButton>(many, "選擇檔案").IsChecked = true;
        await settle(200);
        await many.Read([("辦公室.rdg", () => Task.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(rdg))))]);
        await settle(300);
        save(many, "many-file");
        require(Says(many, "將加入 2 台，略過 2 台") && Says(many, "密碼不會匯入"), "The preview of the file is wrong.");
        var reading = many.Read([("大.rdg", () => Task.FromResult<Stream>(new Endless()))]);
        await settle(100);
        Press(Labelled(many, "取消讀取"));
        require(await Task.WhenAny(reading, Task.Delay(2000)) == reading && Says(many, "已取消讀取"), "Reading a file cannot be ended.");
        reading = many.Read([("大.rdg", () => Task.FromResult<Stream>(new Endless()))]);
        await settle(100);
        Named<RadioButton>(many, "名稱規則").IsChecked = true;
        await settle(100);
        Named<RadioButton>(many, "選擇檔案").IsChecked = true;
        await settle(100);
        require(await Task.WhenAny(reading, Task.Delay(2000)) == reading && Says(many, "已取消讀取") && !Says(many, "讀取中"), "Changing the way while reading leaves it as if it were still reading.");
        await many.Read([.. Enumerable.Range(0, Import.MostFiles + 1).Select(i => ($"{i}.rdg", (Func<Task<Stream>>)(() => Task.FromResult<Stream>(new Endless()))))]);
        await settle(100);
        require(Says(many, "一次最多選"), "Too many files are not refused in plain words.");
        reading = many.Read([("大.rdg", () => Task.FromResult<Stream>(new Endless()))]);
        await settle(100);
        many.Close();
        require(await Task.WhenAny(reading, Task.Delay(2000)) == reading, "Closing the window does not end the reading.");
        window.Book.Change(_ => before);
        return $"longest step through 1000 lines {longest:0} ms";
    }

    /// <summary>Several hosts chosen in the side list, with a list of 1000.</summary>
    /// <summary>A host whose saved password may be sent, opened with another account instead.</summary>
    private static async Task AnotherAccount(MainWindow window, Action<bool, string> require, Action<Window, string> save, Func<int, Task> settle)
    {
        var before = window.Book.Now;
        var account = new Account { Id = Guid.NewGuid(), Name = "存好的", User = "saved", Protocol = Protocol.Ssh, Secret = [1, 2, 3] };
        var host = new Host { Id = Guid.NewGuid(), Name = "別的帳號", Address = "127.0.0.1", Port = 1, Protocol = Protocol.Ssh, Account = account.Id };
        window.Book.Change(n => n with { Accounts = [.. n.Accounts, account], Hosts = [.. n.Hosts, host] });
        window.Book.Change(n => n with { Hosts = [.. n.Hosts.Select(h => h.Id == host.Id ? h with { Allowed = n.AllowanceFor(h) } : h)] });
        var listed = window.Book.Now;
        require(listed.MaySendPassword(listed.Hosts.Single(h => h.Id == host.Id)), "The made-up host may not get its saved password.");
        window.Activate();
        _ = window.OpenAs(host);
        await settle(800);
        var tab = window.Tabs.Single(t => t.Host.Id == host.Id);
        PasswordWindow? Question() => window.OwnedWindows.OfType<PasswordWindow>().SingleOrDefault();
        var question = Question();
        require(question is not null, "With another account nothing is asked, so the saved password would be used.");
        require(!tab.UsesSavedPassword, "With another account the attempt still holds the saved password.");
        if (question is not null)
        {
            var boxes = question.GetVisualDescendants().OfType<TextBox>().ToArray();
            (boxes[0].Text, boxes[1].Text) = ("otherperson", "made-up");
            Press(question, "連線");
            await settle(1500);
            require(tab.Typed == "otherperson" && window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "帳號 otherperson"), "The tab does not say which account it uses.");
            save(window, "another");
            var now = window.Book.Now;
            require(now.Accounts.SequenceEqual(listed.Accounts) && now.Hosts.SequenceEqual(listed.Hosts) && !window.Book.Undo.Can, "Something of the typed account is in the list.");
            tab.Connect();
            await settle(800);
            var again = Question();
            require(again?.GetVisualDescendants().OfType<TextBox>().Select(b => b.Text ?? "").SequenceEqual(["otherperson", ""]) == true, "A reconnect does not ask for the password again.");
            again?.Close();
            await settle(300);
        }
        window.Close(tab);
        window.Book.Change(_ => before);
        await settle(200);
    }

    private static void Press(Window window, string title) => window.GetVisualDescendants().OfType<Button>()
        .First(b => b.Content as string == title || (b.Content as TextBlock)?.Text == title).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    private static async Task<string> Several(MainWindow window, Action<bool, string> require, Action<Window, string> save, Func<int, Task> settle)
    {
        var before = window.Book.Now;
        var extra = Enumerable.Range(0, 900).Select(i => new Host { Id = Guid.NewGuid(), Name = $"大量 {i:000}", Address = $"198.18.{i / 250}.{i % 250 + 1}", Group = before.Groups[3].Id }).ToArray();
        window.Book.Change(n => n with { Hosts = [.. n.Hosts, .. extra] });
        var sidebar = window.GetVisualDescendants().OfType<Sidebar>().Single();
        var list = sidebar.GetVisualDescendants().OfType<ListBox>().Single();
        async Task<double> Time(Action act)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            act();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            return clock.Elapsed.TotalMilliseconds;
        }
        await settle(300);
        list.SelectedIndex = 0;
        list.ContainerFromIndex(0)!.Focus();
        var all = await Time(() => list.ContainerFromIndex(0)!.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.A, KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control }));
        require(sidebar.Chosen.Count == 1000, $"Ctrl+A chooses {sidebar.Chosen.Count} hosts.");
        await settle(200);
        save(window, "several");
        var half = sidebar.Chosen.Take(500).ToArray();
        var into = before.Groups[1].Id;
        var move = await Time(() => window.Book.Step("搬移 500 台主機", i => i.Moved(half, [], into)));
        require(window.Book.Now.Hosts.Count(h => half.Contains(h.Id) && h.Group == into) == 500 && sidebar.Chosen.Count == 1000, $"After moving 500, {sidebar.Chosen.Count} are chosen.");
        var ask = await Time(() => window.Book.TakenBack());
        var undone = await Time(window.Book.TakeBack);
        require(window.Book.Now.Hosts.Count(h => h.Group == into) == before.Hosts.Count(h => h.Group == into), "Taking back the move of 500 leaves some moved.");
        window.Find();
        await settle(300);
        var box = window.SearchBox.GetVisualDescendants().OfType<TextBox>().First();
        var search = await Time(() => box.Text = "大量 12");
        window.SearchBox.Hide();
        require(all < 100 && move < 100 && search < 100 && ask < 100 && undone < 100, $"Too slow with 1000 hosts: all {all:0}, move {move:0}, search {search:0}, ask {ask:0}, undo {undone:0} ms.");
        window.Book.Change(_ => before);
        await settle(300);

        // With the pointer, with two of three hosts chosen: one of the two is dragged, then the third.
        Group one = new() { Id = Guid.NewGuid(), Name = "甲" }, two = new() { Id = Guid.NewGuid(), Name = "乙" };
        var three = Enumerable.Range(1, 3).Select(i => new Host { Id = Guid.NewGuid(), Name = $"拖我 {i}", Address = $"192.0.2.{i}", Group = one.Id }).ToArray();
        window.Book.Change(_ => new Inventory { Groups = [one, two], Hosts = three });
        await settle(300);
        using var pointer = new Avalonia.Input.Pointer(1, PointerType.Mouse, true);
        var held = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        var let = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased);
        Point On(Guid id) => list.ContainerFromIndex(sidebar.RowOf(id))!.TranslatePoint(new Point(60, 14), window)!.Value;
        bool Says(string text) => sidebar.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text);
        async Task Drag(Guid host, Point goal, bool giveUp, Guid[] carried, string? picture = null)
        {
            list.SelectedItems!.Clear();
            list.Selection.Select(sidebar.RowOf(three[0].Id));
            list.Selection.Select(sidebar.RowOf(three[1].Id));
            var source = list.ContainerFromIndex(sidebar.RowOf(host))!.GetVisualDescendants().OfType<Border>().First(x => x.Child is DockPanel);
            var start = On(host);
            source.RaiseEvent(new PointerPressedEventArgs(source, pointer, window, start, 0, held, KeyModifiers.None));
            source.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, source, pointer, window, goal, 0, held, KeyModifiers.None));
            await settle(100);
            require(sidebar.Chosen.Order().SequenceEqual(carried.Order()) && Says($"搬移 {carried.Length} 台（Esc 取消）"), $"While {carried.Length} are dragged, {sidebar.Chosen.Count} are shown.");
            if (picture is not null) save(window, picture);
            window.Book.Change(n => n with { Groups = [.. n.Groups] });
            await settle(100);
            require(Says($"搬移 {carried.Length} 台（Esc 取消）"), "A change of the list takes away what is dragged.");
            if (giveUp) list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            list.RaiseEvent(new PointerReleasedEventArgs(list, pointer, window, goal, 0, let, KeyModifiers.None, MouseButton.Left));
            await settle(100);
            require(Says($"搜尋 {window.Book.Now.Hosts.Count} 台主機") && !Says($"搬移 {carried.Length} 台（Esc 取消）"), "The search hint did not return after dragging.");
        }
        Guid[] both = [three[0].Id, three[1].Id], third = [three[2].Id];
        int In(Guid group) => window.Book.Now.Hosts.Count(h => h.Group == group);
        await Drag(three[0].Id, On(two.Id), true, both, "drag");
        require(In(two.Id) == 0 && sidebar.Chosen.Order().SequenceEqual(both.Order()), "Esc does not give up a drag, or not with the choice as it was.");
        await Drag(three[2].Id, On(two.Id), true, third);
        require(In(two.Id) == 0 && sidebar.Chosen.Order().SequenceEqual(both.Order()), "After a drag of another row the choice is not put back.");
        // In the margin beside a row is no target, and not the top either.
        await Drag(three[0].Id, list.TranslatePoint(new Point(3, list.ContainerFromIndex(sidebar.RowOf(two.Id))!.Bounds.Height), window)!.Value, false, both);
        require(In(one.Id) == 3, "Letting go beside the rows moved something.");
        await Drag(three[2].Id, On(two.Id), false, third);
        require(In(two.Id) == 1 && In(one.Id) == 2, "Dragging a row that is not chosen moves others than it.");
        window.Book.Change(n => n with { Hosts = three });
        await settle(200);
        await Drag(three[0].Id, On(two.Id), false, both);
        require(In(two.Id) == 2 && In(one.Id) == 1, "Dragging one of two chosen rows does not move the two.");
        await Drag(three[2].Id, list.TranslatePoint(new Point(60, list.Bounds.Height - 40), window)!.Value, false, third);
        require(window.Book.Now.Hosts.Single(h => h.Id == three[2].Id).Group is null, "Letting go below the last row does not move to the top.");
        sidebar.Drop([], two.Id, one.Id);
        await settle(100);
        require(window.Book.Now.Groups.Single(g => g.Id == two.Id).Parent == one.Id, "A dropped group does not move.");
        sidebar.Drop([], one.Id, two.Id);
        require(window.Book.Now.Groups.Single(g => g.Id == one.Id).Parent is null, "A group went into one of its own.");
        window.Book.Change(_ => before);
        await settle(300);

        // Recent hosts, tags and rule groups: only those that have something, and shut at first.
        var rows0 = list.ItemCount;
        var tagged = before.Hosts[3];
        var rule = new SmartGroup { Id = Guid.NewGuid(), Name = "SSH 主機", Protocol = Protocol.Ssh };
        window.Book.Change(n => (n with
        {
            Hosts = [.. n.Hosts.Select(h => h.Id == tagged.Id ? h with { Tags = ["備份"] } : h)],
            SmartGroups = [rule, new SmartGroup { Id = Guid.NewGuid(), Name = "空的", Text = "沒有這種主機" }],
        }).Visited(tagged.Id, DateTimeOffset.UtcNow));
        await settle(300);
        require(list.ItemCount == rows0 + 3, $"The three sections add {list.ItemCount - rows0} rows.");
        foreach (var section in new[] { Sidebar.Recents, Sidebar.Tagged, Sidebar.Ruled })
        {
            list.SelectedItems!.Clear();
            var at = sidebar.RowOf(section);
            list.ScrollIntoView(at);
            await settle(100);
            list.SelectedIndex = at;
            list.ContainerFromIndex(at)!.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await settle(150);
        }
        bool Shows(string text) => list.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text);
        require(Shows("備份") && Shows("SSH 主機") && !Shows("空的"), "Tags or rule groups are not shown as they should be.");
        save(window, "sections");
        var editor = new RuleWindow(window, rule);
        editor.Show(window);
        await settle(300);
        save(editor, "rule");
        editor.Close();
        // Made and removed through the editor itself.
        var making = new RuleWindow(window, null);
        _ = making.ShowDialog(window);
        await settle(300);
        making.GetVisualDescendants().OfType<TextBox>().First().Text = "新的規則";
        Press(making, "儲存");
        await settle(200);
        var made = window.Book.Now.SmartGroups.SingleOrDefault(s => s.Name == "新的規則");
        require(made is not null, "The rule editor does not save.");
        var removing = new RuleWindow(window, made);
        _ = removing.ShowDialog(window);
        await settle(300);
        Press(removing, "刪除");
        await settle(800);
        var sure = removing.OwnedWindows.OfType<Ask>().Single();
        require(window.Book.Now.SmartGroups.Any(s => s.Id == made!.Id), "A rule group goes before the answer.");
        Press(sure, "刪除");
        await settle(300);
        require(window.Book.Now.SmartGroups.All(s => s.Id != made!.Id), "A rule group is not removed after a yes.");
        // Ctrl+Z on the list asks, naming the step; the step itself is tried without the question.
        var from = window.Book.Now.Hosts.Single(h => h.Id == tagged.Id).Group;
        var other = window.Book.Now.Groups.First(g => g.Id != from).Id;
        window.Book.Step("搬移 1 台主機", i => i.Moved([tagged.Id], [], other));
        list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Z, KeyModifiers = KeyModifiers.Control });
        await settle(300);
        var question = window.OwnedWindows.OfType<Ask>().Single();
        require(question.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "復原「搬移 1 台主機」？"), "Ctrl+Z does not name the step.");
        save(question, "undo");
        question.Close();
        await settle(200);
        require(window.Book.Now.Hosts.Single(h => h.Id == tagged.Id).Group == other, "A question that is refused takes the step back.");
        window.Book.TakeBack();
        require(window.Book.Now.Hosts.Single(h => h.Id == tagged.Id).Group == from, "Taking a move back does not move back.");
        window.Book.Change(_ => before);
        return $"1000 hosts: choose all {all:0} ms, move 500 {move:0} ms, search {search:0} ms, ask undo {ask:0} ms, undo 500 {undone:0} ms";
    }

    public static async void Run(MainWindow window, string folder, IClassicDesktopStyleApplicationLifetime desktop)
    {
        var problems = new List<string>();
        void Require(bool good, string otherwise) { if (!good) problems.Add(otherwise); }
        try
        {
            await Settle(600);
            var part = SelfTestArguments.Part(Environment.GetCommandLineArgs()[1..]);
            if (OperatingSystem.IsWindows() && part == SelfTestPart.Connections)
                RdpStartSelfTest.ReportModules();
            var measured = "";
            var isDone = false;
            // The checks of the window without a connection are in the first part only.
            if (part is SelfTestPart.All or SelfTestPart.Connections)
            {
                var time = System.Diagnostics.Stopwatch.StartNew();
                Save(window, "empty");
                await AnotherAccount(window, Require, Save, Settle);
                var hosts = window.Book.Now.Hosts;
                var other = new SshTab(window, hosts[42]);
                window.Add(other);
                other.Pretend("$ ");
                var tab = new SshTab(window, hosts[2]);
                window.Add(tab);
                tab.Pretend("\e[1;32mops@web01\e[0m:\e[1;34m~\e[0m$ ls -l --color /var/log\r\ntotal 128\r\ndrwxr-xr-x 2 root root  4096 Dec 24 08:00 \e[1;34mapt\e[0m\r\n-rw-r----- 1 syslog adm  81920 Dec 24 09:12 報表產生.log\r\n-rw-r----- 1 syslog adm   1024 Dec 24 09:12 \e[31m錯誤紀錄.log\e[0m\r\n"
                    + "┌──────────┬────────┐\r\n│ 主機     │ 狀態   │\r\n├──────────┼────────┤\r\n│ 資料庫   │ \e[30;42m 正常 \e[0m │\r\n└──────────┴────────┘\r\n\e[7m 反白 \e[0m \e[4m底線\e[0m \e[2m淡色\e[0m \e[38;5;208m橘色\e[0m\r\n\e[1;32mops@web01\e[0m:\e[1;34m~\e[0m$ ");
                await Settle(300);
                tab.TakeKeyboard();
                await Settle(100);
                Save(window, "terminal");
                var sent = "";
                tab.View.Typed = text => sent += text;
                foreach (var key in new[] { Key.Up, Key.F5, Key.Enter }) tab.View.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
                tab.View.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.C, KeyModifiers = KeyModifiers.Control });
                tab.View.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "中文a" });
                Require(sent == "\e[A\e[15~\r\u0003中文a", $"The keys sent {string.Join(' ', sent.Select(c => ((int)c).ToString("X")))}.");

                // A flood of output must not hold up the window.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                tab.Pretend(string.Concat(Enumerable.Range(0, 20000).Select(i => $"line {i} \e[3{i % 8}m資料\e[0m\r\n")));
                var flood = clock.ElapsedMilliseconds;
                await Settle(100);
                tab.View.ScrollTo(500);
                await Settle(100);
                Save(window, "scrolled");
                Require(tab.View.ScrolledBack == 500, "The history does not scroll.");

                // A server that means harm: short commands that are a lot of work, and a history that goes away under the person.
                tab.Pretend("\e[3J");
                using (tab.View.Enter()) Require(tab.View.ScrolledBack == 0, "The view stays in a history that is gone.");
                var worst = "";
                foreach (var (name, what) in new[] { ("reset", "\ec"), ("clear", "\e[2J"), ("scroll", "\e[999S"), ("insert", "\e[H\e[999L"), ("other screen", "\e[?1049h\e[?1049l"), ("repeat", "資\e[2000b"), ("text", "abc 資料 \e[31m") })
                {
                    using var enough = new CancellationTokenSource();
                    var flooding = tab.Flood(what, enough.Token);
                    var (total, longest) = (System.Diagnostics.Stopwatch.StartNew(), 0.0);
                    while (total.ElapsedMilliseconds < 1000)
                    {
                        var one = System.Diagnostics.Stopwatch.StartNew();
                        await Task.Delay(5);
                        await Dispatcher.UIThread.InvokeAsync(() => { using (tab.View.Enter()) { } }, DispatcherPriority.Input);
                        longest = Math.Max(longest, one.Elapsed.TotalMilliseconds);
                    }
                    enough.Cancel();
                    await flooding;
                    worst += $" {name} {longest:0}";
                    Require(longest < 400, $"The window waits {longest:0} ms while a server floods it with {name}.");
                }
                tab.Pretend("\ec$ ");
                Places(window, [other, tab], Require);
                await FullScreens(window, tab, Require, Save, Settle);
                await AllMonitors(window, tab, Require, Settle);
                await OwnWindow(window, tab, other, Require, Save, Settle);

                await TerminalSelfTest.Run(window, tab, other, Require, Save, Settle);
                await VncTab.CheckViewer(window, tab, Require, Save, Settle);
                Console.WriteLine("ran: VNC viewer without a connection");
                var files = await FilesSelfTest.Run(window, tab, folder, Require, Save, Settle);
                await SplitSelfTest.Run(window, tab, other, folder, Require, Save, Settle);

                window.Find("資料");
                await Settle(400);
                Save(window.SearchBox, "search");
                window.SearchBox.Hide();
                // Some settings of the group and of the host, for a picture that shows all three kinds of source.
                var unset = window.Book.Now;
                var desktopHost = unset.Hosts.First(h => h.Protocol == Protocol.Rdp && h.Group == unset.Groups[0].Id);
                window.Book.Change(i => i.WithGroupOptions(i.Groups[0].Id, [o => o with { Sound = Sound.Here }])
                    .WithHostOptions(desktopHost.Id, [o => o with { Printers = true, Screen = ScreenMode.Fixed }]));
                foreach (var (name, dialog) in new (string, Window)[]
                {
                    ("options", new OptionsWindow(window, window.Book.Now.Hosts.First(h => h.Id == desktopHost.Id))), ("host-rdp", new HostWindow(window, desktopHost)), ("options-group", new OptionsWindow(window, window.Book.Now.Groups[0])),
                    ("host", new HostWindow(window, hosts[2])), ("group", new GroupWindow(window, window.Book.Now.Groups[0])), ("account", new AccountWindow(window, window.Book.Now.Accounts[0], Protocol.Rdp, "主機上次拒絕了這組密碼。為了避免帳號被鎖，請先確認密碼。")),
                    ("accounts", new AccountsWindow(window)), ("trial", new TrialWindow()),
                })
                {
                    dialog.Show(window);
                    await Settle(300);
                    Save(dialog, name);
                    if (dialog is AccountsWindow)
                    {
                        dialog.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "刪除").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                        await Settle(200);
                        var question = dialog.OwnedWindows.OfType<Ask>().SingleOrDefault(w => w.IsVisible);
                        Require(question is not null && question.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("上層群組的共用帳號") == true),
                            "Removing an account does not warn that a host may inherit another one.");
                        question?.Close();
                    }
                    if (dialog is OptionsWindow)
                    {
                        // It is longer than the window.
                        dialog.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
                        await Settle(200);
                        Save(dialog, name + "-end");
                    }
                    dialog.Close();
                }
                // Set here and save, then back to inheriting and save: only that option changes.
                foreach (var (index, expected) in new (int, bool?)[] { (1, true), (0, null) })
                {
                    var options = new OptionsWindow(window, window.Book.Now.Hosts.First(h => h.Id == desktopHost.Id));
                    options.Show(window);
                    await Settle(300);
                    options.GetVisualDescendants().OfType<ComboBox>().First(c => Avalonia.Automation.AutomationProperties.GetName(c) == "序列埠").SelectedIndex = index;
                    options.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "儲存").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    var saved = window.Book.Now.Hosts.First(h => h.Id == desktopHost.Id).Options;
                    Require(!options.IsVisible && saved?.SerialPorts == expected && saved?.Printers == true, $"The settings window saved serial ports as {saved?.SerialPorts} and printers as {saved?.Printers}.");
                }
                // This host is not opened. Use two explicit letters even if they are absent on the test computer.
                window.Book.Change(i => i.WithGroupOptions(i.Groups[0].Id, [o => o with { Drives = "XZ" }]));
                foreach (var (index, expected) in new (int, string?)[] { (2, "X"), (1, ""), (0, null) })
                {
                    var options = new OptionsWindow(window, window.Book.Now.Hosts.First(h => h.Id == desktopHost.Id));
                    options.Show(window);
                    await Settle(300);
                    var pick = options.GetVisualDescendants().OfType<ComboBox>().Single(c => Avalonia.Automation.AutomationProperties.GetName(c) == "磁碟分享");
                    pick.SelectedIndex = index;
                    if (index == 2)
                    {
                        var choices = options.GetVisualDescendants().OfType<CheckBox>().Where(box => box.Content is string s && s.Length >= 2 && s[1] == ':').ToArray();
                        Require(choices.All(box => box.IsChecked != true), "The inherited letters were selected without a choice.");
                        choices.Single(box => ((string)box.Content!)[0] == 'X').IsChecked = true;
                    }
                    options.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "儲存").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    var changed = window.Book.Now.Hosts.First(h => h.Id == desktopHost.Id);
                    Require(!options.IsVisible && changed.Options?.Drives == expected && changed.Options?.Printers == true
                        && window.Book.Now.SettingsOf(changed).Drives.Value == (expected ?? "XZ"), "A drive selection did not survive saving.");
                }
                window.Book.Change(i => i.WithGroupOptions(i.Groups[0].Id, [o => o with { Drives = null }]));
                // The settings of another group than the saved one are not offered.
                var editor = new HostWindow(window, window.Book.Now.Hosts.First(h => h.Id == desktopHost.Id));
                editor.Show(window);
                await Settle(300);
                var button = editor.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "連線設定…");
                var picker = editor.GetVisualDescendants().OfType<ComboBox>().First(c => Avalonia.Automation.AutomationProperties.GetName(c) == "群組");
                var (was, first) = (picker.SelectedIndex, button.IsEnabled);
                picker.SelectedIndex = 0;
                var onOther = button.IsEnabled;
                picker.SelectedIndex = was;
                Require(first && !onOther && button.IsEnabled, "The settings button does not follow the group.");
                editor.Close();
                // A move that is saved through the list switches no sharing on.
                var closed = window.Book.Now.Groups[1];
                window.Book.Put(closed with { Options = new() { Clipboard = false } });
                window.Book.Put(window.Book.Now.Hosts.First(h => h.Id == desktopHost.Id) with { Group = closed.Id });
                window.Book.Put(window.Book.Now.Hosts.First(h => h.Id == desktopHost.Id) with { Group = null });
                Require(window.Book.Now.Hosts.First(h => h.Id == desktopHost.Id).Options?.Clipboard == false, "Moving a host switched the clipboard on.");
                window.Book.Change(_ => unset);
                var steps = await Many(window, Require, Save, Settle) + "\n" + await Several(window, Require, Save, Settle);
                for (var i = 0; i < 20; i++) { window.Select(window.Tabs[i % 2]); await Settle(20); }
                await FirstTurns(window, Require);
                await Questions(window, Require);
                Refusal(window, Require);
                steps += "\n" + await CommandSelfTest.Run(window, folder, Require, Save, Settle);
                OldFiles(folder, Require);
                measured = $"{steps}\n{files}\n20000 lines in {flood} ms\nlongest wait in ms during a flood:{worst}";
                Console.WriteLine($"time {time.Elapsed.TotalSeconds:0.0} s: the window without a connection");
                Console.WriteLine("ran: the window without a connection");
            }
            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("FASTREMOTE_TEST_HOST") is { Length: > 0 } host)
            {
                LiveTest.Prepare();
                if (part != SelfTestPart.Frames)
                    await LiveSteps.Run(problems, "the live checks", () => LiveTest.Run(window, host, problems, desktop, part));
                if (part is SelfTestPart.All or SelfTestPart.Frames)
                {
                    await LiveSteps.Run(problems, "full screen and windows of their own", () => FrameLiveTest.Run(window, host, problems));
                    await LiveSteps.Run(problems, "the check of certificates", () => CertificateLiveTest.Run(window));
                }
                if (part == SelfTestPart.Connections)
                    await LiveSteps.Run(problems, "the standby RDP process", () => RdpStartSelfTest.Run(window));
                isDone = true;
            }
            else if (part != SelfTestPart.All) problems.Add($"The part {part} did not run: there is no computer to connect to.");
            File.WriteAllText(Path.Combine(folder, "selftest.txt"), $"searchable after {Trial.SearchableAfter:0} ms\n{measured}\nsearch {Trial.Middle(Trial.Searches)}\nswitch {Trial.Middle(Trial.Switches)}\nrefused protections: {string.Join(", ", Trial.RefusedProtections)}\n{(problems.Count == 0 ? "passed" : "FAILED\n" + string.Join('\n', problems))}\n");
            // The program that started this asks for this line, and only then reads the report. A part that was ended early
            // does not have it.
            if (isDone) Console.WriteLine($"done {part}");
        }
        catch (Exception problem)
        {
            problems.Add("stopped");
            File.WriteAllText(Path.Combine(folder, "selftest.txt"), $"FAILED\n{string.Join((char)10, problems)}\n{problem}\n");
        }
        foreach (var open in window.Tabs.ToArray()) window.Close(open);
        desktop.Shutdown(problems.Count == 0 ? 0 : 1);

        void Save(Window source, string name)
        {
            var scale = source.RenderScaling;
            using var picture = new RenderTargetBitmap(new PixelSize((int)(source.Bounds.Width * scale), (int)(source.Bounds.Height * scale)), new Vector(96 * scale, 96 * scale));
            picture.Render(source);
            picture.Save(Path.Combine(folder, name + ".png"), new PngBitmapEncoderOptions());
        }
        static async Task Settle(int milliseconds)
        {
            await Task.Delay(milliseconds);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }
}
