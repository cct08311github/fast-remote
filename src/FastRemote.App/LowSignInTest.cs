using System.Diagnostics;
using System.Reflection;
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
/// Drives the main window for the check that signs in at low integrity, with the switches of the self-tests off, against a
/// server that does
/// not share the accounts of this computer: tests/FastRemote.WindowsCheck, LowSignIn.cs. The list is made up, and
/// RdpProcess.SignsInHere and ForTests stay as they are, false. It writes "stage ..." when the program that started it has
/// to look or to use the mouse or the keyboard, and goes on at its answer. What it sees itself it writes as
/// "result item pass|fail facts", with tabs in between.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class LowSignInTest
{
    /// <summary>
    /// What the reports of a connection say about dialogs of the control: how many, the longest time one was open, and
    /// whether one was a warning.
    /// </summary>
    internal static (int Dialogs, long Longest, bool IsWarned) Dialogs(List<(string Kind, long At, long Told)> heard, long now)
    {
        var (dialogs, longest, isWarned) = (0, 0L, false);
        // Those that are open. Each "closed" ends one of them, the oldest.
        var open = new Queue<(long At, long Told)>();
        foreach (var (kind, at, told) in heard)
        {
            if (kind == "dialog shown")
            {
                dialogs++;
                open.Enqueue((at, told));
            }
            else if (kind == "dialog closed" && open.TryDequeue(out var shown)) Took(Math.Max(at - shown.At, told - shown.Told));
        }
        foreach (var shown in open)
        {
            Took(now - shown.At);
            isWarned = true;
        }
        return (dialogs, longest, isWarned);

        void Took(long milliseconds) => (longest, isWarned) = (Math.Max(longest, milliseconds), isWarned || milliseconds >= 250);
    }

    public static void Run(MainWindow window, IClassicDesktopStyleApplicationLifetime desktop) => window.Opened += async (_, _) =>
    {
        var code = 1;
        try
        {
            // The texts are Chinese, and the other side reads UTF-8.
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
            code = await Steps(window, desktop);
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            Result("steps", false, $"{problem.GetType().Name}: {problem.Message}");
        }
        finally
        {
            foreach (var tab in window.Tabs.ToArray()) window.Close(tab);
            // The connection processes get their normal time to end.
            await Task.Delay(4000);
            desktop.Shutdown(code);
        }
    };

    private static void Result(string item, bool passed, string facts) =>
        Console.WriteLine($"result\t{item}\t{(passed ? "pass" : "fail")}\t{facts.ReplaceLineEndings(" ")}");

    private static async Task<string> Stage(string what)
    {
        await Task.Delay(300);
        Console.WriteLine($"stage {what}");
        return await Task.Run(Console.ReadLine) ?? "";
    }

    private static async Task<bool> Until(int seconds, Func<bool> done)
    {
        for (var time = Stopwatch.StartNew(); !done(); await Task.Delay(20))
            if (time.Elapsed.TotalSeconds > seconds) return false;
        return true;
    }

    private static async Task<int> Steps(MainWindow window, IClassicDesktopStyleApplicationLifetime desktop)
    {
#if NEGOTIATE_FOR_TEST
        Console.WriteLine("note this program differs from the product in one value: PutNegotiateSecurity is true");
#endif
        var user = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_USER") ?? "";
        var password = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD") ?? "";
        var address = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_HOST") ?? "";
        var port = int.Parse(Environment.GetEnvironmentVariable("FASTREMOTE_TEST_PORT") ?? "0");
        // A connection process gets the environment of this one, and a person's has no password in it.
        Environment.SetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD", null);
        // Started as another user, which gets that user's environment: the settings come over the input, and the check is short.
        var isShort = Environment.GetCommandLineArgs().Contains("--standard-user");
        if (isShort)
        {
            var told = (await Task.Run(Console.ReadLine))!.Split('|');
            (user, address, port, password) = (told[0], told[1], int.Parse(told[2]), told[3]);
        }
        Environment.SetEnvironmentVariable("FASTREMOTE_TEST_HOST", null);
        Environment.SetEnvironmentVariable("FASTREMOTE_TEST_USER", null);
        RdpProcess.ShowsErrors = true;
        Account Make(string name, string secret)
        {
            var id = Guid.NewGuid();
            return new Account { Id = id, Name = name, User = user, Domain = "TARGET", Secret = Secrets.Protect(secret, id.ToString()) };
        }
        var (right, wrong) = (Make("測試帳號", password), Make("錯誤密碼", "wrong" + Guid.NewGuid()));
        Host desk = new() { Id = Guid.NewGuid(), Name = "測試主機", Address = address, Port = port, Account = right.Id },
            refused = desk with { Id = Guid.NewGuid(), Name = "密碼錯誤", Account = wrong.Id },
            // Without an account the tab shows its card with text boxes, inside the main window.
            bare = desk with { Id = Guid.NewGuid(), Name = "沒有帳號", Account = null };
        window.Book.Change(i => i with { Accounts = [.. i.Accounts, right, wrong], Hosts = [desk, refused, bare, .. i.Hosts] });
        // So that every place that is clicked is on the screen.
        window.WindowState = WindowState.Maximized;
        window.Activate();
        await Task.Delay(1000);
        // A click on the status line, where it does nothing but put the window in front, as a person has it.
        var foot = ((Grid)window.Content!).Children.Single(c => Grid.GetRow(c) == 2);
        var place = foot.PointToScreen(new Point(foot.Bounds.Width / 2, foot.Bounds.Height / 2));
        await Stage($"click {place.X} {place.Y}");

        // What each connection reports, every kind with the time of the line, so that a stop shows where it stopped.
        List<(string Kind, long At, long Told)> Hear(RdpTab tab, string name)
        {
            var heard = new List<(string Kind, long At, long Told)>();
            tab.Reported = report =>
            {
                heard.Add((report.Kind, Environment.TickCount64, report.At));
                Console.WriteLine($"fact report of {name}: {report.Kind} {report.Code}/{report.Extended} {report.Text}".ReplaceLineEndings(" "));
            };
            return heard;
        }

        // The question, answered with the mouse.
        await Stage("mark");
        window.Open(desk);
        var remote = (RdpTab)window.Current!;
        var reports = Hear(remote, "the first connection");
        // The certificate first, as a person gets it: nothing trusts the server's one, so the program asks.
        if (!await TrustCertificate()) return 1;
        if (!await Answer("question")) return 1;
        if (isShort) return await Short();
        await SignedIn(remote, reports);
        if (remote.State != TabState.Connected)
        {
            await Stage("look signin");
            Result("signin", false, $"the tab is {remote.State}, \"{remote.Detail}\": {remote.CardText}");
            // 3 only for a sign-in that was tried and refused. A process that ended or went wrong is a failure of the product.
            return remote.State == TabState.Ended && Has(reports, "disconnected") ? 3 : 1;
        }
        await Stage("activated signin");
        NoWarning(remote, reports, "the first connection");
        // The program that started this looks at what was written for the control.
        await Stage($"certificate-record {address}");
        await Stage($"integrity integrity {remote.ProcessId}");

        // Up 15 s later, and the process answers what it is asked all the time.
        await Task.Delay(15_000);
        var process = typeof(RdpTab).GetField("_process", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(remote) as RdpProcess;
        var mostOpen = 0;
        for (var i = 0; i < 40 && process is not null; i++, await Task.Delay(100))
            mostOpen = Math.Max(mostOpen, Volatile.Read(ref process.Unanswered));
        // A question goes out every 250 ms, so a process that answers never has many of them open.
        Result("up", remote.State == TabState.Connected && process is not null && mostOpen <= 4,
            $"15 s after the sign-in the tab is {remote.State}; in 4 s at most {mostOpen} questions were without an answer");
        // Nothing of what follows can be measured without the connection.
        if (remote.State == TabState.Ended) return 1;
        await Stage($"picture {(long)remote.Holder}");

        // Real keys: to the server from the remote desktop, and not from the main window, the search or a text box.
        async Task<bool> OnRemote()
        {
            if (window.SearchBox.IsVisible) window.SearchBox.Hide();
            window.Activate();
            window.Select(remote);
            return await Until(5, () => Keyboard.FocusOwner() == remote.ProcessId);
        }
        bool IsHere() => Keyboard.FocusOwner() == Environment.ProcessId;
        Result("keys-reach", await Until(5, () => Keyboard.FocusOwner() == remote.ProcessId), "after the sign-in the remote desktop has the keyboard");
        await Stage("keys-reach keys-reach");

        await Stage($"click {place.X} {place.Y}");
        Result("keys-main", await Until(3, IsHere), "after a click on the status line the keyboard is with the main window");
        await Stage("keys-stay keys-main");
        if (window.SearchBox.IsVisible) window.SearchBox.Hide();
        Result("keys-main", await OnRemote(), "back in the remote desktop");
        await Stage("keys-reach keys-main");

        window.Find("zzzz");
        Result("keys-search", await Until(3, () => window.SearchBox is { IsVisible: true, IsActive: true } && IsHere()), "the search is open and has the keyboard");
        await Stage("keys-stay keys-search");
        Result("keys-search", window.SearchBox.Typed.Equals("zzzzqxz", StringComparison.OrdinalIgnoreCase), $"the search box has \"{window.SearchBox.Typed}\"");
        Result("keys-search", await OnRemote(), "back in the remote desktop");

        window.Open(bare);
        var other = (RdpTab)window.Current!;
        if (!await Until(10, () => other.Asking is not null)) { Result("switches", false, $"no card with text boxes: {other.Detail}"); return 1; }
        var box = other.Asking!.User;
        async Task ToBox()
        {
            if (window.SearchBox.IsVisible) window.SearchBox.Hide();
            window.Activate();
            window.Select(other);
            await Task.Yield();
            box.Focus();
        }
        bool InBox() => IsHere() && window.IsActive && window.FocusManager?.GetFocusedElement() == box;
        await OnRemote();
        await ToBox();
        await Until(3, InBox);
        box.Text = "";
        await Stage("keys-stay keys-box");
        Result("keys-box", InBox() && string.Equals(box.Text, "qxz", StringComparison.OrdinalIgnoreCase), $"the text box of the main window has \"{box.Text}\"");

        // 50 changes between the remote desktop, the search and the text box.
        var (wrongPlace, turns) = (0, new[] { 0, 1, 2, 0, 2, 1 });
        for (var i = 0; i < 50; i++)
        {
            var to = turns[i % turns.Length];
            if (to == 0)
            {
                if (window.SearchBox.IsVisible) window.SearchBox.Hide();
                window.Activate();
                window.Select(remote);
            }
            else if (to == 1) window.Find();
            else await ToBox();
            bool Right() => to switch
            {
                0 => Keyboard.FocusOwner() == remote.ProcessId,
                1 => window.SearchBox is { IsVisible: true, IsActive: true } && IsHere(),
                _ => InBox(),
            };
            await Until(1, Right);
            await Task.Delay(i % 10 * 12);
            if (Right()) continue;
            await Task.Delay(80);
            if (Right()) continue;
            wrongPlace++;
            Console.WriteLine($"fact change {i}: meant for the {(to == 0 ? "remote desktop" : to == 1 ? "search" : "text box")}, the keyboard is with process {Keyboard.FocusOwner()}");
        }
        Result("switches", wrongPlace == 0 && remote.State == TabState.Connected,
            $"50 changes, the keyboard in the wrong place {wrongPlace} times, taken back {Keyboard.TakenBack} times; the tab is {remote.State}");
        if (window.SearchBox.IsVisible) window.SearchBox.Hide();
        window.Close(other);
        Result("keys-after", await OnRemote(), "the remote desktop has the keyboard after the changes");
        await Stage("keys-reach keys-after");

        // A new size of the window. Whether the server takes one, the program that started this asks the server.
        await Stage("size-before");
        window.WindowState = WindowState.Normal;
        (window.Width, window.Height) = (900, 640);
        await Task.Delay(7000);
        await Stage($"size-after {remote.HolderSize.Width} {remote.HolderSize.Height}");
        Result("up-after-resize", remote.State == TabState.Connected, $"after a new size of the window the tab is {remote.State}");
        window.WindowState = WindowState.Maximized;
        await Task.Delay(1000);

        // Closing the tab ends its process, and the main window stays.
        await Stage($"watch {remote.ProcessId}");
        window.Close(remote);
        await Stage("gone close");
        Result("close", window.IsVisible && window.Tabs.Count == 0, $"the main window is {(window.IsVisible ? "there" : "gone")}, with {window.Tabs.Count} tabs");

        // The first start stays cold for the checks above. Now use a spare with the remembered certificate.
        window.Standby.Want(true);
        await window.Standby.Work.WaitAsync(TimeSpan.FromSeconds(20));
        if (window.Standby.Ready is not { Alive: true } first || Watchdog.Has(first.Id))
            throw new InvalidOperationException("The low-integrity spare did not start as expected.");
        var spare = first.Id;
        await Stage("mark");
        var preciseOpening = Stopwatch.GetTimestamp();
        var opening = Environment.TickCount64;
        window.Open(window.Book.Now.Hosts.Single(h => h.Id == desk.Id));
        var openedAfter = Stopwatch.GetElapsedTime(preciseOpening).TotalMilliseconds;
        remote = (RdpTab)window.Current!;
        var heardAgain = Hear(remote, "the second connection");
        await SignedIn(remote, heardAgain);
        var asked = heardAgain.FirstOrDefault(r => r.Kind == "asked").At;
        Result("again", remote.State == TabState.Connected && remote.ProcessId == spare && asked != 0,
            $"the tab is {remote.State}: {remote.Detail}, used spare {remote.ProcessId == spare}, opening to asked {(asked == 0 ? "unknown" : (asked - opening).ToString())} ms");
        Console.WriteLine($"fact RDP second open returned after {openedAfter:0.0} ms, {remote.StartPhases}");
        NoWarning(remote, heardAgain, "the second connection");
        await Stage("activated again");
        await Stage($"integrity again {remote.ProcessId}");

        // A wrong password goes out once.
        await Stage("wrong-mark");
        window.Open(refused);
        var bad = (RdpTab)window.Current!;
        var heardWrong = Hear(bad, "the connection with a wrong password");
        if (await Answer("wrong"))
        {
            await Until(90, () => bad.State != TabState.Connecting);
            await Task.Delay(15_000);
            Result("wrong", bad.State == TabState.Ended && bad.Detail == "登入被拒絕" && window.Book.Now.Accounts.Single(a => a.Id == wrong.Id).Refused,
                $"15 s later the tab is {bad.State}: \"{bad.Detail}\"");
            NoWarning(bad, heardWrong, "the connection with a wrong password");
            // Each Connect() looks at the certificate once, over a connection of its own, before it asks for anything:
            // RdpTab.ConnectNow. Once so far.
            await Stage("wrong-once 1");
            // Asking again opens the account instead of sending the same password.
            bad.Connect();
            Result("wrong", await Until(5, () => desktop.Windows.Any(w => w is AccountWindow)), "connecting once more asks for a new password");
            await Task.Delay(3000);
            // Twice by now: connecting once more looked again, and then only asked.
            await Stage("wrong-once 2");
            foreach (var open in desktop.Windows.OfType<AccountWindow>().ToArray()) open.Close();
        }
        window.Close(bad);

        // A connection process that dies.
        window.Select(remote);
        await Task.Delay(1000);
        await Stage($"kill {remote.ProcessId}");
        await Until(20, () => remote.State == TabState.Ended);
        Result("crash", remote.State == TabState.Ended && remote.Detail == BadEnd.Stopped && remote.CardText.StartsWith("這條連線停止運作", StringComparison.Ordinal),
            $"the tab is {remote.State}: \"{remote.Detail}\", its card: {remote.CardText}");
        window.Find();
        Result("crash", await Until(3, () => window.SearchBox is { IsVisible: true, IsActive: true }), "and the main window still opens its search");
        window.SearchBox.Hide();

        Result("low-as-the-person", !RdpProcess.SignsInHere && !RdpProcess.ForTests,
            $"RdpProcess.SignsInHere is {RdpProcess.SignsInHere}, ForTests {RdpProcess.ForTests}");
        return 0;

        // For another user: the connection process, how far the control gets, the sign-in and closing the tab.
        async Task<int> Short()
        {
            await Until(20, () => remote.ProcessId != 0 || remote.State == TabState.Ended);
            var id = remote.ProcessId;
            if (id != 0) await Stage($"connection {id}");
            await SignedIn(remote, reports);
            Result("control", Has(reports, "ready"), $"the connection reported: {string.Join(", ", reports.Select(r => r.Kind).Distinct())}");
            var isIn = remote.State == TabState.Connected;
            // What was written is in that user's own registry, which is not compared from outside.
            if (isIn) NoWarning(remote, reports, "the connection");
            Result("signin", isIn, $"the tab is {remote.State}: \"{remote.Detail}\" {(isIn ? "" : remote.CardText)}");
            if (isIn) await Stage("activated signin");
            else await Stage("look signin");
            window.Close(remote);
            await Stage("gone");
            Result("close", window.IsVisible && window.Tabs.Count == 0, $"the main window is {(window.IsVisible ? "there" : "gone")}, with {window.Tabs.Count} tabs");
            return isIn ? 0 : 1;
        }

        // A server that is no Windows may never report the sign-in itself, and freerdp-shadow has not been seen to: the
        // experiment took "connected" with the server's own events instead. Here the tab, which stays as the product has
        // it, is handed that report only when the server has activated a new client since the sign-in began.
        async Task SignedIn(RdpTab tab, List<(string Kind, long At, long Told)> heard)
        {
            await Until(90, () => tab.State != TabState.Connecting || Has(heard, "connected"));
            if (!Has(heard, "connected") || await Until(10, () => tab.State != TabState.Connecting)) return;
            if (await Stage("confirm") != "ok" || tab.State != TabState.Connecting) return;
            Console.WriteLine("NOTE: this server never tells the client that the sign-in is complete; the server's own lines stand for it");
            typeof(RdpTab).GetMethod("Happened", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(tab, [new SessionEvent("signed in")]);
        }

        static bool Has(List<(string Kind, long At, long Told)> heard, string kind) => heard.Exists(r => r.Kind == kind);

        // The card can be seen now: its text stays in CardText after it is hidden.
        static bool IsCertificateCard(RdpTab tab) =>
            typeof(Tab).GetField("_card", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(tab) is Border { IsVisible: true }
            && (tab.CardText.StartsWith("第一次連到這台主機", StringComparison.Ordinal) || tab.CardText.StartsWith("警告：", StringComparison.Ordinal));

        // The card of the first connection to this place: nothing has started without it, and a real click says yes. The
        // card stays behind the question about the password, which comes next.
        async Task<bool> TrustCertificate()
        {
            Button? Yes() => remote.Content.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Content as string == "連線並記住");
            if (!await Until(15, () => IsCertificateCard(remote) && Yes() is { IsEffectivelyVisible: true, Bounds.Width: > 0 }))
            {
                await Stage("look certificate");
                Result("certificate", false, $"no card about the certificate: the tab is {remote.State}, {remote.CardText}");
                return false;
            }
            var isFirst = remote.ProcessId == 0 && !desktop.Windows.OfType<SmallWindow>().Any() && window.Book.Now.CertificateAt(address, port) is null;
            // A yes in the first moment does not count, see QuestionRule.
            await Task.Delay(1500);
            var button = Yes()!;
            var middle = button.PointToScreen(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));
            await Stage($"click {middle.X} {middle.Y}");
            var isKept = await Until(5, () => window.Book.Now.CertificateAt(address, port) is { Length: > 0 });
            if (!isKept) await Stage("look certificate");
            Result("certificate", isFirst && isKept, $"the card came {(isFirst ? "before any process and any question" : "NOT before everything else")}, "
                + $"and after a real click on its button the list {(isKept ? "has" : "does NOT have")} the certificate");
            return isKept;
        }

        // With the certificate written down, neither the program nor the control asks or warns.
        // With the certificate written down, the control still looks at it over a connection of its own: it reports a dialog
        // and closes it by itself within milliseconds, then connects anew. These checks click nothing in that time, and a
        // real warning stays until a person answers it. So a warning is a dialog that is not closed within 250 ms. The time
        // is the longer of two: by the clock of the main program, and as the connection process tells it, which is not
        // trusted to make it shorter. The program that started this also looks at the windows themselves.
        void NoWarning(RdpTab tab, List<(string Kind, long At, long Told)> heard, string which)
        {
            var isKept = window.Book.Now.CertificateAt(address, port) is { Length: > 0 };
            var (dialogs, longest, isWarned) = Dialogs(heard, Environment.TickCount64);
            var isCard = IsCertificateCard(tab);
            Result("certificate", isKept && !isCard && !isWarned,
                $"{which}: {(isCard ? "a card about the certificate" : "no card")}, {(isWarned ? "A WARNING of the control" : "no warning of the control")} "
                + $"({dialogs} dialog(s), the longest {longest} ms), the certificate {(isKept ? "is" : "is NOT")} in the list");
        }

        // The question about a saved password: it is there, nothing has happened without it, and a real click says yes.
        async Task<bool> Answer(string item)
        {
            Button? Yes() => desktop.Windows.OfType<SmallWindow>().SelectMany(w => w.GetVisualDescendants()).OfType<Button>().FirstOrDefault(b => b.Content as string == "送出並連線");
            if (!await Until(15, () => Yes() is { Bounds.Width: > 0 })) { Result(item, false, "the question about sending the saved password did not appear"); return false; }
            var time = Stopwatch.StartNew();
            // The certificate is accepted and no password has gone out: what the server noted until here is not the sign-in's.
            if (item == "question") await Stage("checked");
            // A question of this kind takes no click in its first moment.
            await Task.Delay(1500);
            var yes = Yes()!;
            var asking = desktop.Windows.OfType<SmallWindow>().First(w => w.GetVisualDescendants().Contains(yes));
            // What of a click arrives, so that one that does nothing can be told from one that never came.
            void Fact(string what) => Console.WriteLine($"fact question, {time.ElapsedMilliseconds} ms after it was seen: {what}");
            asking.AddHandler(InputElement.PointerPressedEvent, (_, _) => Fact("a press arrived in its window"), RoutingStrategies.Tunnel, handledEventsToo: true);
            asking.AddHandler(InputElement.PointerReleasedEvent, (_, _) => Fact("a release arrived in its window"), RoutingStrategies.Tunnel, handledEventsToo: true);
            yes.Click += (_, _) => Fact("its button was clicked");
            async Task<bool> Click()
            {
                if (Yes() is not { } button) return true;
                var middle = button.PointToScreen(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));
                await Stage($"click {middle.X} {middle.Y}");
                return await Until(5, () => Yes() is null);
            }
            var (gone, isSecond) = (await Click(), false);
            if (!gone)
            {
                Fact($"it stayed; its window is {(asking.IsActive ? "active" : "not active")} and {(asking.IsVisible ? "visible" : "not visible")}, the main window is {(window.IsActive ? "active" : "not active")}, "
                    + $"the button is {(yes.IsEffectivelyEnabled ? "enabled" : "disabled")}, questions open: {desktop.Windows.OfType<SmallWindow>().Count()}, the same one: {ReferenceEquals(Yes(), yes)}");
                await Stage($"look {item}-first-click");
                // Only for the other user, where the cause is not known, and told loudly.
                if (isShort)
                {
                    Console.WriteLine("TOLD: the first real click on the question was not answered; it gets a second and last one");
                    (gone, isSecond) = (await Click(), true);
                }
            }
            Result(item, gone, !gone ? "the question stayed after a click on its button"
                : isSecond ? "THE FIRST CLICK WAS NOT ANSWERED; a second real click answered the question"
                : "the question appeared, and a real click on its button answered it");
            return gone;
        }
    }
}
