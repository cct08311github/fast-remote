using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>The search, the saved commands, the size and the colors of a terminal that is connected to nothing.</summary>
internal static class TerminalSelfTest
{
    public static async Task Run(MainWindow window, SshTab tab, Tab other, Action<bool, string> require, Action<Window, string> save, Func<int, Task> settle)
    {
        var before = window.Book.Now;
        var view = tab.View;
        var sent = "";
        view.Typed = text => sent += text;
        window.Select(tab);
        tab.Pretend("\ec\e[3J$ cat /etc/motd\r\nneedle-at-the-start\r\n" + string.Concat(Enumerable.Range(1, 120).Select(i => $"第 {i:000} 行　服務 nginx 狀態正常\r\n"))
            + "ops@web01:~$ grep -i error /var/log/app.log\r\n2024-12-24 09:12:01 ERROR 報表產生失敗：磁碟空間不足\r\n2024-12-24 09:12:05 error retry scheduled\r\nops@web01:~$ ");
        await settle(300);

        void Key(Control target, Key key, KeyModifiers modifiers = KeyModifiers.None) =>
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers, Source = target });
        (int Columns, int Rows) Size() { using (view.Enter()) return (view.Text.Columns, view.Text.Rows); }
        bool Focused(Control control) => ReferenceEquals(window.FocusManager?.GetFocusedElement(), control);
        require(tab.Tools.Count == 3 && tab.Tools.All(t => t.IsEffectivelyVisible && TopLevel.GetTopLevel(t) == window), "The buttons of the terminal are not at the top.");

        // The search.
        var size = Size();
        Key(view, Avalonia.Input.Key.F, KeyModifiers.Control | KeyModifiers.Shift);
        var find = tab.Finder;
        async Task WaitForSearch(string count, int milliseconds = 800)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                await settle(25);
                if (!find.IsSearching && find.Counted == count && (count == "找不到" || view.CurrentMatch is not null)) return;
            }
            while (watch.ElapsedMilliseconds < milliseconds);
        }
        await settle(200);
        require(find.IsVisible && Focused(find.Box) && sent.Length == 0, "Ctrl+Shift+F does not open the search.");
        find.Box.Text = "error";
        await WaitForSearch("3 / 3");
        require(find.Counted == "3 / 3" && view.CurrentMatch == view.Matches[^1], $"The search counts {find.Counted}.");
        Key(find.Box, Avalonia.Input.Key.Enter);
        require(find.Counted == "2 / 3", $"Enter does not go to the older match: {find.Counted}.");
        Key(find.Box, Avalonia.Input.Key.F3, KeyModifiers.Shift);
        require(find.Counted == "3 / 3", $"Shift+F3 does not go to the newer match: {find.Counted}.");
        Key(find.Box, Avalonia.Input.Key.Enter);
        await settle(200);
        save(window, "find");
        find.Box.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "x", Source = find.Box });
        Key(find.Box, Avalonia.Input.Key.Tab);
        require(sent.Length == 0 && Focused(find.Box), "What is typed into the search reaches the terminal.");
        require(Size() == size, "The search changes the size of the terminal.");
        find.Box.Text = "NEEDLE";
        await WaitForSearch("1 / 1");
        require(find.Counted == "1 / 1" && view.ScrolledBack > 0, $"The search does not go to what has scrolled away: {find.Counted}, {view.ScrolledBack}.");
        save(window, "find-back");
        // New output is searched too, and what the person is at stays.
        tab.Pretend("another needle\r\n");
        await WaitForSearch("1 / 2", 1200);
        require(find.Counted == "1 / 2", $"New output is not searched: {find.Counted}.");
        find.Box.Text = "沒有這個";
        await WaitForSearch("找不到");
        require(find.Counted == "找不到", $"Nothing found is not said: {find.Counted}.");
        // An Enter that is quicker than the search for a new word.
        find.Box.Text = "error";
        Key(find.Box, Avalonia.Input.Key.Enter);
        require(find.Counted == "尋找中…", $"Before the search has come back it says: {find.Counted}.");
        await WaitForSearch("3 / 3");
        // Another tab and back: what was typed into the search still does not go to the server.
        window.Select(other);
        window.Select(tab);
        await settle(200);
        require(Focused(find.Box), "The keyboard does not come back to the search.");
        Key(find.Box, Avalonia.Input.Key.Escape);
        await settle(200);
        require(!find.IsVisible && Focused(view) && view.Matches.Count == 0 && sent.Length == 0, "Escape does not close the search.");

        // Zooming narrows a quiet screen. No new output arrives to start another search.
        tab.Pretend("\ec\e[3J" + new string('a', Size().Columns - 7) + "at-end");
        find.Open("at-end");
        await WaitForSearch("1 / 1");
        require(find.Counted == "1 / 1", "The match near the edge was missing before the resize.");
        var wide = Size().Columns;
        view.Zoom(6);
        require(Size().Columns < wide - 7 && view.Matches.Count == 0, "The narrower screen kept the old matches.");
        await WaitForSearch("找不到", 1200);
        require(find.Counted == "找不到" && view.CurrentMatch is null, $"The search after a resize says {find.Counted}.");
        view.ZoomBack();
        await WaitForSearch("1 / 1", 1200);
        require(find.Counted == "1 / 1" && view.CurrentMatch is not null, "Undoing the zoom did not restore the end of the line.");
        view.Zoom(6);
        tab.Pretend("\ec\e[3Jhit\r\nhit\r\nhit");
        find.Box.Text = "hit";
        await WaitForSearch("3 / 3");
        find.Step(-1);
        find.Step(-1);
        require(find.Counted == "1 / 3", "The older match could not be selected.");
        var selected = view.CurrentMatch;
        var narrow = Size().Columns;
        view.ZoomBack();
        find.Step(1);
        require(Size().Columns > narrow && view.Matches.Count == 0 && view.CurrentMatch is null, "A resize left old matches available.");
        await WaitForSearch("1 / 3", 1200);
        require(find.Counted == "1 / 3" && view.CurrentMatch == selected, "Widening the screen lost the selected match.");
        Key(find.Box, Avalonia.Input.Key.Escape);
        await settle(200);

        // A line that was too long is copied as one.
        view.ScrollTo(0);
        var (columns, _) = Size();
        var line = new string('長', columns) + "end";
        tab.Pretend("\ec" + line + "\r\nnext");
        view.SelectLines(0, 3);
        require(view.SelectedText() == new string('長', columns) + "end" + Environment.NewLine + "next", "A line that goes on is copied with a line end in it.");
        tab.Pretend("\ec" + new string('a', columns - 1) + "中");
        view.SelectLines(0, 1);
        require(view.SelectedText() == new string('a', columns - 1) + "中", "A wide character that did not fit leaves a blank in the copy.");
        tab.Pretend("\ec$ ");
        view.SelectNothing();

        // Saved commands. The host is in production.
        var listed = window.Book.Now.Hosts.First(h => h.Id == tab.Host.Id);
        var group = window.Book.Now.GroupsOf(listed).First();
        Snippet[] commands =
        [
            new() { Id = Guid.NewGuid(), Name = "看磁碟空間", Text = "df -h" },
            new() { Id = Guid.NewGuid(), Name = "重新啟動網站服務", Text = "sudo systemctl restart nginx", Group = group.Id, RunNow = true },
            new() { Id = Guid.NewGuid(), Name = "清理暫存檔", Text = "cd /var/tmp\nfind . -mtime +7 -type f -name '*.tmp' -delete", Group = group.Id },
            new() { Id = Guid.NewGuid(), Name = "別的群組", Text = "no", Group = Guid.NewGuid() },
        ];
        window.Book.Change(i => i with { Snippets = commands });
        var list = tab.Snippets;
        async Task Open(string filter)
        {
            Key(view, Avalonia.Input.Key.P, KeyModifiers.Control | KeyModifiers.Shift);
            await settle(200);
            require(list.IsVisible && Focused(list.Box), "Ctrl+Shift+P does not open the saved commands.");
            list.Box.Text = filter;
            await settle(100);
        }
        await Open("");
        require(list.Shown.Count == 4, $"The list of commands has {list.Shown.Count} entries.");
        save(window, "snippets");
        // The list changes elsewhere while one is chosen: it stays chosen, and when it goes nothing is.
        Key(list.Box, Avalonia.Input.Key.Down);
        window.Book.Change(i => i with { Snippets = commands[1..] });
        require(list.Chosen == 0 && list.Shown[0]?.Id == commands[1].Id, $"A change of the list chooses another command: {list.Chosen}.");
        window.Book.Change(i => i with { Snippets = commands[2..] });
        Key(list.Box, Avalonia.Input.Key.Enter);
        require(list.Chosen == -1 && list.IsVisible && window.OwnedWindows.OfType<Ask>().SingleOrDefault() is null && sent.Length == 0, "Enter runs a command that the person did not choose.");
        window.Book.Change(i => i with { Snippets = commands });
        Key(list.Box, Avalonia.Input.Key.Escape);
        require(!list.IsVisible && Focused(view) && sent.Length == 0, "Escape does not close the saved commands.");
        await Open("df");
        Key(list.Box, Avalonia.Input.Key.Enter);
        await settle(200);
        require(sent == "df -h" && !list.IsVisible && Focused(view), $"A saved command was sent as {sent.Length} characters.");

        // One that runs by itself asks first here. A no sends nothing, nor does a yes after the person has gone elsewhere.
        foreach (var (answer, elsewhere, expected) in new[] { ("取消", false, ""), ("執行", true, ""), ("執行", false, "sudo systemctl restart nginx\r") })
        {
            sent = "";
            window.Select(tab);
            await Open("");
            Key(list.Box, Avalonia.Input.Key.Down);
            Key(list.Box, Avalonia.Input.Key.Enter);
            await settle(900);
            var question = window.OwnedWindows.OfType<Ask>().SingleOrDefault();
            require(question is not null && sent.Length == 0, "A command runs in production without a question.");
            if (question is null) break;
            if (answer == "取消") save(question, "snippet-ask");
            if (elsewhere) window.Select(other);
            question.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == answer).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await settle(300);
            require(sent == expected, $"After {answer} {sent.Length} characters were sent.");
        }
        // The program there turns the bracketed paste off while the question is open: what was asked about is sent.
        window.Select(tab);
        sent = "";
        tab.Pretend("\e[?2004h");
        await Open("暫存");
        Key(list.Box, Avalonia.Input.Key.Enter);
        await settle(900);
        var bracketed = window.OwnedWindows.OfType<Ask>().SingleOrDefault();
        tab.Pretend("\e[?2004l");
        bracketed?.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "貼上").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await settle(300);
        require(sent.StartsWith("\e[200~", StringComparison.Ordinal), $"What was asked about is not what was sent: {sent.Length} characters.");

        tab.Pretend("\ec\e[3J" + string.Concat(Enumerable.Repeat("history\r\n", Size().Rows + 3)));
        view.SelectLines(-1, -1);
        require(view.SelectedText() == "history", "The history was not selected.");
        tab.Pretend("\e[3Jfresh text");
        require(view.SelectedText().Length == 0, "A selection outlived the lines it was made on.");
        view.SelectNothing();

        // One line with its line end runs at once, so production asks about that too.
        window.Select(tab);
        sent = "";
        view.TestPaste = "uptime\n";
        try
        {
            Key(view, Avalonia.Input.Key.V, KeyModifiers.Control | KeyModifiers.Shift);
            await settle(900);
            var one = window.OwnedWindows.OfType<Ask>().SingleOrDefault();
            require(one is not null && sent.Length == 0, "One line with a line end is pasted into production without a question.");
            one?.Close();
            await settle(300);
        }
        finally { view.TestPaste = null; }

        // Exercise the same data and the failed cut path without touching the system clipboard.
        if (OperatingSystem.IsWindows())
        {
            var item = MarkedCopy.ForClipboard("sample");
            foreach (var format in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
                require(item.TryGetRaw(DataFormat.CreateBytesPlatformFormat(format)) is byte[] { Length: 4 } flag && flag.All(b => b == 0),
                    "A clipboard mark is missing.");
        }
        var cut = MarkedCopy.Watch(new TextBox { Text = "keep" });
        cut.SelectAll();
        var cutting = new Avalonia.Interactivity.RoutedEventArgs(TextBox.CuttingToClipboardEvent);
        cut.RaiseEvent(cutting);
        require(cutting.Handled && cut.Text == "keep" && cut.SelectedText == "keep", "An unsuccessful cut removed the text.");

        // A command written with a line end at its end: one that only pastes does not run by it, another runs once.
        Snippet[] ended =
        [
            new() { Id = Guid.NewGuid(), Name = "只貼上", Text = "uptime\n" },
            new() { Id = Guid.NewGuid(), Name = "直接跑", Text = "whoami\r\n", RunNow = true },
        ];
        window.Book.Change(i => i with { Snippets = [.. commands, .. ended] });
        foreach (var isBracketed in new[] { false, true })
        {
            window.Select(tab);
            tab.Pretend(isBracketed ? "\e[?2004h" : "\e[?2004l");
            sent = "";
            await Open("只貼上");
            Key(list.Box, Avalonia.Input.Key.Enter);
            await settle(300);
            require(sent == (isBracketed ? "\e[200~uptime\e[201~" : "uptime") && !window.OwnedWindows.OfType<Ask>().Any(), $"A command that only pastes was sent as {sent.Length} characters.");
        }
        tab.Pretend("\e[?2004l");
        sent = "";
        await Open("直接跑");
        Key(list.Box, Avalonia.Input.Key.Enter);
        await settle(900);
        window.OwnedWindows.OfType<Ask>().SingleOrDefault()?.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "執行").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await settle(300);
        require(sent == "whoami\r", $"A command with a line end runs as {sent.Length} characters.");
        window.Book.Change(i => i with { Snippets = commands });

        window.Select(tab);
        sent = "";
        await Open("暫存");
        Key(list.Box, Avalonia.Input.Key.Enter);
        await settle(900);
        var lines = window.OwnedWindows.OfType<Ask>().SingleOrDefault();
        require(lines is not null && sent.Length == 0, "Several lines are sent without a question.");
        lines?.Close();
        await settle(200);

        // The editor.
        var editor = new SnippetsWindow(window);
        editor.Show(window);
        await settle(300);
        save(editor, "snippets-window");
        void Press(string title) => editor.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == title).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        T Named<T>(string name) where T : Control => editor.GetVisualDescendants().OfType<T>().First(c => Avalonia.Automation.AutomationProperties.GetName(c) == name);
        Press("新增");
        await settle(200);
        Named<TextBox>("名稱").Text = "看記憶體";
        Named<TextBox>("內容").Text = "free -h\r\n";
        Press("儲存");
        await settle(200);
        require(window.Book.Now.Snippets is [.., { Name: "看記憶體", Text: "free -h", Group: null, RunNow: false }] && window.Book.Now.Snippets.Count == 5, "The editor does not save a command.");
        window.Book.TakeBack();
        require(window.Book.Now.Snippets.Count == 4, "Undo does not take a new command back.");
        editor.Close();
        await settle(200);

        // A command that was changed elsewhere is not written over, and a text that is too long is not cut.
        editor = new SnippetsWindow(window);
        editor.Show(window);
        await settle(300);
        bool Says(string text) => editor.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.Contains(text, StringComparison.Ordinal) == true);
        var tooLong = new string('a', Snippet.LongestText + 1);
        Named<TextBox>("內容").Text = tooLong;
        Press("儲存");
        await settle(200);
        require(Named<TextBox>("內容").Text == tooLong && Says("內容最多") && window.Book.Now.Snippets[0].Text == commands[0].Text, "A text that is too long is cut or saved.");
        Named<TextBox>("內容").Text = "df -i";
        window.Book.Change(i => i with { Snippets = [commands[0] with { Text = "df -k" }, .. commands[1..]] });
        Press("儲存");
        await settle(200);
        require(Says("在別處改過了") && window.Book.Now.Snippets[0].Text == "df -k", "A command that was changed elsewhere is written over.");
        editor.Close();
        await settle(900);
        editor.OwnedWindows.OfType<Ask>().SingleOrDefault()?.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "放棄").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await settle(300);
        require(!editor.IsVisible, "The editor does not close.");

        // Start with scrollback so the scrollbar takes the same space before and after changing the font.
        window.Select(tab);
        tab.Pretend("\ec\e[3J" + string.Concat(Enumerable.Repeat("history\r\n", Size().Rows + 3)) + "\ec$ ");
        await settle(300);
        using (view.Enter()) require(view.Text.HistoryCount > 0, "There is no history for the font check.");
        sent = "";
        size = Size();
        for (var i = 0; i < 3; i++) Key(view, Avalonia.Input.Key.OemPlus, KeyModifiers.Control);
        require(view.FontSize == 17 && Size().Columns < size.Columns && sent.Length == 0, $"Ctrl+Plus gives size {view.FontSize}.");
        Key(view, Avalonia.Input.Key.OemMinus, KeyModifiers.Control);
        require(view.FontSize == 16 && sent.Length == 0, "Ctrl+Minus does not make the letters smaller.");
        Key(view, Avalonia.Input.Key.OemMinus, KeyModifiers.Control | KeyModifiers.Shift);
        require(view.FontSize == 16 && sent == "\u001f", "Ctrl+Shift+Minus is not sent.");
        sent = "";
        tab.Pretend("\e[?1000h\e[?1006h");
        var wheel = new PointerWheelEventArgs(view, new Pointer(0, PointerType.Mouse, true), window, new Point(50, 50), 0,
            new PointerPointProperties(), KeyModifiers.Control, new Vector(0, 1)) { RoutedEvent = InputElement.PointerWheelChangedEvent };
        view.RaiseEvent(wheel);
        require(view.FontSize == 17 && sent.Length == 0, "Ctrl and the wheel do not only change the size.");
        tab.Pretend("\e[?1000l");
        Key(view, Avalonia.Input.Key.D0, KeyModifiers.Control);
        require(view.FontSize == 14 && Size() == size, "Ctrl+0 does not give the size back.");

        // The settings count at once, and a size made by hand wins over them.
        tab.Pretend("\ec\e[1;32mops@web01\e[0m:\e[1;34m~\e[0m$ ls -l --color /var/log\r\ndrwxr-xr-x 2 root root  4096 Dec 24 08:00 \e[1;34mapt\e[0m\r\n-rw-r----- 1 syslog adm  81920 Dec 24 09:12 報表產生.log\r\n"
            + string.Concat(Enumerable.Range(0, 16).Select(i => $"\e[{(i < 8 ? 30 + i : 82 + i)}m顏色{i:00} \e[0m{(i == 7 ? "\r\n" : "")}"))
            + "\r\n\e[30;42m 正常 \e[0m \e[37;41m 錯誤 \e[0m \e[7m 反白 \e[0m \e[2m淡色\e[0m \e[4m底線\e[0m\r\n\e[1;32mops@web01\e[0m:\e[1;34m~\e[0m$ ");
        foreach (var scheme in new[] { "light", "contrast", "warm" })
        {
            window.Book.Change(i => i.WithHostOptions(tab.Host.Id, [o => o with { ColorScheme = scheme }]));
            await settle(200);
            require(view.Scheme.Name == scheme, "A change of the colors does not count at once.");
            save(window, "terminal-" + scheme);
        }
        window.Book.Change(i => i.WithHostOptions(tab.Host.Id, [o => o with { ColorScheme = "light", FontSize = 18, FontFamily = "DejaVu Sans Mono" }]));
        await settle(200);
        require(view.FontSize == 18 && Size().Columns < size.Columns, "A change of the size of the letters does not count at once.");
        window.Book.Change(i => i.WithHostOptions(tab.Host.Id, [o => o with { FontSize = 14 }]));
        Key(view, Avalonia.Input.Key.F, KeyModifiers.Control | KeyModifiers.Shift);
        find.Box.Text = "ops";
        await settle(800);
        save(window, "find-light");
        Key(find.Box, Avalonia.Input.Key.Escape);
        var options = new OptionsWindow(window, window.Book.Now.Hosts.First(h => h.Id == tab.Host.Id));
        options.Show(window);
        await settle(300);
        save(options, "options-ssh");
        require(options.GetVisualDescendants().OfType<ComboBox>().Count() == 3, "An SSH host is offered other settings than those of the terminal.");
        options.Close();

        window.Book.Change(_ => before);
        await settle(200);
        require(view.Scheme.Name == "default" && view.FontSize == 14 && Size() == size,
            $"The terminal does not go back to the usual look: {view.Scheme.Name}, {view.FontSize}, {Size()} instead of {size}.");
        tab.Pretend("\ec$ ");
    }
}
