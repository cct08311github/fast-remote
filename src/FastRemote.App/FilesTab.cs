using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FastRemote.Core;
using FastRemote.Ssh;

namespace FastRemote.App;

/// <summary>
/// The files of this computer and of one host side by side. It signs in by itself, with the same questions as any tab. Names
/// and paths are only in memory, and no file is ever opened or run.
/// </summary>
internal sealed class FilesTab : SshSignInTab<SftpFiles>
{
    private const int MostQueued = 100;
    private const string PlacesIcon = "M6,8 L10,12.5 L14,8";

    /// <summary>One open connection.</summary>
    // A later visit to the same server is a new session, even when the test server is reused.
    private sealed class Link(IRemoteFiles files, IDisposable? owner)
    {
        public IRemoteFiles Files { get; } = files;
        public IDisposable? Owner { get; } = owner;
    }

    /// <summary>A transfer that the person asked for, with the server that it was asked of.</summary>
    private sealed record Job(Direction Direction, IReadOnlyList<RemoteItem> Items, IReadOnlyList<string> Paths, string Target, SshDestination Destination);

    private sealed class Active(Job job)
    {
        public Job Job => job;
        public CancellationTokenSource Stop { get; } = new();
        public TransferPlan? Plan;
        public Transfer? Transfer;
        /// <summary>Only a yes to a question that actually named production counts for this job.</summary>
        public bool ConfirmedProduction;
        /// <summary>The connection was lost. It goes on after the next sign-in.</summary>
        public bool IsPaused;
    }

    private readonly FilePane _local, _remote;
    private readonly Grid _panes;
    private readonly DockPanel _screen;
    private readonly Button _upload, _download;
    private readonly TextBlock _uploadCount = Look.Text("", size: 11), _downloadCount = Look.Text("", size: 11);

    private readonly Border _panel = new() { Background = Look.Panel, BorderBrush = Look.Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(12, 7), IsVisible = false };
    private readonly DockPanel _resultRow = new() { IsVisible = false }, _statusRow = new() { IsVisible = false };
    private readonly TextBlock _result = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _numbers = Look.Text("", Look.Quiet, 12), _waiting = Look.Text("", Look.Quiet, 12);
    private readonly ProgressBar _bar = new() { Height = 6, MinHeight = 6, MinWidth = 0, Maximum = 100, Foreground = Look.Focus, Background = Look.Frame };
    private readonly Button _details, _cancel, _resume, _giveUp, _reconnect, _clear;
    private readonly DockPanel _waitingRow;
    private IReadOnlyList<string> _detailLines = [];
    // The result line, and what it is called while something newer is under way.
    private string _resultLine = "", _resultWas = "";

    private readonly DispatcherTimer _timer;
    private readonly System.Diagnostics.Stopwatch _clock = new();
    private TransferPace _pace = new();

    private readonly Queue<Job> _queue = new();
    // A job that lost the connection before anything was made is planned again, ahead of the others.
    private Job? _again;
    private Active? _active;
    private Task? _running, _finishing;
    private readonly CancellationTokenSource _closing = new();
    private CancellationTokenSource? _work;
    // The work is all on this computer, and goes on without the connection.
    private bool _worksHere, _workLostConnection;
    // What is using the connection besides a transfer: a delete, and the removal of unfinished files.
    private Task _deleting = Task.CompletedTask, _tidying = Task.CompletedTask;
    private Link? _link;
    private SshDestination? _shownFor;
    private string _home = "/";
    private bool _isPumping, _isClosed, _localShown;
    private int _asking;
    private FilePane _last;
    private (FilePane From, Point At, IReadOnlyList<FileEntry> Items, FileEntry[] Was)? _press;
    private bool _dragging;

