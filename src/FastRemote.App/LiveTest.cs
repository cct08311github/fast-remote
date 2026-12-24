using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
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
internal static class LiveTest
{
    public static async Task Run(MainWindow window, string address, List<string> problems, IClassicDesktopStyleApplicationLifetime desktop)
    {
        RdpProcess.ForTests = true;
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

        // The password only goes out after the person has seen where to.
        window.Open(desk);
        await Press("送出並連線");
        var remote = (RdpTab)window.Current!;
        await Until(90, () => remote.State != TabState.Connecting, "The remote desktop does not sign in.");
        Require(remote.State == TabState.Connected, $"The remote desktop ended with: {remote.Detail}.");
        await Task.Delay(4000);
        await Stage("remote-desktop");

        await Stage("press-search");
        await Until(5, () => window.SearchBox.IsVisible, "Ctrl+Shift+K in the remote desktop does not open the search.");
        await Stage("search-over-remote");
        window.SearchBox.Hide();
        window.Activate();

        window.Open(shell);
        await Press("送出並連線");
        await Press("指紋正確，連線");
        var terminal = (SshTab)window.Current!;
        await Until(30, () => terminal.State != TabState.Connecting, "SSH does not sign in.");
        Require(terminal.State == TabState.Connected, $"SSH ended with: {terminal.Detail}.");
        await Task.Delay(1500);
        terminal.View.Typed!("echo fast-%USERNAME%-remote\r");
        await Until(10, () => Shown(terminal).Contains($"fast-{user}-remote", StringComparison.OrdinalIgnoreCase), "The shell does not answer.");
        await Stage("ssh");
        Require(window.Book.Now.Servers.Any(s => s.Host == address), "The accepted server is not in the list.");

        // What is typed goes to the tab in front, also when the other one takes the keyboard late.
        var wrongPlace = 0;
        for (var i = 0; i < 100; i++)
        {
            var (tab, owner) = i % 2 == 0 ? ((Tab)remote, remote.ProcessId) : (terminal, Environment.ProcessId);
            window.Select(tab);
            var time = Stopwatch.StartNew();
            while (Keyboard.Owner() != owner && time.ElapsedMilliseconds < 1000) await Task.Delay(5);
            await Task.Delay(i % 10 * 12);
            if (Keyboard.Owner() == owner) continue;
            await Task.Delay(80);
            if (Keyboard.Owner() != owner) { wrongPlace++; Console.WriteLine($"fact turn {i}: the keyboard is with {Keyboard.Owner()} instead of {owner}"); }
        }
        Console.WriteLine($"fact the keyboard was in the wrong place {wrongPlace} of 100 times, taken back {Keyboard.TakenBack} times");
        Require(wrongPlace == 0, "The keyboard was in the wrong place.");
        window.Select(remote);
        await Task.Delay(500);
        Require(remote.State == TabState.Connected, "Switching ended the connection.");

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

        // Nor does the connection in front while the person is searching, also when it signs in just then.
        window.Select(remote);
        await Task.Delay(500);
        await SignsInBehindTheSearch(remote, "The remote desktop");
        await Until(5, () => Keyboard.Owner() == remote.ProcessId, "After the search the remote desktop does not get the keyboard.");
        window.Select(terminal);
        await Task.Delay(500);
        await SignsInBehindTheSearch(terminal, "SSH");
        await Until(5, () => Keyboard.Owner() == Environment.ProcessId && window.IsActive && window.FocusManager?.GetFocusedElement() == terminal.View, "After the search the terminal does not get the keyboard.");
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
        await Stage("after-hang");

        remote.Connect();
        await Until(60, () => remote.State == TabState.Connected, "The remote desktop does not come back.");
        await Task.Delay(1000);
        Trial.LongestStop = 0;
        remote.Send(new SessionCommand("crash"));
        await Until(20, () => remote.State == TabState.Ended, "The crash was not noticed.");
        Console.WriteLine($"fact the window stood still for {Trial.LongestStop:0} ms when a connection crashed");
        await Stage("after-crash");

        window.Open(refused);
        await Press("送出並連線");
        await Task.Delay(50);
        var first = window.Current!;
        window.Open(window.Book.Now.Hosts.Single(h => h.Id == twin.Id));
        var second = window.Current!;
        Require(second != first && second.Detail == "等待中", $"The second host with an unproven password does not wait: {second.Detail}.");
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
        await new TrialWindowOnce(window).Show(() => Stage("trial-live"));

        void Require(bool good, string otherwise) { if (!good) problems.Add(otherwise); }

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

        async Task SignsInBehindTheSearch(Tab tab, string name)
        {
            window.Find();
            await Task.Delay(500);
            tab.Connect();
            await Until(60, () => tab.State == TabState.Connected, $"{name} does not come back.");
            await Task.Delay(1500);
            var stays = window.SearchBox is { IsVisible: true, IsActive: true } && Keyboard.Owner() == Environment.ProcessId;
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
