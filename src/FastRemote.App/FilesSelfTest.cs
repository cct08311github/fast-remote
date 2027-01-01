using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>The file tab with a server in memory and a made-up folder below that of the self-test. No network.</summary>
internal static class FilesSelfTest
{
    /// <summary>A server in memory that can be slow, lose the connection and send a name that is not UTF-8.</summary>
    internal sealed class PretendFiles : IRemoteFiles
    {
        public sealed record Node(RemoteKind Kind, byte[] Data, DateTime Modified);

        public static readonly DateTime Then = new(2026, 3, 4, 5, 6, 0, DateTimeKind.Utc);
        private readonly Lock _lock = new();
        public System.Collections.Concurrent.ConcurrentDictionary<string, Node> Nodes { get; } = new(StringComparer.Ordinal) { ["/"] = new(RemoteKind.Folder, [], Then) };
        /// <summary>Reading this folder waits until the source is completed.</summary>
        public (string Folder, TaskCompletionSource Open)? Gate;
        /// <summary>Milliseconds that each block of a file takes, and the number of bytes after which the connection is lost.</summary>
        public int Slow;
        public long LoseAfter = long.MaxValue;
        /// <summary>A delete fails in a way that nothing expects.</summary>
        public bool Breaks;
        /// <summary>The connection goes when content is to be sent.</summary>
        public bool LoseOnUpload;
        private long _sent;
        private bool _gone;

        public void Folder(string path) => Nodes[path] = new(RemoteKind.Folder, [], Then);
        public void File(string path, int size, DateTime? time = null) => Nodes[path] = new(RemoteKind.File, [.. Enumerable.Range(0, size).Select(i => (byte)(i * 7))], time ?? Then);

        private T Do<T>(Func<T> work)
        {
            lock (_lock) return _gone ? throw new RemoteFault(RemoteProblem.Lost, "lost") : work();
        }

        private static RemoteItem Item(string path, Node node) => new(RemotePath.Name(path), path, node.Kind, node.Data.Length, node.Modified, 420, 1000, 1000);
        private Node Existing(string path) => Nodes.TryGetValue(path, out var node) ? node : throw new RemoteFault(RemoteProblem.Gone, "gone");

        public Task<string> Home(CancellationToken stop) => Task.FromResult("/data/demo");

        public async Task<RemoteList> List(string path, CancellationToken stop)
        {
            if (Gate is { } gate && gate.Folder == path) await gate.Open.Task;
            return Do(() => Existing(path).Kind != RemoteKind.Folder ? throw new RemoteFault(RemoteProblem.Other, "Not a folder")
                : new RemoteList(path, [.. Nodes.Where(n => n.Key != "/" && RemotePath.Parent(n.Key) == path).Select(n => Item(n.Key, n.Value))], 0, false));
        }

        public Task<RemoteItem?> Find(string path, CancellationToken stop) => Task.FromResult(Do(() => Nodes.TryGetValue(path, out var node) ? Item(path, node) : null));
        public Task<RemoteItem?> Follow(string path, CancellationToken stop) => Find(path, stop);

        private Task Change(Action change) => Task.FromResult(Do(() => { change(); return true; }));
        private void Add(string path, Node node)
        {
            if (!Nodes.TryAdd(path, node)) throw new RemoteFault(RemoteProblem.Exists, "exists");
        }
        private void Move(string from, string to)
        {
            Add(to, Existing(from));
            Nodes.TryRemove(from, out _);
        }

        public Task MakeFolder(string path, CancellationToken stop) => Change(() => Add(path, new(RemoteKind.Folder, [], Then)));
        public Task Delete(RemoteItem item, CancellationToken stop) => Breaks ? throw new InvalidOperationException("broken") : Change(() => Nodes.TryRemove(item.Path, out _));
        public Task Rename(RemoteItem item, string newName, CancellationToken stop) => Change(() => Move(item.Path, RemotePath.Join(RemotePath.Parent(item.Path), newName)));
        public async Task<IRemotePart> Create(string path, CancellationToken stop)
        {
            await Change(() => Add(path, new(RemoteKind.File, [], Then)));
            return new Part(this, path);
        }
        public Task<IRemotePart> Reopen(string path, CancellationToken stop) => Task.FromResult<IRemotePart>(Do(() => { Existing(path); return new Part(this, path); }));
        public Task MoveNew(string from, string to, CancellationToken stop) => Change(() => Move(from, to));
        public Task Replace(string from, string to, CancellationToken stop) => Change(() => { Nodes.TryRemove(to, out _); Move(from, to); });
        public Task<bool> IsFull(string folder, CancellationToken stop) => Task.FromResult(false);
        public Task<Stream> OpenRead(string path, CancellationToken stop) => Task.FromResult<Stream>(Do(() => new Content(this, Existing(path).Data)));

        // Nothing moves an unfinished file while it is open here, so its path stands for it.
        private sealed class Part(PretendFiles files, string path) : IRemotePart
        {
            public int UsualMode => 420;
            public Task<RemoteItem> Look(CancellationToken stop) => Task.FromResult(files.Do(() => Item(path, files.Existing(path))));
            public Task SetMode(int mode, CancellationToken stop) => Task.CompletedTask;
            public Task SetOwner(int owner, int group, CancellationToken stop) => Task.CompletedTask;

            public Task<int> Read(long offset, Memory<byte> into, CancellationToken stop) => Task.FromResult(files.Do(() =>
            {
                var data = files.Existing(path).Data;
                var count = (int)Math.Clamp(data.Length - offset, 0, into.Length);
                data.AsMemory((int)Math.Min(offset, data.Length), count).CopyTo(into);
                return count;
            }));

            public async Task Write(Stream source, long offset, IProgress<long> arrived, CancellationToken stop)
            {
                if (files.LoseOnUpload) files.Do(() => files._gone = true);
                var sent = new MemoryStream();
                await source.CopyToAsync(sent, stop);
                files.Do(() => files.Nodes[path] = files.Existing(path) with { Data = [.. files.Existing(path).Data.Take((int)offset), .. sent.ToArray()] });
                arrived.Report(offset + sent.Length);
            }