    public FilesTab(MainWindow window, Host host, string? typed = null) : base(window, host)
    {
        Typed = typed;
        var places = Look.IconButton(PlacesIcon, "常用位置", () => { });
        places.Click += (_, _) => ShowPlaces(places);
        _local = new FilePane("這台電腦", places)
        {
            Read = (folder, stop) => Task.FromResult(FileList.ReadLocal(folder, stop)),
            Above = folder => Directory.GetParent(folder)?.FullName,
        };
        _local.Resolve = typedPath => FileList.LocalTyped(typedPath, _local.Folder ?? UserFolder, UserFolder);
        _remote = new FilePane(host.Name)
        {
            Read = async (folder, stop) => _link is { } link ? FileList.From(await link.Files.List(folder, stop).ConfigureAwait(false)) : throw new RemoteFault(RemoteProblem.Lost, "The connection has ended."),
            Above = folder => folder == "/" ? null : RemotePath.Parent(folder),
        };
        _remote.Resolve = typedPath => FileList.RemoteTyped(typedPath, _remote.Folder ?? _home, _home);
        _last = _local;

        _upload = Between("上傳 →", _uploadCount, () => Request(Direction.Upload, _local.Chosen));
        _download = Between("← 下載", _downloadCount, () => Request(Direction.Download, _remote.Chosen));
        var between = Look.Column(10, _upload, _download);
        (between.VerticalAlignment, between.HorizontalAlignment) = (VerticalAlignment.Center, HorizontalAlignment.Center);
        Grid.SetColumn(between, 1);
        Grid.SetColumn(_remote, 2);
        _panes = new Grid { ColumnDefinitions = new ColumnDefinitions("*,72,*"), Margin = new Thickness(6), Children = { _local, between, _remote } };

        _details = Small("詳細", () => Watch(ShowDetails(), "無法顯示詳細結果"));
        var dismiss = Look.IconButton(Look.CloseIcon, "收起結果", () => { _resultRow.IsVisible = false; ShowPanel(); });
        dismiss.Height = 24;
        var right = Look.Row(6, _details, dismiss);
        DockPanel.SetDock(right, Dock.Right);
        _resultRow.Children.Add(right);
        _resultRow.Children.Add(_result);

        _cancel = Small("取消", Cancel);
        _resume = Small("重新連線並繼續", Connect, "primary");
        _giveUp = Small("放棄", () => Watch(GiveUp(), "放棄傳輸沒有完成"));
        _reconnect = Small("重新連線", Connect, "primary");
        var actions = Look.Row(6, _cancel, _resume, _reconnect, _giveUp);
        DockPanel.SetDock(actions, Dock.Right);
        actions.Margin = new Thickness(8, 0, 0, 0);
        _statusRow.Children.Add(actions);
        _statusRow.Children.Add(_status);
        _clear = Small("取消等待中的", () => { _queue.Clear(); _again = null; ShowPanel(); });
        DockPanel.SetDock(_clear, Dock.Right);
        _waitingRow = new DockPanel { Children = { _clear, _waiting } };
        _panel.Child = Look.Column(6, _resultRow, _statusRow, _bar, _numbers, _waitingRow);
        DockPanel.SetDock(_panel, Dock.Bottom);
        _screen = new DockPanel { Background = Look.Panel, IsVisible = false, Children = { _panel, _panes } };
        Content.Children.Insert(0, _screen);

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Normal, (_, _) => Tick());
        _timer.Stop();
        Wire(_local);
        Wire(_remote);
        WireDrag();
        ShowPanel();
        ShowChoices();
    }

    private static string UserFolder => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } folder ? folder : Path.GetPathRoot(Environment.CurrentDirectory)!;

    public override bool IsFiles => true;
    public override bool IsWaitingForAnswer => base.IsWaitingForAnswer || _asking > 0;
    public override bool IsBusy => _active is not null || _again is not null || _queue.Count > 0 || _work is not null || !_tidying.IsCompleted;
    protected override Control Screen => _screen;

#if FASTREMOTE_CHECKS
    // For the self-test.
    public FilePane Local => _local;
    public FilePane Remote => _remote;
    public string Panel => !_panel.IsVisible ? "" : string.Join('\n', new[] { _resultRow.IsVisible ? _result.Text : null, _statusRow.IsVisible ? _status.Text : null, _numbers.IsVisible ? _numbers.Text : null }.OfType<string>());
    public bool IsTransferring => _timer.IsEnabled;
    public Button UploadButton => _upload;
    public Button DownloadButton => _download;
