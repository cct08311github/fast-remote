using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastRemote.Core;
using FastRemote.Ssh;

namespace FastRemote.App;

/// <summary>
/// One command on several SSH hosts: choose hosts and type, look at what will run where, and see what came back. Commands,
/// output and hosts are only held while the window is open; nothing of them is written anywhere.
/// </summary>
internal sealed class CommandWindow : Window, ICommandWorld
{
    private static readonly (string Name, TimeSpan Value)[] Limits =
        [("30 秒", TimeSpan.FromSeconds(30)), ("2 分鐘", TimeSpan.FromMinutes(2)), ("10 分鐘", TimeSpan.FromMinutes(10)), ("1 小時", TimeSpan.FromHours(1))];
    private const int LinesShown = 2000, LinesWhileRunning = 40, CharactersShown = 100_000, GroupsOpened = 12;

    private readonly MainWindow _main;
    // Step 1.
    // Only the rows in view are made. Which hosts are checked is kept in _checked, never in a row.
    private readonly ItemsControl _rows = new() { ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()) };
    private readonly AvaloniaList<HostRow> _items = [];
    private readonly TextBlock _noHosts = Look.Paragraph("清單裡沒有 SSH 主機。", Look.Quiet);
    // Production hosts that could be checked and are not.
    private int _productionLeft;
    // After "run again", the hosts that run again: only those are meant by the button for production.
    private HashSet<Guid>? _rerun;
    private bool _refreshPosted;
    private readonly TextBlock _chosen = Look.Text("", size: 13, weight: FontWeight.SemiBold);
    private readonly TextBox _command = new()
    {
        AcceptsReturn = true, AcceptsTab = false, FontFamily = Look.Fixed, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top,
        PlaceholderText = "例如：df -h /var",
    };
    private readonly ComboBox _limit = new() { ItemsSource = Limits.Select(l => l.Name).ToArray(), SelectedIndex = 1, MinWidth = 120 };
    private readonly TextBlock _unseen = new() { Foreground = Look.Danger, TextWrapping = TextWrapping.Wrap, IsVisible = false, Text = "貼上的內容有看不見的字元或控制字元，已經移除。請再看一次指令。" };
    private readonly TextBlock _problem = new() { Foreground = Look.Danger, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _production;
    private readonly Control _prepare;
    // Step 3.
    private readonly TextBlock _summary = Look.Text("", size: 16, weight: FontWeight.SemiBold);
    private readonly TextBlock _ran = Look.Text("", Look.Quiet, 12);
    private readonly StackPanel _cards = new() { Spacing = 10 };
    private readonly Button _stopAll, _againFailed, _againAll;
    private readonly Control _results;
    private readonly Dictionary<CommandHost, (Border Card, CommandState State)> _byHost = [];

    private readonly Dictionary<string, KeyFileState> _keys = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _checked = [];
    private readonly Queue<long> _starts = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private IReadOnlyList<Guid> _listed = [];
    private CommandRun? _run;
    private bool _mayClose, _asking, _grouped, _closed;

    public CommandWindow(MainWindow main)
    {
        _main = main;
        (Title, Width, Height, MinWidth, MinHeight, WindowStartupLocation, ShowInTaskbar) = ("執行指令", 1000, 700, 780, 500, WindowStartupLocation.CenterOwner, false);
        Icon = main.Icon;
        _production = Look.Button("", () => CheckMany(r => r.Place == Place.Production && IsOfProductionButton(r.Id)));
        _stopAll = Look.Button("全部中斷", StopAll, "danger");
        _againFailed = Look.Button("", () => Again(failedOnly: true));
        _againAll = Look.Button("再執行一次：全部", () => Again(failedOnly: false));
        _rows.ItemTemplate = new FuncDataTemplate<HostRow>((row, _) => row is null ? null : Row(row), supportsRecycling: false);
        _rows.ItemsSource = _items;
        _prepare = MakePrepare();
        _results = MakeResults();
        Avalonia.Automation.AutomationProperties.SetName(_command, "指令");
        Avalonia.Automation.AutomationProperties.SetName(_limit, "時間上限");
        _command.TextChanged += (_, _) => Typed();
        _timer.Tick += (_, _) => _run?.Pump();
        _main.Book.Changed += ListChanged;
        Opened += (_, _) =>
        {
            if (OperatingSystem.IsWindows()) Keyboard.Here(this);
            _command.Focus();
        };
        Closed += (_, _) => Forget();
    }

    /// <summary>A question of this window is open.</summary>
    public bool IsAsking => OwnedWindows.Any(w => w.IsVisible);

    /// <summary>Hosts of the run that is under way which have no result yet.</summary>
    public int Unfinished => _run?.Hosts.Count(h => h.State != CommandState.Done) ?? 0;

#if FASTREMOTE_CHECKS
    /// <summary>For the self-test: stands in for the connection and the servers.</summary>
    public Func<CommandTarget, CancellationToken, Task<ICommandLink>>? Connector { get; set; }
    public CommandRun? Run => _run;
    internal bool CheckingKeys => _keys.Values.Contains(KeyFileState.Unknown);
    public TextBox CommandBox => _command;
    public IReadOnlyCollection<Guid> Checked => _checked;
#endif

    public void StopRefused(Account refused) => _run?.StopRefused(refused);

    Inventory ICommandWorld.Now => _main.Book.Now;
    FirstSignIns ICommandWorld.SignIns => _main.SignIns;
    void ICommandWorld.Refused(Account tried) => _main.RefuseEverywhere(tried, null);
    // To where any unexpected error of the window goes, which says so and lets the program go on.
    void ICommandWorld.Failed(Exception problem) => Dispatcher.UIThread.Post(() => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(problem));
#if FASTREMOTE_CHECKS
    Task<ICommandLink> ICommandWorld.Connect(CommandTarget target, CancellationToken stop) => Connector?.Invoke(target, stop) ?? Connect(target, stop);
#else
    Task<ICommandLink> ICommandWorld.Connect(CommandTarget target, CancellationToken stop) => Connect(target, stop);
#endif

    /// <summary>The password is read here, at once, which is directly after the last look at the list.</summary>
    private async Task<ICommandLink> Connect(CommandTarget target, CancellationToken stop)
    {
        var host = target.Host;
        byte[]? password = null;
        try
        {
            if (target.WithPassword)
            {
                try
                {
                    password = OperatingSystem.IsWindows() ? Secrets.Open(target.Account.Secret!, target.Account.Id.ToString())
                        : throw new PlatformNotSupportedException("A saved password can only be read on Windows.");
                }
                catch (Exception problem) when (problem is not OutOfMemoryException) { throw new CommandConnectFailure(CommandProblem.Other, signInBegan: false, problem); }
            }
            var settings = new SshSettings { Host = host.Address, Port = host.RealPort, User = target.Account.User, Password = password is { Length: > 0 } ? password : null, KeyFile = host.KeyFile };
            var keys = new HostKeys(_main.Book.Now.Servers.Where(s => s.Kind != CertificateRule.Kind).Select(s => new HostKey(s.Host, s.Port, s.Kind, s.Fingerprint)));
            return await Task.Run(() => SshOneCommand.Open(settings, keys, stop), stop);
        }
        catch (SshFailure failure)
        {
            var problem = failure.Problem switch
            {
                SshProblem.WrongSignIn => CommandProblem.WrongSignIn,
                SshProblem.AnotherStep => CommandProblem.AnotherStep,
                SshProblem.ServerNotAccepted => CommandProblem.ServerUnknown,
                SshProblem.ServerChanged => CommandProblem.ServerChanged,
                SshProblem.Unreachable => CommandProblem.Unreachable,
                SshProblem.NoCommonSecurity => CommandProblem.NoCommonSecurity,
                SshProblem.KeyFile => CommandProblem.KeyFile,
                SshProblem.KeyFileLocked => CommandProblem.KeyFileLocked,
                _ => CommandProblem.Other,
            };
            throw new CommandConnectFailure(problem, failure.SignInBegan, failure) { PasswordSent = failure.PasswordSent };
        }
        finally { if (password is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(password); }
    }

    // Step 1: choose the hosts and type the command.

    /// <summary>
    /// Shows the first step with these hosts checked, or with all SSH hosts and none checked. A production host is never
    /// checked by this. False while a run is shown.
    /// </summary>
    public bool TryPrepare(IReadOnlyList<Guid>? hosts)
    {
        if (_run is not null) return false;
        var now = _main.Book.Now;
        _listed = hosts ?? [.. now.Hosts.Where(h => h.Protocol == Protocol.Ssh).Select(h => h.Id)];
        _checked.Clear();
        if (hosts is not null) Check(hosts);
        _rerun = null;
        // What was found in a key file can be of another day.
        _keys.Clear();
        Content = _prepare;
        _unseen.IsVisible = false;
        _problem.Text = "";
        _items.Clear();
        ShowHosts();
        return true;
    }

    /// <summary>The same for a window that may be at its first step already: what it has there stays, and the hosts are added.</summary>
    public bool TryAdd(IReadOnlyList<Guid>? hosts)
    {
        if (_run is not null) return false;
        // The person can have put a key file right meanwhile.
        ForgetBadKeys();
        if (hosts is not null)
        {
            var listed = _listed.ToHashSet();
            _listed = [.. _listed, .. hosts.Where(id => !listed.Contains(id))];
            _rerun?.UnionWith(hosts);
            Check(hosts);
        }
        ShowHosts();
        return true;
    }

    /// <summary>What was wrong with a key file is looked up again the next time the hosts are shown.</summary>
    private void ForgetBadKeys()
    {
        foreach (var (path, state) in _keys.ToArray())
            if (state is not (KeyFileState.Fine or KeyFileState.Unknown)) _keys.Remove(path);
    }

    private void Check(IReadOnlyList<Guid> hosts)
    {
        var (now, wanted) = (_main.Book.Now, hosts.ToHashSet());
        _checked.UnionWith(now.Hosts.Where(h => wanted.Contains(h.Id) && now.PlaceOf(h) != Place.Production).Select(h => h.Id));
    }

    private bool IsOfProductionButton(Guid id) => _rerun?.Contains(id) ?? true;

    private Control MakePrepare()
    {
        var all = Look.Button("全選", () => CheckMany(r => r.Place != Place.Production));
        var none = Look.Button("全不選", () => { _checked.Clear(); ShowMarks(); });
        var buttons = Look.Row(6, all, none, _production);
        buttons.Margin = new Thickness(0, 8);
        var list = new Border { Background = Look.Card, BorderBrush = Look.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(6), Child = new Panel { Children = { new ScrollViewer { Content = _rows }, _noHosts } } };
        var head = Look.Column(0, _chosen, buttons);
        DockPanel.SetDock(head, Dock.Top);
        var left = new DockPanel { Children = { head, list } };

        var saved = new Button { Content = "常用指令…", Classes = { "quiet" } };
        var menu = new MenuFlyout();
        menu.Opening += (_, _) => FillSaved(menu);
        saved.Flyout = menu;
        var title = new DockPanel { Margin = new Thickness(0, 0, 0, 8), Children = { saved, Look.Text("指令", weight: FontWeight.SemiBold) } };
        DockPanel.SetDock(saved, Dock.Right);
        DockPanel.SetDock(title, Dock.Top);
        var note = Look.Paragraph("指令照您輸入的內容送到每一台，沒有終端機，也不能再輸入。需要輸入密碼或按鍵的指令會等到時間上限。", Look.Quiet);
        var foot = Look.Column(8, _unseen, Look.Row(10, Look.Text("每台的時間上限", Look.Quiet), _limit), note);
        foot.Margin = new Thickness(0, 8, 0, 0);
        DockPanel.SetDock(foot, Dock.Bottom);
        var right = new DockPanel { Children = { title, foot, _command } };

        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("9*,11*"), ColumnSpacing = 18, Children = { left, right } };
        Grid.SetColumn(right, 1);

        var next = Look.Button("下一步：確認…", Confirm, "primary");
        var close = Look.Button("關閉", Close);
        var row = Look.Row(8, close, next);
        DockPanel.SetDock(row, Dock.Right);
        var bottom = new DockPanel { Margin = new Thickness(0, 14, 0, 0), Children = { row, _problem } };
        var heading = Look.Text("在多台主機執行指令", size: 16, weight: FontWeight.SemiBold);
        heading.Margin = new Thickness(0, 0, 0, 12);
        DockPanel.SetDock(heading, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        return new DockPanel { Margin = new Thickness(20, 16), Children = { heading, bottom, columns } };
    }

    private void Typed()
    {
        var text = _command.Text ?? "";
        if (text.Length == 0) _unseen.IsVisible = false;
        if (!Snippet.HasUnseen(text)) return;
        // Taken out at once, so that what is read in the box is what will run.
        var caret = _command.CaretIndex;
        var clean = Snippet.WithoutUnseen(text);
        _command.Text = clean;
        _command.CaretIndex = Math.Min(caret, clean.Length);
        _unseen.IsVisible = true;
    }

    private void FillSaved(MenuFlyout menu)
    {
        menu.Items.Clear();
        var now = _main.Book.Now;
        var hosts = now.Hosts.Where(h => _checked.Contains(h.Id)).ToArray();
        // One for a group only when every checked host is in that group.
        var offered = now.Snippets.Where(s => s.Group is not { } group || hosts.Length > 0 && hosts.All(h => now.GroupsOf(h).Any(g => g.Id == group))).ToArray();
        foreach (var snippet in offered)
        {
            var item = new MenuItem { Header = new TextBlock { Text = snippet.Name } };
            // Only into the box: it runs after the person has confirmed, like anything typed.
            item.Click += (_, _) =>
            {
                _command.Text = snippet.Text;
                _command.CaretIndex = snippet.Text.Length;
                _command.Focus();
            };
            menu.Items.Add(item);
        }
        if (offered.Length == 0) menu.Items.Add(new MenuItem { Header = "沒有可用的常用指令", IsEnabled = false });
    }

    private IEnumerable<Host> Listed()
    {
        var byId = _main.Book.Now.Hosts.Where(h => h.Protocol == Protocol.Ssh).ToDictionary(h => h.Id);
        return _listed.Where(byId.ContainsKey).Select(id => byId[id]);
    }

    private string? WhyNot(Inventory own, Host host) => CommandRun.WhyNot(own, host, _main.SignIns.IsRefused,
#if FASTREMOTE_CHECKS
        host.KeyFile is { } path && Connector is null ? KeyState(path) : KeyFileState.Fine);
#else
        host.KeyFile is { } path ? KeyState(path) : KeyFileState.Fine);
#endif

    // Reading a key file can take a moment, so it happens beside the window, once for each file.
    private KeyFileState KeyState(string path)
    {
        if (_keys.TryGetValue(path, out var state)) return state;
        _keys[path] = KeyFileState.Unknown;
        _ = Read();
        return KeyFileState.Unknown;

        async Task Read()
        {
            var found = await Task.Run(() => SshOneCommand.StateOfKeyFile(path));
            _keys[path] = found;
            // Several files that are read together give one refresh.
            if (_refreshPosted) return;
            _refreshPosted = true;
            Dispatcher.UIThread.Post(() =>
            {
                _refreshPosted = false;
                if (!_closed && _run is null) ShowHosts();
            }, DispatcherPriority.Background);
        }
    }

    /// <summary>What a row shows. Two that are equal look the same.</summary>
    private sealed record HostRow(Guid Id, string Name, string Where, Place Place, string? Why);

    /// <summary>Looks every listed host up, and changes only the rows that differ, so that the list stays where it is.</summary>
    private void ShowHosts()
    {
        var lookup = new HostLookup(_main.Book.Now);
        var next = new List<HostRow>();
        foreach (var host in Listed())
        {
            var own = lookup.For(host);
            var why = WhyNot(own, host);
            // While its key file is being read a host keeps its mark.
            var isReading = host.KeyFile is { } path && _keys.GetValueOrDefault(path, KeyFileState.Fine) == KeyFileState.Unknown;
            if (why is not null && !isReading) _checked.Remove(host.Id);
            var user = own.AccountOf(host)?.User is { Length: > 0 } name ? name : "（沒有使用者）";
            next.Add(new(host.Id, host.Name, $"{Inventory.PlaceText(host)}　{user}", own.PlaceOf(host), why));
        }
        if (_items.Count == 0) _items.AddRange(next);
        else
        {
            var kept = next.Select(r => r.Id).ToHashSet();
            for (var i = _items.Count - 1; i >= 0; i--)
                if (!kept.Contains(_items[i].Id)) _items.RemoveAt(i);
            // Both are in the order of the list that the window was opened with.
            for (var i = 0; i < next.Count; i++)
                if (i >= _items.Count || _items[i].Id != next[i].Id) _items.Insert(i, next[i]);
                else if (_items[i] != next[i]) _items[i] = next[i];
        }
        // A host that is gone from the list, or is no SSH host any more, is not checked out of sight.
        _checked.IntersectWith(next.Select(r => r.Id));
        _noHosts.IsVisible = _items.Count == 0;
        ShowMarks();
    }

    private Control Row(HostRow row)
    {
        var first = Look.Row(8, Look.Square(row.Place), Look.Text(row.Name, weight: FontWeight.SemiBold));
        if (row.Place == Place.Production) first.Children.Add(Look.Text(Look.Name(row.Place), Look.Danger, 11, FontWeight.SemiBold));
        var text = Look.Column(1, first, Look.Text(row.Where, Look.Quiet, 12));
        if (row.Why is not null) text.Children.Add(new TextBlock { Text = row.Why, Foreground = Look.Quiet, FontSize = 12, FontStyle = FontStyle.Italic, TextWrapping = TextWrapping.Wrap });
        foreach (var line in text.Children) line.HorizontalAlignment = HorizontalAlignment.Left;
        var box = new CheckBox { Content = text, IsChecked = _checked.Contains(row.Id), IsEnabled = row.Why is null, Padding = new Thickness(8, 3), Margin = new Thickness(0, 1), Opacity = row.Why is null ? 1 : 0.6 };
        Avalonia.Automation.AutomationProperties.SetName(box, row.Name);
        box.IsCheckedChanged += (_, _) =>
        {
            // Nothing changes when the box only follows what is kept already.
            var changed = box.IsChecked == true ? _checked.Add(row.Id) : _checked.Remove(row.Id);
            if (!changed) return;
            if (row.Place == Place.Production && row.Why is null && IsOfProductionButton(row.Id)) _productionLeft += box.IsChecked == true ? -1 : 1;
            ShowCount();
        };
        return box;
    }

    /// <summary>After <see cref="_checked"/> was changed as a whole: the rows that are there follow it.</summary>
    private void ShowMarks()
    {
        foreach (var container in _rows.GetRealizedContainers())
            if (container is ContentPresenter { Content: HostRow row, Child: CheckBox box }) box.IsChecked = _checked.Contains(row.Id);
        _productionLeft = _items.Count(r => r.Place == Place.Production && r.Why is null && !_checked.Contains(r.Id) && IsOfProductionButton(r.Id));
        ShowCount();
    }

    private void ShowCount()
    {
        _chosen.Text = $"主機（已選 {_checked.Count} 台）";
        (_production.Content, _production.IsVisible) = ($"加入正式環境 {_productionLeft} 台", _productionLeft > 0);
    }

    private void CheckMany(Func<HostRow, bool> which)
    {
        _checked.UnionWith(_items.Where(r => r.Why is null && which(r)).Select(r => r.Id));
        ShowMarks();
    }

    // Step 2: the question, also for one host.

    private async void Confirm()
    {
        if (_asking) return;
        var typed = _command.Text ?? "";
        var command = Snippet.Cleaned(typed);
        _problem.Text = command.Trim().Length == 0 ? "請輸入指令。"
            // A command that is cut would be another command.
            : typed.ReplaceLineEndings("\n").Length > Snippet.LongestText ? $"指令太長，最多 {Snippet.LongestText:N0} 個字元。" : "";
        if (_problem.Text.Length > 0) return;

        var limit = Limits[Math.Max(0, _limit.SelectedIndex)];
        CommandTarget[] targets;
        _asking = true;
        try
        {
            // A key file can have changed since it was looked at.
            var files =
#if FASTREMOTE_CHECKS
                Connector is not null ? [] :
#endif
                Listed().Where(h => _checked.Contains(h.Id)).Select(h => h.KeyFile).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            if (files.Length > 0)
            {
                var states = await Task.Run(() => files.Select(path => (path, state: SshOneCommand.StateOfKeyFile(path))).ToArray());
                if (_closed || _run is not null) return;
                foreach (var (path, state) in states) _keys[path] = state;
            }
            var lookup = new HostLookup(_main.Book.Now);
            var chosen = Listed().Where(h => _checked.Contains(h.Id)).Select(h => (Host: h, Own: lookup.For(h))).ToArray();
            // None is left out without a word: what was checked is what the person takes to run.
            var cannot = chosen.Count(x => WhyNot(x.Own, x.Host) is not null);
            _problem.Text = cannot > 0 ? $"有 {cannot} 台勾選的主機現在不能執行，請看過清單後再按一次。"
                : chosen.Length == 0 ? "請勾選至少一台主機。" : "";
            if (_problem.Text.Length > 0)
            {
                ShowHosts();
                ForgetBadKeys();
                return;
            }
            targets = [.. chosen.Select(x => CommandRun.TargetOf(x.Own, x.Host))];
            var production = targets.Count(t => t.Place == Place.Production);
            var yes = production > 0 ? $"在 {targets.Length} 台執行，含正式環境 {production} 台" : $"在 {targets.Length} 台執行";
            if (!await Ask.Show(this, $"在 {targets.Length} 台主機執行這個指令？", $"指令送出後會立刻執行。每台的時間上限：{limit.Name}。", yes, danger: production > 0, careful: true, more: Summary(command, targets))) return;
        }
        finally { _asking = false; }
        if (_closed || _run is not null) return;
        Start(command, limit.Value, targets);
    }

    private Control Summary(string command, CommandTarget[] targets)
    {
        static Border Framed(Control content, double height) => new()
        {
            Background = Look.Card, BorderBrush = Look.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(10, 7),
            Child = new ScrollViewer { MaxHeight = height, Content = content },
        };
        var list = new StackPanel { Spacing = 3 };
        foreach (var target in targets)
        {
            var dangerous = target.Place == Place.Production;
            var text = new TextBlock
            {
                Text = $"{CommandText.Line(target.Host.Name, 200)}　{CommandText.Line(target.Account.User, 200)}@{Inventory.PlaceText(target.Host)}{(dangerous ? "　正式環境" : "")}", TextWrapping = TextWrapping.Wrap,
                Foreground = dangerous ? Look.Danger : Look.Ink, FontWeight = dangerous ? FontWeight.SemiBold : FontWeight.Normal,
            };
            var row = new DockPanel { Children = { new Border { Child = Look.Square(target.Place), Margin = new Thickness(0, 0, 8, 0) }, text } };
            DockPanel.SetDock(row.Children[0], Dock.Left);
            list.Children.Add(row);
        }
        var all = Look.Column(8, Framed(MarkedCopy.Watch(new SelectableTextBlock { Text = command, FontFamily = Look.Fixed, TextWrapping = TextWrapping.Wrap }), 140), Framed(list, 170));
        var production = targets.Count(t => t.Place == Place.Production);
        if (production > 0)
        {
            all.Children.Add(new Border { Height = 3, Background = Look.Danger });
            all.Children.Add(Look.Text($"其中 {production} 台是正式環境。", Look.Danger, 13, FontWeight.SemiBold));
        }
        return all;
    }

    // Step 3: the results.

    private void Start(string command, TimeSpan limit, IReadOnlyList<CommandTarget> targets)
    {
        _run = new CommandRun(command, limit, targets, this, starts: _starts);
        _run.Updated += ShowRun;
        _byHost.Clear();
        _cards.Children.Clear();
        _grouped = false;
        var lines = command.Split('\n');
        _ran.Text = lines.Length > 1 ? $"{lines[0]}　…共 {lines.Length} 行" : lines[0];
        _ran.FontFamily = Look.Fixed;
        ToolTip.SetTip(_ran, command.Length > 1000 ? command[..1000] + "…" : command);
        Content = _results;
        _timer.Start();
        ShowRun();
        _run.Pump();
    }

    private Control MakeResults()
    {
        var buttons = Look.Row(8, _againFailed, _againAll, _stopAll);
        DockPanel.SetDock(buttons, Dock.Right);
        var head = Look.Column(4, new DockPanel { Children = { buttons, _summary } }, _ran);
        _ran.HorizontalAlignment = HorizontalAlignment.Left;
        head.Margin = new Thickness(0, 0, 0, 12);
        DockPanel.SetDock(head, Dock.Top);
        var close = Look.Button("關閉", Close);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(close, Dock.Right);
        var note = Look.Text("比較結果時，不計行尾的空白和結尾的空行。指令與輸出只留在這個視窗，關閉就清除。", Look.Quiet, 12);
        note.HorizontalAlignment = HorizontalAlignment.Left;
        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0), Children = { close, note } };
        DockPanel.SetDock(bottom, Dock.Bottom);
        var scroll = new ScrollViewer { Content = _cards, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        // The scroll bar lies over the edge.
        _cards.Margin = new Thickness(0, 0, 12, 0);
        return new DockPanel { Margin = new Thickness(20, 16), Children = { head, bottom, scroll } };
    }

    private void ShowRun()
    {
        if (_run is not { } run) return;
        var done = run.Hosts.Where(h => h.Result is not null).ToArray();
        var (good, failed, active) = (done.Count(h => !h.Result!.Failed), done.Count(h => h.Result!.Failed), run.Active);
        var waiting = run.Hosts.Count - done.Length - active;
        _summary.Text = $"完成 {good}／{run.Hosts.Count}　失敗 {failed}" + (active > 0 ? $"　執行中 {active}" : "") + (waiting > 0 ? $"　等待中 {waiting}" : "");
        _stopAll.IsVisible = !run.IsOver;
        _againAll.IsVisible = run.IsOver;
        (_againFailed.IsVisible, _againFailed.Content) = (run.IsOver && failed > 0, $"再執行一次：失敗的 {failed} 台");
        if (run.IsOver)
        {
            _timer.Stop();
            if (!_grouped) ShowGroups(run);
            return;
        }
        // By host while it goes on. A card is only made anew when its host has moved on, so that a selection stays.
        foreach (var host in run.Hosts)
        {
            if (_byHost.TryGetValue(host, out var shown) && shown.State == host.State) continue;
            var card = shown.Card ?? Card();
            card.Child = HostContent(host);
            if (shown.Card is null) _cards.Children.Add(card);
            _byHost[host] = (card, host.State);
        }
    }

    private static Border Card() => new() { Background = Look.Card, BorderBrush = Look.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10) };

    private Control HostContent(CommandHost host)
    {
        var target = host.Target;
        var state = host.State switch { CommandState.Waiting => "等待中", CommandState.Connecting => "連線中", CommandState.Running => "執行中", _ => host.Result!.Text };
        var bad = host.Result is { } failed && (failed.Failed || failed.Danger);
        var head = Look.Row(9, Look.Square(target.Place), Look.Text(target.Host.Name, weight: FontWeight.SemiBold), Look.Text(Inventory.PlaceText(target.Host), Look.Quiet, 12));
        var column = Look.Column(6, head, new TextBlock { Text = state, Foreground = bad ? Look.Danger : Look.Quiet, TextWrapping = TextWrapping.Wrap });
        if (host.Result is { } result) Outputs(column, result, LinesWhileRunning, "完成後可以看到完整內容。");
        return column;
    }

    private void ShowGroups(CommandRun run)
    {
        _grouped = true;
        _byHost.Clear();
        _cards.Children.Clear();
        var results = run.Hosts.Select(h => h.Result!).ToArray();
        var groups = CommandResults.Group(results);
        var biggest = CommandResults.Biggest(groups);
        for (var i = 0; i < groups.Count; i++)
        {
            var card = Card();
            card.Child = GroupContent(run, groups[i], biggest, open: i < GroupsOpened);
            if (groups[i].Result.Danger) (card.BorderBrush, card.BorderThickness) = (Look.Danger, new Thickness(2));
            _cards.Children.Add(card);
        }
    }

    private Control GroupContent(CommandRun run, CommandGroup group, CommandGroup biggest, bool open)
    {
        var members = group.Members.Select(i => run.Hosts[i]).ToArray();
        var result = group.Result;
        var title = members.Length > 1 ? $"{members.Length} 台結果相同" : members[0].HostName;
        var names = string.Join("、", members.Select(m => m.Target.Place == Place.Production ? $"{m.HostName}（正式環境）" : m.HostName));
        var status = new TextBlock { Text = result.Text, Foreground = result.Failed ? Look.Danger : Look.Ink, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        var copy = Look.Button("複製全部", () => { });
        copy.Click += async (_, _) => copy.Content = await MarkedCopy.Put(copy, Whole(members, result)) ? "已複製" : "無法複製";
        DockPanel.SetDock(copy, Dock.Right);
        var column = Look.Column(6, new DockPanel { Children = { copy, Look.Text(title, size: 14, weight: FontWeight.SemiBold) } });
        if (members.Length > 1) column.Children.Add(Selectable(names, fixedWidth: false, Look.Quiet));
        column.Children.Add(status);
        var body = new StackPanel { Spacing = 6 };
        column.Children.Add(body);
        if (open) Fill();
        else
        {
            var more = Look.Button("顯示內容", () => { });
            more.HorizontalAlignment = HorizontalAlignment.Left;
            more.Click += (_, _) => { body.Children.Clear(); Fill(); };
            body.Children.Add(more);
        }
        return column;

        void Fill()
        {
            Outputs(body, result, LinesShown, "其餘請按「複製全部」。");
            // A host that did not run has nothing to compare.
            if (ReferenceEquals(group, biggest) || result.End == CommandEnd.NotRun || biggest.Result.End == CommandEnd.NotRun) return;
            var other = biggest.Members.Count > 1 ? "和多數不同的地方" : $"和「{run.Hosts[biggest.Members[0]].HostName}」不同的地方";
            body.Children.Add(Label(other));
            var difference = CommandResults.Difference(biggest.Result, result);
            if (difference is null) body.Children.Add(Look.Paragraph("輸出太長，不比較差異", Look.Quiet));
            else if (difference.Count == 0) body.Children.Add(Look.Paragraph("輸出相同，只有結束的方式不同。", Look.Quiet));
            else
            {
                var text = string.Join('\n', difference.Take(200).Select(d => (d.Added ? "＋ 只有這裡：" : "－ 只有多數：") + CommandText.Line(d.Line, 400)));
                if (difference.Count > 200) text += $"\n…另外還有 {difference.Count - 200} 行不同";
                body.Children.Add(Block(text, 180));
            }
        }
    }

    private static string Whole(CommandHost[] members, CommandResult result)
    {
        var all = new System.Text.StringBuilder();
        foreach (var member in members) all.Append(CommandText.Line(member.HostName, 200)).Append('　').Append(Inventory.PlaceText(member.Target.Host)).Append('\n');
        all.Append(result.Text).Append('\n');
        if (result.Data.Output.Length > 0) all.Append('\n').Append(CommandText.Shown(result.Data.Output));
        if (result.Data.Error.Length > 0) all.Append("\n［錯誤輸出］\n").Append(CommandText.Shown(result.Data.Error));
        return all.ToString().ReplaceLineEndings(Environment.NewLine);
    }

    private static TextBlock Label(string text)
    {
        var label = Look.Text(text, Look.Quiet, 12);
        label.HorizontalAlignment = HorizontalAlignment.Left;
        return label;
    }

    private static void Outputs(Panel into, CommandResult result, int lines, string rest)
    {
        foreach (var (name, raw) in new[] { ("輸出", result.Data.Output), ("錯誤輸出", result.Data.Error) })
        {
            if (raw.Length == 0) continue;
            var (text, isCut) = First(raw, lines);
            into.Children.Add(Label(name));
            into.Children.Add(Block(text, 260));
            if (isCut) into.Children.Add(Label($"只顯示前面一部分（最多 {lines:N0} 行）。{rest}"));
        }
        if (result.End != CommandEnd.NotRun && result.Data.Output.Length == 0 && result.Data.Error.Length == 0) into.Children.Add(Label("沒有輸出。"));
    }

    // Cut before it is cleaned, so that a megabyte of one kind of character costs nothing that is not shown.
    private static (string Text, bool IsCut) First(string raw, int lines)
    {
        var end = 0;
        for (var line = 0; line < lines && end < raw.Length && end < CharactersShown; line++)
            end = raw.IndexOf('\n', end) is >= 0 and var next ? next + 1 : raw.Length;
        end = Math.Min(end, CharactersShown);
        return (CommandText.Shown(raw[..end]).TrimEnd('\n'), end < raw.Length);
    }

    private static Border Block(string text, double height) => new()
    {
        Background = Look.Panel, BorderBrush = Look.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(10, 6),
        Child = new ScrollViewer { MaxHeight = height, Content = Selectable(text, fixedWidth: true, Look.Ink) },
    };

    private static SelectableTextBlock Selectable(string text, bool fixedWidth, IBrush brush)
    {
        var block = new SelectableTextBlock { Text = text, Foreground = brush, TextWrapping = TextWrapping.Wrap };
        if (fixedWidth) block.FontFamily = Look.Fixed;
        return MarkedCopy.Watch(block);
    }

    private async void StopAll()
    {
        if (_asking || _run is not { IsOver: false } run) return;
        if (run.Active > 0)
        {
            _asking = true;
            try { if (!await Ask.Show(this, "全部中斷？", "正在執行的連線會關閉，還沒開始的不會執行。已經送出的指令可能還在主機上繼續執行。", "全部中斷", danger: true)) return; }
            finally { _asking = false; }
        }
        run.StopAll();
    }

    private void Again(bool failedOnly)
    {
        if (_run is not { IsOver: true } run) return;
        var hosts = run.Hosts.Where(h => !failedOnly || h.Result!.Failed).Select(h => h.Target.Host.Id).ToArray();
        var (command, listed) = (run.Command, _listed);
        _run = null;
        _byHost.Clear();
        _cards.Children.Clear();
        TryPrepare(hosts);
        // The others of the list can still be chosen.
        _listed = listed;
        _rerun = [.. hosts];
        ShowHosts();
        _command.Text = command;
        _limit.SelectedIndex = Math.Max(0, Array.FindIndex(Limits, l => l.Value == run.Limit));
    }

    private void ListChanged()
    {
        if (_run is { } run) run.ListChanged();
        else if (Content == _prepare) ShowHosts();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        // When the main window closes it has asked already, or asks next.
        if (_mayClose || Unfinished == 0 || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown or WindowCloseReason.OwnerWindowClosing) return;
        e.Cancel = true;
        if (_asking) return;
        _asking = true;
        try { if (!await Ask.Show(this, "中斷指令並關閉？", "還有主機沒有完成，結果不會保留。已經送出的指令可能還在主機上執行。", "中斷並關閉", danger: true)) return; }
        finally { _asking = false; }
        _mayClose = true;
        Close();
    }

    private void Forget()
    {
        _closed = true;
        _main.Book.Changed -= ListChanged;
        _timer.Stop();
        if (_run is { } run)
        {
            run.Updated -= ShowRun;
            run.StopAll();
        }
        _run = null;
        _byHost.Clear();
        _cards.Children.Clear();
        _command.Text = "";
        Content = null;
    }
}
