using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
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
        window.WindowState = Avalonia.Controls.WindowState.Normal;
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
        window.TakeKeyboardBack();
        Require(await Until(5, () => Keyboard.Owner() == Environment.ProcessId), "the frame does not get the keyboard back in full screen");
        window.ToggleFullScreen();
        Require(await Until(10, () => remote.HolderSize == size), "the picture does not have its size again after full screen");

        // Over all monitors. With one monitor the window has to be as large as the desktop that Windows names, without a frame.
        window.SpreadForChecks();
        await Task.Delay(2000);
        Require(window.FullScreen == FullScreenMode.AllMonitors && IsVirtualScreen(window.TryGetPlatformHandle()!.Handle), "the window over all monitors does not have the bounds of the virtual screen");
        Require(remote.ProcessId == process && remote.HolderSize.Width > size.Width, "the picture over all monitors was connected anew or did not grow");
        window.ToggleFullScreen();
        Require(await Until(10, () => remote.HolderSize == size), "the picture does not have its size again after all monitors");
        var two = window.Screens.All.Count > 1;
        Console.WriteLine($"fact frames: NOT MEASURED{(two ? "" : ", needs two monitors: the area around them, negative coordinates, different heights")}; different scalings, a monitor going away, the taskbar on a second monitor");

        window.Detach(remote);
        await Task.Delay(2000);
        Require(remote.ProcessId == process && remote.State == TabState.Connected, "moving to a window of its own ended the connection");
        Require(window.Front != window && window.IsFrame(GetAncestor(remote.Holder, 2)), "the picture is not inside the new window");
        remote.TakeKeyboard();
        Require(await Until(10, HasKeys), "the connection does not get the keyboard in its own window");
        await Task.Delay(3000);
        Require(HasKeys() && Keyboard.GrabsOf(process) == 0, "the protection takes a connection in its own window for one that grabs");
        window.Activate();
        Require(await Until(5, () => !HasKeys()), "a connection in another window keeps the keyboard when the main window is used");
        await Task.Delay(1500);
        Require(!HasKeys(), "activating the main window gave the keyboard to the connection of another window");

        window.Return(remote);
        await Task.Delay(2000);
        Require(remote.ProcessId == process && remote.State == TabState.Connected && window.Front == window, "coming back ended the connection");
        Require(window.IsFrame(GetAncestor(remote.Holder, 2)), "the picture is not back inside the main window");
        window.Close(remote);

        // A connection in a window of its own, behind, that takes the focus and so brings its window up. With another tab in
        // use, with a card for a password open, and with a question of this program open: it never gets the keyboard.
        var other = host with { Id = Guid.NewGuid(), Name = "另一個分頁", Protocol = Protocol.Vnc, Account = null };
        var asking = host with { Id = Guid.NewGuid(), Name = "等密碼" };
        window.Book.Change(i => i with { Hosts = [.. i.Hosts, other, asking] });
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
            foreach (var open in window.OwnedWindows.OfType<AccountsWindow>().ToArray()) open.Close();
            if (question is not null) await question;
            foreach (var open in window.Tabs.ToArray()) window.Close(open);
            await Task.Delay(1000);
        }
        window.Book.Change(i => i with { Hosts = [.. i.Hosts.Where(h => h.Id != host.Id && h.Id != other.Id && h.Id != asking.Id)], Accounts = [.. i.Accounts.Where(a => a.Id != id)] });
        Console.WriteLine("fact frames: full screen and a window of its own checked");

        void Require(bool good, string otherwise)
        {
            if (!good) problems.Add($"frames: {otherwise}.");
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

    private static unsafe bool IsVirtualScreen(nint window)
    {
        const int left = 76, top = 77, width = 78, height = 79;
        var area = stackalloc int[4];
        return GetWindowRect(window, area) != 0 && area[0] == GetSystemMetrics(left) && area[1] == GetSystemMetrics(top)
            && area[2] - area[0] == GetSystemMetrics(width) && area[3] - area[1] == GetSystemMetrics(height);
    }

    [LibraryImport("user32")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static partial int AllowSetForegroundWindow(int process);
    [LibraryImport("user32")] private static unsafe partial int GetWindowRect(nint window, int* area);
    [LibraryImport("user32")] private static partial nint WindowFromPoint(long point);
    [LibraryImport("user32")] private static unsafe partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial nint GetAncestor(nint window, uint which);
}
