using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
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

    public static async void Run(MainWindow window, string folder, IClassicDesktopStyleApplicationLifetime desktop)
    {
        var problems = new List<string>();
        void Require(bool good, string otherwise) { if (!good) problems.Add(otherwise); }
        try
        {
            await Settle(600);
            Save(window, "empty");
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

            window.Find("資料");
            await Settle(400);
            Save(window.SearchBox, "search");
            window.SearchBox.Hide();
            foreach (var (name, dialog) in new (string, Window)[]
            {
                ("host", new HostWindow(window, hosts[2])), ("group", new GroupWindow(window, window.Book.Now.Groups[0])), ("account", new AccountWindow(window, window.Book.Now.Accounts[0], Protocol.Rdp, "主機上次拒絕了這組密碼。為了避免帳號被鎖，請先確認密碼。")),
                ("accounts", new AccountsWindow(window)), ("trial", new TrialWindow()),
            })
            {
                dialog.Show(window);
                await Settle(300);
                Save(dialog, name);
                dialog.Close();
            }
            for (var i = 0; i < 20; i++) { window.Select(window.Tabs[i % 2]); await Settle(20); }
            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("FASTREMOTE_TEST_HOST") is { Length: > 0 } host) await LiveTest.Run(window, host, problems, desktop);
            File.WriteAllText(Path.Combine(folder, "selftest.txt"), $"searchable after {Trial.SearchableAfter:0} ms\n20000 lines in {flood} ms\nlongest wait in ms during a flood:{worst}\nsearch {Trial.Middle(Trial.Searches)}\nswitch {Trial.Middle(Trial.Switches)}\nrefused protections: {string.Join(", ", Trial.RefusedProtections)}\n{(problems.Count == 0 ? "passed" : "FAILED\n" + string.Join('\n', problems))}\n");
        }
        catch (Exception problem)
        {
            problems.Add("stopped");
            File.WriteAllText(Path.Combine(folder, "selftest.txt"), $"FAILED\n{problem}\n");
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