            public Task Complete(CancellationToken stop) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class Content(PretendFiles files, byte[] data) : MemoryStream(data, writable: false)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken stop = default)
            {
                if (files.Slow > 0) await Task.Delay(files.Slow, stop);
                lock (files._lock)
                {
                    if (files._sent >= files.LoseAfter) files._gone = true;
                    if (files._gone) throw new RemoteFault(RemoteProblem.Lost, "lost");
                    var count = Read(buffer.Span[..Math.Min(buffer.Length, 16 * 1024)]);
                    files._sent += count;
                    return count;
                }
            }
        }
    }

    private const int Large = 6 * 1024 * 1024;

    internal static PretendFiles Server()
    {
        var server = new PretendFiles();
        foreach (var folder in (string[])["/data", "/data/demo", "/data/demo/conf", "/data/demo/logs", "/data/demo/slow", "/data/demo/many"]) server.Folder(folder);
        server.File("/data/demo/logs/access.log", 4000);
        server.File("/data/demo/conf/nginx.conf", 1800);
        server.File("/data/demo/notes.txt", 2400, new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        server.File("/data/demo/部署說明.md", 5200, new(2026, 12, 20, 8, 30, 0, DateTimeKind.Utc));
        server.File("/data/demo/backup-2026-11-完整資料庫匯出與設定檔.tar.gz", Large);
        server.File("/data/demo/run.sh", 300);
        server.File("/data/demo/caf\uFFFD.txt", 12);
        server.Nodes["/data/demo/current"] = new(RemoteKind.Link, [], PretendFiles.Then);
        return server;
    }

    private static string MakeLocal(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "files-local")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "報表"));
        Directory.CreateDirectory(Path.Combine(folder, "設定"));
        foreach (var (name, size) in new[] { ("notes.txt", 3100), ("部署說明.md", 4800), ("2026 年 11 月系統維護紀錄與問題追蹤清單.xlsx", 88_000), ("安裝包.zip", 2_400_000) })
        {
            var path = Path.Combine(folder, name);
            File.WriteAllBytes(path, new byte[size]);
            File.SetLastWriteTimeUtc(path, new(2026, 12, 1, 3, 20, 0, DateTimeKind.Utc));
        }
        return folder;
    }

    public static async Task<string> Run(MainWindow window, SshTab terminal, string folder, Action<bool, string> require, Action<Window, string> save, Func<int, Task> settle)
    {
        var before = window.Book.Now;
        var size = (window.Width, window.Height);
        var local = MakeLocal(folder);
        var server = Server();
        var account = new Account { Id = Guid.NewGuid(), Protocol = Protocol.Ssh, Name = "example", User = "demo" };
        var host = terminal.Host with { Account = account.Id };
        window.Book.Put(account);
        window.Book.Put(host);
        var tab = new FilesTab(window, host);
        window.Add(tab);
        tab.Pretend(server, local);
        var measured = "";

        async Task<bool> Until(Func<bool> what, int milliseconds = 8000)
        {
            var clock = Stopwatch.StartNew();
            while (!what() && clock.ElapsedMilliseconds < milliseconds) await settle(40);
            return what();
        }
        Task<bool> Shows(FilePane pane, string at) => Until(() => pane.Folder == at && !pane.IsReading);
        static void Key(Control target, Key key, KeyModifiers modifiers = KeyModifiers.None) =>
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers, Source = target });
        static void Press(Window from, string text) => from.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == text).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Choose(FilePane pane, params string[] names)
        {
            pane.List.SelectedItems!.Clear();
            foreach (var entry in pane.Items.Where(e => names.Contains(e.Name))) pane.List.SelectedItems.Add(entry);
        }
        T? Dialog<T>() where T : Window => window.OwnedWindows.OfType<T>().FirstOrDefault(w => w.IsVisible);
        async Task<T?> Comes<T>() where T : Window
        {
            await Until(() => Dialog<T>() is not null);
            return Dialog<T>();
        }
        Button PanelButton(string text) => tab.Content.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == text && b.IsEffectivelyVisible);
        void CheckHead(Tab current)
        {
            var head = window.HeadOf(current) ?? throw new InvalidOperationException("No head for the chosen tab.");
            var close = head.GetVisualDescendants().OfType<Button>().Single();
            bool Hits(double x) => CheckPlaces.IsOnHead(window, current, head.PointToScreen(new Point(x, head.Bounds.Height / 2)));
            var middle = close.PointToScreen(new Point(close.Bounds.Width / 2, close.Bounds.Height / 2));
            var left = Hits(2);
            var right = Hits(head.Bounds.Width - 2);
            var onClose = window.InputHitTest(window.PointToClient(middle)) is Visual hit && (hit == close || close.IsVisualAncestorOf(hit));
            var view = head.GetVisualAncestors().OfType<ScrollViewer>().First();
            require(window.Current == current && left && right && onClose,
                $"A narrow window hides part of the chosen tab or its close button. Files={current.IsFiles} " +
                $"head={head.Bounds.Width} viewport={view.Viewport.Width} left={left} right={right} close={onClose}");
            // A left-clipped name must never leave a live, anonymous close button.
            foreach (var other in window.Tabs.Where(t => t != current))
            {
                var item = window.HeadOf(other) ?? throw new InvalidOperationException("Missing tab.");
                var button = item.GetVisualDescendants().OfType<Button>().Single();
                var origin = view.PointToClient(item.PointToScreen(default));
                if (origin.X >= 0 || origin.X + item.Bounds.Width <= 0) continue;
                var point = button.PointToScreen(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));
                var target = window.InputHitTest(window.PointToClient(point)) as Visual;
                require(button.Opacity == 0 && !button.IsEnabled && !button.IsHitTestVisible &&
                    (target is null || (target != button && !button.IsVisualAncestorOf(target))),
                    "A clipped name left a live close button.");
                if (!button.IsEnabled)
                {
                    Click(button);
                    var mouse = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
                    var middlePress = new PointerPointProperties(RawInputModifiers.MiddleMouseButton, PointerUpdateKind.MiddleButtonPressed);
                    var at = item.TranslatePoint(new Point(item.Bounds.Width - 2, item.Bounds.Height / 2), window)!.Value;
                    item.RaiseEvent(new PointerPressedEventArgs(item, mouse, window, at, 0, middlePress, KeyModifiers.None));
                    require(window.Tabs.Contains(other) && window.Current == current, "A clipped tab could be closed.");
                }
            }
        }

        // What has no room is cut with an ellipsis; names may be, nothing else.
        async Task Sizes(string name)
        {
            (window.Width, window.Height) = (1280, 800);
            await settle(500);
            save(window, name);
            (window.Width, window.Height) = (760, 480);
            await settle(500);
            CheckHead(tab);
            save(window, name + "-small");
            if (name == "files")
            {
                var first = window.Tabs.First();
                window.Select(first);
                await settle(300);
                CheckHead(first);
                save(window, "terminal-small");
                foreach (var tool in first.Tools)
                {
                    var centre = tool.PointToScreen(new Point(tool.Bounds.Width / 2, tool.Bounds.Height / 2));
                    require(tool.IsEffectivelyVisible && window.InputHitTest(window.PointToClient(centre)) is Visual hit
                        && (hit == tool || tool.IsVisualAncestorOf(hit)), "A narrow window hides a terminal tool.");
                }
                window.Select(tab);
                await settle(300);
                CheckHead(tab);
                // Choosing a different tab while the strip is hidden.
                window.Select(first);
                await settle(300);
                CheckHead(first);
                window.ToggleFullScreen();
                await settle(1500);
                require(window.FullScreen == FullScreenMode.OneMonitor, "The tab strip was not hidden.");
                window.Select(tab);
                await settle(300);
                window.ToggleFullScreen();
                await settle(1500);
                require(window.FullScreen == FullScreenMode.Off && Math.Abs(window.Width - 760) < 2,
                    "The narrow window was not restored.");
                CheckHead(tab);
            }
            (window.Width, window.Height) = (1280, 800);
            await settle(300);
            CheckHead(tab);
            var restored = window.HeadOf(window.Tabs.First())!.GetVisualDescendants().OfType<Button>().Single();
            require(restored.IsEnabled && restored.Opacity > 0 && restored.IsHitTestVisible, "A close button stayed hidden after widening the window.");
        }

        require(await Shows(tab.Local, local) && await Shows(tab.Remote, "/data/demo"), "The panes do not show the two folders.");
        require(window.TabOf(host) == terminal && window.FilesOf(host) == tab, "A terminal and a file tab of one host are not told apart.");
        window.Select(terminal);
        window.OpenFiles(host, another: false);
        require(window.Current == tab && window.Tabs.Count(t => t.Host.Id == host.Id) == 2, "Opening the files of a host does not go to the open tab.");
        // With another account the rights are others, so each way of signing in has its own tab.
        var asOther = new FilesTab(window, host, "root") { Another = true };
        window.Add(asOther);
        window.Select(tab);
        window.OpenFiles(host, another: true, typed: "root");
        require(window.Current == asOther, "Files for another account go to the tab of the saved one.");
        window.OpenFiles(host, another: false);
        require(window.Current == tab, "Files for the saved account go to the tab of another one.");
        window.Close(asOther);
        // Editing the default does not change a session that is already signed in.
        window.Book.Put(account with { User = "second" });
        require(!tab.Matches(host, false, null) && tab.SignedInUser == "demo", "An open file session moved to an edited account.");
        window.Book.Put(account);
        require(tab.Matches(host, false, null), "The same account no longer matches its open file tab.");
        window.Select(tab);
        require(tab.Local.Items[0].Kind == EntryKind.Folder && tab.Remote.Items.TakeWhile(e => e.Kind == EntryKind.Folder).Count() == 4, "Folders are not first.");
        require(!tab.Remote.Items.Single(e => e.Name.StartsWith("caf", StringComparison.Ordinal)).IsUsable, "A name that is not UTF-8 counts as usable.");
        Choose(tab.Remote, "caf\uFFFD.txt");
        require(tab.Remote.Chosen.Count == 0 && !tab.DownloadButton.IsEnabled, "A name that is not UTF-8 can be downloaded.");
        Choose(tab.Local, "notes.txt", "部署說明.md");
        Choose(tab.Remote, "run.sh");
        require(tab.UploadButton.IsEnabled && tab.DownloadButton.IsEnabled && tab.Local.Chosen.Count == 2, "The buttons between the panes do not count what is chosen.");
        await Sizes("files");
        foreach (var column in (FileColumn[])[FileColumn.Size, FileColumn.Time, FileColumn.Name]) tab.Remote.Sort(column, descending: true);
        require(tab.Remote.Chosen.Select(e => e.Name).SequenceEqual(["run.sh"]) && tab.Remote.Items[0].Kind == EntryKind.Folder, "Sorting loses what is chosen, or folders do not stay first.");
        tab.Remote.Sort(FileColumn.Name, descending: false);

        // Folders: Enter, Backspace, F5, the path box, and a folder that cannot be read.
        Choose(tab.Remote, "logs");
        Key(tab.Remote.List, Avalonia.Input.Key.Enter);
        require(await Shows(tab.Remote, "/data/demo/logs"), "Enter does not open a folder.");
        Key(tab.Remote.List, Avalonia.Input.Key.Back);
        require(await Shows(tab.Remote, "/data/demo"), "Backspace does not go up.");
        server.File("/data/demo/new.txt", 5);
        Choose(tab.Remote, "run.sh");
        Key(tab.Remote.List, Avalonia.Input.Key.F5);
        require(await Until(() => tab.Remote.Items.Any(e => e.Name == "new.txt")) && tab.Remote.Chosen.Select(e => e.Name).SequenceEqual(["run.sh"]), "F5 does not read again, or loses the choice.");
        server.Nodes.TryRemove("/data/demo/new.txt", out _);
        // A path that is being typed is not written over by reading the folder again.
        tab.Remote.PathBox.Focus();
        tab.Remote.PathBox.Text = "/data/de";
        await tab.Remote.Reload();
        require(tab.Remote.PathBox.Text == "/data/de", $"Reading again writes over what is being typed: {tab.Remote.PathBox.Text}");
        Key(tab.Remote.PathBox, Avalonia.Input.Key.Escape);
        require(tab.Remote.PathBox.Text == "/data/demo", "Escape does not give the path back.");
        tab.Remote.PathBox.Text = "~/nothing-here";
        Key(tab.Remote.PathBox, Avalonia.Input.Key.Enter);
        require(await Until(() => tab.Remote.Note.Contains("找不到這個資料夾", StringComparison.Ordinal)) && tab.Remote.Folder == "/data/demo" && tab.Remote.PathBox.Text == "/data/demo", "A folder that is not there moves the pane.");
        tab.Local.PathBox.Text = "報表";
        Key(tab.Local.PathBox, Avalonia.Input.Key.Enter);
        require(await Shows(tab.Local, Path.Combine(local, "報表")), "A typed path is not opened.");
        tab.Local.Up();
        require(await Shows(tab.Local, local), "Up does not go to the folder above.");

        // An answer that comes after the person went elsewhere is thrown away.
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Gate = ("/data/demo/slow", open);
        var late = tab.Remote.Go("/data/demo/slow");
        await settle(100);
        require(tab.Remote.IsReading && tab.Remote.Folder == "/data/demo", "While a folder is read the last one does not stay.");
        await tab.Remote.Go("/data/demo/conf");
        open.SetResult();
        await late;
        await settle(100);
        require(tab.Remote.Folder == "/data/demo/conf", "A late answer takes the pane elsewhere.");
        // Reading again, as after a delete or a transfer, does not undo a folder that is being opened.
        open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Gate = ("/data/demo/slow", open);
        var going = tab.Remote.Go("/data/demo/slow");
        var reread = tab.Remote.Reload();
        open.SetResult();
        await reread;
        await going;
        require(tab.Remote.Folder == "/data/demo/slow", $"Reading again takes the pane back to {tab.Remote.Folder}.");
        server.Gate = null;

        // A name that reads other than it is: shown with a mark, and left as shown it means the real one.
        const string odd = "/data/demo/slow/log\u202egpj";
        server.Folder(odd);
        await tab.Remote.Go(odd);
        require(tab.Remote.Folder == odd && tab.Remote.PathBox.Text == FileNames.Shown(odd) && !tab.Remote.PathBox.Text!.Contains('\u202e'), "The path box shows a name as it came.");
        Key(tab.Remote.PathBox, Avalonia.Input.Key.Enter);
        await settle(300);
        require(tab.Remote.Folder == odd && tab.Remote.Note.Length == 0, $"Enter on the path as shown does not stay there: {tab.Remote.Note}");
        tab.Remote.Up();
        require(await Shows(tab.Remote, "/data/demo/slow"), "Up does not leave the folder.");
        Choose(tab.Remote, RemotePath.Name(odd));
        Key(tab.Remote.List, Avalonia.Input.Key.F2);
        var offered = await Comes<NameWindow>();
        require(offered is not null && offered.GetVisualDescendants().OfType<TextBox>().First().Text == FileNames.Shown(RemotePath.Name(odd)), "Renaming offers a name as it came.");
        if (offered is not null) Press(offered, "確定");
        await settle(300);
        require(server.Nodes.ContainsKey(odd), "A name that was left as offered is changed.");
        server.Nodes.TryRemove(odd, out _);
        await tab.Remote.Go("/data/demo");

        // Very many entries.
        for (var i = 0; i < 50_000; i++) server.Nodes[$"/data/demo/many/file-{i:00000}.log"] = new(RemoteKind.File, [], PretendFiles.Then);
        var clock = Stopwatch.StartNew();
        await tab.Remote.Go("/data/demo/many");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var shown = clock.ElapsedMilliseconds;
        require(tab.Remote.Items.Count == 50_000 && tab.Remote.List.GetRealizedContainers().Count() is > 0 and < 80, $"50000 entries make {tab.Remote.List.GetRealizedContainers().Count()} rows.");
        var longest = 0.0;
        for (var i = 0; i < 50_000; i += 1777)
        {
            var one = Stopwatch.StartNew();
            tab.Remote.List.ScrollIntoView(i);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            longest = Math.Max(longest, one.Elapsed.TotalMilliseconds);
        }
        clock.Restart();
        tab.Remote.List.SelectAll();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var all = clock.ElapsedMilliseconds;
        require(tab.Remote.Chosen.Count == 50_000, "Not all of 50000 are chosen.");
        // A drag of all of them: the press chooses one row alone, and the move chooses the others again.
        tab.Remote.List.ScrollIntoView(0);
        await settle(200);
        var grip = tab.Remote.List.ContainerFromIndex(0)!.GetVisualDescendants().OfType<Grid>().First();
        var down = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var at = grip.TranslatePoint(new Point(40, 10), window)!.Value;
        var pressed = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        grip.RaiseEvent(new PointerPressedEventArgs(grip, down, window, at, 0, pressed, KeyModifiers.None));
        clock.Restart();
        grip.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, grip, down, window, at + new Point(20, 20), 0, pressed, KeyModifiers.None));
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var dragging = clock.ElapsedMilliseconds;
        tab.Remote.List.RaiseEvent(new PointerReleasedEventArgs(tab.Remote.List, down, window, at, 0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        require(tab.Remote.Chosen.Count == 50_000 && dragging < 1000, $"A drag of 50000 chosen: {tab.Remote.Chosen.Count} stay chosen, after {dragging} ms.");
        clock.Restart();
        tab.Remote.Sort(FileColumn.Name, descending: true);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var sorting = clock.ElapsedMilliseconds;
        require(longest < 250 && all < 1000 && sorting < 2000, $"50000 entries: step {longest:0} ms, choose all {all} ms, sort {sorting} ms.");
        measured = $"50000 files: shown in {shown} ms, longest scroll step {longest:0} ms, choose all {all} ms, sort all chosen {sorting} ms, start of a drag of all {dragging} ms";
        tab.Remote.Sort(FileColumn.Name, descending: false);
        await tab.Remote.Go("/data/demo");

        // Names that are taken at the target. This host is in production.
        require(window.Book.Now.PlaceOf(host) == Place.Production, "The made-up host is not in production.");
        Choose(tab.Local, "notes.txt", "部署說明.md");
        Click(tab.UploadButton);
        var conflicts = await Comes<ConflictWindow>();
        require(conflicts is not null, "Nothing is asked about names that are taken.");
        if (conflicts is null) return measured;
        await settle(400);
        save(conflicts, "files-conflict");
        bool Says(Window from, string text) => from.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains(text, StringComparison.Ordinal) == true);
        require(Says(conflicts, "（ACL）不會保留"), "An upload over files does not say what is not kept.");
        require(Says(conflicts, "正式環境") && Says(conflicts, "較新") && conflicts.GetVisualDescendants().OfType<ComboBox>().All(c => c.SelectedIndex == 0), "The list of taken names does not start as it should.");
        Press(conflicts, "覆寫");
        await settle(300);
        var replace = conflicts.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Content as string == "開始，覆寫 2 個");
        require(replace is not null && replace.Classes.Contains("danger"), "The button does not say how many are replaced.");
        save(conflicts, "files-conflict-replace");
        var notes = server.Nodes["/data/demo/notes.txt"].Data.Length;
        Key(conflicts, Avalonia.Input.Key.Escape);
        require(await Until(() => tab.Panel.Contains("已取消", StringComparison.Ordinal) && !tab.IsBusy) && server.Nodes["/data/demo/notes.txt"].Data.Length == notes, "Escape does not cancel everything.");

        Choose(tab.Local, "notes.txt", "部署說明.md");
        Click(tab.UploadButton);
        // The person went elsewhere before the question came: it waits, as a sign-in does.
        window.Select(terminal);
        require(await Until(() => tab.IsWaitingForAnswer) && Dialog<ConflictWindow>() is null && tab.Panel.Contains("需要您回答", StringComparison.Ordinal), $"The question does not wait for its tab: {tab.Panel}");
        window.Select(tab);
        conflicts = await Comes<ConflictWindow>();
        if (conflicts is null) { require(false, "The second question does not come."); return measured; }
        require(!tab.IsWaitingForAnswer, "The tab still waits for an answer that is being asked.");
        await settle(200);
        Press(conflicts, "兩個都留");
        Press(conflicts, "開始傳輸");
        require(conflicts.IsVisible, "A yes counts in the first moment.");
        await settle(700);
        Press(conflicts, "開始傳輸");
        require(await Until(() => tab.Panel.Contains("完成 2 個，略過 0 個，失敗 0 個", StringComparison.Ordinal)), $"The upload did not end well: {tab.Panel}");
        require(server.Nodes.ContainsKey("/data/demo/notes (2).txt") && server.Nodes["/data/demo/notes.txt"].Data.Length == notes && await Until(() => tab.Remote.Items.Any(e => e.Name == "notes (2).txt")), "Keeping both did not keep both, or the target is not read again.");
        await settle(200);
        save(window, "files-result");

        // In production an upload asks also when no name is taken.
        Choose(tab.Local, "安裝包.zip");
        Click(tab.UploadButton);
        var sure = await Comes<Ask>();
        require(sure is not null && Says(sure, "正式環境") && Says(sure, "/data/demo"), "An upload to production starts without a question.");
        if (sure is not null)
        {
            await settle(300);
            save(sure, "files-production");
            Press(sure, "取消");
        }
        require(await Until(() => !tab.IsBusy) && !server.Nodes.ContainsKey("/data/demo/安裝包.zip"), "A refused upload was made.");

        // A session does not leave production because its host is moved in the list.
        var inProduction = window.Book.Now;
        window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => h.Id == host.Id ? h with { Group = null } : h)] });
        require(window.Book.Now.PlaceOf(window.Book.Now.Hosts.First(h => h.Id == host.Id)) != Place.Production, "The host was not moved out of production.");
        require(window.PlaceOf(tab) == Place.Production && window.PlaceOf(terminal) == Place.Production, "A tab that was signed in to production is shown as something else.");
        Choose(tab.Local, "安裝包.zip");
        Click(tab.UploadButton);
        sure = await Comes<Ask>();
        require(sure is not null && Says(sure, "正式環境"), "After the host was moved an upload starts without a question.");
        sure?.Close();
        await Until(() => !tab.IsBusy);
        window.Book.Change(_ => inProduction);

        // Changing the group itself, including while another tab has the keyboard.
        {
            var group = inProduction.Groups.First(g => g.Id == host.Group);
            var test = group with { Place = Place.Test };
            var madeInProduction = new FilesTab(window, host);
            window.Book.Put(test);
            window.Add(madeInProduction);
            madeInProduction.Pretend(Server(), local);
            require(madeInProduction.IsProduction, "Editing a group erased the original place of a file tab.");
            window.Close(madeInProduction);

            var pending = new FilesTab(window, host);
            var source = Server();
            window.Add(pending);
            window.Select(pending);
            pending.Pretend(source, local);
            require(!pending.IsProduction && await Shows(pending.Local, local) && await Shows(pending.Remote, "/data/demo"),
                "The file tab for a test host is not ready.");
            Choose(pending.Local, "notes.txt");
            Click(pending.UploadButton);
            window.Select(tab);
            require(await Until(() => pending.IsWaitingForAnswer), "The conflict question did not wait.");
            window.Book.Put(group);
            window.Select(pending);
            var later = await Comes<ConflictWindow>();
            require(later is not null && Says(later, "正式環境"), "The question did not use the new place.");
            if (later is not null) Key(later, Avalonia.Input.Key.Escape);
            require(await Until(() => !pending.IsBusy), "The conflict question did not close.");

            window.Book.Put(test);
            source.LoseOnUpload = true;
            Choose(pending.Local, "安裝包.zip");
            Click(pending.UploadButton);
            bool Paused() => pending.IsBusy && pending.State == TabState.Ended && pending.Panel.Contains("連線中斷，已傳 ", StringComparison.Ordinal);
            require(await Until(Paused), "The simulated upload did not pause.");
            var resumed = Server();
            foreach (var (path, node) in source.Nodes) resumed.Nodes[path] = node;
            window.Book.Put(group);
            window.Select(tab);
            pending.Pretend(resumed);
            require(await Until(() => pending.IsWaitingForAnswer), "The production question was not held for the active tab.");
            pending.PretendLost();
            require(await Until(() => !pending.IsWaitingForAnswer && Paused()),
                "A second loss while waiting abandoned the upload.");
            window.Select(pending);
            pending.Pretend(resumed);
            var lost = await Comes<Ask>();
            require(lost is not null && Says(lost, "正式環境"), "The resumed production question is missing.");
            pending.PretendLost();
            if (lost is not null)
            {
                await settle(QuestionRule.SettleMilliseconds + 100);
                Press(lost, "確認上傳");
            }
            if (!await Until(() => Paused() && Dialog<Ask>() is null))
            {
                lost?.Close();
                throw new InvalidOperationException("The question about a lost connection did not close with the upload paused.");
            }
            require(!resumed.Nodes.ContainsKey("/data/demo/安裝包.zip"), "An answer applied to a connection that was lost.");
            pending.Pretend(resumed);
            var resume = await Comes<Ask>();
            require(resume is not null && Says(resume, "正式環境") && Says(resume, "/data/demo"), "Resuming did not ask about production.");
            resume?.Close();
            require(await Until(() => !pending.IsBusy) && !resumed.Nodes.ContainsKey("/data/demo/安裝包.zip"),
                "A declined upload continued after a change of place.");
            window.Close(pending);
            window.Select(tab);
        }

        // Given up while it was being counted, and the connection goes: it was cancelled, and is not planned again.
        var cut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Gate = ("/data/demo/slow", cut);
        Choose(tab.Remote, "slow");
        Click(tab.DownloadButton);
        require(await Until(() => tab.IsBusy && tab.Panel.Contains("正在計算", StringComparison.Ordinal)), $"The download is not being planned: {tab.Panel}");
        // Until the listing that is held has been asked for.
        await settle(300);
        Click(PanelButton("取消"));
        cut.SetException(new RemoteFault(RemoteProblem.Lost, "lost"));
        require(await Until(() => !tab.IsBusy) && tab.State == TabState.Ended && tab.Panel.Contains("已取消", StringComparison.Ordinal), $"A cancelled plan that lost its connection is kept: {tab.Panel}");
        server.Gate = null;
        tab.Pretend(server);
        require(await Shows(tab.Remote, "/data/demo"), "The folder is not shown again.");

        // A delete counts as work from the start: closing asks first.
        var counted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Gate = ("/data/demo/slow", counted);
        Choose(tab.Remote, "slow");
        Key(tab.Remote.List, Avalonia.Input.Key.Delete);
        require(await Until(() => tab.IsBusy), "A delete that is being counted does not count as work.");
        window.Close(tab);
        sure = await Comes<Ask>();
        require(sure is not null && Says(sure, "刪除") && window.Tabs.Contains(tab), "A tab with a delete closes without a question.");
        if (sure is not null) Press(sure, "取消");
        await settle(200);
        counted.SetResult();
        sure = await Comes<Ask>();
        require(sure is not null && tab.IsBusy, "The delete does not ask after counting.");
        sure?.Close();
        require(await Until(() => !tab.IsBusy) && server.Nodes.ContainsKey("/data/demo/slow"), "A refused delete was made, or still counts as work.");
        server.Gate = null;
        // Files from the file manager of the system go onto the side of the host only.
        var dropped = await window.StorageProvider.TryGetFileFromPathAsync(Path.Combine(local, "安裝包.zip"));
        foreach (var (pane, counts) in new[] { (tab.Local, false), (tab.Remote, true) })
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile(dropped));
            pane.List.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, pane.List, default, KeyModifiers.None));
            if (counts) sure = await Comes<Ask>();
            else
            {
                // A transfer would be under way at once, and its question would come a little later.
                require(!tab.IsBusy, "A file dropped on the left side starts something.");
                await settle(300);
                sure = Dialog<Ask>();
            }
            require(sure is not null == counts, $"A file dropped on the {(counts ? "right" : "left")} side is taken wrongly.");
            sure?.Close();
            require(await Until(() => !tab.IsBusy), "The tab stays busy after a drop.");
        }

        // Dragging from one side to the other.
        var held = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        var let = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased);
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        Choose(tab.Local, "notes.txt", "安裝包.zip");
        var index = tab.Local.Items.ToList().FindIndex(e => e.Name == "安裝包.zip");
        var row = tab.Local.List.ContainerFromIndex(index)!.GetVisualDescendants().OfType<Grid>().First();
        var from = row.TranslatePoint(new Point(40, 10), window)!.Value;
        var to = tab.Remote.TranslatePoint(new Point(tab.Remote.Bounds.Width / 2, tab.Remote.Bounds.Height / 2), window)!.Value;
        row.RaiseEvent(new PointerPressedEventArgs(row, pointer, window, from, 0, held, KeyModifiers.None));
        row.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, row, pointer, window, to, 0, held, KeyModifiers.None));
        require(tab.Local.Chosen.Count == 2, "A drag loses the choice.");
        tab.Local.List.RaiseEvent(new PointerReleasedEventArgs(tab.Local.List, pointer, window, to, 0, let, KeyModifiers.None, MouseButton.Left));
        conflicts = await Comes<ConflictWindow>();
        require(conflicts is not null && Says(conflicts, "共 ") , "Dragging to the other side does not start a transfer.");
        conflicts?.Close();
        await Until(() => !tab.IsBusy);

        // Progress, one more that waits, and cancel.
        const string big = "backup-2026-11-完整資料庫匯出與設定檔.tar.gz";
        server.Slow = 25;
        Choose(tab.Remote, big);
        Click(tab.DownloadButton);
        require(await Until(() => tab.IsTransferring), "A download does not start.");
        require(await Until(() => tab.Panel.StartsWith("上一個傳輸：", StringComparison.Ordinal)), $"The line of the one before reads as if about this one: {tab.Panel}");
        Choose(tab.Remote, "run.sh");
        Click(tab.DownloadButton);
        await settle(3800);
        require(tab.Panel.Contains("MB", StringComparison.Ordinal) && tab.Panel.Contains("/秒", StringComparison.Ordinal) && tab.Panel.Contains("剩 ", StringComparison.Ordinal), $"The progress does not say how far, how fast and how long: {tab.Panel}");
        await Sizes("files-progress");
        Click(PanelButton("取消等待中的"));
        Click(PanelButton("取消"));
        require(await Until(() => !tab.IsBusy) && tab.Panel.Contains("已取消", StringComparison.Ordinal), $"Cancel does not end the transfer: {tab.Panel}");
        require(!tab.IsTransferring && !Directory.EnumerateFiles(local, "*.part").Any() && !File.Exists(Path.Combine(local, big)), "Something is left of a cancelled download.");

        // The connection is lost, and the transfer goes on after the next sign-in.
        server.Slow = 2;
        server.LoseAfter = Large / 2;
        Choose(tab.Remote, big);
        Click(tab.DownloadButton);
        require(await Until(() => tab.Panel.Contains("連線中斷，已傳 ", StringComparison.Ordinal), 20000) && tab.State == TabState.Ended && tab.IsBusy, $"A lost connection is not said: {tab.Panel}");
        require(!tab.IsTransferring && PanelButton("重新連線並繼續").IsEnabled && Directory.EnumerateFiles(local, "*.part").Count() == 1, "After a lost connection the unfinished file or the button is missing.");
        // A chosen row has one colour also with the keyboard on it, which is shown by an outline.
        Choose(tab.Local, "notes.txt");
        tab.Local.List.ScrollIntoView(tab.Local.List.SelectedIndex);
        ListBoxItem? ChosenRow() => tab.Local.List.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault(r => r.IsSelected);
        require(await Until(() => ChosenRow() is not null), "There is no selected row to check.");
        if (ChosenRow() is { } chosenRow)
        {
            chosenRow.Focus(NavigationMethod.Directional);
            await settle(200);
            var painted = chosenRow.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First().Background as Avalonia.Media.ISolidColorBrush;
            require(painted is not null && Look.Selected is Avalonia.Media.ISolidColorBrush expected && painted.Color == expected.Color, "A chosen row with the keyboard has another colour.");
        }
        await Sizes("files-lost");

        // Signed in anew as another: the unfinished file is not touched there, whatever stands at its path.
        {
            var first = new FilesTab(window, host);
            window.Add(first);
            window.Select(first);
            var own = Server();
            var target = Directory.CreateDirectory(Path.Combine(local, "報表")).FullName;
            first.Pretend(own, target);
            require(await Shows(first.Local, target) && await Shows(first.Remote, "/data/demo"), "The second file tab does not show its folders.");
            File.WriteAllBytes(Path.Combine(target, "upload.bin"), new byte[200_000]);
            await first.Local.Reload();
            // The connection goes while the content is sent, so the unfinished file stays on the server.
            own.LoseOnUpload = true;
            Choose(first.Local, "upload.bin");
            Click(first.UploadButton);
            var upload = await Comes<Ask>();
            if (upload is not null)
            {
                await settle(700);
                Press(upload, "開始上傳");
            }
            require(await Until(() => first.Panel.Contains("連線中斷，已傳 ", StringComparison.Ordinal)), $"The upload does not lose its connection: {first.Panel}");
            window.Close();
            var closing = await Comes<Ask>();
            require(closing is not null && Says(closing, "上傳的暫存檔可能留在主機上"), "Closing the app after an interrupted upload omits the cleanup warning.");
            if (closing is not null) Press(closing, "取消");
            require(first.IsBusy && window.IsVisible, "Cancelling the close discarded the interrupted upload.");
            var other = Server();
            foreach (var (path, node) in own.Nodes) other.Nodes[path] = node;
            var parts = other.Nodes.Keys.Count(path => path.EndsWith(".part", StringComparison.Ordinal));
            var had = other.Nodes.Count;
            first.Pretend(other, user: "another");
            require(parts == 1 && await Until(() => first.Panel.Contains("主機或帳號已經改變", StringComparison.Ordinal)), $"Another account is not noticed: {first.Panel}");
            Click(first.Content.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "放棄" && b.IsEffectivelyVisible));
            require(await Until(() => !first.IsBusy && first.Panel.Contains("可能留下未完成的暫存檔", StringComparison.Ordinal)) && other.Nodes.Count == had, $"Giving up removes something on another server: {first.Panel}");
            window.Close(first);
            File.Delete(Path.Combine(target, "upload.bin"));
            window.Select(tab);
        }
        var again = Server();
        tab.Pretend(again);
        require(await Until(() => !tab.IsBusy, 20000) && File.ReadAllBytes(Path.Combine(local, big)).AsSpan().SequenceEqual(again.Nodes["/data/demo/" + big].Data), $"The transfer does not go on by itself: {tab.Panel}");
        require(tab.State == TabState.Connected && await Shows(tab.Remote, "/data/demo") && await Until(() => tab.Local.Items.Any(e => e.Name == big)), "After going on the panes are not as they should be.");
        server = again;
        File.Delete(Path.Combine(local, big));

        // Delete, rename and new folder on the host. First a delete that fails as nothing expects.
        server.Breaks = true;
        Choose(tab.Remote, "run.sh");
        Key(tab.Remote.List, Avalonia.Input.Key.Delete);
        sure = await Comes<Ask>();
        if (sure is not null)
        {
            await settle(700);
            Press(sure, "刪除");
        }
        require(await Until(() => tab.Remote.Note.Contains("刪除沒有完成", StringComparison.Ordinal)), $"A delete that fails says nothing: {tab.Remote.Note}");
        server.Breaks = false;
        Choose(tab.Remote, "conf", "run.sh");
        Key(tab.Remote.List, Avalonia.Input.Key.Delete);
        sure = await Comes<Ask>();
        require(sure is not null && Says(sure, "1 個資料夾、2 個檔案") && Says(sure, "找不回來"), "Deleting does not ask with the number.");
        if (sure is not null)
        {
            await settle(700);
            save(sure, "files-delete");
            Press(sure, "刪除");
        }
        require(await Until(() => tab.Remote.Items.All(e => e.Name != "conf" && e.Name != "run.sh")) && !server.Nodes.ContainsKey("/data/demo/conf/nginx.conf"), "Delete did not delete.");
        Choose(tab.Remote, "notes.txt");
        Key(tab.Remote.List, Avalonia.Input.Key.F2);
        var naming = await Comes<NameWindow>();
        if (naming is not null)
        {
            var box = naming.GetVisualDescendants().OfType<TextBox>().First();
            require(box.SelectedText == "notes", "Renaming does not select the name without its ending.");
            require(Says(naming, "這是正式環境。"), "Renaming on a production host does not say where it is.");
            box.Text = "a/b";
            Press(naming, "確定");
            require(naming.IsVisible, "A name with a slash is taken.");
            box.Text = "筆記.txt";
            await settle(200);
            save(naming, "files-rename");
            Press(naming, "確定");
        }
        require(naming is not null && await Until(() => server.Nodes.ContainsKey("/data/demo/筆記.txt")), "F2 does not rename.");
        Key(tab.Remote.List, Avalonia.Input.Key.N, KeyModifiers.Control | KeyModifiers.Shift);
        naming = await Comes<NameWindow>();
        if (naming is not null)
        {
            require(Says(naming, "這是正式環境。"), "A new folder on a production host does not say where it is.");
            naming.GetVisualDescendants().OfType<TextBox>().First().Text = "logs";
            Press(naming, "確定");
        }
        require(naming is not null && await Until(() => tab.Remote.Note.Contains("已經有同名", StringComparison.Ordinal)), "A new folder over an old one is not refused.");
        Key(tab.Local.List, Avalonia.Input.Key.N, KeyModifiers.Control | KeyModifiers.Shift);
        naming = await Comes<NameWindow>();
        if (naming is not null)
        {
            require(!Says(naming, "這是正式環境。"), "A new folder on this computer is said to be in production.");
            naming.GetVisualDescendants().OfType<TextBox>().First().Text = "新資料夾";
            Press(naming, "確定");
        }
        require(naming is not null && await Until(() => Directory.Exists(Path.Combine(local, "新資料夾"))), "No new folder on this computer.");

        // Only on Windows is anything deleted here, and only into the recycle bin.
        if (OperatingSystem.IsWindows())
        {
            var doomed = Path.Combine(local, "to-the-bin.txt");
            File.WriteAllText(doomed, "made up");
            string[] gone = [doomed, Path.Combine(local, "設定")];
            var bin = Path.Combine(Path.GetPathRoot(doomed)!, "$Recycle.Bin", System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value);
            HashSet<string> Records() => Directory.Exists(bin) ? [.. Directory.EnumerateFiles(bin, "$I*")] : [];
            var earlier = Records();
            var report = await RecycleBin.Move(gone, window.TryGetPlatformHandle()?.Handle ?? 0, CancellationToken.None);
            require(report is { Files: 1, Folders: 1, Failed.Count: 0, Destroyed.Count: 0 } && !File.Exists(doomed), $"The recycle bin did not take them: {string.Join(' ', report.Failed.Select(f => f.Reason))}");
            var found = Emptied(gone, earlier);
            require(found == 2, $"{found} of 2 are in the recycle bin.");

            // What does not fit into the bin: Windows has to ask, or the sink has to stop it. Each in a program of its own,
            // because the settings of the bin can be kept by one that is running.
            if (!RecycleProbe.MayRun)
            {
                require(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true", "Recycle checks need a hosted runner.");
                Tell("recycle bin, too large or turned off: skipped, only on the build machine");
            }
            else
            {
                foreach (var (what, bytes, settings) in new (string, int, (string, int)[])[]
                {
                    ("a file of 8 MB and a bin of 1 MB", 8 << 20, [("MaxCapacity", 1), ("NukeOnDelete", 0)]),
                    ("a bin that is turned off", 100, [("NukeOnDelete", 1)]),
                })
                {
                    var file = Path.Combine(local, $"fastremote-probe-{bytes}.bin");
                    File.WriteAllBytes(file, new byte[bytes]);
                    var had = Records();
                    var (good, line) = await RecycleProbe.Run(file, settings);
                    Tell($"{(good ? "PASS" : "FAIL")} recycle bin, {what}: {line}");
                    // Should it have gone into the bin after all, only that record goes. Before the check, which may end the test.
                    Emptied([file], had);
                    File.Delete(file);
                    require(good, $"Recycle bin, {what}: {line}");
                }
            }

            // In the report, and at once on the output as well: a test that stops early writes a report without it.
            void Tell(string fact)
            {
                measured += "\n" + fact;
                using var output = new StreamWriter(Console.OpenStandardOutput());
                output.WriteLine(fact);
            }

            // Removes the records of these from the bin, and says how many there were.
            int Emptied(string[] paths, HashSet<string> had)
            {
                // Gone from the folder is not enough. A $I file of the bin names where its $R file came from; only ours are removed.
                var found = 0;
                foreach (var record in Records().Except(had))
                {
                    var bytes = File.ReadAllBytes(record);
                    if (bytes.Length < 28) continue;
                    var start = BitConverter.ToInt64(bytes, 0) == 2 ? 28 : 24;
                    var origin = System.Text.Encoding.Unicode.GetString(bytes, start, (bytes.Length - start) & ~1).Split('\0')[0];
                    if (!paths.Any(path => origin.EndsWith(Path.Combine("files-local", Path.GetFileName(path)), StringComparison.OrdinalIgnoreCase))) continue;
                    var kept = Path.Combine(bin, "$R" + Path.GetFileName(record)[2..]);
                    if (Directory.Exists(kept)) Directory.Delete(kept, true);
                    else if (File.Exists(kept)) File.Delete(kept);
                    else continue;
                    File.Delete(record);
                    found++;
                }
                return found;
            }
        }
        else require(tab.Menu(tab.Local).Items.OfType<MenuItem>().All(i => i.Header as string is { } header && !header.Contains("刪除", StringComparison.Ordinal)), "Deleting here is offered without a recycle bin.");

        // Closing asks while a transfer runs.
        server.Slow = 25;
        Choose(tab.Remote, big);
        Click(tab.DownloadButton);
        require(await Until(() => tab.IsTransferring), "The last download does not start.");
        window.Close(tab);
        sure = await Comes<Ask>();
        require(sure is not null && Says(sure, "傳輸或刪除還沒完成") && window.Tabs.Contains(tab), "A tab with a transfer closes without a question.");
        if (sure is not null)
        {
            require(Says(sure, "上傳的暫存檔可能留在主機上"), "Closing a file tab promises cleanup even after a disconnect.");
            await settle(300);
            save(sure, "files-close");
            Press(sure, "取消");
        }
        await settle(200);
        require(window.Tabs.Contains(tab) && tab.IsTransferring, "A refused close stops the transfer.");
        window.Close(tab);
        sure = await Comes<Ask>();
        if (sure is not null)
        {
            await settle(700);
            Press(sure, "停止並關閉");
        }
        require(await Until(() => !window.Tabs.Contains(tab)) && await Until(() => !Directory.EnumerateFiles(local, "*.part").Any()), "Closing leaves the tab or the unfinished file.");
        require(window.Tabs.Contains(terminal) && terminal.State == TabState.Connected, "Closing the file tab touches the terminal.");

        (window.Width, window.Height) = size;
        window.Select(terminal);
        window.Book.Change(_ => before);
        return measured;
    }
}