#endif

    protected override void AfterListChanged() => _remote.Title.Text = Listed.Name;

    private static Button Small(string text, Action click, string kind = "quiet")
    {
        var button = Look.Button(text, click, kind);
        (button.Height, button.MinWidth, button.Padding) = (26, 0, new Thickness(10, 0));
        return button;
    }

    private static Button Between(string text, TextBlock count, Action click)
    {
        var button = Look.Button(text, click, "primary");
        count.HorizontalAlignment = HorizontalAlignment.Center;
        count.ClearValue(TextBlock.ForegroundProperty);
        var label = Look.Text(text);
        label.ClearValue(TextBlock.ForegroundProperty);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        button.Content = Look.Column(1, label, count);
        Avalonia.Automation.AutomationProperties.SetName(button, text);
        (button.Width, button.MinWidth, button.Height, button.Padding) = (64, 0, 44, new Thickness(2));
        return button;
    }

    private void ShowChoices()
    {
        var (up, down) = (_local.Chosen.Count, _remote.Chosen.Count);
        var connected = _link is not null;
        _uploadCount.Text = up > 0 ? $"{up:N0} 個" : "";
        _downloadCount.Text = down > 0 ? $"{down:N0} 個" : "";
        _uploadCount.IsVisible = up > 0;
        _downloadCount.IsVisible = down > 0;
        _upload.IsEnabled = connected && up > 0 && _remote.Folder is not null;
        _download.IsEnabled = connected && down > 0 && _local.Folder is not null;
    }

    // Keyboard, menus and drag

    private void Wire(FilePane pane)
    {
        pane.ChoiceChanged += ShowChoices;
        pane.GotFocus += (_, _) => _last = pane;
        pane.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.F5 || e.KeyModifiers != KeyModifiers.None) return;
            e.Handled = true;
            _ = pane.Reload();
        }, RoutingStrategies.Tunnel);
        // On the list only: in the path box Backspace and Delete edit the text.
        pane.List.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            var plain = e.KeyModifiers == KeyModifiers.None;
            if (e.Key == Key.Enter && plain && pane.List.Selection.Count == 1 && pane.List.SelectedItem is FileEntry entry) pane.Open(entry);
            else if (e.Key == Key.Back && plain) pane.Up();
            else if (e.Key == Key.F2 && plain) Watch(Rename(pane), "沒有改名", pane);
            else if (e.Key == Key.Delete && plain) Watch(Delete(pane), "刪除沒有完成", pane);
            else if (e.Key == Key.N && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)) Watch(NewFolder(pane), "沒有新增資料夾", pane);
            else return;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        pane.List.AddHandler(Control.ContextRequestedEvent, (_, e) =>
        {
            // The press of the other button does not choose by itself.
            if (FilePane.EntryOf(e.Source) is { } entry && !pane.List.Selection.SelectedItems.Contains(entry)) pane.List.SelectedItem = entry;
            Menu(pane).ShowAt(pane.List, showAtPointer: true);
            e.Handled = true;
        });
    }

    internal MenuFlyout Menu(FilePane pane)
    {
        var (isLocal, chosen, menu) = (pane == _local, pane.Chosen, new MenuFlyout());
        void Item(string header, bool may, Action act)
        {
            var item = new MenuItem { Header = header, IsEnabled = may };
            // After the menu has gone, which gives the keyboard back to where it was.
            item.Click += (_, _) => Dispatcher.UIThread.Post(act, DispatcherPriority.Background);
            menu.Items.Add(item);
        }
        var may = pane.Folder is not null && (isLocal || _link is not null);
        var one = chosen.Count == 1;
        if (isLocal) Item(chosen.Count > 1 ? $"上傳 {chosen.Count:N0} 個 →" : "上傳 →", _upload.IsEnabled, () => Request(Direction.Upload, pane.Chosen));
        else Item(chosen.Count > 1 ? $"← 下載 {chosen.Count:N0} 個" : "← 下載", _download.IsEnabled, () => Request(Direction.Download, pane.Chosen));
        Item("開啟資料夾", may && one && chosen[0].Kind is EntryKind.Folder or EntryKind.Link, () => pane.Open(chosen[0]));
        Item("重新命名…（F2）", may && one, () => Watch(Rename(pane), "沒有改名", pane));
        if (!isLocal) Item("刪除…（Delete）", may && chosen.Count > 0, () => Watch(Delete(pane), "刪除沒有完成", pane));
        else if (OperatingSystem.IsWindows()) Item("移到資源回收筒…（Delete）", may && chosen.Count > 0, () => Watch(Delete(pane), "刪除沒有完成", pane));
        Item("新增資料夾…（Ctrl+Shift+N）", may, () => Watch(NewFolder(pane), "沒有新增資料夾", pane));
        Item("重新整理（F5）", may, () => _ = pane.Reload());
        return menu;
    }

    private void ShowPlaces(Control at)
    {
        var menu = new MenuFlyout();
        void Place(string name, string folder)
        {
            if (folder.Length == 0) return;
            var item = new MenuItem { Header = name };
            item.Click += (_, _) => _ = _local.Go(folder);
            menu.Items.Add(item);
        }
        Place("桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Place("文件", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Place("下載", Path.Combine(UserFolder, "Downloads"));
        // Only their names: asking a drive about itself can take long when it is on a network.
        try
        {
            foreach (var drive in DriveInfo.GetDrives()) Place(drive.Name, drive.Name);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
        menu.ShowAt(at);
    }

    private void WireDrag()
    {
        foreach (var pane in (FilePane[])[_local, _remote])
        {
            pane.List.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
            {
                _press = null;
                if (!e.GetCurrentPoint(pane.List).Properties.IsLeftButtonPressed || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Meta)) != 0) return;
                if (FilePane.EntryOf(e.Source) is not { IsUsable: true } entry) return;
                // Said now: the press on one of several chosen rows chooses that one alone.
                var chosen = pane.Chosen;
                FileEntry[] was = [.. pane.List.Selection.SelectedItems.OfType<FileEntry>()];
                _press = (pane, e.GetPosition(this.Screen), chosen.Contains(entry) ? chosen : [entry], was.Contains(entry) ? was : [entry]);
            }, RoutingStrategies.Tunnel);
            pane.List.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
            {
                if (_press is not { } press) return;
                if (!e.GetCurrentPoint(pane.List).Properties.IsLeftButtonPressed) { EndDrag(); return; }
                var at = e.GetPosition(Screen);
                if (!_dragging)
                {
                    if (Math.Abs(at.X - press.At.X) + Math.Abs(at.Y - press.At.Y) < 8) return;
                    _dragging = true;
                    e.Pointer.Capture(press.From.List);
                    ChooseAgain(press.From, press.Was);
                    press.From.List.Cursor = new Cursor(StandardCursorType.DragCopy);
                }
                var to = Other(press.From);
                to.BorderBrush = IsOver(to, e) ? Look.Focus : Look.Line;
            }, handledEventsToo: true);
            pane.List.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
            {
                // Only in the tab in front: the keys can have gone to another place while the button was held.
                if (_dragging && Window.Current == this && _press is { } press && IsOver(Other(press.From), e))
                    Request(press.From == _local ? Direction.Upload : Direction.Download, press.Items);
                EndDrag();
            }, handledEventsToo: true);
            pane.List.PointerCaptureLost += (_, _) => EndDrag();
        }
        // From the file manager of the system, onto the side of the host only.
        DragDrop.SetAllowDrop(_screen, true);
        _screen.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = Window.Current == this && IsOnRemote(e.Source) && _link is not null && _remote.Folder is not null && e.DataTransfer.Formats.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        _screen.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            e.Handled = true;
            if (Window.Current == this && IsOnRemote(e.Source) && e.DataTransfer.TryGetFiles() is { } files) Upload([.. files.Select(file => file.TryGetLocalPath()).OfType<string>()]);
        });

        bool IsOnRemote(object? source) => source is Visual visual && (visual == _remote || visual.GetVisualAncestors().Contains(_remote));
        FilePane Other(FilePane pane) => pane == _local ? _remote : _local;
        static bool IsOver(Control control, PointerEventArgs e) => new Rect(control.Bounds.Size).Contains(e.GetPosition(control));
    }

    /// <summary>One pass over the list, however many there are: a look through the chosen ones for each would take minutes.</summary>
    private static void ChooseAgain(FilePane pane, IReadOnlyList<FileEntry> entries)
    {
        var wanted = entries.ToHashSet();
        var selection = pane.List.Selection;
        selection.BeginBatchUpdate();
        for (var i = 0; i < pane.Items.Count; i++)
            if (wanted.Contains(pane.Items[i])) selection.Select(i);
        selection.EndBatchUpdate();
    }

    private void EndDrag()
    {
        if (_press is { } press) press.From.List.Cursor = Cursor.Default;
        (_press, _dragging) = (null, false);
        _local.BorderBrush = _remote.BorderBrush = Look.Line;
    }

    // The connection

    protected override Task<SftpFiles> Open(SshSettings settings, HostKeys keys, Func<HostKey, bool> accept, CancellationToken stop) =>
        Task.Run(() => SftpFiles.Open(settings, keys, accept, stop), CancellationToken.None);

    protected override void Begin(SftpFiles files)
    {
        var link = Attach(files, files);
        files.Lost += () => Dispatcher.UIThread.Post(() => LostConnection(link));
        if (files.IsLost) LostConnection(link);
    }

