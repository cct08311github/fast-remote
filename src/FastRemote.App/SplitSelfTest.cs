using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FastRemote.Core;
using FastRemote.Terminal;

namespace FastRemote.App;

/// <summary>Several tabs side by side, with terminals and a file tab that are connected to nothing.</summary>
internal static class SplitSelfTest
{
    /// <summary>A tab that connects to nothing and counts what a drag of a line says to it.</summary>
    private sealed class Counter(MainWindow window, Host host) : Tab(window, host)
    {
        protected override Control Screen { get; } = new Panel();
        public int Held { get; private set; }
        public int LetGo { get; private set; }
        public override void HoldSize(bool held)
        {
            if (held) Held++;
            else LetGo++;
        }
        protected override void ConnectNow() { }
        public override void TakeKeyboard() { }
        public override void Close() { }
    }

    private const string Tag = "使用中", Empty = "開啟另一台主機，就會放在這裡";

    /// <param name="tab">A terminal that stays open.</param>
    /// <param name="other">A second one. It is closed on the way, and another one of its host is opened in its place.</param>
    /// <summary>Puts the list, the size of the window and the clipboard back, however the check ends.</summary>
    public static async Task Run(MainWindow window, SshTab tab, SshTab other, string folder, Action<bool, string> require, Action<Window, string> save, Func<int, Task> settle)
    {
        var before = window.Book.Now;
        var (width, height, minWidth, minHeight) = (window.Width, window.Height, window.MinWidth, window.MinHeight);
        var clipboard = TopLevel.GetTopLevel(window)!.Clipboard!;
        // The clipboard of the system can be held by another program for a moment.
        async Task<bool> Clipboard(Func<Task<bool>> act)
        {
            for (var i = 0; i < 20; i++)
            {
                try
                {
                    if (await act()) return true;
                }
                catch (Exception problem) when (problem is System.Runtime.InteropServices.COMException or TimeoutException) { }
                await settle(100);
            }
            return false;
        }
        string? had = null;
        await Clipboard(async () => { had = await clipboard.TryGetTextAsync(); return true; });
        try { await Check(window, tab, other, folder, Clipboard, require, save, settle); }
        finally
        {
            (window.MinWidth, window.MinHeight, window.Width, window.Height) = (minWidth, minHeight, width, height);
            window.Book.Change(_ => before);
            var restored = await Clipboard(async () =>
            {
                if (had is null) await clipboard.ClearAsync();
                else await clipboard.SetTextAsync(had);
                return true;
            });
            require(restored, "The clipboard was not put back.");
            await settle(400);
        }
    }

