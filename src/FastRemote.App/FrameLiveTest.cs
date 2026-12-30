using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>
/// For the Windows checks, with a real connection: what only Windows can show of full screen and of a tab in a window of its
/// own. The bar is not covered, the connection follows the size and is not made anew, and the keyboard protection neither
/// lets a connection keep the keyboard from the frame nor takes one in its own window for a prompt.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class FrameLiveTest
{
    public static async Task Run(MainWindow window, string address, List<string> problems)
    {
        var id = Guid.NewGuid();
        var account = new Account { Id = id, Name = "測試 視窗", User = Environment.GetEnvironmentVariable("FASTREMOTE_TEST_USER") ?? "", Domain = Environment.MachineName, Secret = Secrets.Protect(Environment.GetEnvironmentVariable("FASTREMOTE_TEST_PASSWORD") ?? "", id.ToString()) };
        var host = new Host { Id = Guid.NewGuid(), Name = "視窗測試", Address = address, Account = id };
        window.Book.Change(i => i with { Accounts = [.. i.Accounts, account], Hosts = [.. i.Hosts, host] });
        window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => h.Id == host.Id ? h with { Allowed = i.AllowanceFor(h) } : h)] });
        foreach (var open in window.Tabs.ToArray()) window.Close(open);
        var other = host with { Id = Guid.NewGuid(), Name = "另一個分頁", Protocol = Protocol.Vnc, Account = null };
        window.WindowState = Avalonia.Controls.WindowState.Normal;
        // In the corner of the screen, so that the made-up prompts, which have a fixed place, do not come up on the head
        // of a tab or on the status line, from where they would be moved away.
        window.Position = default;
        window.Activate();
        window.Open(host);
        var remote = (RdpTab)window.Current!;
        if (!await Until(90, () => remote.State == TabState.Connected))
        {
            problems.Add($"frames: no connection ({remote.Detail}).");
            return;
        }
        await Task.Delay(4000);
        var (process, size) = (remote.ProcessId, remote.HolderSize);
        bool HasKeys() => Keyboard.Owner() == remote.ProcessId;

        window.ToggleFullScreen();
        Require(await Until(10, () => remote.HolderSize.Width > size.Width && remote.HolderSize.Height > size.Height), "the picture does not grow in full screen");
        await Task.Delay(1500);
        Require(IsOursAbove(remote.Holder, (int)(FullScreenRule.BarHeight * window.RenderScaling / 2)), "something of another process covers the bar of full screen");
        remote.TakeKeyboard();
        Require(await Until(10, HasKeys), "the connection does not get the keyboard in full screen");
        await KeptOffTheBar(Bars().FirstOrDefault(), "a window of a connection does not stay on the bar");
        window.TakeKeyboardBack();
        Require(await Until(5, () => Keyboard.Owner() == Environment.ProcessId), "the frame does not get the keyboard back in full screen");
        Keyboard.Trace = [];
        await NeedsAClick("in full screen");
        // The connection did not have the keyboard when the prompt came, so only the person gives it: asking is not enough.
        remote.TakeKeyboard();
        Require(!await Until(1, HasKeys), "after a prompt, the connection that did not have the keyboard got it without a press");
        await Task.Delay(500);
        var (x, y) = PlaceOnPicture(remote.Holder);
        Require(IsPointerThere(x, y, window.TryGetPlatformHandle()!.Handle), "NOT MEASURED: the place of the click is not on the picture");
        await LiveSteps.Stage($"click {x} {y}");
        Require(await Until(10, HasKeys), "a press on the picture does not give the connection the keyboard in full screen");
        Ran("after a prompt without the keyboard the picture has to be pressed");
        // And one that had the keyboard before the prompt has it again after the answer, by itself.
        Keyboard.Trace = [];
        await NeedsAClick("in full screen over the connection with the keyboard");
        Require(await Until(10, HasKeys), "after a prompt, the connection that had the keyboard does not have it again in full screen");
        Ran("after a prompt the connection that had the keyboard has it again");
        await SearchBar(window, window.FullScreenBar, "search from the full-screen bar");
        // The key of full screen, while the connection has the keyboard, which is what it is registered for.
        await LiveSteps.Stage("press-break");
        var left = await Until(5, () => window.FullScreen == FullScreenMode.Off);
        if (window.IsHotKeyRefused) Require(false, "NOT MEASURED: Windows did not let Ctrl+Alt+Break be registered");
        else
        {
            Require(left, "Ctrl+Alt+Break did not leave full screen");
            Ran("leaving full screen with its key");
        }
        if (window.FullScreen != FullScreenMode.Off) window.ToggleFullScreen();
        Require(await Until(10, () => remote.HolderSize == size), "the picture does not have its size again after full screen");
        Ran("full screen");

        // Out of full screen the tabs and the status line say where the person is.
        await Task.Delay(1000);
        var places = Bars().OrderBy(b => b.Top).ToArray();
        Require(places.Length == 2, $"with a connection in the main window {places.Length} places are kept free, not the strip of the tabs and the status line");
        if (places.Length == 2)
        {
            await KeptOffTheBar(places[1], "a window of a connection does not stay on the status line");
            await KeptOffTheBar(places[0], "a window of a connection does not stay on the tab strip");
        }

        // Also with another kind of tab in front, and the connection behind it.
        window.Book.Change(i => i with { Hosts = [.. i.Hosts, other] });
        window.Open(other);
        await Task.Delay(1500);
        if (window.Current is not RdpTab && Bars().OrderBy(b => b.Top).ToArray() is [var tabStrip, _])
            await KeptOffTheBar(tabStrip, "a window of a connection behind another tab does not stay on the tab strip");
        else Require(false, "NOT MEASURED: no other tab in front of the connection, or the strip and the status line are not kept free with it");
        foreach (var open in window.Tabs.Where(t => t != remote).ToArray()) window.Close(open);
        window.Select(remote);
        await Task.Delay(1500);

        // Over all monitors. With one monitor the window has to be as large as the desktop that Windows names, without a frame.
        window.SpreadForChecks();
        await Task.Delay(2000);
        Require(window.FullScreen == FullScreenMode.AllMonitors && IsVirtualScreen(window.TryGetPlatformHandle()!.Handle), "the window over all monitors does not have the bounds of the virtual screen");
        Require(remote.ProcessId == process && remote.HolderSize.Width > size.Width, "the picture over all monitors was connected anew or did not grow");
        window.ToggleFullScreen();
        Require(await Until(10, () => remote.HolderSize == size), "the picture does not have its size again after all monitors");
        var monitors = window.Screens.All.Count;
        Ran(monitors == 1 ? "all monitors, on one monitor" : $"all monitors, on {monitors} monitors");
        var two = monitors > 1;
        Console.WriteLine($"fact frames: NOT MEASURED{(two ? "" : ", needs two monitors: the area around them, negative coordinates, different heights")}; different scalings, a monitor going away, the taskbar on a second monitor");

        window.Detach(remote);
        await Task.Delay(2000);
        Require(remote.ProcessId == process && remote.State == TabState.Connected, "moving to a window of its own ended the connection");
        Require(window.Front != window && window.IsFrame(GetAncestor(remote.Holder, 2)), "the picture is not inside the new window");
        // So that the made-up prompt below does not come up on its bar, from where it would be moved away.
        window.Front.Position = default;
        remote.TakeKeyboard();
        Require(await Until(10, HasKeys), "the connection does not get the keyboard in its own window");
        await Task.Delay(3000);
        Require(HasKeys() && Keyboard.GrabsOf(process) == 0, "the protection takes a connection in its own window for one that grabs");
        await NeedsAClick("in a window of its own");
        remote.TakeKeyboard();
        Require(await Until(10, HasKeys), "the connection does not get the keyboard again in its own window");
        if (window.Front is TabWindow apartFrame)
        {
            apartFrame.ToggleFullScreen();
            try
            {
                await Task.Delay(1500);
                remote.TakeKeyboard();
                await SearchBar(apartFrame, apartFrame.Bar, "search from a detached full-screen bar");
            }
            finally
            {
                if (apartFrame.WindowState == WindowState.FullScreen) apartFrame.ToggleFullScreen();
            }
            await Task.Delay(1000);
        }
        window.Activate();
        Require(await Until(5, () => !HasKeys()), "a connection in another window keeps the keyboard when the main window is used");
        await Task.Delay(1500);
        Require(!HasKeys(), "activating the main window gave the keyboard to the connection of another window");

        window.Return(remote);
        await Task.Delay(2000);
        Require(remote.ProcessId == process && remote.State == TabState.Connected && window.Front == window, "coming back ended the connection");
        Require(window.IsFrame(GetAncestor(remote.Holder, 2)), "the picture is not back inside the main window");
        Ran("a window of its own");
        await SideBySide();
        window.Close(remote);

        // A connection in a window of its own, behind, that takes the focus and so brings its window up. With another tab in
        // use, with a card for a password open, and with a question of this program open: it never gets the keyboard.
        var asking = host with { Id = Guid.NewGuid(), Name = "等密碼" };
        window.Book.Change(i => i with { Hosts = [.. i.Hosts, asking] });
        foreach (var scene in new[] { "another tab in use", "a password card open", "a question of the program open" })
        {
            window.Open(host);
            remote = (RdpTab)window.Current!;
            if (!await Until(90, () => remote.State == TabState.Connected))
            {
                problems.Add($"frames: no connection for {scene} ({remote.Detail}).");
                break;
            }
            await Task.Delay(4000);
            var its = remote.ProcessId;
            window.Detach(remote);
            await Task.Delay(1500);
            window.Open(other);
            // The main window is in front, so that the other one has to come up.
            window.Activate();
            await Task.Delay(500);
            Task? question = null;
            if (scene == "a password card open")
            {
                await window.OpenAs(asking);
                Require(await Until(30, () => window.Current is RdpTab { Asking: not null }), "no card for a password came");
            }
            else if (scene == "a question of the program open")
            {
                question = window.ShowAccounts();
                Require(await Until(10, () => window.HasOtherWindow), "no question came");
            }
            var front = window.Current;
            await Task.Delay(1500);
            var frame = GetAncestor(remote.Holder, 2);
            var (wasBehind, cameUp) = (GetForegroundWindow() != frame, false);
            var apart = window.Frames.First(w => w.TryGetPlatformHandle()?.Handle == frame);
            apart.Activated += (_, _) => cameUp = true;
            // Windows lets another process put a window in front only if the one in front allows it.
            AllowSetForegroundWindow(its);
            remote.Send(new FastRemote.Rdp.SessionCommand("front-cling"));
            var isDone = await Until(5, () => remote.TestPrompt is { Kind: "fronted" });
            var did = remote.TestPrompt;
            // Time for it to be taken back, and for one that goes on to be ended. One that is left with the keyboard as
            // if it had a right to it is not ended, and is seen below.
            await Until(8, () => remote.State != TabState.Connected);
            // Without the activation the scene did not happen, and what follows says nothing.
            var happened = wasBehind && cameUp && isDone && did is { Code: 1 } && (scene != "another tab in use" || window.Current == remote);
            Require(happened, $"NOT MEASURED with {scene}: the window of the connection was not activated (behind {wasBehind}, came up {cameUp}, Windows {did?.Code}, focus {did?.Extended})");
            var time = Stopwatch.StartNew();
            var had = 0;
            while (time.ElapsedMilliseconds < 4000)
            {
                if (Keyboard.Owner() == its) had++;
                await Task.Delay(50);
            }
            Require(had == 0, $"with {scene}, a connection that took the focus in its own window had the keyboard at {had} looks");
            if (scene != "another tab in use") Require(window.Current == front, $"with {scene}, the tab in front changed");
            if (happened) Ran($"a connection behind takes the focus, {scene}");
            foreach (var open in window.OwnedWindows.OfType<AccountsWindow>().ToArray()) open.Close();
            if (question is not null) await question;
            foreach (var open in window.Tabs.ToArray()) window.Close(open);
            await Task.Delay(1000);
        }
        await ClosedFromTheBar();
        await NoRoomFor();
        window.Book.Change(i => i with { Hosts = [.. i.Hosts.Where(h => h.Id != host.Id && h.Id != other.Id && h.Id != asking.Id)], Accounts = [.. i.Accounts.Where(a => a.Id != id)] });
        Keyboard.Trace = null;
        Console.WriteLine("fact frames: full screen and a window of its own checked");

        // A made-up prompt of the connection that is being typed into: it gets no key until it is clicked. With real keys.
        async Task NeedsAClick(string where)
        {
            var (old, takenBack) = (remote.TestPrompt, Keyboard.TakenBack);
            remote.Send(new FastRemote.Rdp.SessionCommand("prompt"));
            if (!await Until(10, () => remote.TestPrompt != old && remote.TestPrompt is { Kind: "prompt shown" }))
            {
                Require(false, $"NOT MEASURED: no prompt {where}");
                return;
            }
            var shown = remote.TestPrompt!;
            var (prompt, x, y) = ((nint)long.Parse(shown.Text!), shown.Code, shown.Extended);
            bool IsAnswered() => remote.TestPrompt is { Kind: "prompt answered" };
            await Task.Delay(500);
            await LiveSteps.Stage("enter");
            await Task.Delay(500);
            // Without this the rest could pass for a prompt that never came near the keyboard.
            var took = Keyboard.TakenBack > takenBack;
            var alone = !IsAnswered() && GetAncestor(Keyboard.WindowWithKeyboard(), 2) != prompt;
            await LiveSteps.Stage($"click {x} {y}");
            await Task.Delay(500);
            var kept = GetAncestor(Keyboard.WindowWithFocus(), 2) == prompt;
            await LiveSteps.Stage("enter");
            var answered = await Until(3, IsAnswered);
            Console.WriteLine($"fact frames: a prompt {where} {(took ? "had" : "never had")} the keyboard by itself, before a click {(alone ? "Enter did not reach it" : "Enter reached it")}, after a click {(kept ? "it had" : "it did not have")} the keyboard and Enter {(answered ? "answered" : "did not answer")} it");
            Require(took && alone && kept && answered, $"the prompt {where} does not need a click before it gets keys");
            if (!answered)
            {
                remote.Send(new FastRemote.Rdp.SessionCommand("close-prompt"));
                await Task.Delay(1000);
            }
            Ran($"a prompt {where} needs a click");
        }

        // A small window of the connection on top of such a place is moved off it, and nothing else changes.
        async Task KeptOffTheBar(PlaceBox bar, string step)
        {
            var (old, had) = (remote.TestPrompt, Keyboard.Owner());
            var (left, top) = (bar.Left + 4, bar.Top + 4);
            var time = Stopwatch.StartNew();
            remote.Send(new FastRemote.Rdp.SessionCommand("bar-window") { X = left, Y = top, Width = 160, Height = 24 });
            if (!await Until(10, () => remote.TestPrompt != old && remote.TestPrompt is { Kind: "bar window", Code: 1 }) || bar.Bottom <= top)
            {
                Require(false, $"NOT MEASURED: no window for: {step}");
                return;
            }
            var its = (nint)long.Parse(remote.TestPrompt!.Text!);
            // Where it may be put: all of the screen beside a full screen, else what the taskbar leaves.
            PixelRect? Area() => window.Screens.ScreenFromWindow(window) is not { } screen ? null
                : window.FullScreen != FullScreenMode.Off || window.WindowState == Avalonia.Controls.WindowState.FullScreen ? screen.Bounds : screen.WorkingArea;
            // Still there, not moved sideways, wholly inside that from top to bottom, and on no place that is kept free. Right
            // above or below one of them, or at the bottom of the area when the covered one reaches below that, as a status
            // line behind the taskbar does.
            bool IsMoved() => IsWindowVisible(its) != 0 && BoxOf(its) is var box && box.Left == left && Bars().Append(bar).ToArray() is var kept
                && Area() is { } area && box.Top >= area.Y && box.Bottom <= area.Bottom
                && (kept.Any(b => box.Top == b.Bottom || box.Bottom == b.Top) || box.Bottom == area.Bottom && bar.Bottom > area.Bottom)
                && !kept.Any(b => BarRule.Covers(box, b, false));
            while (!IsMoved() && time.ElapsedMilliseconds < 1500) await Task.Delay(20);
            var took = time.ElapsedMilliseconds;
            var isOff = IsMoved();
            Console.WriteLine($"fact frames: {step}: the window was {(isOff ? "" : "NOT ")}moved off after {took} ms; bar {bar}, window {BoxOf(its)}, area {Area()}");
            await Task.Delay(500);
            var isKept = remote.State == TabState.Connected && remote.ProcessId == process && Keyboard.Owner() == had;
            Require(isOff && IsMoved(), $"not so: {step}");
            Require(isKept, $"moving a window off ended the connection or moved the keyboard: {step}");
            remote.Send(new FastRemote.Rdp.SessionCommand("close-bar-window"));
            await Until(5, () => BoxOf(its) == default);
            if (isOff && isKept) Ran(step);
        }

        // Two connections beside each other. The second goes to a server that says nothing; the connections of this part start
        // with the rights of the program, not in a container, so it can be on this computer.
        async Task SideBySide()
        {
            const string step = "two connections side by side";
            var failed = problems.Count;
            var (process, alone, height) = (remote.ProcessId, remote.HolderSize, window.Height);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var slow = host with { Id = Guid.NewGuid(), Name = "沒有回應", Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
            try
            {
                window.Book.Change(i => i with { Hosts = [.. i.Hosts, slow] });
                window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => h.Id == slow.Id ? h with { Allowed = i.AllowanceFor(h) } : h)] });
                // It says nothing, so only this tab is opened with the check of the certificate left out.
                var skipped = RdpTab.SkipsCertificateForTests;
                RdpTab silent;
                try
                {
                    RdpTab.SkipsCertificateForTests = true;
                    window.Open(window.Book.Now.Hosts.Single(h => h.Id == slow.Id));
                    silent = (RdpTab)window.Current!;
                    await Until(10, () => silent.ProcessId != 0);
                }
                finally { RdpTab.SkipsCertificateForTests = skipped; }
                if (silent.ProcessId == 0)
                {
                    Require(false, $"NOT MEASURED: the connection to the server that says nothing has no process ({silent.Detail}), for: {step}");
                    return;
                }

                window.Select(remote);
                window.Activate();
                window.Arrange(PaneLayout.Columns);
                await Task.Delay(2000);
                bool IsEnabled(RdpTab tab) => IsWindowEnabled(tab.Holder) != 0;
                // In pixels of the desktop: where the layout has the content, and where its picture is.
                PlaceBox PlaceOf(RdpTab tab)
                {
                    var (from, to) = (tab.Content.PointToScreen(default), tab.Content.PointToScreen(new Point(tab.Content.Bounds.Width, tab.Content.Bounds.Height)));
                    return new(from.X, from.Y, to.X, to.Y);
                }
                bool IsIn(RdpTab tab) => BoxOf(tab.Holder) is var picture && PlaceOf(tab) is var place && Math.Abs(picture.Left - place.Left) <= 2 && Math.Abs(picture.Top - place.Top) <= 2
                    && Math.Abs(picture.Right - place.Right) <= 2 && Math.Abs(picture.Bottom - place.Bottom) <= 2;
                Console.WriteLine($"fact frames: {step}: pictures {BoxOf(remote.Holder)} and {BoxOf(silent.Holder)}, places {PlaceOf(remote)} and {PlaceOf(silent)}");
                Require(IsWindowVisible(remote.Holder) != 0 && IsWindowVisible(silent.Holder) != 0, "side by side, not both pictures can be seen");
                Require(await Until(5, () => IsIn(remote) && IsIn(silent)), "side by side, a picture does not have the size of its place");
                Require(BoxOf(remote.Holder).Right <= BoxOf(silent.Holder).Left, "the two pictures are not beside each other");
                Require(remote.ProcessId == process && remote.State == TabState.Connected && IsRunning(process) && IsRunning(silent.ProcessId), "side by side, a connection process is gone, or the first connection was made anew");
                Require(window.Current == remote && IsEnabled(remote) && !IsEnabled(silent), "not only the picture of the tab in front is open to input");
                window.Select(silent);
                await Task.Delay(500);
                Require(IsEnabled(silent) && !IsEnabled(remote), "after choosing the other tab, not only its picture is open to input");
                window.Select(remote);
                await Task.Delay(500);

                // A real press on the picture that is not in front chooses it, and one back gives the signed-in one the keyboard.
                foreach (var (to, from) in new[] { (silent, remote), (remote, silent) })
                {
                    var (x, y) = PlaceOnPicture(to.Holder);
                    // A disabled window is passed over, so the one around it is the one at that place.
                    if (!IsPointerThere(x, y, window.TryGetPlatformHandle()!.Handle) || WindowFromPoint((uint)x | (long)y << 32) != GetAncestor(to.Holder, 1))
                    {
                        Require(false, $"NOT MEASURED: the place of the click is not on the picture that is not in front, for: {step}");
                        break;
                    }

                    await LiveSteps.Stage($"click {x} {y}");
                    Require(await Until(10, () => window.Current == to && IsEnabled(to) && !IsEnabled(from)), "a press on the picture that is not in front does not choose it");
                }
                Require(await Until(10, HasKeys), "choosing the signed-in connection with a press does not give it the keyboard");

                window.Select(silent);
                await Task.Delay(500);
                remote.Send(new FastRemote.Rdp.SessionCommand("focus"));
                var had = 0;
                for (var i = 0; i < 6; i++)
                {
                    await Task.Delay(250);
                    if (HasKeys()) had++;
                }
                Require(had == 0 && window.Current == silent && remote.State == TabState.Connected, $"the connection beside the one in front had the keyboard at {had} looks after asking for it");

                // The places change with the window. While a line is held the picture keeps its size.
                var held = remote.HolderSize;
                remote.HoldSize(true);
                window.Height = height - 60;
                await Task.Delay(1000);
                Require(remote.HolderSize == held && !IsIn(remote), "a picture that is to keep its size changed it");
                remote.HoldSize(false);
                Require(await Until(5, () => remote.HolderSize.Height < held.Height && IsIn(remote)), "a picture does not take the size of its place after it was held");
                window.Height = height;
                Require(await Until(5, () => remote.HolderSize == held && IsIn(remote)), "a picture does not follow the size of its place");
            }
            finally
            {
                try
                {
                    remote.HoldSize(false);
                    if (window.Tabs.FirstOrDefault(tab => tab.Host.Id == slow.Id) is { } created) window.Close(created);
                }
                finally
                {
                    try { window.Height = height; }
                    finally { window.Book.Change(i => i with { Hosts = [.. i.Hosts.Where(h => h.Id != slow.Id)] }); }
                }
            }
            Require(await Until(10, () => remote.HolderSize == alone), "back in one place the picture does not have its size again");
            Require(remote.ProcessId == process && remote.State == TabState.Connected, "side by side ended the first connection, or made it anew");
            if (problems.Count == failed) Ran(step);
        }

        // The bar of full screen closes the tab, and with that the connection. It has no button that only disconnects.
        async Task ClosedFromTheBar()
        {
            window.Open(host);
            remote = (RdpTab)window.Current!;
            if (!await Until(90, () => remote.State == TabState.Connected))
            {
                Require(false, $"no connection to close from the bar ({remote.Detail})");
                return;
            }
            await Task.Delay(4000);
            var its = remote.ProcessId;
            window.ToggleFullScreen();
            if (!await Until(10, () => window.FullScreen != FullScreenMode.Off))
            {
                Require(false, "no full screen to close the connection from");
                return;
            }
            await Task.Delay(2000);
            // Only in the bar of full screen: a button of the same name elsewhere would show nothing about the bar.
            var button = window.FullScreenBar.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Content as string == "關閉分頁" && b.IsEffectivelyVisible);
            if (button is null)
            {
                Require(false, "the bar of full screen has no button to close the tab");
                window.ToggleFullScreen();
                return;
            }
            var place = button.PointToScreen(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));
            await LiveSteps.Stage($"click {place.X} {place.Y}");
            Require(await Until(10, () => !window.Tabs.Contains(remote)), "the button of the bar did not close the tab");
            Require(await Until(10, () => !IsRunning(its)), "the connection went on after its tab was closed from the bar");
            Require(await Until(5, () => window.FullScreen == FullScreenMode.Off), "full screen stayed without a tab");
            Ran("closing from the bar of full screen");
        }

        // A window that fits nowhere off the bars ends its connection, and the card says why.
        async Task NoRoomFor()
        {
            const string step = "a window that has no room ends its connection and says why";
            window.Open(host);
            remote = (RdpTab)window.Current!;
            if (!await Until(90, () => remote.State == TabState.Connected))
            {
                Require(false, $"no connection for: {step} ({remote.Detail})");
                window.Close(remote);
                return;
            }
            await Task.Delay(4000);
            var bar = Bars().FirstOrDefault();
            var screen = window.Screens.ScreenFromWindow(window)?.Bounds.Height ?? 0;
            if (bar.Bottom <= bar.Top || screen <= 0) Require(false, $"NOT MEASURED: no bar or no screen for: {step}");
            else
            {
                remote.Send(new FastRemote.Rdp.SessionCommand("bar-window") { X = bar.Left + 4, Y = bar.Top, Width = 160, Height = screen + 100 });
                var isEnded = await Until(5, () => remote.State == TabState.Ended && remote.Detail == BadEnd.NoRoom && remote.CardText.Contains(RdpTab.NoRoomTitle, StringComparison.Ordinal));
                Require(isEnded, $"not so: {step} ({remote.State}, \"{remote.CardText.ReplaceLineEndings(" | ")}\")");
                if (isEnded) Ran(step);
            }
            window.Close(remote);
            await Task.Delay(1000);
        }

        // Exercise the user-facing fallback with a real click even if the key reached the frame.
        async Task SearchBar(Window frame, Control bar, string step)
        {
            bool SameTab() => window.Front == frame && window.Current == remote && remote.ProcessId == process
                && remote.State == TabState.Connected && frame.WindowState == WindowState.FullScreen;
            bool OverFrame() => window.SearchBox.IsOpen && window.SearchBox.Owner == frame && window.SearchBox.IsActive
                && Keyboard.Owner() == Environment.ProcessId && SameTab();

            async Task<bool> Dismiss()
            {
                if (!await Until(5, OverFrame)) return false;
                await LiveSteps.Stage("escape");
                return await Until(5, () => !window.SearchBox.IsOpen && SameTab() && frame.IsActive);
            }

            if (!await Until(5, () => SameTab() && HasKeys() && !Keyboard.HasPrompt()))
            {
                Require(false, $"NOT MEASURED: no full-screen connection with the keyboard for {step}");
                return;
            }
            if (frame == window)
            {
                await LiveSteps.Stage($"full-search {process}");
                var received = await Until(1, () => window.SearchBox.IsOpen);
                Console.WriteLine($"fact frames: Ctrl+Alt+Space opened search with RDP in front: {received}");
                if (received && !await Dismiss())
                {
                    Require(false, "the shortcut opened on another window or Escape did not return to full screen");
                    return;
                }
            }
            var button = bar.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Content as string == "搜尋" && b.IsEffectivelyVisible);
            if (button is null || button.Focusable || !button.IsEnabled || !SameTab() || Keyboard.HasPrompt())
            {
                Require(false, $"no usable button for {step}");
                return;
            }
            var center = button.PointToScreen(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));
            if (!IsPointerThere(center.X, center.Y, frame.TryGetPlatformHandle()!.Handle))
            {
                Require(false, $"NOT MEASURED: cannot reach the button for {step}");
                return;
            }
            await LiveSteps.Stage($"click {center.X} {center.Y}");
            if (!await Dismiss())
            {
                Require(false, $"{step} did not open and close on its own window");
                return;
            }
            // Unlike the RDP key above, this event goes to the frame itself, never a field or terminal.
            if (frame == window)
            {
                frame.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Space, KeyModifiers = KeyModifiers.Control | KeyModifiers.Alt });
                if (!await Dismiss())
                {
                    Require(false, "Ctrl+Alt+Space on the frame did not open search and return");
                    return;
                }
                Ran("search from a key event on the frame");
            }
            var point = PlaceOnPicture(remote.Holder);
            if (!IsPointerThere(point.X, point.Y, frame.TryGetPlatformHandle()!.Handle) || Keyboard.HasPrompt())
            {
                Require(false, $"NOT MEASURED: no picture after {step}");
                return;
            }
            await LiveSteps.Stage($"click {point.X} {point.Y}");
            if (await Until(5, () => SameTab() && HasKeys())) Ran(step);
            else Require(false, $"the original picture did not get the keyboard back after {step}");
        }

        PlaceBox[] Bars() => [.. window.ReadBars().Read.Select(place => place.Box)];

        static bool IsRunning(int process)
        {
            try
            {
                using var its = Process.GetProcessById(process);
                return !its.HasExited;
            }
            catch (ArgumentException) { return false; }
        }
        static void Ran(string scene) => Console.WriteLine($"ran: {scene}");
        void Require(bool good, string otherwise)
        {
            if (good) return;
            problems.Add($"frames: {otherwise}.");
            foreach (var line in Keyboard.Trace ?? []) Console.WriteLine($"fact trace {line}");
            if (Keyboard.Trace is not null) Keyboard.Trace = [];
        }
        static async Task<bool> Until(int seconds, Func<bool> done)
        {
            var time = Stopwatch.StartNew();
            while (!done())
            {
                if (time.Elapsed.TotalSeconds > seconds) return false;
                await Task.Delay(50);
            }
            return true;
        }
    }

    /// <summary>Whether the window in the middle of the bar, this far above the picture, is one of this program.</summary>
    private static unsafe bool IsOursAbove(nint picture, int up)
    {
        var area = stackalloc int[4];
        if (GetWindowRect(picture, area) == 0) return false;
        uint owner = 0;
        GetWindowThreadProcessId(WindowFromPoint((uint)((area[0] + area[2]) / 2) | (long)(area[1] - up) << 32), &owner);
        return owner == Environment.ProcessId;
    }

    [LibraryImport("user32")] private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32")] private static partial int IsWindowEnabled(nint window);

    private static unsafe PlaceBox BoxOf(nint window)
    {
        var area = stackalloc int[4];
        return GetWindowRect(window, area) == 0 ? default : new(area[0], area[1], area[2], area[3]);
    }

    /// <summary>A place near the left edge of the picture, three quarters down, where it is empty.</summary>
    private static unsafe (int X, int Y) PlaceOnPicture(nint picture)
    {
        var area = stackalloc int[4];
        return GetWindowRect(picture, area) == 0 ? default : (area[0] + 30, area[1] + (area[3] - area[1]) * 3 / 4);
    }

    /// <summary>Puts the pointer there. Whether it then is there, on a window inside this frame.</summary>
    private static unsafe bool IsPointerThere(int x, int y, nint frame)
    {
        SetCursorPos(x, y);
        var at = stackalloc int[2];
        return GetCursorPos(at) != 0 && at[0] == x && at[1] == y && GetAncestor(WindowFromPoint((uint)x | (long)y << 32), 2) == frame;
    }

    private static unsafe bool IsVirtualScreen(nint window)
    {
        const int left = 76, top = 77, width = 78, height = 79;
        var area = stackalloc int[4];
        return GetWindowRect(window, area) != 0 && area[0] == GetSystemMetrics(left) && area[1] == GetSystemMetrics(top)
            && area[2] - area[0] == GetSystemMetrics(width) && area[3] - area[1] == GetSystemMetrics(height);
    }

    [LibraryImport("user32")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("user32")] private static partial int SetCursorPos(int x, int y);
    [LibraryImport("user32")] private static unsafe partial int GetCursorPos(int* point);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static partial int AllowSetForegroundWindow(int process);
    [LibraryImport("user32")] private static unsafe partial int GetWindowRect(nint window, int* area);
    [LibraryImport("user32")] private static partial nint WindowFromPoint(long point);
    [LibraryImport("user32")] private static unsafe partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial nint GetAncestor(nint window, uint which);
}