#if FASTREMOTE_CHECKS
    /// <summary>For the self-test: a server in memory, and a made-up folder of this computer.</summary>
    public void Pretend(IRemoteFiles files, string? localFolder = null, string user = "demo")
    {
        Destination = new(Listed.Address, Listed.RealPort, user, "", Another ? null : Book.Now.AccountOf(Listed)?.Id);
        if (localFolder is not null)
        {
            _localShown = true;
            _ = _local.Go(localFolder);
        }
        Attach(files, files as IDisposable);
    }

    /// <summary>For the self-test: the connection ends by itself.</summary>
    public void PretendLost()
    {
        if (_link is { } link) LostConnection(link);
    }
#endif

    private Link Attach(IRemoteFiles files, IDisposable? owner)
    {
        var link = _link = new Link(files, owner);
        var same = _shownFor == Destination;
        var folder = same ? _remote.Folder : null;
        _shownFor = Destination;
        _remote.Forget();
        _remote.Title.Text = Listed.Name;
        ShowScreen();
        Set(TabState.Connected, "已連線");
        if (!_localShown)
        {
            _localShown = true;
            _ = _local.Go(UserFolder);
        }
        Watch(ReadHome(link, folder), "無法顯示主機上的資料夾", _remote);
        ShowChoices();
        // Not while a search or a question is in front. The main window gives the keyboard on when it comes back.
        if (Window.Current == this && Window.FrontIsActive) TakeKeyboard();
        if (_active is { IsPaused: true } paused && paused.Job.Destination == Destination) Watch(Resume(paused), "傳輸沒有繼續");
        else Kick();
        ShowPanel();
        return link;
    }

    private async Task ReadHome(Link link, string? folder)
    {
        string home;
        try { home = await Task.Run(() => link.Files.Home(_closing.Token)); }
        catch (Exception problem) when (problem is RemoteFault or OperationCanceledException) { home = "/"; }
        // Too late for this one: the folder of another connection is not to be replaced.
        if (_link != link) return;
        _home = home;
        await _remote.Go(folder ?? _home);
        ShowChoices();
    }

    private void LostConnection(Link link)
    {
        if (_link != link) return;
        Drop();
        Set(TabState.Ended, "連線已結束");
        ShowChoices();
        ShowPanel();
    }

    private void Drop()
    {
        if (_link is not { } link) return;
        _link = null;
        if (!_worksHere && _work is { IsCancellationRequested: false } work)
        {
            _workLostConnection = true;
            work.Cancel();
        }
        // Saying goodbye can take a while when the server is gone.
        if (link.Owner is { } owner) Task.Run(owner.Dispose);
    }

    protected override void End()
    {
        base.End();
        Drop();
    }

    public override void TakeKeyboard()
    {
        Window.TakeKeyboardBack();
        var list = _last.List;
        if (list.SelectedIndex >= 0 && list.ContainerFromIndex(list.SelectedIndex) is { } row) row.Focus();
        else list.Focus();
    }

    public override void Close() => _ = Finish();

    public override Task Finish() => _finishing ??= Wind();

    /// <summary>Stops everything, removes the unfinished files while the connection is still there, and ends it.</summary>
    private async Task Wind()
    {
        _isClosed = true;
        _queue.Clear();
        _again = null;
        _timer.Stop();
        base.End();
        _closing.Cancel();
        _work?.Cancel();
        _active?.Stop.Cancel();
        var link = _link;
        _link = null;
        // All of them were told to stop, and until they have they use the connection.
        await Over(_running);
        await Over(_deleting);
        await Over(_tidying);
        if (_active is { Transfer: not null } active) await Clean(active, link);
        _active = null;
        if (link?.Owner is { } owner) await Task.Run(owner.Dispose);
    }

    private static async Task Over(Task? work)
    {
        if (work is null) return;
        try { await work; }
        catch (Exception problem) when (problem is not OutOfMemoryException) { /* It is over in any case, and who started it says how. */ }
    }

    // Transfers

    private void Request(Direction direction, IReadOnlyList<FileEntry> entries)
    {
        if (direction == Direction.Upload) Upload([.. entries.Select(e => e.Path)]);
        else if (_link is not null && _local.Folder is { } target && Destination is { } to)
            Add(new(direction, [.. entries.Select(e => e.Remote).OfType<RemoteItem>()], [], target, to));
    }

    private void Upload(IReadOnlyList<string> paths)
    {
        if (_link is not null && _remote.Folder is { } target && Destination is { } to) Add(new(Direction.Upload, [], paths, target, to));
    }

    private void Add(Job job)
    {
        if (job.Items.Count + job.Paths.Count == 0 || _isClosed) return;
        if (_queue.Count >= MostQueued) { Say(new($"等待中的傳輸已經有 {MostQueued} 個，這次沒有加入。", []), ""); return; }
        _queue.Enqueue(job);
        Kick();
        ShowPanel();
    }

    private async void Kick()
    {
        if (_isPumping) return;
        _isPumping = true;
        try
        {
            while (!_isClosed && _link is not null && _active is null)
            {
                if (_again is { } first) _again = null;
                else if (!_queue.TryDequeue(out first)) break;
                var active = _active = new(first);
                try { await Start(active); }
                catch (Exception problem) when (problem is not OutOfMemoryException) { await Broke(active, problem); }
            }
        }
        finally
        {
            _isPumping = false;
            if (!_isClosed) ShowPanel();
        }
    }

    /// <summary>Whether what a question was about is still so: this tab, this connection and this host.</summary>
    private bool IsStillThere(Link link) =>
        !_isClosed && ReferenceEquals(_link, link) && Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) is { Protocol: Protocol.Ssh } now
        && Destination is { } at && now.Address == at.Address && now.RealPort == at.Port;

    /// <summary>Waits until this tab may ask, as the sign-in does. False when the question is not wanted any more.</summary>
    private async Task<bool> WaitForTurn(Func<bool> isWanted)
    {
        if (!Window.MayAsk(this))
        {
            _asking++;
            ShowPanel();
            RaiseChanged();
            try
            {
                while (isWanted() && !Window.MayAsk(this)) await Task.Delay(100);
            }
            finally
            {
                _asking--;
                if (!_isClosed)
                {
                    ShowPanel();
                    RaiseChanged();
                }
            }
        }
        return isWanted() && Window.MayAsk(this);
    }

    private string ProductionWarning(TransferPlan plan)
    {
        var what = plan.Files.Count > 0 ? $"{plan.Files.Count:N0} 個檔案，共 {FileList.Size(plan.TotalBytes)}" : $"{plan.Folders.Count:N0} 個資料夾";
        return $"這是正式環境。要上傳到「{Listed.Name}」：{what}。\n目的地：{FileNames.Shown(plan.Root)}";
    }

    /// <summary>Plans, asks what has to be asked, and runs.</summary>
    private async Task Start(Active active)
    {
        var (job, stop) = (active.Job, active.Stop.Token);
        if (_link is not { } link) return;
        void Over(string? why, IReadOnlyList<string>? lines = null)
        {
            if (_active == active) _active = null;
            if (why is not null) Say(new(why, lines ?? []));
        }
        if (job.Destination != Destination) { Over("沒有開始傳輸：主機或帳號已經改變。"); return; }
        ShowPanel();
        TransferPlan plan;
        try
        {
            // Planning reads the disk while it runs.
            var planning = Task.Run(() => job.Direction == Direction.Download
                ? TransferPlan.Download(link.Files, job.Items, job.Target, stop) : TransferPlan.Upload(link.Files, job.Paths, job.Target, stop), stop);
            _running = planning;
            plan = await planning;
        }
        catch (PlanRefused refused) { Over(refused.Message); return; }
        catch (Exception problem) when (problem is OperationCanceledException && stop.IsCancellationRequested) { Over("已取消，沒有傳輸任何東西。"); return; }
        catch (Exception problem) when (problem is OperationCanceledException or RemoteFault { Problem: RemoteProblem.Lost })
        {
            if (_isClosed) return;
            // Nothing has been made yet. Unless the person had given it up, it is planned again after the next sign-in.
            if (stop.IsCancellationRequested) Over("已取消，沒有傳輸任何東西。");
            else
            {
                Over(null);
                _again = job;
            }
            LostConnection(link);
            return;
        }
        catch (RemoteFault fault) { Over(fault.Problem == RemoteProblem.Denied ? "沒有開始傳輸：主機上沒有權限。" : $"沒有開始傳輸：{fault.ForPerson()}。"); return; }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { Over("沒有開始傳輸：無法讀取本機的檔案或資料夾。"); return; }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Over($"沒有開始傳輸：發生未預期的錯誤（{problem.GetType().Name}）。"); return; }
        if (_isClosed) return;
        if (stop.IsCancellationRequested) { Over("已取消，沒有傳輸任何東西。"); return; }

        if (plan.Files.Count == 0 && plan.Folders.Count == 0)
        {
            var lines = WorkResult.NotTaken(plan);
            Over("沒有可以傳輸的項目。", lines);
            if (lines.Count > 0 && Window.MayAsk(this)) await new ListWindow("沒有可以傳輸的項目", lines).ShowDialog(Window.Front);
            return;
        }

        active.Plan = plan;
        var conflicts = new Conflicts(plan);
        var isProduction = job.Direction == Direction.Upload && IsProduction;
        if (conflicts.Items.Count > 0 || isProduction)
        {
            ShowPanel();
            if (!await WaitForTurn(() => !stop.IsCancellationRequested && IsStillThere(link)))
            {
                if (!_isClosed) Over(stop.IsCancellationRequested ? "已取消，沒有傳輸任何東西。" : "沒有開始傳輸：連線或主機在回答前改變了。");
                return;
            }
            isProduction |= job.Direction == Direction.Upload && IsProduction;
            var warning = isProduction ? ProductionWarning(plan) : null;
            var yes = conflicts.Items.Count > 0 ? await ConflictWindow.Ask(Window.Front, conflicts, warning, isUpload: job.Direction == Direction.Upload)
                : await Ask.Show(Window.Front, "上傳到正式環境？", warning!, "開始上傳", careful: true);
            if (_isClosed) return;
            if (!yes || stop.IsCancellationRequested) { Over("已取消，沒有傳輸任何東西。"); return; }
            if (!IsStillThere(link)) { Over("沒有開始傳輸：連線或主機在回答前改變了。"); return; }
            active.ConfirmedProduction = isProduction;
            conflicts.Apply();
        }
        try { plan.RequireRoom(); }
        catch (PlanRefused refused) { Over(refused.Message); return; }
        active.Transfer = new Transfer(plan);
        await Drive(active, link);
    }

    private async Task Resume(Active active)
    {
        if (_link is not { } link) return;
        active.IsPaused = false;
        try { await Drive(active, link); }
        catch (Exception problem) when (problem is not OutOfMemoryException) { await Broke(active, problem); }
        Kick();
    }

    /// <summary>A transfer that something unexpected ended is not left as the one under way, which would hold up the rest.</summary>
    private async Task Broke(Active active, Exception problem)
    {
        _timer.Stop();
        if (_isClosed || _active != active) return;
        if (active.Transfer is not null) await Clean(active, _link);
        if (_isClosed) return;
        var left = active.Transfer is { HasUnfinished: true } ? FileList.LeftUnfinished(active.Job.Direction) : "。";
        _active = null;
        Say(new($"傳輸因為未預期的錯誤停止（{problem.GetType().Name}）{left}", []), "");
    }

    private async Task Drive(Active active, Link link)
    {
        var (transfer, stop) = (active.Transfer!, active.Stop.Token);
        // The list can change while the conflict dialog is open or while a transfer is interrupted.
        // Both ways of resuming come through this point, before any more data is sent.
        if (active.Job.Direction == Direction.Upload && !active.ConfirmedProduction && IsProduction)
        {
            bool Wanted() => _active == active && !stop.IsCancellationRequested && IsStillThere(link) && active.Job.Destination == Destination;
            bool? answer = null;
            if (await WaitForTurn(Wanted))
                answer = await Ask.Show(Window.Front, "上傳到正式環境？", ProductionWarning(active.Plan!), "確認上傳", careful: true);
            if (_isClosed || _active != active) return;
            if (answer != true || !Wanted())
            {
                // Losing the connection is not a refusal. A later session needs its own confirmation.
                if (answer != false && !stop.IsCancellationRequested && _link != link) await Pause(active, link);
                else await Abandon(active, transfer, active.Plan!);
                return;
            }
            active.ConfirmedProduction = true;
        }
        _pace = new();
        _clock.Restart();
        _timer.Start();
        ShowPanel();
        Tick();
        string? broken = null;
        var run = Task.Run(() => transfer.Run(link.Files, stop), CancellationToken.None);
        _running = run;
        try { await run; }
        catch (Exception problem) when (problem is not OutOfMemoryException) { broken = $"傳輸因為未預期的錯誤停止（{problem.GetType().Name}）。"; }
        _timer.Stop();
        // Closing tidies up by itself, with the connection that was there.
        if (_isClosed) return;
        var cancelled = stop.IsCancellationRequested;
        if (!cancelled && broken is null && (transfer.IsInterrupted || link.Files is SftpFiles { IsLost: true } && transfer.Files.Any(f => f.Status.State is FileState.Waiting or FileState.Interrupted)))
        {
            await Pause(active, link);
            return;
        }
        if (cancelled || broken is not null) await Clean(active, _link);
        if (_isClosed) return;
        var result = WorkResult.Of(active.Plan!, transfer, cancelled);
        if (broken is not null) result = result with { Line = broken + result.Line };
        if (transfer.HasUnfinished) result = result with { Line = result.Line + FileList.LeftUnfinished(active.Job.Direction) };
        _active = null;
        Say(result);
        await (active.Job.Direction == Direction.Download ? _local : _remote).Reload();
        ShowChoices();
    }

    private async Task Pause(Active active, Link link)
    {
        active.IsPaused = true;
        // A time limit can end a run while the connection still counts as open.
        LostConnection(link);
        // If a new session arrived before the old one finished, Attach could not resume it yet.
        if (_link is { } next && next != link && active.Job.Destination == Destination && IsStillThere(next))
        {
            active.IsPaused = false;
            await Drive(active, next);
        }
        if (!_isClosed) ShowPanel();
    }

    /// <summary>
    /// Removes the unfinished files. Those of a server only on the server, account and key that the transfer was for: a path
    /// means another file elsewhere. Without it those stay, and the result says so.
    /// </summary>
    private async Task Clean(Active active, Link? link)
    {
        var files = Destination == active.Job.Destination ? link?.Files : null;
        using var enough = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var removing = Task.Run(() => active.Transfer!.Clean(files, enough.Token));
        _tidying = Task.WhenAll(_tidying, removing);
        // What is left is said by HasUnfinished.
        await Over(removing);
    }

    private void Cancel()
    {
        if (_active is not { } active) return;
        active.Stop.Cancel();
        ShowPanel();
    }

    private Task GiveUp() => _active is { IsPaused: true, Transfer: { } transfer, Plan: { } plan } active
        ? Abandon(active, transfer, plan) : Task.CompletedTask;

    private async Task Abandon(Active active, Transfer transfer, TransferPlan plan)
    {
        _active = null;
        await Clean(active, _link);
        if (_isClosed) return;
        var result = WorkResult.Of(plan, transfer, cancelled: true);
        if (transfer.HasUnfinished) result = result with { Line = result.Line + FileList.LeftUnfinished(active.Job.Direction) };
        Say(result);
        Kick();
    }

    /// <param name="result">What has happened.</param>
    /// <param name="was">Put before it while a transfer is under way, so that it is not read as being about that one.</param>
    private void Say(WorkResult result, string was = "上一個傳輸：")
    {
        (_resultLine, _resultWas) = (result.Line, was);
        _detailLines = result.Details;
        _details.IsVisible = result.Details.Count > 0;
        _resultRow.IsVisible = true;
        ShowPanel();
    }

    private async Task ShowDetails()
    {
        if (_detailLines.Count > 0 && Window.MayAsk(this)) await new ListWindow("詳細結果", _detailLines).ShowDialog(Window.Front);
    }

    private void Tick()
    {
        if (_active?.Transfer is not { } transfer) return;
        var (done, total, now) = (transfer.DoneBytes, transfer.TotalBytes, _clock.ElapsedMilliseconds);
        _pace.Add(now, done);
        var current = transfer.Current;
        if (current is not null && !_active.Stop.IsCancellationRequested && _asking == 0)
            _status.Text = $"{(_active.Job.Direction == Direction.Upload ? "上傳" : "下載")}：{FileNames.Shown(_active.Job.Direction == Direction.Upload ? Path.GetFileName(current.Plan.From) : RemotePath.Name(current.Plan.From))}";
        _bar.Value = TransferPace.Percent(done, total);
        var finished = transfer.Files.Count(f => f.Status.State is FileState.Done or FileState.Failed or FileState.Skipped);
        var parts = new List<string> { TransferPace.Amount(done, total) };
        if (_pace.BytesPerSecond is { } speed) parts.Add(TransferPace.Speed(speed));
        if (_pace.Left(total) is { } left) parts.Add(TransferPace.Remaining(left));
        parts.Add($"{finished:N0}/{transfer.Files.Count:N0} 個");
        _numbers.Text = string.Join("　", parts);
    }

    /// <summary>The line about what is under way. The buttons are made once, so that a click on one can be under way.</summary>
    private void ShowPanel()
    {
        var active = _active;
        var paused = active is { IsPaused: true };
        var lost = _link is null && State == TabState.Ended;
        var running = active is not null && !paused;
        string? status = null;
        if (_asking > 0) status = "需要您回答：回到這個分頁，並關閉搜尋和其他視窗後，就會出現問題。";
        else if (paused && active!.Transfer is { } transfer)
        {
            var sent = transfer.TotalBytes > 0 ? TransferPace.Percent(transfer.DoneBytes, transfer.TotalBytes) : TransferPace.Percent(transfer.Files.Count(f => f.Status.State == FileState.Done), transfer.Files.Count);
            status = _link is null ? $"連線中斷，已傳 {sent}%" : "主機或帳號已經改變，這次傳輸不會繼續。";
        }
        else if (running) status = active!.Stop.IsCancellationRequested ? "正在取消…" : active.Transfer is null ? "正在計算…" : _status.Text;
        else if (lost) status = "連線已結束";
        _status.Text = status;
        _status.Foreground = paused || lost || _asking > 0 ? Look.Danger : Look.Ink;
        _status.TextWrapping = running && _asking == 0 ? TextWrapping.NoWrap : TextWrapping.Wrap;
        _statusRow.IsVisible = status is not null;
        _cancel.IsVisible = running && !active!.Stop.IsCancellationRequested;
        _resume.IsVisible = paused && _link is null;
        _giveUp.IsVisible = paused;
        _reconnect.IsVisible = lost && !paused;
        _bar.IsVisible = _numbers.IsVisible = running && active!.Transfer is not null && _asking == 0;
        // A paused one has not said its result yet, so the line is about another one then too.
        _result.Text = active is null && _again is null ? _resultLine : _resultWas + _resultLine;
        var waiting = _queue.Count + (_again is null ? 0 : 1);
        _waiting.Text = $"另有 {waiting} 個傳輸在等";
        _waitingRow.IsVisible = waiting > 0;
        _panel.IsVisible = _resultRow.IsVisible || _statusRow.IsVisible || waiting > 0;
    }

    // Renaming, new folders, deleting

    /// <summary>For work that nothing waits for: however it ends, the person is told.</summary>
    private async void Watch(Task work, string failed, FilePane? pane = null)
    {
        try { await work; }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            if (_isClosed) return;
            var line = problem is OperationCanceledException ? $"{failed}：操作中斷。" : $"{failed}：發生未預期的錯誤（{problem.GetType().Name}）。";
            if (pane is null) { Say(new(line, []), ""); return; }
            // Part of it can have been done, so the folder is read again first.
            await pane.Reload();
            pane.Say(line);
        }
    }

    private async Task Rename(FilePane pane)
    {
        var isLocal = pane == _local;
        var link = _link;
        if (pane.Folder is not { } folder || pane.Chosen is not [var entry] || !isLocal && link is null || !Window.MayAsk(this)) return;
        if (isLocal && FileNames.AnyLosesItsEnd(entry.Path)) { pane.Say("沒有改名：名稱結尾有點或空白，Windows 會當成另一個檔案。"); return; }
        var name = await NameWindow.Ask(Window.Front, "重新命名", entry.Name, typed => Unusable(isLocal, typed), ProductionNote(isLocal));
        if (name is null || name == entry.Name || _isClosed || pane.Folder != folder || !isLocal && !IsStillThere(link!)) return;
        await Do(pane, "沒有改名", async () =>
        {
            if (!isLocal) await link!.Files.Rename(entry.Remote!, name, _closing.Token);
            else
            {
                var to = Path.Combine(folder, name);
                // Only the case of the letters may differ from what is there.
                if (!string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase) && (File.Exists(to) || Directory.Exists(to))) throw new IOException("exists");
                if (Directory.Exists(entry.Path)) Directory.Move(entry.Path, to);
                else File.Move(entry.Path, to, overwrite: false);
            }
        });
    }

    private async Task NewFolder(FilePane pane)
    {
        var isLocal = pane == _local;
        var link = _link;
        if (pane.Folder is not { } folder || !isLocal && link is null || !Window.MayAsk(this)) return;
        var name = await NameWindow.Ask(Window.Front, "新增資料夾", "", typed => Unusable(isLocal, typed), ProductionNote(isLocal));
        if (name is null || _isClosed || pane.Folder != folder || !isLocal && !IsStillThere(link!)) return;
        await Do(pane, "沒有新增資料夾", async () =>
        {
            if (!isLocal) await link!.Files.MakeFolder(RemotePath.Join(folder, name), _closing.Token);
            else
            {
                var path = Path.Combine(folder, name);
                if (File.Exists(path) || Directory.Exists(path)) throw new IOException("exists");
                Directory.CreateDirectory(path);
            }
        });
    }

    private string? ProductionNote(bool isLocal) => !isLocal && IsProduction ? "這是正式環境。" : null;

    internal static string? Unusable(bool isLocal, string name) =>
        isLocal ? FileNames.Local(name) == name ? null : "這個名稱不能用在這台電腦。" : RemotePath.IsName(name) ? null : "名稱不能空白，也不能是「.」「..」或含有「/」。";

    private async Task Do(FilePane pane, string failed, Func<Task> work)
    {
        string? problem = null;
        try { await Task.Run(work); }
        catch (OperationCanceledException) { problem = "操作中斷，請確認結果"; }
        catch (RemoteFault fault) { problem = fault.ForPerson(); }
        catch (UnauthorizedAccessException) { problem = "沒有權限"; }
        catch (IOException) { problem = "已經有同名的項目，或項目正在使用中"; }
        catch (Exception other) when (other is not OutOfMemoryException) { problem = $"發生未預期的錯誤（{other.GetType().Name}）"; }
        if (_isClosed) return;
        await pane.Reload();
        if (problem is not null) pane.Say($"{failed}：{problem}。");
    }

    /// <summary>Counts, asks with the number, and then deletes. What is on this computer only ever goes to the recycle bin.</summary>
    private async Task Delete(FilePane pane)
    {
        var isLocal = pane == _local;
        var link = _link;
        var chosen = pane.Chosen;
        if (chosen.Count == 0 || pane.Folder is not { } folder || !isLocal && link is null || _work is not null) return;
        if (isLocal && !OperatingSystem.IsWindows()) return;
        var work = _work = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        var stop = work.Token;
        (_worksHere, _workLostConnection) = (isLocal, false);
        try
        {
            pane.Working("正在計算要刪除多少…");
            RemoteItem[] items = [.. chosen.Select(e => e.Remote).OfType<RemoteItem>()];
            string[] paths = [.. chosen.Select(e => e.Path)];
            WorkCount? count;
            RemoteDeletion? removal = null;
            try
            {
                var counting = Task.Run(async () =>
                {
                    if (isLocal) return FileList.CountLocal(paths, stop);
                    removal = await FileWork.PrepareDelete(link!.Files, items, stop).ConfigureAwait(false);
                    return removal.Count;
                }, stop);
                _deleting = counting;
                count = await counting;
            }
            catch (PlanRefused refused) { pane.Say($"沒有刪除：{refused.Message}"); return; }
            catch (Exception problem) when (problem is RemoteFault or IOException or UnauthorizedAccessException) { pane.Say("沒有刪除：無法數清楚要刪除的項目。"); return; }
            if (count is null) { pane.Say("沒有刪除：項目太多，請分批刪除。"); return; }
            pane.Working(null);
            bool IsWanted() => !stop.IsCancellationRequested && pane.Folder == folder && (isLocal ? !_isClosed : IsStillThere(link!));
            if (!await WaitForTurn(IsWanted)) return;
            var names = string.Join('\n', chosen.Take(5).Select(e => $"「{e.Shown}」")) + (chosen.Count > 5 ? $"\n等 {chosen.Count:N0} 個" : "");
            var what = count.Amount;
            var unread = count.Warning is { } warning ? $"\n{warning}" : "";
            var yes = isLocal
                ? await Ask.Show(Window.Front, $"把 {what}移到資源回收筒？", $"{names}\n放不進資源回收筒的項目不會刪除。如果 Windows 詢問是否永久刪除，選「否」就會保留。{unread}", "移到資源回收筒", danger: true)
                : await Ask.Show(Window.Front, $"從「{Listed.Name}」刪除 {what}？", $"{names}\n主機上沒有資源回收筒，刪掉就找不回來。{unread}{(IsProduction ? "\n這是正式環境。" : "")}", "刪除", danger: true);
            if (!yes || !IsWanted()) return;
            pane.Working(isLocal ? "正在移到資源回收筒…" : "正在刪除…");
            var owner = Window.Front.TryGetPlatformHandle()?.Handle ?? 0;
            var deleting = isLocal && OperatingSystem.IsWindows() ? RecycleBin.Move(paths, owner, stop) : Task.Run(() => removal!.Delete(stop));
            _deleting = deleting;
            var report = await deleting;
            if (_isClosed) return;
            if (_workLostConnection && report.Stopped == "已取消") report = report with { Stopped = "連線中斷" };
            Say(WorkResult.Of(report, recycled: isLocal), "先前的刪除：");
            await pane.Reload();
        }
        finally
        {
            if (_work == work) _work = null;
            work.Dispose();
            pane.Working(null);
        }
    }
}