    private static async Task Check(MainWindow window, SshTab tab, SshTab other, string folder, Func<Func<Task<bool>>, Task<bool>> onClipboard,
        Action<bool, string> require, Action<Window, string> save, Func<int, Task> settle)
    {
        require(window.Tabs.Count == 2 && window.Tabs.Contains(tab) && window.Tabs.Contains(other), "The check of the split does not start with its two terminals.");
        var before = window.Book.Now;
        var size = (window.Width, window.Height);
        var least = (window.MinWidth, window.MinHeight);
        var hosts = before.Hosts;
        // With an account, so that the lines of the places have a user to show.
        var account = before.Accounts.First(a => a.Protocol == Protocol.Ssh).Id;
        Host[] used = [tab.Host, other.Host, hosts[72], hosts[57], hosts[92]];
        window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => used.Any(u => u.Id == h.Id) ? h with { Account = account } : h)] });
        (window.Width, window.Height) = (1280, 800);
        window.Select(tab);
        await settle(600);
        var panel = tab.Content.GetVisualParent() as Panel ?? throw new InvalidOperationException("The content of the terminal is in no panel.");

        // What each terminal would have sent.
        var sent = new Dictionary<SshTab, string>();
        void Listen(SshTab one)
        {
            sent[one] = "";
            one.View.Typed = text => sent[one] += text;
        }
        void Forget() { foreach (var one in sent.Keys.ToArray()) sent[one] = ""; }
        bool NothingSent() => sent.Values.All(text => text.Length == 0);
        Listen(tab);
        Listen(other);

        object? Focused() => window.FocusManager?.GetFocusedElement();
        bool IsIn(Tab one, object? element) => element is Visual visual && (visual == one.Content || one.Content.IsVisualAncestorOf(visual));
        static void Key(Interactive target, Key key, KeyModifiers modifiers = KeyModifiers.None) =>
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers, Source = target });
        void KeyHere(Key key, KeyModifiers modifiers = KeyModifiers.None) => Key((Interactive)Focused()!, key, modifiers);
        void TypeHere(string text)
        {
            var target = (Interactive)Focused()!;
            target.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text, Source = target });
        }

        static string What(Visual target) => $"{target.GetType().Name} {(target is StyledElement { DataContext: FileEntry entry } ? entry.Name : target is Control control ? Avalonia.Automation.AutomationProperties.GetName(control) : null)}".TrimEnd();
        Point InWindow(Visual target, Point? at = null) => target.TranslatePoint(at ?? new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException($"{What(target)} is not in the window (size {target.Bounds.Size}, in a tree: {TopLevel.GetTopLevel(target) is not null}), at {window.Bounds.Size}.");
        static (RawInputModifiers Held, PointerUpdateKind Down, PointerUpdateKind Up) Of(MouseButton button) => button switch
        {
            MouseButton.Middle => (RawInputModifiers.MiddleMouseButton, PointerUpdateKind.MiddleButtonPressed, PointerUpdateKind.MiddleButtonReleased),
            MouseButton.Right => (RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed, PointerUpdateKind.RightButtonReleased),
            _ => (RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed, PointerUpdateKind.LeftButtonReleased),
        };
        Pointer Down(Interactive target, MouseButton button = MouseButton.Left, int clicks = 1)
        {
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            var (held, down, _) = Of(button);
            target.RaiseEvent(new PointerPressedEventArgs(target, pointer, window, InWindow((Visual)target), 0, new PointerPointProperties(held, down), KeyModifiers.None, clicks));
            return pointer;
        }
        void Move(Interactive target, Pointer pointer, Point to) => target.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, target, pointer, window, to, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
        void Up(Interactive target, Pointer pointer, MouseButton button = MouseButton.Left, Point? at = null) =>
            target.RaiseEvent(new PointerReleasedEventArgs(target, pointer, window, at ?? InWindow((Visual)target), 0,
                new PointerPointProperties(RawInputModifiers.None, Of(button).Up), KeyModifiers.None, button));
        void Press(Interactive target, MouseButton button = MouseButton.Left) => Up(target, Down(target, button), button);
        void Wheel(TerminalView view) => view.RaiseEvent(new PointerWheelEventArgs(view, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, InWindow(view), 0,
            new PointerPointProperties(), KeyModifiers.None, new Vector(0, 1)) { RoutedEvent = InputElement.PointerWheelChangedEvent });

        // What the panel shows. A content is told apart by where it is.
        List<TextBlock> Texts(string text) => [.. panel.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text == text && t.IsEffectivelyVisible)];
        Visual ChildOfPanel(Visual visual) => visual.GetSelfAndVisualAncestors().First(v => v.GetVisualParent() == panel);
        bool IsTagged(Tab one) => Texts(Tag) is [var tag] && ChildOfPanel(tag).Bounds.Contains(one.Content.Bounds.Center);
        int PlaceOf(Tab one, PaneLayout layout)
        {
            if (!one.Content.IsVisible) return -1;
            var boxes = PaneAreas.Places(layout, panel.Bounds.Width, panel.Bounds.Height, 0.5, 0.5);
            for (var i = 0; i < boxes.Count; i++)
                if (Math.Abs(one.Content.Bounds.X - boxes[i].Left - 2) < 1.5 && Math.Abs(one.Content.Bounds.Y - boxes[i].Top - 26) < 1.5
                    && Math.Abs(one.Content.Bounds.Width - boxes[i].Width + 4) < 1.5 && Math.Abs(one.Content.Bounds.Height - boxes[i].Height + 28) < 1.5) return i;
            return -1;
        }
        bool Fills(Tab one) => one.Content.IsVisible && Math.Abs(one.Content.Bounds.Width - panel.Bounds.Width) < 1.5 && Math.Abs(one.Content.Bounds.Height - panel.Bounds.Height) < 1.5;
        bool IsOnePlace() => window.Current is { } one && Fills(one) && window.Tabs.Count(t => t.Content.IsVisible) == 1 && Texts(Tag).Count == 0 && Texts(Empty).Count == 0;
        static T OneOf<T>(IEnumerable<T> found, string what) => found.ToArray() is [var one] ? one : throw new InvalidOperationException($"There is not exactly one {what}, but {found.Count()}.");
        Button CloseOfPlace(Tab one) => OneOf(panel.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(b) == $"關閉 {one.Host.Name}"),
            $"× of the place of {one.Host.Name}");
        Tab Hidden() => OneOf(window.Tabs.Where(t => !t.Content.IsVisible), "tab that is not shown");
        async Task Choose(Tab one)
        {
            window.Select(one);
            await settle(120);
        }
        async Task<bool> Until(Func<bool> what, int milliseconds = 8000)
        {
            var clock = Stopwatch.StartNew();
            while (!what() && clock.ElapsedMilliseconds < milliseconds) await settle(40);
            return what();
        }
        async Task Expect(Func<bool> what, string otherwise) => require(await Until(what, 5000), otherwise);
        // The row of an entry as it is now, with its middle, where it is pressed, in view. A list makes and drops its rows as it scrolls and changes size.
        async Task<Control> Row(FilePane pane, string name)
        {
            var list = pane.List;
            var index = pane.Items.TakeWhile(e => e.Name != name).Count();
            if (index == pane.Items.Count) throw new InvalidOperationException($"The list has no entry {name}.");
            Control? row = null;
            bool IsSeen() => (row = list.ContainerFromIndex(index)) is { } r && TopLevel.GetTopLevel(r) is not null && FilePane.EntryOf(r)?.Name == name
                && r.TranslatePoint(new Point(0, r.Bounds.Height / 2), list) is { } middle && middle.Y >= 0 && middle.Y <= list.Bounds.Height;
            list.ScrollIntoView(index);
            await Until(IsSeen, 4000);
            await settle(100);
            return IsSeen() ? row! : throw new InvalidOperationException($"The row {name} does not come into view in a list {list.Bounds.Height} high.");
        }

        // Left and right.
        var contents = (tab.Content, other.Content);
        window.Arrange(PaneLayout.Columns);
        await Until(() => PlaceOf(tab, PaneLayout.Columns) == 0 && PlaceOf(other, PaneLayout.Columns) == 1);
        await settle(200);
        require(PlaceOf(tab, PaneLayout.Columns) == 0 && PlaceOf(other, PaneLayout.Columns) == 1, "Two terminals are not left and right with the size of their places.");
        require(ReferenceEquals(tab.Content, contents.Item1) && ReferenceEquals(other.Content, contents.Item2) && tab.Content.GetVisualParent() == panel && other.Content.GetVisualParent() == panel,
            "A content was made anew or moved by the split.");
        require(Texts(Tag).Count == 1 && IsTagged(tab) && window.Current == tab, "The tag is not on the one place of the tab that is selected.");
        // Also the place that has never been the one in front.
        require(Texts(tab.Host.Name).Any(t => t.Foreground == Look.Ink) && Texts(other.Host.Name).Any(t => t.Foreground == Look.Quiet), "The names of the places are not told apart by their colour.");
        tab.Pretend("\ec\e[1;32mops@web01\e[0m:\e[1;34m~\e[0m$ systemctl status nginx\r\n● nginx.service\r\n   Active: \e[1;32mactive (running)\e[0m\r\nops@web01:~$ ");
        other.Pretend("\ec\e[3J" + string.Concat(Enumerable.Range(1, 120).Select(i => $"第 {i:000} 行　服務狀態正常\r\n")) + "ops@test01:~$ ");
        await settle(400);
        save(window, "split-two");

        // Keys and text go to the one in front, whoever asks for the focus.
        Forget();
        require(IsIn(tab, Focused()), "The terminal in front does not have the focus.");
        KeyHere(Avalonia.Input.Key.Enter);
        TypeHere("a中");
        require(sent[tab] == "\ra中" && sent[other].Length == 0, "Keys and text do not reach the terminal in front alone.");
        var had = Focused();
        require(!other.View.Focus() && ReferenceEquals(Focused(), had), "Focus() moves the focus to the terminal beside the one in front.");

        // A press in the other one chooses it and does nothing else.
        var clipboard = TopLevel.GetTopLevel(window)!.Clipboard!;
        var isCopied = await onClipboard(async () =>
        {
            await clipboard.SetTextAsync("pasted");
            return await clipboard.TryGetTextAsync() == "pasted";
        });
        require(isCopied, "NOT MEASURED: the clipboard does not take the text for the paste.");
        foreach (var isReporting in new[] { false, true })
        {
            other.Pretend(isReporting ? "\e[?1000h\e[?1006h" : "\e[?1000l\e[?1006l");
            foreach (var button in new[] { MouseButton.Left, MouseButton.Middle, MouseButton.Right })
            {
                var how = $"{button} button, mouse reporting {(isReporting ? "on" : "off")}";
                await Choose(tab);
                other.View.SelectNothing();
                Forget();
                Press(other.View, button);
                await settle(250);
                require(window.Current == other && IsTagged(other) && IsIn(other, Focused()), $"A press beside does not choose that place: {how}.");
                require(NothingSent() && other.View.SelectedText().Length == 0, $"The press that chooses a place does more than that: {how}.");
            }
        }
        Forget();
        Press(other.View);
        require(sent[other].StartsWith("\e[<0;", StringComparison.Ordinal) && sent[tab].Length == 0, "The press after the choosing one does not reach the program.");
        // And the paste that the choosing press must not do is there for the next one.
        other.Pretend("\e[?1000l\e[?1006l");
        other.View.SelectNothing();
        Forget();
        Press(other.View, MouseButton.Right);
        require(await Until(() => sent[other] == "pasted", 3000), "A right press in the terminal in front does not paste, so the check of the choosing press says nothing.");

        // The wheel over the one that is not in front.
        await Choose(tab);
        other.Pretend(string.Concat(Enumerable.Range(1, 60).Select(i => $"行 {i}\r\n")));
        other.View.ScrollTo(0);
        Forget();
        Wheel(other.View);
        require(other.View.ScrolledBack > 0 && NothingSent() && window.Current == tab, "The wheel beside does not scroll the history there.");
        other.View.ScrollTo(0);
        other.Pretend("\e[?1000h\e[?1006h");
        Wheel(other.View);
        require(NothingSent(), "The wheel beside tells the program of the mouse.");
        other.View.ScrollTo(0);
        other.Pretend("\e[?1000l\e[?1006l\e[?1049h");
        Wheel(other.View);
        require(NothingSent() && window.Current == tab, "The wheel beside sends arrows to a program on the other screen.");
        other.Pretend("\e[?1049l");

        // A composition is not taken along.
        var input = new TextInputMethodClientRequestedEventArgs { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
        tab.View.RaiseEvent(input);
        (input.Client ?? throw new InvalidOperationException("The terminal gives no client to an input method.")).SetPreeditText("ㄓㄨㄥ");
        require(tab.View.Composing == "ㄓㄨㄥ", "The terminal does not take what an input method composes.");
        Forget();
        Press(other.View);
        await settle(200);
        require(window.Current == other && tab.View.Composing.Length == 0 && NothingSent(), "Choosing another place keeps or sends what was being composed.");

        // The two entries of the menu of a head.
        foreach (var (header, layout) in new[] { ("放到右邊", PaneLayout.Columns), ("放到下面", PaneLayout.Rows) })
        {
            await Choose(tab);
            window.Arrange(PaneLayout.One);
            await settle(300);
            // The strip can be narrower than its heads.
            window.HeadOf(other)?.BringIntoView();
            await settle(100);
            var head = window.HeadOf(other) ?? throw new InvalidOperationException("The second terminal has no head in the strip.");
            var menu = (MenuFlyout)head.ContextFlyout!;
            menu.ShowAt(head);
            await settle(300);
            var item = menu.Items.OfType<MenuItem>().Single(m => m.Header as string == header);
            require(item.IsEnabled, $"The entry {header} is disabled in a large window.");
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
            await Until(() => window.Current == other && PlaceOf(tab, layout) == 0 && PlaceOf(other, layout) == 1);
            await settle(200);
            require(window.Current == other && PlaceOf(tab, layout) == 0 && PlaceOf(other, layout) == 1 && IsTagged(other), $"The entry {header} does not put the tab there.");
        }

        // With one place the keys that move between places are the terminal's.
        window.Arrange(PaneLayout.One);
        await Choose(tab);
        Forget();
        KeyHere(Avalonia.Input.Key.Right, KeyModifiers.Control | KeyModifiers.Shift);
        bool arrows;
        using (tab.View.Enter()) arrows = tab.View.Text.ApplicationArrows;
        require(sent[tab] == Keys.Sequence(TerminalKey.Right, true, false, true, arrows) && window.Current == tab, "With one place Ctrl+Shift+Right does not reach the terminal.");

        // Four places with three terminals and a file tab.
        var third = new SshTab(window, window.Book.Now.Hosts.Single(h => h.Id == hosts[72].Id));
        window.Add(third);
        Listen(third);
        third.Pretend("ops@dev01:~$ tail -f app.log\r\n");
        var server = FilesSelfTest.Server();
        var local = Directory.CreateDirectory(Path.Combine(folder, "split-local")).FullName;
        var dropped = Path.Combine(local, "split.txt");
        File.WriteAllText(dropped, "split");
        var files = new FilesTab(window, window.Book.Now.Hosts.Single(h => h.Id == hosts[57].Id));
        window.Add(files);
        files.Pretend(server, local);
        require(await Until(() => files.Local.Folder == local && !files.Local.IsReading && files.Remote.Folder == "/data/demo" && !files.Remote.IsReading), "The file tab of the split does not read its folders.");
        await Choose(tab);
        window.Arrange(PaneLayout.Four);
        Tab[] four = [tab, other, third, files];
        Tab At(int place) => four.Single(t => PlaceOf(t, PaneLayout.Four) == place);
        await Until(() => four.Select(t => PlaceOf(t, PaneLayout.Four)).Order().SequenceEqual([0, 1, 2, 3]));
        await settle(200);
        require(four.Select(t => PlaceOf(t, PaneLayout.Four)).Order().SequenceEqual([0, 1, 2, 3]) && Texts(Tag).Count == 1 && IsTagged(tab) && window.Current == tab, "Four tabs are not in four places.");

        // The file tab beside the one in front.
        had = Focused();
        require(!files.Local.PathBox.Focus() && !files.Remote.List.Focus() && !files.UploadButton.Focus() && ReferenceEquals(Focused(), had), "Focus() reaches a control of a file tab that is not in front.");
        const string chosen = "notes.txt";
        var menus = 0;
        void Asked(object? sender, ContextRequestedEventArgs e) => menus++;
        files.Remote.List.AddHandler(Control.ContextRequestedEvent, Asked, handledEventsToo: true);
        foreach (var button in new[] { MouseButton.Left, MouseButton.Right })
        {
            await Choose(tab);
            Press(await Row(files.Remote, chosen), button);
            await settle(250);
            require(window.Current == files && IsTagged(files), $"A press with the {button} button in a file tab beside does not choose it.");
            require(files.Remote.List.Selection.SelectedItems.Count == 0 && menus == 0, $"The press with the {button} button that chooses a file tab also chooses a row or opens a menu.");
        }
        Press(await Row(files.Remote, chosen));
        await Until(() => files.Remote.List.Selection.SelectedItems.Count == 1);
        require(files.Remote.List.Selection.SelectedItems.Count == 1, "A press in the file tab in front chooses no row, so the check of the choosing press says nothing.");
        Press(await Row(files.Remote, chosen), MouseButton.Right);
        await Until(() => menus > 0);
        await settle(200);
        require(menus == 1, "A right press in the file tab in front asks for no menu, so the check of the choosing press says nothing.");
        KeyHere(Avalonia.Input.Key.Escape);
        await settle(200);
        files.Remote.List.RemoveHandler(Control.ContextRequestedEvent, Asked);

        await Choose(tab);
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateFile(await window.StorageProvider.TryGetFileFromPathAsync(dropped) ?? throw new InvalidOperationException("The file to drop is not found.")));
        void Drop() => files.Remote.List.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, files.Remote.List, default, KeyModifiers.None));
        Drop();
        await settle(500);
        require(!files.IsBusy && !server.Nodes.ContainsKey("/data/demo/split.txt") && window.Current == tab, "A file dropped on a file tab beside starts a transfer.");
        await Choose(files);
        Drop();
        require(await Until(() => server.Nodes.ContainsKey("/data/demo/split.txt") && !files.IsBusy), "A file dropped on the file tab in front does not arrive, so the check of the other says nothing.");

        // Tab goes around inside the file tab in front.
        require(files.Local.PathBox.Focus(), "The file tab in front does not take the focus.");
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var isOutside = false;
        foreach (var modifiers in new[] { KeyModifiers.None, KeyModifiers.Shift })
            for (var i = 0; i < 60; i++)
            {
                KeyHere(Avalonia.Input.Key.Tab, modifiers);
                if (Focused() is { } now) visited.Add(now);
                if (new Tab[] { tab, other, third }.Any(t => IsIn(t, Focused()))) isOutside = true;
            }
        require(visited.Count > 3 && !isOutside && window.Current == files, $"The Tab key leaves the file tab in front for another place ({visited.Count} controls visited).");

        // Ctrl+Shift and the arrows, around the four places.
        const KeyModifiers across = KeyModifiers.Control | KeyModifiers.Shift;
        await Choose(At(0));
        Forget();
        foreach (var (key, place) in new[] { (Avalonia.Input.Key.Right, 1), (Avalonia.Input.Key.Down, 3), (Avalonia.Input.Key.Left, 2), (Avalonia.Input.Key.Up, 0) })
        {
            // Out of the text boxes of the file tab, which keep these keys.
            if (window.Current == files) require((await Row(files.Remote, files.Remote.Items[0].Name)).Focus(), "A row of the file tab does not take the focus.");
            KeyHere(key, across);
            await settle(150);
            // A file tab with no chosen row leaves the focus on the window, as without a split.
            require(window.Current == At(place) && IsTagged(At(place)) && (IsIn(At(place), Focused()) || At(place) == files && ReferenceEquals(Focused(), window)), $"Ctrl+Shift+{key} does not choose place {place}.");
        }
        foreach (var (key, place) in new[] { (Avalonia.Input.Key.Left, 0), (Avalonia.Input.Key.Up, 0), (Avalonia.Input.Key.Right, 3), (Avalonia.Input.Key.Down, 3) })
        {
            await Choose(At(place));
            if (window.Current == files) require((await Row(files.Remote, files.Remote.Items[0].Name)).Focus(), "A row of the file tab does not take the focus.");
            Forget();
            KeyHere(key, across);
            await settle(150);
            require(window.Current == At(place) && NothingSent(), $"Ctrl+Shift+{key} at the edge does something.");
        }
        require(NothingSent(), "Moving between the places sends something to a terminal.");
        await Choose(files);
        require(files.Local.PathBox.Focus(), "The path of the file tab does not take the focus.");
        foreach (var key in new[] { Avalonia.Input.Key.Left, Avalonia.Input.Key.Right, Avalonia.Input.Key.Up, Avalonia.Input.Key.Down })
        {
            KeyHere(key, across);
            require(window.Current == files && ReferenceEquals(Focused(), files.Local.PathBox), $"Ctrl+Shift+{key} in a text box chooses another place.");
        }

        // A tab of the split in a window of its own, and back.
        await Choose(third);
        window.Detach(third);
        await Until(() => window.Front != window && Texts(Tag).Count == 0);
        await settle(300);
        require(window.Current == third && window.Front != window && Texts(Tag).Count == 0, "A place has the tag while the tab in front is in a window of its own.");
        window.Return(third);
        await Until(() => window.Front == window && IsTagged(third) && PlaceOf(third, PaneLayout.Four) >= 0);
        await settle(300);
        require(window.Front == window && window.Current == third && IsTagged(third) && PlaceOf(third, PaneLayout.Four) >= 0, "The tab does not come back into the split.");

        // Full screen out of the split and back.
        int[] Where() => [.. four.Select(t => PlaceOf(t, PaneLayout.Four))];
        await Choose(tab);
        var placed = Where();
        window.ToggleFullScreen();
        await Until(() => window.FullScreen != FullScreenMode.Off && Fills(tab));
        await settle(1000);
        require(window.FullScreen != FullScreenMode.Off && Fills(tab) && four.Count(t => t.Content.IsVisible) == 1 && Texts(Tag).Count == 0, "Full screen out of the split does not show the tab in front alone.");
        KeyHere(Avalonia.Input.Key.Tab, KeyModifiers.Control);
        await Until(() => window.Current is { } next && next != tab && Fills(next));
        await settle(200);
        require(window.Current is { } after && after != tab && Fills(after) && four.Count(t => t.Content.IsVisible) == 1, "Ctrl+Tab in full screen does not show the next tab.");
        window.ToggleFullScreen();
        await Until(() => window.FullScreen == FullScreenMode.Off && Where().SequenceEqual(placed) && Texts(Tag).Count == 1);
        await settle(1000);
        require(window.FullScreen == FullScreenMode.Off && Where().SequenceEqual(placed) && Texts(Tag).Count == 1, "The split does not have its places again after full screen.");

        // The lines between the places.
        var counter = new Counter(window, window.Book.Now.Hosts.Single(h => h.Id == hosts[92].Id));
        window.Add(counter);
        await Until(() => counter.Content.IsVisible && counter.Content.Bounds.Width > 0);
        await settle(200);
        Border Line(bool isUpright) => OneOf(panel.Children.OfType<Border>().Where(b => b.IsVisible && (isUpright ? Math.Abs(b.Bounds.Width - PaneAreas.Gap) < 0.5 : Math.Abs(b.Bounds.Height - PaneAreas.Gap) < 0.5)),
            isUpright ? "upright line between the places" : "level line between the places");
        Tab TopLeft() => window.Tabs.Where(t => t.Content.IsVisible).OrderBy(t => t.Content.Bounds.Y).ThenBy(t => t.Content.Bounds.X).First();
        var corner = TopLeft();
        var equal = corner.Content.Bounds.Size;
        foreach (var isUpright in new[] { true, false })
        {
            // The line is moved to 0.6 of the room, which the least size of the other place must leave free.
            var (length, smallest) = isUpright ? (panel.Bounds.Width, PaneAreas.LeastWidth) : (panel.Bounds.Height, PaneAreas.LeastHeight);
            require(length - PaneAreas.Gap >= 2.5 * smallest, $"NOT MEASURED: the window is too small to drag a line, {panel.Bounds.Size} for the places.");
            var line = Line(isUpright);
            var (held, letGo) = (counter.Held, counter.LetGo);
            var pointer = Down(line);
            require(counter.Held == held + 1 && counter.LetGo == letGo, "A drag of a line does not say at its start to keep the sizes.");
            Move(line, pointer, InWindow(panel, new Point(panel.Bounds.Width * 0.6, panel.Bounds.Height * 0.6)));
            await settle(150);
            require(isUpright ? corner.Content.Bounds.Width > equal.Width + 20 : corner.Content.Bounds.Height > equal.Height + 20, "A dragged line does not change the sizes.");
            Move(line, pointer, InWindow(panel, default(Point)));
            await settle(150);
            require(isUpright ? Math.Abs(corner.Content.Bounds.Width - PaneAreas.LeastWidth + 4) < 1.5 : Math.Abs(corner.Content.Bounds.Height - PaneAreas.LeastHeight + 28) < 1.5,
                "A dragged line does not keep the least size.");
            Up(line, pointer);
            await settle(150);
            require(counter.Held == held + 1 && counter.LetGo == letGo + 1, "The end of a drag is not said once.");
            // The second press of a double click.
            pointer = Down(Line(isUpright), MouseButton.Left, 2);
            Up(Line(isUpright), pointer);
            await settle(150);
            require(Math.Abs(corner.Content.Bounds.Width - equal.Width) < 1.5 && Math.Abs(corner.Content.Bounds.Height - equal.Height) < 1.5, "A double click on a line does not make the places equal.");
        }
        {
            var line = Line(true);
            var (held, letGo) = (counter.Held, counter.LetGo);
            var pointer = Down(line);
            pointer.Capture(line);
            pointer.Capture(null);
            await settle(150);
            require(counter.Held == held + 1 && counter.LetGo == letGo + 1, "A drag whose capture is lost does not end.");
            Up(line, pointer);
            require(counter.Held == held + 1 && counter.LetGo == letGo + 1, "The end of a lost drag is said twice.");
        }
        window.Close(counter);
        await settle(400);

        // A window too small for the split.
        await Choose(third);
        var wide = panel.Bounds.Size;
        (window.MinWidth, window.MinHeight) = (300, 300);
        window.Width = 480;
        require(await Until(() => Fills(third), 4000) && window.Current == third && IsOnePlace(), "A window too small for the split does not go back to one place with the same tab.");
        var split = OneOf(window.GetVisualDescendants().OfType<Button>().Where(b => b.Content as string == "分割"), "button of the split");
        var flyout = (MenuFlyout)split.Flyout!;
        flyout.ShowAt(split);
        await Until(() => flyout.IsOpen);
        await settle(200);
        var entries = flyout.Items.OfType<MenuItem>().ToArray();
        require(entries.Where(m => m.Header is string h && (h.StartsWith("左右", StringComparison.Ordinal) || h.StartsWith("四格", StringComparison.Ordinal))).ToArray() is { Length: 2 } tooWide
            && tooWide.All(m => !m.IsEnabled), "A layout that does not fit is offered.");
        flyout.Hide();
        (window.MinWidth, window.MinHeight) = least;
        (window.Width, window.Height) = (1280, 800);
        await Expect(() => Math.Abs(panel.Bounds.Width - wide.Width) < 1.5 && Math.Abs(panel.Bounds.Height - wide.Height) < 1.5, $"The window does not get its size again after being small: {panel.Bounds.Size}, not {wide}.");
        await settle(200);

        // Pictures of four places, the second with the production host in front in the smallest window.
        await Choose(tab);
        window.Arrange(PaneLayout.Four);
        await Expect(() => four.All(t => PlaceOf(t, PaneLayout.Four) >= 0), "Four places are not there again.");
        // The drags cut the lines of the terminals short.
        tab.Pretend("\ec\e[1;32mops@web01\e[0m:\e[1;34m~\e[0m$ systemctl status nginx\r\n● nginx.service\r\n   Active: \e[1;32mactive (running)\e[0m\r\nops@web01:~$ ");
        await settle(300);
        save(window, "split-four");
        (window.Width, window.Height) = least;
        await Until(() => panel.Bounds.Width < wide.Width - 1);
        await settle(500);
        await Choose(tab);
        require(four.All(t => PlaceOf(t, PaneLayout.Four) >= 0) && IsTagged(tab), "Four places do not fit the smallest window.");
        save(window, "split-production");
        (window.Width, window.Height) = (1280, 800);
        await Until(() => Math.Abs(panel.Bounds.Width - wide.Width) < 1.5);
        await settle(200);

        // The × of a place. A tab that is not shown takes the place in front when it is chosen, also between press and click.
        await Choose(third);
        var fifth = new SshTab(window, window.Book.Now.Hosts.Single(h => h.Id == hosts[92].Id));
        window.Add(fifth);
        Listen(fifth);
        fifth.Pretend("$ ");
        await settle(400);
        var hidden = Hidden();
        {
            // Chosen between the press and the release: the tab of the press is meant.
            var close = CloseOfPlace(fifth);
            var pointer = Down(close);
            await Choose(hidden);
            Up(close, pointer);
            await Until(() => !window.Tabs.Contains(fifth));
            await settle(200);
            require(!window.Tabs.Contains(fifth) && window.Tabs.Contains(hidden), "The × of a place does not close the tab that was there at the press.");
        }
        foreach (var (isLost, shown) in new (bool, Func<Tab>)[] { (false, () => third), (true, () => files) })
        {
            // It gives its place to the new one, and takes it back without a pointer.
            await Choose(shown());
            var one = new SshTab(window, window.Book.Now.Hosts.Single(h => h.Id == hosts[92].Id));
            window.Add(one);
            await settle(300);
            var next = Hidden();
            var close = CloseOfPlace(one);
            var pointer = Down(close);
            // A press that ends without a click: the capture is lost, or the release is outside of the button.
            if (isLost)
            {
                pointer.Capture(close);
                pointer.Capture(null);
            }
            else Up(close, pointer, at: InWindow(panel, default(Point)));
            require(window.Tabs.Contains(one), "A press on × that ends without a click closes the tab.");
            await Choose(next);
            // As an accessibility tool clicks, without a pointer.
            CloseOfPlace(next).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => !window.Tabs.Contains(next));
            await settle(200);
            require(!window.Tabs.Contains(next) && window.Tabs.Contains(one), $"A click without a pointer closes the tab of an earlier press{(isLost ? " whose capture was lost" : " released outside")}.");
            window.Close(one);
            await settle(300);
            // For the second round there has to be a tab that is not shown, and the last one closed was one of the four.
            if (!isLost)
            {
                var extra = new SshTab(window, window.Book.Now.Hosts.Single(h => h.Id == hosts[47].Id));
                window.Add(extra);
                await settle(300);
            }
        }

        // Fewer tabs than places. Everything but the two first terminals goes, and one of those three tabs is a new one.
        foreach (var one in window.Tabs.Where(t => t != tab && t != other).ToArray()) window.Close(one);
        var last = new SshTab(window, window.Book.Now.Hosts.Single(h => h.Id == hosts[72].Id));
        window.Add(last);
        Listen(last);
        last.Pretend("ops@dev01:~$ ");
        await Choose(tab);
        window.Arrange(PaneLayout.Four);
        Tab[] three = [tab, other, last];
        await Until(() => three.All(t => PlaceOf(t, PaneLayout.Four) >= 0) && Texts(Empty).Count == 1);
        await settle(300);
        var free = Enumerable.Range(0, 4).Except(three.Select(t => PlaceOf(t, PaneLayout.Four))).ToArray();
        require(window.Tabs.Count == 3 && free.Length == 1 && three.All(t => PlaceOf(t, PaneLayout.Four) >= 0) && Texts(Empty).Count == 1, "Three tabs in four places do not leave one empty with its text.");
        save(window, "split-empty");
        var newest = new SshTab(window, window.Book.Now.Hosts.Single(h => h.Id == hosts[92].Id));
        window.Add(newest);
        Listen(newest);
        newest.Pretend("$ ");
        await settle(400);
        require(PlaceOf(newest, PaneLayout.Four) == free.FirstOrDefault() && Texts(Empty).Count == 0 && window.Current == newest, "A new tab does not take the empty place.");

        await Choose(tab);
        had = Focused();
        Press(CloseOfPlace(last));
        await Until(() => !window.Tabs.Contains(last));
        await settle(200);
        require(!window.Tabs.Contains(last) && window.Current == tab && ReferenceEquals(Focused(), had) && IsTagged(tab), "Closing another place moves the tab in front or the focus.");
        // Now the one in front.
        await Choose(newest);
        window.Close(newest);
        await settle(400);
        require(window.Tabs.Count == 2 && window.Current is { } left && left.Content.IsVisible && IsTagged(left) && IsIn(left, Focused()), "Closing the tab in front of the split leaves no other one in front with the focus.");
        window.Close(other);
        await settle(400);
        require(window.Tabs.Count == 1 && window.Current == tab && IsOnePlace() && IsIn(tab, Focused()), "Down to one tab there is not one place with that tab.");

        // As it was: one place, the two terminals, the size and the list.
        var again = new SshTab(window, window.Book.Now.Hosts.Single(h => h.Id == hosts[42].Id));
        window.Add(again);
        again.Pretend("$ ");
        window.Arrange(PaneLayout.One);
        window.Select(tab);
        (window.Width, window.Height) = size;
    }
}
