using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.App;

/// <summary>
/// The part of the self-test that connects for real, to the computer it runs on. It says on its output how far it is, and
/// the program that started it takes pictures of the screen and presses keys.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class LiveTest
{
    /// <summary>For every part of the checks with a real connection, before the first of them.</summary>
    public static void Prepare()
    {
        // It signs in to the computer it runs on.
        (RdpProcess.ForTests, RdpProcess.SignsInHere) = (true, true);
        // The texts are Chinese, and the other side reads UTF-8.
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
    }

    public static async Task Run(MainWindow window, string address, List<string> problems, IClassicDesktopStyleApplicationLifetime desktop, SelfTestPart part)
    {
        var (connections, signIns) = (part is SelfTestPart.All or SelfTestPart.Connections, part is SelfTestPart.All or SelfTestPart.SignIns);
        var user = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_USER") ?? "";
        var password = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD") ?? "";
        Account Make(Protocol protocol, string domain, string secret)
        {
            var id = Guid.NewGuid();
            return new Account { Id = id, Name = $"測試 {protocol}", User = user, Domain = domain, Protocol = protocol, Secret = Secrets.Protect(secret, id.ToString()) };
        }
        var (rdp, ssh, wrong) = (Make(Protocol.Rdp, Environment.MachineName, password), Make(Protocol.Ssh, "", password), Make(Protocol.Rdp, Environment.MachineName, "wrong" + Guid.NewGuid()));
        Host desk = new() { Id = Guid.NewGuid(), Name = "這台電腦", Address = address, Account = rdp.Id, Group = window.Book.Now.Groups[1].Id }, shell = desk with { Id = Guid.NewGuid(), Name = "這台電腦 SSH", Protocol = Protocol.Ssh, Account = ssh.Id },
            refused = desk with { Id = Guid.NewGuid(), Name = "密碼錯誤", Account = wrong.Id };
        var twin = refused with { Id = Guid.NewGuid(), Name = "密碼錯誤 2" };
        window.Book.Change(i => i with { Accounts = [.. i.Accounts, rdp, ssh, wrong], Hosts = [desk, shell, refused, twin, .. i.Hosts] });
        window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => h.Id == twin.Id ? h with { Allowed = i.AllowanceFor(h) } : h)] });

        // In the corner of the screen, so that the made-up prompts, which have a fixed place, do not come up on the head of
        // a tab, from where they would be moved away.
        window.Position = default;
        var frame = window.TryGetPlatformHandle()!.Handle;
        var sizeFile = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_SIZE_FILE") ?? "";
        var skipsAtStart = RdpTab.SkipsCertificateForTests;
        RdpTab remote = null!;
        SshTab terminal = null!;
        var hasSignedIn = false;

        // Each step is caught by itself. One that fails does not hide the ones after it, and one that cannot run for that
        // reason is a failure too.

        await Step("the remote desktop signs in", Need.Nothing, async () =>
        {
            // The password only goes out after the person has seen where to.
            window.Open(desk);
            await Press("送出並連線");
            remote = (RdpTab)window.Current!;
            await Until(90, () => remote.State != TabState.Connecting, "The remote desktop does not sign in.");
            Require(remote.State == TabState.Connected, $"The remote desktop ended with: {remote.Detail}.");
            await Task.Delay(4000);
            hasSignedIn = remote.State == TabState.Connected;
            await Stage("remote-desktop");
        });

        if (connections)
        {
            await Step("the size of the remote desktop", Need.Remote, async () =>
            {
                // The remote desktop has the size of its place, as the remote session itself sees it.
                await SameSize("on the first connection", default);
                var normal = remote.HolderSize;
                window.WindowState = WindowState.Maximized;
                await SameSize("in the maximized window", normal);
                window.WindowState = WindowState.Normal;
                await Until(10, () => remote.HolderSize == normal, "", required: false);
                (window.Width, window.Height) = (900, 640);
                await SameSize("after the window changed its size", normal);
                // Without a question the tab connects as soon as it is made, before its place has a size by itself. The correction
                // after the sign-in would hide a wrong size at connecting, so this connection has none.
                var narrow = remote.HolderSize;
                window.Close(remote);
                RdpProcess.AlsoSend = new SessionCommand("keep");
                (window.Width, window.Height) = (1280, 800);
                await Task.Delay(1000);
                window.Open(desk);
                remote = (RdpTab)window.Current!;
                await Until(90, () => remote.State != TabState.Connecting, "The remote desktop does not sign in again.");
                Require(remote.State == TabState.Connected, $"The second connection ended with: {remote.Detail}.");
                await SameSize("on the second connection, as it connected", narrow);
                RdpProcess.AlsoSend = null;

                // A server that takes no new size keeps the one it has, and the connection stays up.
                remote.Send(new SessionCommand("refuse"));
                var (place, screen) = (remote.HolderSize, RemoteScreen(sizeFile));
                (window.Width, window.Height) = (900, 640);
                await Task.Delay(7000);
                var after = RemoteScreen(sizeFile);
                Console.WriteLine($"fact size refused: the place for it is {remote.HolderSize.Width}x{remote.HolderSize.Height}, the remote desktop {after.Width}x{after.Height}");
                Require(remote.HolderSize != place && remote.State == TabState.Connected && screen != default && after == screen, $"A refused new size is not harmless: {remote.Detail}.");
                (window.Width, window.Height) = (1280, 800);
                await Task.Delay(2000);
                window.Activate();
            });

            await Step("the search over the remote desktop", Need.Remote, async () =>
            {
                await Stage("press-search");
                await Until(5, () => window.SearchBox.IsVisible, "Ctrl+Shift+K in the remote desktop does not open the search.");
                await Stage("search-over-remote");
                window.SearchBox.Hide();
                window.Activate();
            });

            await Step("SSH signs in", Need.Nothing, async () =>
            {
                window.Open(shell);
                await Press("送出並連線");
                await Press("指紋正確，連線");
                terminal = (SshTab)window.Current!;
                await Until(30, () => terminal.State != TabState.Connecting, "SSH does not sign in.");
                Require(terminal.State == TabState.Connected, $"SSH ended with: {terminal.Detail}.");
                await Task.Delay(1500);
                terminal.View.Typed!("echo fast-%USERNAME%-remote\r");
                await Until(10, () => Shown(terminal).Contains($"fast-{user}-remote", StringComparison.OrdinalIgnoreCase), "The shell does not answer.");
                await Stage("ssh");
                Require(window.Book.Now.Servers.Any(s => s.Host == address), "The accepted server is not in the list.");
            });

            await Step("typing goes to the tab in front", Need.Both, async () =>
            {
                // What is typed goes to the tab in front, also when the other one takes the keyboard late.
                var wrongPlace = 0;
                for (var i = 0; i < 100; i++)
                {
                    var (tab, owner) = i % 2 == 0 ? ((Tab)remote, remote.ProcessId) : (terminal, Environment.ProcessId);
                    window.Select(tab);
                    var time = Stopwatch.StartNew();
                    while (Keyboard.FocusOwner() != owner && time.ElapsedMilliseconds < 1000) await Task.Delay(5);
                    await Task.Delay(i % 10 * 12);
                    if (Keyboard.FocusOwner() == owner) continue;
                    await Task.Delay(80);
                    if (Keyboard.FocusOwner() != owner) { wrongPlace++; Console.WriteLine($"fact turn {i}: the keyboard is with {Keyboard.FocusOwner()} instead of {owner}"); }
                }
                Console.WriteLine($"fact the keyboard was in the wrong place {wrongPlace} of 100 times, taken back {Keyboard.TakenBack} times");
                Require(wrongPlace == 0, "The keyboard was in the wrong place.");
                window.Select(remote);
                await Task.Delay(500);
                Require(remote.State == TabState.Connected, "Switching ended the connection.");
            });

            await Step("a connection that asks gets no keyboard", Need.Both, async () =>
            {
                // A connection behind, that asks for the keyboard by itself, gets nothing.
                window.Select(terminal);
                await Task.Delay(500);
                await AsksInVain("from behind another tab");
                // The next two with the connection in front. Behind another tab its window is closed to input anyway.
                window.Select(remote);
                await Task.Delay(500);
                window.Find();
                await Task.Delay(500);
                await AsksInVain("with the search open");
                Require(window.SearchBox is { IsVisible: true, IsActive: true }, "The search did not stay in front.");
                window.SearchBox.Hide();
                window.Activate();
                window.Select(remote);
                await Task.Delay(500);
                var question = window.ShowTrial();
                await Task.Delay(500);
                await AsksInVain("with a window of the program open");
                foreach (var open in desktop.Windows.OfType<TrialWindow>().ToArray()) open.Close();
                await question;
                window.Activate();
            });

            await Step("signing in behind the search", Need.Both, async () =>
            {
                // Nor does the connection in front while the person is searching, also when it signs in just then.
                window.Select(remote);
                await Task.Delay(500);
                await SignsInBehindTheSearch(remote, "The remote desktop");
                await Until(5, () => Keyboard.FocusOwner() == remote.ProcessId, "After the search the remote desktop does not get the keyboard.");
                window.Select(terminal);
                await Task.Delay(500);
                await SignsInBehindTheSearch(terminal, "SSH");
                await Until(5, () => Keyboard.FocusOwner() == Environment.ProcessId && window.IsActive && window.FocusManager?.GetFocusedElement() == terminal.View, "After the search the terminal does not get the keyboard.");
                window.Select(remote);
                await Task.Delay(500);
            });

            await Step("a prompt needs a click", Need.Both, async () =>
            {
                // A prompt of Windows, here a made-up one, only gets the keyboard from the mouse. First that of a tab behind.
                window.Select(terminal);
                await Task.Delay(500);
                await NeedsAClick("of a tab behind");
                await Until(5, () => Keyboard.FocusOwner() == Environment.ProcessId && Native.Root(Keyboard.WindowWithFocus()) == frame, "After the prompt the main window does not get the keyboard.");
                // In the first second after a switch.
                window.Select(remote);
                await NeedsAClick("of the tab just switched to");
                await Task.Delay(1500);
                // While the person searches for something that is not there, so that Enter opens nothing.
                Keyboard.Trace = [];
                window.Find("zzzz");
                await Task.Delay(500);
                await NeedsAClick("while the person searches", isSearching: true);
                Keyboard.Trace = null;
                window.SearchBox.Hide();
                window.Activate();
                await PointerOverTheSearch();
                window.SearchBox.Hide();
                window.Activate();
                window.Select(remote);
                await Task.Delay(1500);
                await Until(5, () => Keyboard.FocusOwner() == remote.ProcessId, "The remote desktop does not have the keyboard.");
                await NeedsAClick("of the connection that is being typed into");
                await Until(5, () => Keyboard.FocusOwner() == remote.ProcessId && Native.Root(Keyboard.WindowWithFocus()) == frame, "After the prompt the remote desktop does not get the keyboard.");
            });

            await Step("the window of an input method", Need.Remote, async () =>
            {
                await InputMethodWindow();
            });

            await Step("the ways out of the search", Need.Both, async () =>
            {
                await LeavesTheSearch();
            });

            await Step("the keyboard comes back from a window that is gone", Need.Both, async () =>
            {
                // The window that had the keyboard is hidden, or gone, when a connection takes it.
                foreach (var isClosed in new[] { false, true })
                {
                    window.Select(terminal);
                    await Task.Delay(500);
                    var other = new Window();
                    try
                    {
                        Keyboard.Here(other);
                        if (isClosed) other.Close();
                        var before = Keyboard.TakenBack;
                        var (prompt, _, _) = await ShowPrompt();
                        await Task.Delay(500);
                        var took = Keyboard.TakenBack > before;
                        var got = Native.Root(Keyboard.WindowWithFocus()) == frame;
                        Console.WriteLine($"fact with the window before {(isClosed ? "closed" : "hidden")}, the connection {(took ? "had" : "never had")} the keyboard and the main window {(got ? "got" : "did not get")} it back");
                        Require(took && got, "The keyboard did not come back from a connection when the window that had it was gone.");
                        remote.Send(new SessionCommand("close-prompt"));
                        await Until(5, () => !Native.IsShown(prompt), "The made-up prompt does not close.");
                    }
                    finally
                    {
                        if (!isClosed) other.Close();
                    }
                }
            });
        }

        if (signIns)
        {
            await CertificateWarning();
            await Step("a host without an account", Need.Remote, async () =>
            {
                await WithoutAccount();
            });
        }

        Console.WriteLine($"fact the keyboard had to be taken back more than once {Keyboard.Retried} times when windows were closed");
        Console.WriteLine($"fact a connection kept the keyboard in a closed window {Keyboard.Stuck} times");
        Require(Keyboard.Stuck == 0, "A connection kept the keyboard in a window that was closed to input.");
        if (connections)
        {
            await Step("a connection that hangs", Need.Both, async () =>
            {
                window.Select(remote);
                await Task.Delay(500);

                // A connection that has the keyboard and stops answering.
                Trial.LongestStop = 0;
                remote.Send(new SessionCommand("hang") { Width = 60000 });
                await Task.Delay(300);
                window.Select(terminal);
                window.Select(remote);
                await Until(20, () => Trial.Released > 0, "", required: false);
                await Task.Delay(3000);
                Console.WriteLine($"fact the window stood still for {Trial.LongestStop:0} ms while a connection hung, released {Trial.Released}");
                Require(Trial.LongestStop < 3500, "The window stood still for too long.");
                Require(terminal.State == TabState.Connected, "The other connection went down.");
                // It is the tab in front, which has the keyboard rightly. One that hangs and has it anywhere else would be ended.
                Require(!remote.CardText.StartsWith(RdpTab.GrabbingTitle, StringComparison.Ordinal), "A connection that hung was ended for taking the keyboard.");
                await Stage("after-hang");
            });

            await Step("a connection that crashes", Need.RemoteTab, async () =>
            {
                remote.Connect();
                await Until(60, () => remote.State == TabState.Connected, "The remote desktop does not come back.");
                await Task.Delay(1000);
                Trial.LongestStop = 0;
                remote.Send(new SessionCommand("crash"));
                await Until(20, () => remote.State == TabState.Ended, "The crash was not noticed.");
                Console.WriteLine($"fact the window stood still for {Trial.LongestStop:0} ms when a connection crashed");
                await Stage("after-crash");
            });

            await Step("a refused password", Need.Nothing, async () =>
            {
                window.Open(refused);
                await Press("送出並連線");
                await Task.Delay(50);
                var first = window.Current!;
                window.Open(window.Book.Now.Hosts.Single(h => h.Id == twin.Id));
                var second = window.Current!;
                // Both check the certificate first. Whether it waits shows after that, and before a process gets the password.
                await Until(15, () => second.Detail is not ("" or "核對憑證中"), "The second host does nothing.");
                Require(second != first && second.Detail == "等待中" && ((RdpTab)second).ProcessId == 0, $"The second host with an unproven password does not wait: {second.Detail}.");
                await Until(30, () => first.State == TabState.Ended && second.State == TabState.Ended, "The wrong password is not reported.");
                Require(second.Detail == "沒有送出密碼", $"The second host ended with: {second.Detail}.");
                window.Close(second);
                window.Select(first);
                Require(window.Book.Now.Accounts.Single(a => a.Id == wrong.Id).Refused, "The refused password would be used again.");
                await Stage("wrong-password");
                window.Current!.Connect();
                await Until(5, () => desktop.Windows.Any(w => w is AccountWindow), "The refused password does not open the account.");
                foreach (var open in desktop.Windows.OfType<AccountWindow>().ToArray()) open.Close();
                await Task.Delay(300);
            });

            await Step("a connection that keeps the keyboard", Need.RemoteTab, async () =>
            {
                var skipped = RdpTab.SkipsCertificateForTests;
                try { await KeepsGrabbing(); }
                finally { RdpTab.SkipsCertificateForTests = skipped; }
            });

            await Step("the trial window over a connection", Need.Remote, async () =>
            {
                await new TrialWindowOnce(window).Show(() => Stage("trial-live"));
            });
            // Again, for the steps since the last look. None of them is meant to make a connection keep the keyboard.
            Console.WriteLine($"fact after the last steps, a connection kept the keyboard in a closed window {Keyboard.Stuck} times");
            Require(Keyboard.Stuck == 0, "A connection kept the keyboard in a window that was closed to input, by the end of the last steps.");
        }

        void Require(bool good, string otherwise) { if (!good) problems.Add(otherwise); }

        // signsInHere: with which rights the connections of this step start, medium (true) or low. Each step has its switches
        // set for itself and puts back what was there, so that none depends on how the one before it ended.
        async Task Step(string name, Need need, Func<Task> body, bool signsInHere = true)
        {
            var missing = need switch
            {
                Need.Nothing => null,
                Need.RemoteTab => IsOpen(remote) && hasSignedIn ? null : "there is no remote desktop",
                Need.Remote => IsOpen(remote) && remote.State == TabState.Connected ? null : "the remote desktop is not connected",
                _ => IsOpen(remote) && remote.State == TabState.Connected && IsOpen(terminal) && terminal.State == TabState.Connected ? null : "the remote desktop or SSH is not connected",
            };
            if (missing is not null) LiveSteps.DidNotRun(problems, name, missing);
            else if (!await LiveSteps.Run(problems, name, Alone)) await LiveSteps.Run(problems, $"restoring after {name}", Restore);

            async Task Alone()
            {
                var before = (RdpProcess.SignsInHere, RdpProcess.AlsoSend, RdpTab.SkipsCertificateForTests, Keyboard.Trace);
                (RdpProcess.SignsInHere, RdpProcess.AlsoSend, RdpTab.SkipsCertificateForTests, Keyboard.Trace) = (signsInHere, null, skipsAtStart, null);
                try { await body(); }
                finally { (RdpProcess.SignsInHere, RdpProcess.AlsoSend, RdpTab.SkipsCertificateForTests, Keyboard.Trace) = before; }
            }
        }

        bool IsOpen(Tab? tab) => tab is not null && window.Tabs.Contains(tab);

        // Back to what the steps start from. What the failed one left open goes, and the two connections are made again.
        async Task Restore()
        {
            window.SearchBox.Hide();
            foreach (var open in desktop.Windows.OfType<SmallWindow>().ToArray()) open.Close();
            foreach (var tab in window.Tabs.Where(t => t != remote && t != terminal).ToArray()) window.Close(tab);
            ForgetOdd();
            window.WindowState = WindowState.Normal;
            (window.Width, window.Height) = (1280, 800);
            window.Activate();
            if (IsOpen(terminal) && terminal.State != TabState.Connected)
            {
                window.Select(terminal);
                terminal.Connect();
                await Until(30, () => terminal.State == TabState.Connected, "", required: false);
            }
            if (!hasSignedIn) return;
            // Anew also when it looks connected: a made-up prompt or cover would go with its process.
            if (IsOpen(remote))
            {
                window.Select(remote);
                remote.Connect();
            }
            else
            {
                window.Open(window.Book.Now.Hosts.Single(h => h.Id == desk.Id));
                remote = (RdpTab)window.Current!;
            }
            await Until(90, () => remote.State == TabState.Connected, "", required: false);
        }

        // A connection that takes the keyboard again and again without a click is ended, also one that takes it back as soon
        // as it is taken from it. All of connections to a server that says nothing.
        async Task KeepsGrabbing()
        {
            Console.WriteLine($"fact in all checks before, the highest count of grabs of a connection in {GrabRule<RdpProcess>.Span / 1000} s was {Keyboard.MostGrabs}, the limit is {GrabRule<RdpProcess>.Most}");
            remote.Connect();
            await Until(60, () => remote.State == TabState.Connected, "The remote desktop does not come back before the last check.");
            // Stopped also when a check below ends this early.
            using var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            silent.Start();
            Host greedy = desk with { Id = Guid.NewGuid(), Name = "搶鍵盤", Address = "127.0.0.1", Port = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port };
            window.Book.Change(i => i with { Hosts = [greedy, .. i.Hosts] });
            window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => h.Id == greedy.Id ? h with { Allowed = i.AllowanceFor(h) } : h)] });
            // This server says nothing, so the check of the certificate would end each of its tabs before a connection
            // process is there. Only these tabs are opened while it is left out.
            RdpTab.SkipsCertificateForTests = true;
            async Task<RdpTab> Greedy(bool isBehind)
            {
                window.Open(window.Book.Now.Hosts.Single(h => h.Id == greedy.Id));
                var opened = (RdpTab)window.Current!;
                if (isBehind) window.Select(terminal);
                window.Activate();
                // Without a process there is nothing that could take the keyboard, and a command to it goes nowhere.
                await Until(10, () => opened.ProcessId != 0, "A connection to the server that says nothing has no process.");
                await Task.Delay(1500);
                return opened;
            }
            var grabber = await Greedy(isBehind: true);
            var frame = window.TryGetPlatformHandle()!.Handle;
            var (time, shown) = (Stopwatch.StartNew(), 0);
            while (grabber.State != TabState.Ended && shown < 3 * GrabRule<RdpProcess>.Most)
            {
                var (before, takenBack) = (grabber.TestPrompt, Keyboard.TakenBack);
                grabber.Send(new SessionCommand("prompt"));
                await Until(5, () => grabber.State == TabState.Ended || grabber.TestPrompt != before && grabber.TestPrompt is { Kind: "prompt shown" }, "", required: false);
                if (grabber.State == TabState.Ended) break;
                shown++;
                await Until(2, () => grabber.State == TabState.Ended || Keyboard.TakenBack > takenBack, "", required: false);
                await Task.Delay(100);
                grabber.Send(new SessionCommand("close-prompt"));
                await Task.Delay(200);
            }
            Console.WriteLine($"fact a connection that keeps taking the keyboard: {grabber.State} after {shown} windows and {time.ElapsedMilliseconds} ms, highest count {Keyboard.MostGrabs}, card \"{grabber.CardText.ReplaceLineEndings(" | ")}\"");
            Require(grabber.State == TabState.Ended && grabber.CardText.StartsWith(RdpTab.GrabbingTitle, StringComparison.Ordinal), "A connection that keeps taking the keyboard is not ended for it.");
            await Task.Delay(1000);
            var isHere = Keyboard.FocusOwner() == Environment.ProcessId && Native.Root(Keyboard.WindowWithFocus()) == frame;
            Console.WriteLine($"fact after it was ended the keyboard is {(isHere ? "with the main window" : "somewhere else")}, the other connection is {remote.State}");
            Require(isHere && remote.State == TabState.Connected && terminal.State == TabState.Connected, "Ending it did not leave the rest as it was.");
            window.Select(remote);
            await Until(5, () => Keyboard.FocusOwner() == remote.ProcessId, "After a connection was ended, another does not get the keyboard.");
            window.Close(grabber);

            // In the picture of the tab in front. It rightly has the keyboard there unless something is asked, so a made-up
            // prompt of another connection is open meanwhile.
            grabber = await Greedy(isBehind: false);
            var (other, _, _) = await ShowPrompt();
            await Task.Delay(500);
            await HoldsOn("cling", "a window in the picture", 2000, 10_000);
            remote.Send(new SessionCommand("close-prompt"));
            await Until(5, () => !Native.IsShown(other), "The made-up prompt does not close.");
            window.Close(grabber);

            grabber = await Greedy(isBehind: true);
            await HoldsOn("cling-prompt", "a prompt nobody clicked", 9000, 30_000);
            window.Close(grabber);

            // Nobody can see this one, so nobody is about to click it.
            grabber = await Greedy(isBehind: true);
            await HoldsOn("cling-hidden", "a window of its own that cannot be seen", 2000, 8000);
            window.Close(grabber);

            // With the search or the accounts open what is typed is meant for those. A prompt that comes up once is left alone
            // there, and one that takes the keyboard back is ended at the second time.
            foreach (var place in new[] { "the search", "the accounts" })
            {
                grabber = await Greedy(isBehind: true);
                if (place == "the search") window.Find("zzzz");
                else _ = window.ShowAccounts();
                await Task.Delay(700);
                var isOpen = window.SearchBox.IsVisible || window.HasOtherWindow;
                var takenBack = Keyboard.TakenBack;
                grabber.Send(new SessionCommand("prompt"));
                await Until(5, () => Keyboard.TakenBack > takenBack, "", required: false);
                await Task.Delay(2000);
                var (isSeen, isWithout) = (Keyboard.TakenBack > takenBack, Keyboard.Owner() == Environment.ProcessId);
                Console.WriteLine($"fact a prompt that comes up with {place} open ({(isOpen ? "open" : "NOT open")}): {(isSeen ? "it took the keyboard" : "it never took the keyboard")}, after 2 s the keyboard is {(isWithout ? "with the program" : "NOT with the program")}, {grabber.State}, counted {Keyboard.GrabsOf(grabber.ProcessId)}");
                Require(isOpen && isWithout && grabber.State != TabState.Ended, $"A prompt that comes up with {place} open is not left alone without the keyboard.");
                var last = grabber.TestPrompt is { Kind: "prompt shown", Text: { } text } ? (nint)long.Parse(text) : 0;
                grabber.Send(new SessionCommand("close-prompt"));
                await Until(5, () => last != 0 && !Native.IsShown(last), "The made-up prompt does not close.");
                await Task.Delay(500);
                await HoldsOn("cling-prompt", $"a prompt nobody clicked and {place} open", 200, 3000);
                if (place == "the search") window.SearchBox.Hide();
                else window.OwnedWindows.OfType<AccountsWindow>().Single().Close();
                await Task.Delay(300);
                window.Close(grabber);
            }

            // No window of it has the keyboard at two looks running, so only the process can be counted.
            grabber = await Greedy(isBehind: true);
            await HoldsOn("cling-prompts", "two prompts that hand it to each other", 9000, 30_000);
            window.Close(grabber);

            // Active, and no window has the focus: Windows sends the keys to the active window then.
            await DoesNotKeep("unfocus-prompt", "is active without the focus");
            await DoesNotKeep("cling-active", "is active without the focus and makes itself active again");

            // The person clicks the terminal, and what they hit is a window of a connection that they cannot have meant.
            grabber = await Greedy(isBehind: true);
            await Covers(1, "a window that can hardly be seen");
            await Covers(2, "one that can hardly be seen and follows the pointer");
            await Covers(3, "one that jumps under the pointer");
            await CountsWhatCovers();
            window.Close(grabber);
            silent.Stop();
            RdpTab.SkipsCertificateForTests = false;
            window.Select(remote);

            // A window of another program over a prompt counts, so that the prompt has to stand there anew once that is gone.
            // One that can hardly be seen does not.
            async Task CountsWhatCovers()
            {
                var (prompt, x, y) = await ShowPrompt();
                await Task.Delay(1000);
                var before = Keyboard.WindowsOver(prompt);
                var old = grabber.TestPrompt;
                grabber.Send(new SessionCommand("cover") { X = x, Y = y, Width = 200, Height = 120, Scale = 1 });
                await Until(5, () => grabber.TestPrompt != old && grabber.TestPrompt is { Kind: "prompt shown" }, "", required: false);
                var cover = grabber.TestPrompt is { Kind: "prompt shown", Text: { } text } ? (nint)long.Parse(text) : 0;
                await Task.Delay(300);
                var (isThere, faint) = (Native.IsShown(cover), Keyboard.WindowsOver(prompt));
                grabber.Send(new SessionCommand("close-cover"));
                await Until(3, () => !Native.IsShown(cover), "The window over the prompt does not close.");
                await Stage($"other-at {x} {y}");
                await Until(2, () => Keyboard.WindowsOver(prompt) > before, "", required: false);
                var over = Keyboard.WindowsOver(prompt);
                await Stage("other-gone");
                await Until(2, () => Keyboard.WindowsOver(prompt) == before, "", required: false);
                var after = Keyboard.WindowsOver(prompt);
                Console.WriteLine($"fact windows over a prompt: {before} before, {faint} with one that can hardly be seen ({(isThere ? "shown" : "NOT shown")}), {over} with one of another program, {after} after that is gone");
                Require(isThere && faint == before && over > before && after == before, "A window of another program over a prompt is not counted as it should be.");
                remote.Send(new SessionCommand("close-prompt"));
                await Until(5, () => !Native.IsShown(prompt), "The made-up prompt does not close.");
            }

            async Task Covers(int kind, string what)
            {
                const int width = 240, height = 120;
                var at = terminal.View!.PointToScreen(new Point(terminal.View.Bounds.Width / 2, terminal.View.Bounds.Height / 3));
                var isFree = Native.RootAt(at.X, at.Y) == frame;
                // Away from the place, where it still is from the click before.
                Native.SetCursorPos(5, 5);
                Keyboard.Trace = [];
                var before = await Keys();
                var (old, takenBack) = (grabber.TestPrompt, Keyboard.TakenBack);
                grabber.Send(new SessionCommand("cover") { X = at.X - width / 2, Y = at.Y - height / 2, Width = width, Height = height, Scale = kind });
                await Until(5, () => grabber.TestPrompt != old && grabber.TestPrompt is { Kind: "prompt shown" }, "", required: false);
                var cover = grabber.TestPrompt is { Kind: "prompt shown", Text: { } text } ? (nint)long.Parse(text) : 0;
                // Long enough for a real prompt.
                await Task.Delay(800);
                var why = Keyboard.WhyHidden(cover);
                // Also while the click is made.
                var (had, everHad, clock, isWatching) = (0L, false, Stopwatch.StartNew(), true);
                var watching = Watch();
                async Task Watch()
                {
                    for (; isWatching; await Task.Delay(5))
                        if (Keyboard.Owner() == grabber.ProcessId) (had, everHad) = (clock.ElapsedMilliseconds, true);
                }
                await Stage($"click {at.X} {at.Y}");
                (had, clock) = (0, Stopwatch.StartNew());
                await Task.Delay(1000);
                isWatching = false;
                await watching;
                var taken = Keyboard.TakenBack - takenBack;
                var after = await Keys();
                var clicks = grabber.TestPrompt is { Kind: "prompt keys" } told ? told.Extended : 0;
                await Stage("type");
                var typed = await Keys();
                var isWithout = Keyboard.Owner() != grabber.ProcessId;
                Console.WriteLine($"fact a click that lands on {what} of a connection: the place was {(isFree ? "free" : "NOT free")} before, it counts as {why ?? "plainly visible"}, it got {clicks} clicks, "
                    + $"the keyboard was {(everHad ? "" : "never ")}seen with it, taken back {taken} times and last with it {had} ms after the click, keys it got before {before?.ToString() ?? "-"}, after the click {after?.ToString() ?? "-"}, after a real key {typed?.ToString() ?? "-"}, then the keyboard is {(isWithout ? "not with it" : "WITH it")}, {grabber.State}");
                var good = isFree && cover != 0 && why is null == (kind == 3) && clicks > 0 && (taken > 0 || !everHad) && had < 500 && before is not null && typed == before && isWithout && grabber.State != TabState.Ended;
                if (!good) foreach (var line in Keyboard.Trace ?? []) Console.WriteLine($"fact trace {line}");
                Require(good, $"A click on {what} gives a connection the keyboard.");
                grabber.Send(new SessionCommand("close-cover"));
                await Until(3, () => !Native.IsShown(cover), "The window over the terminal does not close.");
                Keyboard.Trace = null;
            }

            async Task DoesNotKeep(string command, string what)
            {
                grabber = await Greedy(isBehind: true);
                var takenBack = Keyboard.TakenBack;
                var clock = Stopwatch.StartNew();
                grabber.Send(new SessionCommand(command));
                await Until(5, () => Keyboard.TakenBack > takenBack, "", required: false);
                var isSeen = Keyboard.TakenBack > takenBack;
                // Until it is ended, or has been without the keyboard for a while.
                var without = Stopwatch.StartNew();
                while (grabber.State != TabState.Ended && without.ElapsedMilliseconds < 1500 && clock.ElapsedMilliseconds < 30_000)
                {
                    if (Keyboard.Owner() == grabber.ProcessId) without.Restart();
                    await Task.Delay(10);
                }
                var isEnded = grabber.State == TabState.Ended && grabber.CardText.StartsWith(RdpTab.GrabbingTitle, StringComparison.Ordinal);
                var isWithout = grabber.State != TabState.Ended && without.ElapsedMilliseconds >= 1500;
                var after = clock.ElapsedMilliseconds;
                int? before = null, keys = null;
                if (isWithout)
                {
                    before = await Keys();
                    await Stage("enter");
                    keys = await Keys();
                }
                Console.WriteLine($"fact a prompt that {what}: {(isSeen ? "seen" : "NOT seen")}, {(isEnded ? "ended for it" : isWithout ? "it lost the keyboard" : $"it KEPT the keyboard, {grabber.State}")} after {after} ms, keys it got before {before?.ToString() ?? "-"}, after a real Enter {keys?.ToString() ?? "-"}");
                Require(isSeen && (isEnded || isWithout && before is not null && keys == before), $"A prompt that {what} goes on getting what is typed.");
                window.Close(grabber);
            }

            async Task<int?> Keys()
            {
                var old = grabber.TestPrompt;
                grabber.Send(new SessionCommand("count-keys"));
                bool IsTold() => grabber.TestPrompt != old && grabber.TestPrompt is { Kind: "prompt keys" };
                await Until(5, IsTold, "", required: false);
                return IsTold() ? grabber.TestPrompt!.Code : null;
            }

            async Task HoldsOn(string command, string with, int least, int most)
            {
                var clock = Stopwatch.StartNew();
                grabber.Send(new SessionCommand(command));
                await Until(most / 1000.0 + 5, () => grabber.State == TabState.Ended, "", required: false);
                var after = clock.ElapsedMilliseconds;
                var isEnded = grabber.State == TabState.Ended && grabber.CardText.StartsWith(RdpTab.GrabbingTitle, StringComparison.Ordinal);
                Console.WriteLine($"fact a connection that takes the keyboard back at once, with {with}: {(isEnded ? "ended for it" : $"NOT ended, {grabber.State}")} after {after} ms, expected between {least} and {most}");
                Require(isEnded && after >= least && after <= most, $"A connection that will not give the keyboard up, with {with}, was not ended in time.");
            }
        }

        async Task SameSize(string when, (int Width, int Height) before)
        {
            (int Width, int Height) holder = default, far = default;
            bool Same()
            {
                (holder, far) = (remote.HolderSize, RemoteScreen(sizeFile));
                return holder != before && holder.Width > RemoteView.FirstSize && far == (DesktopSize.Fit(holder.Width, holder.Height) is var fit ? (fit.Width, fit.Height) : default);
            }
            await Until(20, Same, "", required: false);
            var same = Same();
            Console.WriteLine($"fact size {when}: the place for it is {holder.Width}x{holder.Height}, the remote desktop {far.Width}x{far.Height}");
            Require(same, $"The remote desktop does not have the size of the window {when}.");
        }

        async Task AsksInVain(string when)
        {
            var got = 0;
            for (var i = 0; i < 10; i++)
            {
                remote.Send(new SessionCommand("focus"));
                // The other process takes a moment to do it.
                var (time, has) = (Stopwatch.StartNew(), false);
                while (time.ElapsedMilliseconds < 500)
                {
                    has |= Keyboard.Owner() == remote.ProcessId;
                    await Task.Delay(5);
                }
                if (has) got++;
            }
            Console.WriteLine($"fact {when}, a connection got the keyboard {got} of 10 times that it asked");
            Require(got == 0, $"A connection took the keyboard {when}.");
        }

        // The list of an input method is a window of the connection too. It must not take the keyboard from it.
        async Task InputMethodWindow()
        {
            var before = remote.TestPrompt;
            remote.Send(new SessionCommand("ime-window"));
            await Until(5, () => remote.TestPrompt != before && remote.TestPrompt is { Kind: "ime window" }, "No answer about the window of an input method.");
            if (remote.TestPrompt!.Code == 0)
            {
                // Thrown, so that the step does not count as one that ran.
                throw new InvalidOperationException("NOT TESTED: a window of an input method, Windows did not make one with CS_IME.");
            }
            var taken = Keyboard.TakenBack;
            await Task.Delay(1500);
            var kept = Keyboard.FocusOwner() == remote.ProcessId && Keyboard.TakenBack == taken;
            // A real Ctrl+Shift+K, which only the connection that gets it reports.
            await Stage("press-search");
            await Until(5, () => window.SearchBox.IsVisible, "", required: false);
            var reached = window.SearchBox.IsVisible;
            Console.WriteLine($"fact with a window of an input method the connection {(kept ? "kept" : "LOST")} the keyboard, and a key {(reached ? "reached it" : "did NOT reach it")}");
            Require(kept && reached, "A window of an input method counted as a prompt.");
            window.SearchBox.Hide();
            window.Activate();
            window.Select(remote);
            await Until(5, () => Keyboard.FocusOwner() == remote.ProcessId, "After the search the remote desktop does not get the keyboard.");
            remote.Send(new SessionCommand("close-ime-window"));
            await NeedsAClick("right after a window of an input method");
        }

        async Task<(nint Prompt, int X, int Y)> ShowPrompt()
        {
            var before = remote.TestPrompt;
            remote.Send(new SessionCommand("prompt"));
            await Until(5, () => remote.TestPrompt != before && remote.TestPrompt is { Kind: "prompt shown" }, "The made-up prompt does not appear.");
            return ((nint)long.Parse(remote.TestPrompt!.Text!), remote.TestPrompt.Code, remote.TestPrompt.Extended);
        }

        // The keys and the clicks are real ones, from the program that started this.
        async Task NeedsAClick(string whose, bool isSearching = false)
        {
            // While the person searches, the connection in front must not get the keyboard at any moment until the prompt
            // is answered.
            var (old, takenBack) = (remote.TestPrompt, Keyboard.TakenBack);
            bool IsAnswered() => remote.TestPrompt != old && remote.TestPrompt is { Kind: "prompt answered" };
            // Before the click and after it are counted by themselves, each with the time of the first time.
            var (isWatching, clickedAt, sinceStart, stays) = (isSearching, long.MaxValue, Stopwatch.StartNew(), true);
            var (leakedBefore, leakedAfter, heldAtClick) = ((long?)null, (long?)null, false);
            bool HasIt() => Keyboard.Owner() == remote.ProcessId && Native.Root(Keyboard.WindowWithKeyboard()) == frame;
            var watching = Watch();
            async Task Watch()
            {
                for (; isWatching && !IsAnswered(); await Task.Delay(5))
                {
                    if (!HasIt()) continue;
                    if (sinceStart.ElapsedMilliseconds >= clickedAt) leakedAfter ??= sinceStart.ElapsedMilliseconds;
                    else leakedBefore ??= sinceStart.ElapsedMilliseconds;
                }
            }
            static string When(long? ms) => ms is null ? "never got" : $"got after {ms} ms";
            // A person who types has the pointer anywhere. Here it is on neither the search nor the prompt: the search stays
            // under a pointer that is on it, which has a scene of its own.
            if (isSearching && window.Screens.Primary is { WorkingArea: var work }) Native.SetCursorPos(work.Right - 5, work.Bottom - 5);
            var (prompt, x, y) = await ShowPrompt();
            await Stage("enter");
            await Task.Delay(300);
            // Without this the checks below could pass for a prompt that never came near the keyboard.
            var took = Keyboard.TakenBack > takenBack;
            if (isSearching)
            {
                stays = window.SearchBox is { IsVisible: true, IsActive: true, Typed: "zzzz" } && Keyboard.FocusOwner() == Environment.ProcessId;
                Console.WriteLine($"fact with a prompt and the search open: the search {(stays ? "stayed, with its text and the keyboard" : "did not stay")}, from the prompt to the click the connection in front {When(leakedBefore)} the keyboard");
                Require(stays && leakedBefore is null, "A prompt took the search away.");
                // A real key, with the prompt up: it belongs in the search box.
                await Stage("type");
                await Until(2, () => window.SearchBox.Typed == "zzzzx", "", required: false);
                stays = window.SearchBox is { IsVisible: true, Typed: "zzzzx" };
                Console.WriteLine($"fact a key pressed with the prompt and the search open {(stays ? "arrived in the search box" : "did not arrive in the search box")}");
                if (!stays) foreach (var line in Keyboard.Trace ?? []) Console.WriteLine($"fact trace {line}");
                Require(stays && leakedBefore is null, "A key typed with a prompt up did not reach the search.");
            }
            var alone = remote.TestPrompt is { Kind: "prompt shown" } && Native.IsShown(prompt) && Native.Root(Keyboard.WindowWithKeyboard()) != prompt;
            var seen = Native.RootAt(x, y) == prompt;
            if (isSearching)
            {
                var (box, under) = (Native.Area(window.SearchBox.TryGetPlatformHandle()!.Handle), Native.Area(prompt));
                var pointer = Native.Pointer();
                Console.WriteLine($"fact with a prompt and the search open: the search at {box}, the prompt at {under}, the pointer at {pointer}");
                Require(!box.Overlaps(under) && window.SearchBox is { IsVisible: true, IsActive: true, Typed: "zzzzx", SaysPrompt: false } && Keyboard.FocusOwner() == Environment.ProcessId,
                    "Before the click the search covers the prompt, or has lost its text or the keyboard.");
            }
            // A stage waits this long before it asks for the click.
            (clickedAt, heldAtClick) = (sinceStart.ElapsedMilliseconds + 300, isSearching && HasIt());
            Keyboard.Note("the click is asked for");
            await Stage($"click {x} {y}");
            var kept = true;
            for (var time = Stopwatch.StartNew(); time.ElapsedMilliseconds < 2000; await Task.Delay(20)) kept &= Native.Root(Keyboard.WindowWithFocus()) == prompt;
            if (isSearching) Require(!window.SearchBox.IsVisible, "The search stayed open over a prompt that was clicked.");
            await Stage("enter");
            await Until(3, IsAnswered, "", required: false);
            var answered = IsAnswered();
            isWatching = false;
            await watching;
            if (isSearching)
            {
                Console.WriteLine($"fact from the click to the answer the connection in front {When(leakedAfter)} the keyboard{(heldAtClick ? ", and had it when the click was asked for" : "")}");
                // The person was searching, so after the prompt the keyboard is for the window, not for the connection.
                await Task.Delay(1000);
                var isInFrame = Keyboard.FocusOwner() == Environment.ProcessId && Native.Root(Keyboard.WindowWithFocus()) == frame;
                Console.WriteLine($"fact after the prompt that came while searching, the keyboard is {(isInFrame ? "with the main window" : "somewhere else")}");
                if (!isInFrame) foreach (var line in Keyboard.Trace ?? []) Console.WriteLine($"fact trace {line}");
                Require(leakedAfter is null, "The connection got the keyboard after a click on the prompt.");
                Require(isInFrame, "After the prompt the keyboard is not with the main window.");
            }
            Console.WriteLine($"fact prompt {whose}: it {(took ? "had" : "never had")} the keyboard by itself, before a click {(alone ? "Enter did not reach it" : "Enter reached it")}, {(seen ? "it could be seen" : "it was covered")}, after a click {(kept ? "it kept" : "it lost")} the keyboard and Enter {(answered ? "answered" : "did not answer")} it");
            if (isSearching && !(stays && leakedBefore is null && leakedAfter is null && took && alone && seen && kept && answered))
                foreach (var line in Keyboard.Trace ?? []) Console.WriteLine($"fact trace {line}");
            Require(took && alone && seen && kept && answered, $"The prompt {whose} does not behave.");
            if (answered) return;
            remote.Send(new SessionCommand("close-prompt"));
            await Until(5, () => !Native.IsShown(prompt), "The made-up prompt does not close.");
        }

        // The search is not moved from under the pointer: a click meant for it would go to the prompt. It says so instead.
        async Task PointerOverTheSearch()
        {
            Keyboard.Trace = [];
            window.Find("zzzz");
            await Task.Delay(500);
            var search = window.SearchBox.TryGetPlatformHandle()!.Handle;
            var before = Native.Area(search);
            Native.SetCursorPos((before.Left + before.Right) / 2, (before.Top + before.Bottom) / 2);
            var (prompt, _, _) = await ShowPrompt();
            await Task.Delay(1500);
            var (after, under, pointer) = (Native.Area(search), Native.Area(prompt), Native.Pointer());
            var stayed = after == before && before.Contains(pointer.X, pointer.Y);
            var says = window.SearchBox is { IsVisible: true, SaysPrompt: true, Typed: "zzzz" };
            Console.WriteLine($"fact with the pointer over the search, at {before} then {after}, the prompt at {under}: the search {(stayed ? "stayed" : "moved")} and {(says ? "says" : "does not say")} that a prompt waits");
            Require(before.Overlaps(under), "NOT MEASURED: the search does not lie over the prompt.");
            Require(stayed && says, "With the pointer over the search it moved, or does not say that a prompt waits.");
            remote.Send(new SessionCommand("close-prompt"));
            await Until(5, () => !Native.IsShown(prompt), "The made-up prompt does not close.");
            await Until(2, () => !window.SearchBox.SaysPrompt, "The search goes on saying that a prompt waits.", required: false);
            var isBack = !window.SearchBox.SaysPrompt;
            if (!stayed || !says || !isBack) foreach (var line in Keyboard.Trace ?? []) Console.WriteLine($"fact trace {line}");
            Require(isBack, "The search goes on saying that a prompt waits.");
            Keyboard.Trace = null;
            Console.WriteLine("ran: the search stays under the pointer and says that a prompt waits");
        }

        // The ways out of the search with the connection in front, each with real input.
        async Task LeavesTheSearch()
        {
            var (isWatching, wasOpen) = (true, false);
            var watching = Watch();
            // At no moment while the search is open may a connection's window be open to input.
            async Task Watch()
            {
                for (; isWatching; await Task.Delay(5))
                    wasOpen |= window.SearchBox.IsVisible && window.Tabs.OfType<RdpTab>().Any(t => t.Holder != 0 && Native.IsWindowEnabled(t.Holder) != 0);
            }
            bool HasIt() => Keyboard.Owner() == remote.ProcessId;
            bool IsInFrame() => Keyboard.FocusOwner() == Environment.ProcessId && Native.Root(Keyboard.WindowWithFocus()) == frame;
            bool IsClosed() => !window.SearchBox.IsVisible;
            // A place in the remote picture that is empty.
            (int X, int Y) Picture() => Native.At(remote.Holder, 30, 0.75);
            // A click at a place on the screen, after a look at what is there. A place above the screen is not where the
            // pointer goes, and what it then lies on can be something that does something.
            async Task ClickAt((int X, int Y) wanted)
            {
                // The pointer of the build machine once stayed where it was. Put there again for up to a second, and tell each try.
                var (at, tries, time) = (default((int X, int Y)), new List<string>(), Stopwatch.StartNew());
                while (true)
                {
                    var returned = Native.SetCursorPos(wanted.X, wanted.Y);
                    var error = Marshal.GetLastPInvokeError();
                    at = Native.Pointer();
                    tries.Add($"{returned}/{error}");
                    if (at == wanted || time.ElapsedMilliseconds >= 1000) break;
                    await Task.Delay(50);
                }
                var under = Native.WindowAt(at.X, at.Y);
                var control = window.InputHitTest(window.PointToClient(new PixelPoint(at.X, at.Y)))?.GetType().Name ?? "none";
                var isMain = Native.Root(under) == frame;
                Console.WriteLine($"fact click wanted at ({wanted.X}, {wanted.Y}), pointer at ({at.X}, {at.Y}), on {Native.ClassOf(under)} of {(isMain ? "the main window" : "ANOTHER window")}, control there {control}, tries {tries.Count} (returned/error: {string.Join(' ', tries)})");
                Require(at == wanted && isMain, "The place of a click is not on the screen, or not in the main window.");
                await Stage($"click {wanted.X} {wanted.Y}");
            }
            // A place in the window where a press does nothing: the status line, or else the edge of the sidebar.
            Task ClickElsewhere()
            {
                foreach (var place in CheckPlaces.Harmless(window))
                {
                    if (!window.Screens.All.Any(screen => screen.WorkingArea.Contains(place)) || Native.RootAt(place.X, place.Y) != frame) continue;
                    if (CheckPlaces.IsHarmless(window, place)) return ClickAt((place.X, place.Y));
                }
                Require(false, "No harmless place in the window is on the screen.");
                return Task.CompletedTask;
            }
            async Task FromTheConnection()
            {
                Keyboard.Trace = [];
                window.Select(remote);
                await Until(3, HasIt, "The remote desktop does not get the keyboard when its tab is chosen.");
                window.Find("zzzz");
                await Task.Delay(400);
            }
            async Task<bool> Types()
            {
                await Stage("type");
                await Until(2, () => window.SearchBox.Typed == "zzzzx", "", required: false);
                return window.SearchBox is { IsVisible: true, Typed: "zzzzx" } && Keyboard.FocusOwner() == Environment.ProcessId;
            }
            // A real key after the search is gone. It goes to what has the keyboard, which must not be the connection.
            async Task<bool> KeyStaysHere()
            {
                var had = !IsInFrame();
                await Stage("type");
                for (var time = Stopwatch.StartNew(); time.ElapsedMilliseconds < 400; await Task.Delay(5)) had |= HasIt();
                return !had && IsInFrame();
            }
            void Report(bool good, string fact)
            {
                Console.WriteLine($"fact {fact}{(wasOpen ? "; a connection was open to input while the search was open" : "")}");
                if (!good) foreach (var line in Keyboard.Trace ?? []) Console.WriteLine($"fact trace {line}");
                Require(good && !wasOpen, $"Leaving the search does not behave: {fact}.");
                wasOpen = false;
            }
            static string Yes(bool good) => good ? "yes" : "NO";

            await FromTheConnection();
            var typed = await Types();
            await ClickElsewhere();
            await Until(1.5, IsClosed, "", required: false);
            await Task.Delay(400);
            var (closed, kept) = (IsClosed(), await KeyStaysHere());
            // The search that is gone must not have the keys: Enter in it would open a host.
            var (tabs, shown, inactive) = (window.Tabs.Count, window.Current, !window.SearchBox.IsActive);
            await Stage("enter");
            await Task.Delay(300);
            var opened = window.Tabs.Count != tabs || window.Current != shown;
            Console.WriteLine($"fact after a click elsewhere the search {(inactive ? "is not active" : "IS STILL ACTIVE")} and Enter {(opened ? "OPENED a host" : "opens no host")}");
            Require(inactive && !opened, "The search that was closed still has the keys.");
            Report(typed && closed && kept, $"a click elsewhere in the window while searching: the key before arrived in the search {Yes(typed)}, the search closed {Yes(closed)}, the next key stayed with the main window {Yes(kept)}");

            await FromTheConnection();
            typed = await Types();
            var (x, y) = Picture();
            var reaches = Native.RootAt(x, y) == frame;
            await ClickAt((x, y));
            await Until(1.5, () => IsClosed() && HasIt(), "", required: false);
            var (first, second) = (IsClosed() && HasIt(), false);
            closed = IsClosed();
            if (!first)
            {
                await ClickAt((x, y));
                await Until(1.5, HasIt, "", required: false);
                second = HasIt();
            }
            Report(typed && reaches && closed && (first || second), $"a click on the picture while searching: the key before arrived in the search {Yes(typed)}, the search closed {Yes(closed)}, the first click gave the connection the keyboard {Yes(first)}{(first ? "" : $", the second {Yes(second)}")}");

            await FromTheConnection();
            typed = await Types();
            await Stage("other-program");
            await Until(2, IsClosed, "", required: false);
            var other = Native.ProcessNumber(Native.GetForegroundWindow());
            var isAway = other != 0 && other != Environment.ProcessId && other != remote.ProcessId;
            closed = IsClosed();
            await Stage("other-gone");
            await ClickElsewhere();
            await Task.Delay(500);
            kept = await KeyStaysHere();
            await ClickAt(Picture());
            await Until(1.5, HasIt, "", required: false);
            var back = HasIt();
            Report(typed && isAway && closed && kept && back, $"another program in front while searching: it was in front {Yes(isAway)}, the key before arrived in the search {Yes(typed)}, the search closed {Yes(closed)}, back in the window a key stayed there {Yes(kept)}, a click on the picture gave the connection the keyboard {Yes(back)}");

            // Back from another program without a click on the picture: the tab, or the keyboard, asks for the connection.
            foreach (var way in new[] { "a click on its tab", "Ctrl+Tab", "the search and Escape" })
            {
                await FromTheConnection();
                typed = await Types();
                await Stage("other-program");
                await Until(2, IsClosed, "", required: false);
                await Stage("other-gone");
                await ClickElsewhere();
                await Task.Delay(500);
                kept = await KeyStaysHere();
                if (way == "a click on its tab")
                {
                    var place = CheckPlaces.OnHead(window, remote);
                    await ClickAt((place.X, place.Y));
                }
                else if (way == "Ctrl+Tab")
                    for (var i = 0; i < window.Tabs.Count && (i == 0 || window.Current != remote); i++)
                    {
                        await Stage("next-tab");
                        await Task.Delay(500);
                    }
                else
                {
                    await Stage("press-search");
                    await Until(2, () => !IsClosed(), "", required: false);
                    await Task.Delay(300);
                    await Stage("escape");
                }
                await Until(2, () => IsClosed() && HasIt(), "", required: false);
                Report(typed && kept && window.Current == remote && HasIt(), $"back from another program, then {way}: a key stayed with the main window before {Yes(kept)}, the connection got the keyboard {Yes(HasIt())}");
            }

            await FromTheConnection();
            typed = await Types();
            await Stage("escape");
            await Until(2, () => IsClosed() && HasIt(), "", required: false);
            (closed, back) = (IsClosed(), HasIt());
            Report(typed && closed && back, $"Escape while searching: the key before arrived in the search {Yes(typed)}, the search closed {Yes(closed)}, the connection got the keyboard back {Yes(back)}");

            await FromTheConnection();
            var (prompt, _, _) = await ShowPrompt();
            await Task.Delay(300);
            typed = await Types();
            await Stage("escape");
            await Until(2, IsClosed, "", required: false);
            await Task.Delay(400);
            (closed, kept) = (IsClosed(), await KeyStaysHere());
            remote.Send(new SessionCommand("close-prompt"));
            await Until(5, () => !Native.IsShown(prompt), "The made-up prompt does not close.");
            await Task.Delay(500);
            var stayed = IsInFrame();
            Report(typed && closed && kept && stayed, $"Escape while searching with a prompt open: the key before arrived in the search {Yes(typed)}, the search closed {Yes(closed)}, the next key stayed with the main window {Yes(kept)}, also after the prompt was gone {Yes(stayed)}");

            // The same with a terminal in front, which is a part of the main window itself.
            window.Select(terminal);
            await Task.Delay(400);
            Keyboard.Trace = [];
            window.Find("zzzz");
            await Task.Delay(400);
            typed = await Types();
            await Stage("other-program");
            await Until(2, IsClosed, "", required: false);
            closed = IsClosed();
            await Stage("other-gone");
            await ClickElsewhere();
            await Task.Delay(500);
            var sent = Echoes();
            await Stage("type");
            await Task.Delay(700);
            kept = Echoes() == sent;
            var from = terminal.View.PointToScreen(new Avalonia.Point(terminal.View.Bounds.Width / 2, terminal.View.Bounds.Height / 2));
            await ClickAt((from.X, from.Y));
            await Task.Delay(300);
            await Stage("type");
            await Until(3, () => Echoes() > sent, "", required: false);
            back = Echoes() > sent;
            Report(typed && closed && kept && back, $"a terminal in front, another program in front while searching: the key before arrived in the search {Yes(typed)}, the search closed {Yes(closed)}, back in the window a key stayed out of the terminal {Yes(kept)}, after a click into the terminal a key arrived {Yes(back)}");
            int Echoes() => Shown(terminal).Count(c => c == 'x');
            Keyboard.Trace = null;

            // Two prompts at once: the second from a connection that is still signing in, to a server that says nothing.
            window.Select(remote);
            await Task.Delay(500);
            var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            silent.Start();
            Host slow = desk with { Id = Guid.NewGuid(), Name = "沒有回應", Address = "127.0.0.1", Port = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port };
            window.Book.Change(i => i with { Hosts = [slow, .. i.Hosts] });
            window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => h.Id == slow.Id ? h with { Allowed = i.AllowanceFor(h) } : h)] });
            // It says nothing, so only this tab is opened with the check of the certificate left out.
            var skipped = RdpTab.SkipsCertificateForTests;
            RdpTab late;
            try
            {
                RdpTab.SkipsCertificateForTests = true;
                window.Open(window.Book.Now.Hosts.Single(h => h.Id == slow.Id));
                late = (RdpTab)window.Current!;
                window.Select(remote);
                await Until(10, () => late.ProcessId != 0, "The connection to the server that says nothing has no process.");
            }
            finally { RdpTab.SkipsCertificateForTests = skipped; }
            await Task.Delay(1500);
            var (one, ax, ay) = await ShowPrompt();
            await Task.Delay(300);
            await Stage($"click {ax} {ay}");
            var before = remote.TestPrompt;
            var its = late.TestPrompt;
            var takenBack = Keyboard.TakenBack;
            late.Send(new SessionCommand("prompt"));
            await Until(5, () => late.TestPrompt != its && late.TestPrompt is { Kind: "prompt shown" }, "", required: false);
            if (late.TestPrompt is not { Kind: "prompt shown" }) Require(false, $"NOT MEASURED: no second prompt, the other connection is {late.State} {late.Detail}.");
            else
            {
                var two = (nint)long.Parse(late.TestPrompt.Text!);
                await Task.Delay(700);
                var grabbed = Keyboard.TakenBack > takenBack;
                var held = Native.Root(Keyboard.WindowWithFocus()) == one;
                Console.WriteLine($"fact two prompts: the second {(grabbed ? "took" : "never took")} the keyboard by itself, and the clicked first one {(held ? "has" : "does not have")} it");
                Require(held, "A second prompt took the keyboard from the one that is answered.");
                await Stage("enter");
                await Until(3, () => remote.TestPrompt != before && remote.TestPrompt is { Kind: "prompt answered" }, "", required: false);
                var answered = remote.TestPrompt is { Kind: "prompt answered" };
                await Task.Delay(700);
                var framed = IsInFrame();
                Console.WriteLine($"fact two prompts: Enter {(answered ? "answered" : "did not answer")} the first, and then the keyboard {(framed ? "was with the main window" : "was not with the main window")}");
                Require(framed, "With another prompt open a connection got the keyboard after the answer.");
                late.Send(new SessionCommand("close-prompt"));
                await Until(5, () => !Native.IsShown(two), "The second made-up prompt does not close.");
            }
            if (Native.IsShown(one))
            {
                remote.Send(new SessionCommand("close-prompt"));
                await Until(5, () => !Native.IsShown(one), "The made-up prompt does not close.");
            }
            window.Close(late);
            silent.Stop();

            isWatching = false;
            await watching;
            window.Select(remote);
            await Task.Delay(500);
        }

        // The real warning about a certificate: this computer by an address that its certificate does not name. That is the
        // only certificate that is ever accepted here, by a click, for one connection to the made-up list: nothing is
        // remembered, nothing is added to what Windows trusts, and no setting of the control is changed. At medium integrity
        // the sign-in follows. At low Windows lets nobody sign in to the computer itself, so there the answer is what counts.
        // The program has more rights than the connection process both times, on a runner too.
        async Task CertificateWarning()
        {
            foreach (var isMedium in new[] { true, false })
                foreach (var accepts in new[] { false, true })
                {
                    await Step($"the certificate warning of the control at {(isMedium ? "medium" : "low")}, {(accepts ? "accepted" : "refused")}", Need.RemoteTab, () => Warned(isMedium ? "medium" : "low", accepts), isMedium);
                }
            // With the rights that the person's connections have, which are low.
            await Step("the certificate warning with the accounts open", Need.RemoteTab, () => WarnedWhileTyping("the accounts"), signsInHere: false);
            await Step("the certificate warning with the search open", Need.RemoteTab, () => WarnedWhileTyping("the search"), signsInHere: false);
            // With the check of the program, whose card comes first. After the warnings of the control: an accepted card
            // writes down the certificate for the control.
            foreach (var isMedium in new[] { true, false })
                foreach (var accepts in new[] { false, true })
                {
                    await Step($"the certificate card at {(isMedium ? "medium" : "low")}, {(accepts ? "accepted" : "refused")}", Need.RemoteTab, () => Carded(isMedium ? "medium" : "low", accepts), isMedium);
                }
            await Step("the certificate card with the accounts open", Need.RemoteTab, () => CardedWhileTyping("the accounts"), signsInHere: false);
            await Step("the certificate card with the search open", Need.RemoteTab, () => CardedWhileTyping("the search"), signsInHere: false);
        }

        bool IsCard(RdpTab tab) => tab.CardText.StartsWith("第一次連到這台主機", StringComparison.Ordinal);

        // So that the next card is asked again, and the control has nothing written down.
        void ForgetOdd() => window.Book.Change(i => i with
        {
            Hosts = [.. i.Hosts.Where(h => h.Address != "127.0.0.2")], Servers = [.. i.Servers.Where(s => s.Host != "127.0.0.2")],
        });

        // The card of the program: nothing is started before the answer, nor after a no. After a yes the connection goes
        // on, and it is written down whether the control still warns by itself.
        async Task Carded(string level, bool accepts)
        {
            var about = $"certificate card at {level}, {(accepts ? "accepted" : "refused")}";
            var tab = OpenOdd($"憑證卡 {level} {accepts}");
            var connected = false;
            tab.Changed += () => connected |= tab.State == TabState.Connected;
            // Heard from the start: nothing is connected before the answer.
            List<SessionEvent> heard = [];
            tab.Reported = heard.Add;
            await Until(20, () => IsCard(tab), "", required: false);
            var isAsked = IsCard(tab) && tab.ProcessId == 0 && tab.NothingSent;
            Require(isAsked, $"No {about} before a connection process: the connection is {tab.State}, \"{tab.CardText.ReplaceLineEndings(" | ")}\".");
            if (isAsked)
            {
                // A yes in the first moment does not count.
                await Task.Delay(1500);
                var answer = accepts ? "連線並記住" : "取消";
                tab.Content.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == answer).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!accepts)
                {
                    await Task.Delay(3000);
                    Console.WriteLine($"fact {about}: the connection is {tab.State}, \"{tab.CardText.ReplaceLineEndings(" | ")}\", process {tab.ProcessId}");
                    Require(tab.State == TabState.Ended && tab.ProcessId == 0 && tab.NothingSent && !connected, $"After the {about} something was started.");
                }
                else
                {
                    await Until(20, () => tab.ProcessId != 0, "", required: false);
                    var process = tab.ProcessId;
                    Require(process != 0, $"After the {about} the connection does not go on.");
                    nint prompt = 0;
                    await Until(40, () => (prompt = Native.PromptOf(process)) != 0 || tab.State != TabState.Connecting, "", required: false);
                    Console.WriteLine($"fact {about}: with its certificate written down the control {(prompt != 0 ? $"STILL warns, \"{Native.TextOf(prompt)}\"" : "shows no warning of its own")}, the connection is {tab.State}, \"{tab.CardText.ReplaceLineEndings(" | ")}\"");
                    Require(!BadEnd.Is(tab.Detail), $"After the {about} the connection did not end well.");
                    // At low the connection is in a container, and the control reads the record that was written for it.
                    if (level == "low")
                    {
                        // A connection that did not get there at all shows no warning either.
                        var isPast = tab.State == TabState.Connected || tab.State == TabState.Ended && !tab.NothingSent;
                        Require(prompt == 0, "the control does not read the certificate record in the container");
                        Require(prompt != 0 || isPast, $"After the {about} no sign-in was tried, so the missing warning says nothing.");
                        // The control got as far as the server and ended there by itself, and the connection process did not
                        // stop before it because of the record.
                        var isRead = heard.Exists(r => r.Kind == "connecting") && heard.Exists(r => r is { Kind: "disconnected", Code: 2308, Extended: 7 })
                            && !heard.Exists(r => r.Kind == "certificate differs") && tab.TrialEnd != "憑證紀錄不符";
                        Require(isRead, $"After the {about} the control did not end by itself after it had connected: {string.Join(", ", heard.Select(r => $"{r.Kind} {r.Code}/{r.Extended}"))}.");
                        // The check looks whether this process was in a container.
                        if (prompt == 0 && isRead) Console.WriteLine($"record-read {process}");
                    }
                    // At low Windows lets nobody sign in to this computer.
                    if (prompt == 0 && level == "medium") Require(tab.State == TabState.Connected, $"After the {about} there is no sign-in.");
                }
            }
            window.Close(tab);
            ForgetOdd();
            await Task.Delay(500);
            if (connected) await BringBack(about);
            // So that the step does not count as one that ran.
            if (!isAsked) throw new InvalidOperationException($"No {about}, so nothing was answered.");
        }

        // The card takes no keyboard from the search or the accounts.
        async Task CardedWhileTyping(string place)
        {
            var about = $"certificate card with {place} open";
            window.Activate();
            await Task.Delay(300);
            var tab = OpenOdd($"憑證卡 {place}");
            if (place == "the search") window.Find("zzzz");
            else _ = window.ShowAccounts();
            bool IsOpen() => place == "the search" ? window.SearchBox.IsOpen : window.HasOtherWindow;
            var wasOpen = IsOpen() && !IsCard(tab);
            await Until(20, () => IsCard(tab), "", required: false);
            await Task.Delay(3000);
            var (isThere, isOpen) = (IsCard(tab) && tab.ProcessId == 0, IsOpen());
            var isLeft = !tab.Content.IsKeyboardFocusWithin && Keyboard.Owner() == Environment.ProcessId && Native.GetForegroundWindow() != frame;
            Console.WriteLine($"fact {about}: {place} {(wasOpen ? "was open before it" : "was NOT open before it")} and {(isOpen ? "still is" : "is NOT any more")}, the card {(isThere ? "is there" : "is NOT there")}, the keyboard {(isLeft ? "stayed where it was" : "did NOT stay")}");
            Require(wasOpen && isOpen && isThere && isLeft, $"The {about} takes the keyboard.");
            if (place == "the search") window.SearchBox.Hide();
            else foreach (var accounts in window.OwnedWindows.OfType<AccountsWindow>().ToArray()) accounts.Close();
            await Task.Delay(300);
            window.Close(tab);
            ForgetOdd();
            await Task.Delay(500);
        }

        RdpTab OpenOdd(string name)
        {
            Host odd = desk with { Id = Guid.NewGuid(), Name = name, Address = "127.0.0.2" };
            window.Book.Change(i => i with { Hosts = [odd, .. i.Hosts] });
            window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => h.Id == odd.Id ? h with { Allowed = i.AllowanceFor(h) } : h)] });
            window.Open(window.Book.Now.Hosts.Single(h => h.Id == odd.Id));
            return (RdpTab)window.Current!;
        }

        // Only for a tab that is to get the warning of the control: the check of the program is left out while it starts.
        async Task<(RdpTab, nint)> OpenUnchecked(string name, Func<RdpTab, Task> then)
        {
            var skipped = RdpTab.SkipsCertificateForTests;
            try
            {
                RdpTab.SkipsCertificateForTests = true;
                var tab = OpenOdd(name);
                await then(tab);
                nint prompt = 0;
                await Until(20, () => (prompt = Native.PromptOf(tab.ProcessId)) != 0 || tab.State != TabState.Connecting, "", required: false);
                return (tab, prompt);
            }
            finally { RdpTab.SkipsCertificateForTests = skipped; }
        }

        // The warning comes up while the person types in the program, where a connection that takes the keyboard back twice is
        // ended. The warning is no such one. Nobody answers it, so nobody signs in.
        async Task WarnedWhileTyping(string place)
        {
            var about = $"certificate warning with {place} open";
            window.Activate();
            await Task.Delay(300);
            var takenBack = Keyboard.TakenBack;
            bool IsOpen() => place == "the search" ? window.SearchBox.IsOpen : window.HasOtherWindow;
            var wasFirst = false;
            var (tab, prompt) = await OpenUnchecked($"憑證不符 {place}", opened =>
            {
                if (place == "the search") window.Find("zzzz");
                else _ = window.ShowAccounts();
                wasFirst = IsOpen() && Native.PromptOf(opened.ProcessId) == 0;
                return Task.CompletedTask;
            });
            var (most, hasUndone) = (0, false);
            async Task Watch(int time, Func<bool> isDone)
            {
                for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < time && !isDone(); await Task.Delay(10))
                    (most, hasUndone) = (Math.Max(most, Keyboard.GrabsOf(tab.ProcessId)), hasUndone || Keyboard.HasUndone(tab.ProcessId));
            }
            await Watch(20_000, () => (prompt = Native.PromptOf(tab.ProcessId)) != 0 || tab.State != TabState.Connecting);
            await Watch(5000, () => tab.State != TabState.Connecting);
            var (isThere, isOpen, isHere) = (prompt != 0 && Native.IsShown(prompt) && tab.State == TabState.Connecting, IsOpen(), Keyboard.Owner() == Environment.ProcessId);
            var took = Keyboard.TakenBack - takenBack;
            Console.WriteLine($"fact {about}: {place} {(wasFirst ? "was open before it" : "was NOT open before it")} and {(isOpen ? "still is" : "is NOT any more")}, the warning {(prompt == 0 ? "never came" : isThere ? "is still there" : "is GONE")}, the connection is {tab.State}, \"{tab.CardText.ReplaceLineEndings(" | ")}\", "
                + $"the keyboard was taken back {took} times and is {(isHere ? "with the program" : "NOT with the program")}, {most} grabs counted of {GrabRule<RdpProcess>.Most}, {(hasUndone ? "1 take-back" : "no take-back")} undone, the 2nd ends it");
            Require(took > 0, $"NOT MEASURED: the {about} never took the keyboard by itself, so taking it back was not checked.");
            Require(wasFirst && isOpen && isThere && isHere, $"The {about} is not left alone without the keyboard.");
            if (place == "the search") window.SearchBox.Hide();
            else foreach (var accounts in window.OwnedWindows.OfType<AccountsWindow>().ToArray()) accounts.Close();
            await Task.Delay(300);
            window.Close(tab);
            await Task.Delay(500);
        }

        async Task Warned(string level, bool accepts)
        {
            var about = $"certificate warning at {level}, {(accepts ? "accepted" : "refused")}";
            var takenBack = Keyboard.TakenBack;
            var connected = false;
            List<(string Kind, long At, long Told)> heard = [];
            var (tab, prompt) = await OpenUnchecked($"憑證不符 {level} {accepts}", opened =>
            {
                opened.Changed += () => connected |= opened.State == TabState.Connected;
                // Every report, with its codes and the exit code of the process. None has a user name or password.
                opened.Reported = report =>
                {
                    heard.Add((report.Kind, Environment.TickCount64, report.At));
                    if (report.Kind is not ("focus" or "listening")) Console.WriteLine($"fact {about}: report at {report.At} ms: {report.Kind} {report.Code}/{report.Extended} {report.Text?.ReplaceLineEndings(" ")}");
                };
                return Task.CompletedTask;
            });
            Console.WriteLine($"fact {about}: integrity 0x{Native.Integrity(tab.ProcessId):X} of the connection, 0x{Native.Integrity(Environment.ProcessId):X} of the program");
            if (prompt == 0)
            {
                await Task.Delay(1000);
                window.Close(tab);
                throw new InvalidOperationException($"No {about}: the connection is {tab.State}, \"{tab.CardText.ReplaceLineEndings(" | ")}\".");
            }
            await Task.Delay(500);
            var owner = Native.GetWindow(prompt, 4);
            var isOwn = owner != 0 && owner != frame && Native.ProcessNumber(owner) == (uint)tab.ProcessId;
            Console.WriteLine($"fact {about}: class {Native.ClassOf(prompt)}, {Keyboard.WhyHidden(prompt) ?? "plainly visible"}, title \"{Native.TextOf(prompt)}\", owner {(owner == 0 ? "none" : owner == frame ? "the main window" : $"{Native.ClassOf(owner)} of {Native.ProcessNumber(owner)}")}, "
                + $"main window {(Native.IsWindowEnabled(frame) != 0 ? "enabled" : "disabled")}, in front {Native.ClassOf(Native.GetForegroundWindow())} of {Native.ProcessNumber(Native.GetForegroundWindow())} (connection {tab.ProcessId}, main {Environment.ProcessId}), "
                + $"parts: {string.Join(", ", Native.Inside(prompt).Select(w => $"{Native.ClassOf(w)} \"{Native.ReadText(w)}\""))}");
            Require(isOwn && Native.IsWindowEnabled(frame) != 0, $"The {about} does not belong to its connection process alone.");
            // Nothing is written down for this one, so the control in its container has to warn. The check looks whether it was
            // in a container.
            if (!accepts && level == "low") Console.WriteLine($"record-missing {tab.ProcessId} {prompt}");
            await Stage($"certificate-{level}");
            // Once, with the rights that the person's connections have.
            var tookFirst = Keyboard.TakenBack > takenBack;
            if (!accepts && level == "low")
            {
                await IsLeftAlone(tab, prompt, about);
                // What was taken back there says nothing about what follows.
                takenBack = Keyboard.TakenBack;
            }
            if (!accepts)
            {
                var had = false;
                for (var time = Stopwatch.StartNew(); time.ElapsedMilliseconds < 1500; await Task.Delay(5)) had |= Native.Root(Keyboard.WindowWithKeyboard()) == prompt;
                await Stage("enter");
                await Task.Delay(500);
                var alone = Native.IsShown(prompt) && Native.Root(Keyboard.WindowWithKeyboard()) != prompt;
                var took = Keyboard.TakenBack > takenBack;
                Require(tookFirst || took || had, $"NOT MEASURED: the {about} never had the keyboard by itself, so taking it back was not checked.");
                // On the title bar, where there is nothing that could accept.
                var (x, y) = Native.Title(prompt);
                var seen = Native.RootAt(x, y) == prompt;
                await Stage($"click {x} {y}");
                await Task.Delay(1000);
                var kept = Native.Root(Keyboard.WindowWithFocus()) == prompt;
                Console.WriteLine($"fact {about}: before a click {(alone ? "Enter did not reach it" : "Enter reached it")}, {(seen ? "it could be seen" : "it was covered")}, after a click it {(kept ? "had" : "did not have")} the keyboard");
                Require(alone && seen && kept && (took || !had), $"The {about} does not behave.");
            }
            // The button itself, with the mouse, as a person does.
            var answer = accepts ? "Yes" : "No";
            var button = Native.Inside(prompt).FirstOrDefault(w => Native.ClassOf(w) == "Button" && Native.ReadText(w).Replace("&", "") == answer);
            Require(button != 0, $"The {about} has no button \"{answer}\".");
            // What happens to the keyboard from before the press on, told only when the first click does not end it.
            var traced = Keyboard.Trace;
            Keyboard.Trace = [];
            if (button != 0)
            {
                var (left, down) = Native.At(button, 10, 0.5);
                await Stage($"click {left} {down}");
            }
            bool IsDone() => accepts && level == "medium" ? tab.State != TabState.Connecting : tab.State == TabState.Ended;
            // Watched beside what follows, so that telling why it stays does not give it more time.
            var (sinceClick, isInTime, isClickedAgain) = (Stopwatch.StartNew(), false, false);
            async Task Watch()
            {
                while (!(isInTime = IsDone()) && sinceClick.Elapsed.TotalSeconds <= 30) await Task.Delay(20);
            }
            var watching = Watch();
            await Until(10, IsDone, "", required: false);
            if (button != 0 && !IsDone()) foreach (var line in Keyboard.Trace ?? []) Console.WriteLine($"fact trace {line}");
            Keyboard.Trace = traced;
            if (button != 0 && !IsDone()) isClickedAgain = await TellWhyItStays(tab, prompt, button, level, about, IsDone);
            await watching;
            Require(button == 0 || isInTime, $"The button of the {about} did not end anything within 30 s.");
            // What the second click does is only told.
            Require(!isClickedAgain, $"The first click on the button of the {about} did not end it.");
            await Task.Delay(1000);
            var isAsking = Native.PromptOf(tab.ProcessId) != 0;
            Console.WriteLine($"fact {about}: after the button the connection is {tab.State}, {(connected ? "it was signed in" : "never signed in")}, {(isAsking ? "a window is still there" : "no window")}, card \"{tab.CardText.ReplaceLineEndings(" | ")}\", front {Native.ClassOf(Native.GetForegroundWindow())} of {Native.ProcessNumber(Native.GetForegroundWindow())}");
            Require(!isAsking && !BadEnd.Is(tab.Detail), $"The {about} did not end well.");
            // The rule by which the low sign-in judges that there was no warning has to take this one for a warning.
            Require(LowSignInTest.Dialogs(heard, Environment.TickCount64).IsWarned, $"The rule for a warning of the control does not take the {about} for one.");
            if (accepts && level == "medium")
            {
                Require(tab.State == TabState.Connected, $"After the {about} there is no sign-in.");
                await Stage("accepted");
            }
            else Require(!connected && tab.State == TabState.Ended, $"After the {about} the connection did not end without a sign-in.");
            window.Close(tab);
            await Task.Delay(500);
            if (accepts && level == "medium") await BringBack(about);
        }

        // For a warning that stays after its button was clicked: whether the click missed, another window took the place,
        // or the connection process stopped answering. True when the button was clicked a second time.
        async Task<bool> TellWhyItStays(RdpTab tab, nint prompt, nint button, string level, string about, Func<bool> isDone)
        {
            var process = tab.ProcessId;
            var connection = Watchdog.Find(process);
            void Tell(string what) => Console.WriteLine($"fact {about}: {what.ReplaceLineEndings(" ")}");
            string Of(nint window) => window == 0 ? "no window" : $"0x{window:X} {Native.ClassOf(window)} of {Native.ProcessNumber(window)}{(window == prompt ? " (the warning)" : window == button ? " (the button)" : "")}";
            bool Responds() => Native.IsHungAppWindow(prompt) == 0 && Native.Answers(prompt);
            Tell($"10 s after the button the connection is {tab.State}, the clicked warning is {Of(prompt)}");
            // Not on this thread: a message to a window that has stopped waits, and the watchdog would take that for a stop here.
            var lines = await Task.Run(() => Native.Shown().Where(w => Native.ProcessNumber(w) == (uint)process).Select(w =>
                $"a window of the connection: {Of(w)}, title \"{Native.TextOf(w)}\", at {Native.Area(w)}, {(w == prompt ? "the original warning" : "not the original warning")}, "
                + $"parts: {string.Join(", ", Native.Inside(w).Select(part => $"{Native.ClassOf(part)} \"{Native.ReadText(part)}\""))}").ToArray());
            foreach (var line in lines) Tell(line);
            var told = await Task.Run(() => $"the warning is {(Native.IsHungAppWindow(prompt) != 0 ? "HUNG" : "not hung")} and {(Native.Answers(prompt) ? "answers" : "does NOT answer")} a message");
            Tell($"{told}; {(connection is null ? "the process is not watched any more" : $"{Volatile.Read(ref connection.Unanswered)} questions to the process are without an answer")}");
            Tell($"the button is {(Native.IsWindowEnabled(button) != 0 ? "enabled" : "disabled")}, the focus is on {Of(Keyboard.WindowWithFocus())}, keys go to {Of(Keyboard.WindowWithKeyboard())}, in front is {Of(Native.GetForegroundWindow())}");
            await Stage($"certificate-{level}-after");
            await Stage($"stacks {process}");
            var mayClick = await Task.Run(() => Responds() && Native.IsShown(prompt) && Native.ProcessNumber(prompt) == (uint)process && Native.Inside(prompt).Contains(button) && Native.IsShown(button));
            if (isDone() || !mayClick)
            {
                Tell($"no second click: {(isDone() ? "it has ended meanwhile" : "the warning or its button is gone, or it does not respond")}");
                return false;
            }
            var (left, down) = Native.At(button, 10, 0.5);
            Tell($"a second click at {left},{down}, on {Of(Native.WindowAt(left, down))}");
            await Stage($"click {left} {down}");
            await Until(10, isDone, "", required: false);
            Tell($"a second click {(isDone() ? "ended it" : "did not end it")}: the connection is {tab.State}");
            return true;
        }

        async Task BringBack(string about)
        {
            // That sign-in was to the same computer with the same account as `remote`, so Windows gave the session to it and
            // the connection of `remote` ended. What comes after needs `remote` connected, in front and with the keyboard.
            Console.WriteLine($"fact {about}: after its tab was closed, the remote desktop opened before it is {remote.State}, \"{remote.Detail}\"");
            window.Activate();
            window.Select(remote);
            if (remote.State != TabState.Connected) remote.Connect();
            await Until(90, () => remote.State == TabState.Connected, "The remote desktop does not come back after the accepted certificate warning.");
            await Until(10, () => window.Current == remote && Keyboard.FocusOwner() == remote.ProcessId, "The remote desktop does not have the keyboard after it came back.");
        }

        // The person reads the warning for a while, and brings it to the front without a click a few times. That must not end
        // the connection. The program has the front, so Windows lets it give that to the warning, as the taskbar would.
        async Task IsLeftAlone(RdpTab tab, nint prompt, string about)
        {
            const int few = 6;
            var (clock, times, most, longest, first) = (Stopwatch.StartNew(), 0, 0, 0L, 0);
            var since = (Stopwatch?)null;
            var (isEnabled, reached, inFront) = (true, 0, 0);
            // A grab is counted at the look that takes the keyboard back, so none is missed between two looks here.
            for (int? before = null; clock.ElapsedMilliseconds < 15_000 && tab.State == TabState.Connecting; await Task.Delay(10))
            {
                if (times < 3 && clock.ElapsedMilliseconds >= 6000 + times * 3000)
                {
                    if (times++ == 0) first = most;
                    // Only the program in front may give the front away.
                    if (Native.ProcessNumber(Native.GetForegroundWindow()) == (uint)Environment.ProcessId) inFront++;
                    before = Keyboard.GrabsOf(tab.ProcessId);
                    Native.SetForegroundWindow(prompt);
                }
                var count = Keyboard.GrabsOf(tab.ProcessId);
                most = Math.Max(most, count);
                if (count > before) (reached, before) = (reached + 1, null);
                isEnabled &= Native.IsWindowEnabled(frame) != 0;
                if (Native.Root(Keyboard.WindowWithKeyboard()) == prompt)
                {
                    longest = Math.Max(longest, (since ??= Stopwatch.StartNew()).ElapsedMilliseconds);
                }
                else since = null;
            }
            var isThere = tab.State == TabState.Connecting && Native.IsShown(prompt);
            Console.WriteLine($"fact {about}: left alone for {clock.ElapsedMilliseconds} ms it is {(isThere ? "still there" : $"GONE, {tab.State}, \"{tab.CardText.ReplaceLineEndings(" | ")}\"")}, {first} grabs counted before it was brought to the front without a click, "
                + $"{most} after {times} times, the program was in front {inFront} times before that and took the keyboard back from it {reached} times after it, the limit is {GrabRule<RdpProcess>.Most}, it had the keyboard for at most {longest} ms, the main window was {(isEnabled ? "always enabled" : "DISABLED for a time")}");
            Require(isThere && times == 3 && most <= few, $"The {about} does not stay when nobody answers it.");
            Require(inFront == 3, $"NOT MEASURED: the program was in front only {inFront} of 3 times before it brought the {about} to the front.");
            Require(reached == 3, $"NOT MEASURED: the {about} got the keyboard only {reached} of 3 times that it was brought to the front.");
        }

        // Without a saved password the program asks, in the tab. The account window of Windows must never come.
        async Task WithoutAccount()
        {
            var before = Native.Shown();
            var windows = false;
            var isWatching = true;
            var watching = Watch();
            async Task Watch()
            {
                for (; isWatching; await Task.Delay(100))
                    windows |= Native.Shown().Any(w => !before.Contains(w) && NameOf((int)Native.ProcessNumber(w)) == "CredentialUIBroker");
            }
            bool IsFocusIn(RdpTab tab) => window.FocusManager?.GetFocusedElement() is Visual element && tab.Content.IsVisualAncestorOf(element);
            RdpTab Open(string name)
            {
                Host bare = desk with { Id = Guid.NewGuid(), Name = name, Account = null, Group = null };
                window.Book.Change(i => i with { Hosts = [bare, .. i.Hosts] });
                window.Open(window.Book.Now.Hosts.Single(h => h.Id == bare.Id));
                return (RdpTab)window.Current!;
            }

            window.Activate();
            await Task.Delay(500);
            var tab = Open("沒有帳號");
            await Until(10, () => tab.Asking is not null, "A host without an account does not ask for one.");
            await Task.Delay(1500);
            var opened = IsFocusIn(tab) && tab.ProcessId == 0;
            Console.WriteLine($"fact without a saved account: the program {(tab.Asking is null ? "did not ask" : "asked in the tab")}, the keyboard of a host just opened {(opened ? "was in the question" : "was not in the question")}");
            Require(opened, "The question of a host just opened does not have the keyboard, or a connection was started before it.");
            await Stage("no-account");
            window.Close(tab);

            tab = Open("在後面");
            window.Select(remote);
            await Until(10, () => tab.Asking is not null, "A tab behind does not ask.");
            await Task.Delay(1000);
            var (hadFocus, owner, far) = (IsFocusIn(tab), Keyboard.FocusOwner(), $"{remote.State} \"{remote.Detail}\", process {remote.ProcessId}");
            window.Select(tab);
            await Task.Delay(500);
            var chosen = IsFocusIn(tab);
            var quiet = !hadFocus && owner == remote.ProcessId && !chosen;
            Console.WriteLine($"fact the question of a tab behind {(quiet ? "took no keyboard, also not when its tab was chosen" : "is NOT as it should be")}: "
                + $"the focus {(hadFocus ? "was" : "was not")} in it before its tab was chosen and {(chosen ? "was" : "was not")} after, the keyboard was then with process {owner} "
                + $"(main window {Environment.ProcessId}), and the remote desktop was {far}");
            Require(quiet, "The question of a tab behind took the keyboard.");
            window.Close(tab);

            foreach (var (kind, name, secret) in new[]
            {
                ("a wrong password", user, "wrong" + Guid.NewGuid()),
                ("an expired password", Environment.GetEnvironmentVariable("FASTREMOTE_TEST_EXPIRED_USER") ?? "", Environment.GetEnvironmentVariable("FASTREMOTE_TEST_EXPIRED_PASSWORD") ?? ""),
                ("a disabled account", Environment.GetEnvironmentVariable("FASTREMOTE_TEST_DISABLED_USER") ?? "", Environment.GetEnvironmentVariable("FASTREMOTE_TEST_DISABLED_PASSWORD") ?? ""),
            })
            {
                if (name.Length == 0)
                {
                    Console.WriteLine($"fact NOT TESTED: {kind}, this computer has no such user");
                    problems.Add($"NOT TESTED: {kind}, this computer has no such user.");
                    continue;
                }
                tab = Open(kind);
                await Until(10, () => tab.Asking is not null, "A host without an account does not ask for one.");
                var card = tab.Asking!;
                (card.User.Text, card.Password.Text) = ($"{Environment.MachineName}\\{name}", secret);
                await Stage("sign-ins-mark");
                card.Connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(60, () => tab.State == TabState.Connected || tab.State == TabState.Ended && tab.Detail != "等待帳號密碼", "", required: false);
                // Long enough for a second try that must not come.
                await Task.Delay(4000);
                Console.WriteLine($"fact {kind} typed into the question: {tab.State} {tab.Detail}, a window of CredentialUIBroker {(windows ? "APPEARED" : "never appeared")}");
                Require(!windows, $"Windows asked in its own window after {kind}.");
                Require(tab.State == TabState.Ended, $"The connection with {kind} did not end.");
                if (kind == "a wrong password")
                {
                    await Stage("sign-ins-expect 1");
                    Require(tab.Detail == "登入被拒絕", $"A wrong password ended with: {tab.Detail}.");
                }
                window.Close(tab);
                Console.WriteLine($"ran: without a saved account, {kind}");
            }
            isWatching = false;
            await watching;
            Console.WriteLine($"fact while the program asked, a window of CredentialUIBroker {(windows ? "APPEARED" : "never appeared")}");
            Require(!windows, "Windows asked in its own window.");
            window.Select(remote);

            static string NameOf(int process)
            {
                try { return Process.GetProcessById(process).ProcessName; }
                catch (Exception problem) when (problem is ArgumentException or InvalidOperationException) { return "an unknown process"; }
            }
        }

        async Task SignsInBehindTheSearch(Tab tab, string name)
        {
            window.Find();
            await Task.Delay(500);
            tab.Connect();
            await Until(60, () => tab.State == TabState.Connected, $"{name} does not come back.");
            await Task.Delay(1500);
            var stays = window.SearchBox is { IsVisible: true, IsActive: true } && Keyboard.FocusOwner() == Environment.ProcessId;
            Console.WriteLine($"fact {name} signed in behind the search, which {(stays ? "kept" : "lost")} the keyboard");
            Require(stays, $"{name} took the keyboard from the search when it signed in.");
            window.SearchBox.Hide();
            window.Activate();
        }

        async Task Until(double seconds, Func<bool> done, string otherwise, bool required = true)
        {
            var time = Stopwatch.StartNew();
            while (!done())
            {
                if (time.Elapsed.TotalSeconds > seconds)
                {
                    if (!required) return;
                    await Stage("failed");
                    throw new TimeoutException(otherwise);
                }
                await Task.Delay(50);
            }
        }

        async Task Press(string text)
        {
            Button? Find() => desktop.Windows.OfType<SmallWindow>().SelectMany(w => w.GetVisualDescendants()).OfType<Button>().FirstOrDefault(b => b.Content as string == text);
            await Until(20, () => Find() is not null, $"There is no button {text}.");
            await Task.Delay(800);
            if (text.StartsWith("指紋", StringComparison.Ordinal)) await Stage("first-time");
            Find()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        static async Task Stage(string name)
        {
            await Task.Delay(300);
            Console.WriteLine($"stage {name}");
            await Task.Run(Console.ReadLine);
        }

        static string Shown(SshTab tab)
        {
            var text = new System.Text.StringBuilder();
            using (tab.View.Enter())
                for (var row = 0; row < tab.View.Text.Rows; row++)
                    foreach (var cell in tab.View.Text.Line(row))
                        if (cell.Text > 0) text.Append(char.ConvertFromUtf32(cell.Text));
            return text.ToString();
        }
    }

    /// <summary>What has to be there for a step.</summary>
    private enum Need { Nothing, RemoteTab, Remote, Both }

    /// <summary>What the checks ask Windows about windows.</summary>
    private static unsafe partial class Native
    {
        /// <summary>A visible window of its own that this process shows, or 0.</summary>
        public static nint PromptOf(int process)
        {
            for (var window = FindWindowExW(0, 0, 0, 0); window != 0; window = FindWindowExW(0, window, 0, 0))
                if (ProcessOf(window) == process && IsWindowVisible(window) != 0) return window;
            return 0;
        }

        public static uint ProcessNumber(nint window) => (uint)ProcessOf(window);
        private static int ProcessOf(nint window)
        {
            uint process = 0;
            GetWindowThreadProcessId(window, &process);
            return (int)process;
        }

        /// <summary>The visible windows of all programs.</summary>
        public static HashSet<nint> Shown()
        {
            HashSet<nint> all = [];
            for (var window = FindWindowExW(0, 0, 0, 0); window != 0; window = FindWindowExW(0, window, 0, 0))
                if (IsWindowVisible(window) != 0) all.Add(window);
            return all;
        }

        public static string TextOf(nint window)
        {
            var text = stackalloc char[200];
            return new string(text, 0, GetWindowTextW(window, text, 200));
        }

        public static nint Root(nint window) => GetAncestor(window, 2);

        /// <summary>All the windows inside a window.</summary>
        public static List<nint> Inside(nint window)
        {
            List<nint> all = [];
            for (var child = FindWindowExW(window, 0, 0, 0); child != 0; child = FindWindowExW(window, child, 0, 0))
            {
                all.Add(child);
                all.AddRange(Inside(child));
            }
            return all;
        }

        /// <summary>The text of a control of another process, which GetWindowText does not read.</summary>
        public static string ReadText(nint window)
        {
            var text = stackalloc char[200];
            nint length = 0;
            const uint getText = 0x000D, abortIfHung = 2;
            SendMessageTimeoutW(window, getText, 200, (nint)text, abortIfHung, 1000, &length);
            return new string(text, 0, (int)length);
        }

        /// <summary>Whether the thread of a window takes a message within a second.</summary>
        public static bool Answers(nint window)
        {
            nint result = 0;
            const uint nothing = 0, abortIfHung = 2;
            return SendMessageTimeoutW(window, nothing, 0, 0, abortIfHung, 1000, &result) != 0;
        }

        /// <summary>The integrity level of a process, such as 0x2000 for medium, or 0.</summary>
        public static int Integrity(int process)
        {
            const uint limited = 0x1000, query = 0x8;
            const int integrityLevel = 25;
            var handle = OpenProcess(limited, 0, process);
            if (handle == 0) return 0;
            nint token = 0;
            var label = stackalloc byte[256];
            uint size = 0;
            var level = 0;
            if (OpenProcessToken(handle, query, &token) != 0 && GetTokenInformation(token, integrityLevel, label, 256, &size) != 0)
            {
                var sid = *(byte**)label;
                level = *(int*)(sid + 8 + 4 * (sid[1] - 1));
            }
            if (token != 0) CloseHandle(token);
            CloseHandle(handle);
            return level;
        }

        [LibraryImport("user32")] private static partial nint SendMessageTimeoutW(nint window, uint message, nint w, nint l, uint how, uint milliseconds, nint* result);
        [LibraryImport("kernel32")] private static partial nint OpenProcess(uint access, int inherit, int process);
        [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
        [LibraryImport("advapi32")] private static partial int OpenProcessToken(nint process, uint access, nint* token);
        [LibraryImport("advapi32")] private static partial int GetTokenInformation(nint token, int kind, void* data, uint size, uint* needed);
        public static PlaceBox Area(nint window)
        {
            var area = stackalloc int[4];
            return GetWindowRect(window, area) != 0 ? new(area[0], area[1], area[2], area[3]) : default;
        }

        public static nint WindowAt(int x, int y) => WindowFromPoint(new Point { X = x, Y = y });
        public static nint RootAt(int x, int y) => Root(WindowAt(x, y));

        public static (int X, int Y) Pointer()
        {
            Point point;
            return GetCursorPos(&point) != 0 ? (point.X, point.Y) : default;
        }
        public static bool IsShown(nint window) => IsWindowVisible(window) != 0;

        /// <summary>A place in a window, so far from its left edge and at this part of its height.</summary>
        public static (int X, int Y) At(nint window, int left, double down)
        {
            var area = stackalloc int[4];
            GetWindowRect(window, area);
            return (area[0] + left, area[1] + (int)((area[3] - area[1]) * down));
        }

        /// <summary>The middle of the title bar, where there is nothing to press.</summary>
        public static (int X, int Y) Title(nint window)
        {
            var area = stackalloc int[4];
            GetWindowRect(window, area);
            return ((area[0] + area[2]) / 2, area[1] + 15);
        }

        public static string ClassOf(nint window)
        {
            var name = stackalloc char[100];
            return new string(name, 0, GetClassNameW(window, name, 100));
        }

        private struct Point
        {
            public int X, Y;
        }

        [LibraryImport("user32")] private static partial nint FindWindowExW(nint parent, nint after, nint windowClass, nint title);
        [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
        [LibraryImport("user32")] private static partial int IsWindowVisible(nint window);
        [LibraryImport("user32")] public static partial int IsWindowEnabled(nint window);
        [LibraryImport("user32")] public static partial int IsHungAppWindow(nint window);
        [LibraryImport("user32")] private static partial nint GetAncestor(nint window, uint flags);
        [LibraryImport("user32")] public static partial nint GetWindow(nint window, uint which);
        [LibraryImport("user32")] public static partial nint GetForegroundWindow();
        [LibraryImport("user32")] private static partial int GetWindowRect(nint window, int* area);
        [LibraryImport("user32")] private static partial int GetClassNameW(nint window, char* name, int size);
        [LibraryImport("user32")] private static partial int GetWindowTextW(nint window, char* text, int size);
        [LibraryImport("user32")] private static partial nint WindowFromPoint(Point point);
        [LibraryImport("user32", SetLastError = true)] public static partial int SetCursorPos(int x, int y);
        [LibraryImport("user32")] public static partial int SetForegroundWindow(nint window);
        [LibraryImport("user32")] private static partial int GetCursorPos(Point* point);
        [LibraryImport("user32")] public static partial int PostMessageW(nint window, uint message, nint w, nint l);
    }

    /// <summary>
    /// The size of the screen inside the remote session, which a script there writes down twice a second. See
    /// tools/prepare-loopback.ps1. Zero when there is nothing new.
    /// </summary>
    private static (int Width, int Height) RemoteScreen(string file)
    {
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromSeconds(3)) return default;
            return File.ReadAllText(file).Split() is [var width, var height, ..] && int.TryParse(width, out var w) && int.TryParse(height, out var h) ? (w, h) : default;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or ArgumentException) { return default; }
    }

    private sealed class TrialWindowOnce(MainWindow owner)
    {
        public async Task Show(Func<Task> look)
        {
            var window = new TrialWindow();
            window.Show(owner);
            await Task.Delay(400);
            await look();
            window.Close();
        }
    }
}
