using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>All hosts by group. A green dot means that this program is connected; nothing here asks the network.</summary>
internal sealed class Sidebar : Border
{
    internal static readonly Guid Favorites = new("00000000-0000-0000-0000-000000000001"), Loose = new("00000000-0000-0000-0000-000000000002"),
        Recents = new("00000000-0000-0000-0000-000000000003"),
        Tagged = new("00000000-0000-0000-0000-000000000004"), Ruled = new("00000000-0000-0000-0000-000000000005");
    private const int RecentShown = 8;

    private sealed record Line(Guid Id, int Depth, Group? Group, Host? Host, string Title, int Count, Place Place, bool Open)
    {
        /// <summary>
        /// The section above the groups that the row is in, empty for the groups themselves. A host can be in several, and
        /// this tells its rows apart. Nothing is dropped on such a row.
        /// </summary>
        public Guid Under { get; init; }
    }

    private readonly MainWindow _window;
    private readonly ListBox _list;
    private readonly TextBlock _hint = Look.Text("", Look.Quiet);
    private readonly HashSet<Guid> _shut = [], _met = [];
    private readonly Dictionary<string, Guid> _tags = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<Guid, TabState> _states = [];
    private Tab? _followed;
    private (Point At, IReadOnlyList<Guid> Hosts, Guid? Group)? _press;
    private bool _dragging;
    private IPointer? _held;
    private Border? _marked;
    // The rows that were chosen before the press, and what the hint said, to be put back when a drag is given up.
    private HashSet<(Guid, Guid)> _was = [];
    private string? _said, _carrying;
    private Border _bottom = null!;
    private Control _buttons = null!;
    private readonly TextBlock _top = Look.Text("放到這裡：移到最上層", Look.Quiet);

    public Sidebar(MainWindow window)
    {
        _window = window;
        (Background, BorderBrush, BorderThickness) = (Look.Panel, Look.Line, new Thickness(0, 0, 1, 0));
        var keys = Look.Text("Ctrl+K", Look.Quiet, 11);
        keys.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(keys, Dock.Right);
        var find = new Border
        {
            Height = 34, Margin = new Thickness(10, 10, 10, 8), Padding = new Thickness(10, 0), Background = Look.Card, BorderBrush = Look.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Child = new DockPanel { Children = { keys, _hint } }, Cursor = new Cursor(StandardCursorType.Hand),
        };
        find.PointerPressed += (_, _) => window.Find();
        _list = new ListBox { SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(8, 0), ItemTemplate = new FuncDataTemplate<Line>((line, _) => line is null ? null : Show(line)) };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        _list.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Enter && _list.SelectedItems?.Count == 1 && _list.SelectedItem is Line line) { Use(line); e.Handled = true; } }, RoutingStrategies.Tunnel);
        // Typing on the list starts a search with what was typed.
        _list.TextInput += (_, e) => { if (e.Text is { Length: > 0 } text && !text.Any(char.IsControl) && text != " ") window.Find(text); };

        // Only while the list has the keyboard: a connection or a terminal gets its own keys.
        _list.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key != Key.Z || e.KeyModifiers is not (KeyModifiers.Control or KeyModifiers.Meta) || _dragging) return;
            e.Handled = true;
            await ListCommands.TakeBack(window);
        }, RoutingStrategies.Tunnel);
        Avalonia.Automation.AutomationProperties.SetName(_list, "主機清單");
        // For a click and for the menu key alike.
        _list.AddHandler(ContextRequestedEvent, (_, e) =>
        {
            if (LineOf(e.Source) is not { } line || MenuFor(line) is not { } menu) return;
            menu.ShowAt((Control)e.Source!, showAtPointer: true);
            e.Handled = true;
        });

        // Dragging. The list itself holds the pointer, so that leaving a row does not end it.
        _list.AddHandler(PointerPressedEvent, (_, e) =>
        {
            _press = null;
            if (!e.GetCurrentPoint(_list).Properties.IsLeftButtonPressed || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Meta)) != 0) return;
            if (LineOf(e.Source) is not { } line || line.Host is null && line.Group is null) return;
            // Said now: the press on one of several chosen rows chooses that one alone.
            var chosen = Chosen;
            _was = [.. _list.Selection.SelectedItems.OfType<Line>().Select(l => (l.Id, l.Under))];
            _press = (e.GetPosition(_list), line.Host is { } host ? chosen.Contains(host.Id) ? chosen : [host.Id] : [], line.Group?.Id);
        }, RoutingStrategies.Tunnel);
        _list.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (_press is not { } press) return;
            if (!e.GetCurrentPoint(_list).Properties.IsLeftButtonPressed) { EndDrag(); return; }
            var at = e.GetPosition(_list);
            if (!_dragging && Math.Abs(at.X - press.At.X) + Math.Abs(at.Y - press.At.Y) < 8) return;
            if (!_dragging) ShowCarried(press.Hosts, press.Group);
            _dragging = true;
            e.Pointer.Capture(_list);
            _held = e.Pointer;
            Over(at);
        }, handledEventsToo: true);
        _list.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (_dragging && _press is { } press && Target(e.GetPosition(_list), press) is { } target)
            {
                // What moves stays chosen.
                _was = [];
                Drop(press.Hosts, press.Group, target.Into);
                EndDrag(keep: true);
            }
            else EndDrag();
        }, handledEventsToo: true);
        _list.PointerCaptureLost += (_, _) => EndDrag();
        _list.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape || !_dragging) return;
            EndDrag();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        var more = Look.IconButton(Look.MoreIcon, "更多", () => { });
        more.Flyout = Menu(("新增群組…", () => window.Edit((Group?)null)), ("帳號…", window.ShowAccounts), ("常用指令…", window.ShowSnippets), ("匯入主機…", () => window.AddMany(from: ManyWindow.From.File)), ("匯出清單…", window.ExportHosts), ("在多台執行指令…", () => window.RunCommands(null)), ("新增規則群組…", () => window.EditRule(null)), ("試用結果…", window.ShowTrial));
        var undo = new MenuItem();
        undo.Click += async (_, _) => await ListCommands.TakeBack(window);
        var menu = (MenuFlyout)more.Flyout;
        menu.Items.Insert(0, undo);
        menu.Opening += (_, _) => (undo.Header, undo.IsEnabled) = (window.Book.Undo.Last is { } step ? $"復原：{step.Name}…" : "復原", window.Book.Undo.Can);
        DockPanel.SetDock(more, Dock.Right);
        var add = new Button { Content = Look.Row(6, Look.Icon(Look.PlusIcon), Look.Text("新增主機")), Classes = { "bar" }, HorizontalAlignment = HorizontalAlignment.Left };
        Guid? Picked() => (_list.SelectedItem as Line)?.Group?.Id ?? (_list.SelectedItem as Line)?.Host?.Group;
        add.Click += async (_, _) => await window.Edit((Host?)null, Picked());
        var many = new Button { Content = Look.Text("多台…"), Classes = { "bar" } };
        Avalonia.Automation.AutomationProperties.SetName(many, "加入多台主機");
        ToolTip.SetTip(many, "加入多台主機");
        many.Click += async (_, _) => await window.AddMany(Picked());
        DockPanel.SetDock(add, Dock.Left);
        var bottom = new Border { Padding = new Thickness(8, 5), BorderBrush = Look.Line, BorderThickness = new Thickness(0, 1, 0, 0), Child = new DockPanel { Children = { more, add, many }, LastChildFill = false } };
        (_bottom, _buttons) = (bottom, bottom.Child!);
        _top.HorizontalAlignment = HorizontalAlignment.Center;
        _top.Height = 30;
        DockPanel.SetDock(find, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Child = new DockPanel { Children = { find, bottom, _list } };

        window.Book.Changed += Fill;
        window.TabsChanged += () =>
        {
            // A host can have a tab for its files too. Either connection makes it one that this program is connected to.
            var states = window.Tabs.GroupBy(t => t.Host.Id).ToDictionary(g => g.Key, g => g.Any(t => t.State == TabState.Connected) ? TabState.Connected : g.First().State);
            var same = states.Count == _states.Count && states.All(s => _states.TryGetValue(s.Key, out var old) && old == s.Value);
            if (!same) { _states = states; Fill(); }
            // Several that are chosen stay chosen, until the person goes to another tab.
            var moved = _followed != window.Current;
            _followed = window.Current;
            if (window.Current is { } tab && (moved || _list.SelectedItems?.Count <= 1) && (_list.SelectedItem as Line)?.Host?.Id != tab.Host.Id) _list.SelectedItem = (_list.ItemsSource as List<Line>)?.FirstOrDefault(l => l.Host?.Id == tab.Host.Id);
        };
        Fill();
    }

    private void Fill()
    {
        var now = _window.Book.Now;
        var count = now.Hosts.Count == 0 ? "搜尋主機" : $"搜尋 {now.Hosts.Count} 台主機";
        // While something is dragged the hint says what; a change of the list does not take that away.
        if (_dragging) (_said, _hint.Text) = (count, _carrying);
        else _hint.Text = count;
        var lines = new List<Line>();
        Section(Favorites, "常用", now.Hosts.Where(h => h.Favorite).ToArray());
        // These three start shut, so that the groups stay where they are when something is added to one of them.
        Section(Recents, "最近使用", [.. now.RecentHosts().Take(RecentShown).Select(r => r.Host)], shutAtFirst: true);
        var tagged = now.Hosts.SelectMany(h => h.Tags.Select(t => (Tag: t, Host: h))).GroupBy(t => t.Tag, t => t.Host, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.CurrentCulture).ToArray();
        Folder(Tagged, "標籤", tagged.Select(t => (_tags.TryGetValue(t.Key, out var id) ? id : _tags[t.Key] = Guid.NewGuid(), t.Key, t.ToArray())).ToArray());
        Folder(Ruled, "規則群組", now.SmartGroups.Select(s => (s.Id, s.Name, now.Matching(s).ToArray())).Where(s => s.Item3.Length > 0).ToArray());
        var hosts = now.Hosts.ToLookup(h => h.Group);
        var inner = now.Groups.ToLookup(g => g.Parent);
        var known = now.Groups.Select(g => g.Id).ToHashSet();
        var seen = new HashSet<Guid>();
        foreach (var group in inner[null]) Under(group, 0);
        Section(Loose, "不分組", now.Hosts.Where(h => h.Group is not { } g || !known.Contains(g)).ToArray());

        var selected = _list.SelectedItems?.OfType<Line>().Select(l => (l.Id, l.Under)).ToHashSet() ?? [];
        _list.ItemsSource = lines;
        _list.Selection.BeginBatchUpdate();
        _list.Selection.Clear();
        // A row that has gone, by a move for example, is chosen where it is now.
        var there = lines.Select(l => (l.Id, l.Under)).ToHashSet();
        var moved = selected.Where(s => !there.Contains(s)).Select(s => s.Id).ToHashSet();
        for (var i = 0; i < lines.Count; i++)
            if (selected.Contains((lines[i].Id, lines[i].Under)) || lines[i].Under == default && moved.Contains(lines[i].Id)) _list.Selection.Select(i);
        _list.Selection.EndBatchUpdate();

        void Section(Guid id, string title, Host[] members, bool shutAtFirst = false, int depth = 0)
        {
            if (members.Length == 0) return;
            if (_met.Add(id) && shutAtFirst) _shut.Add(id);
            var open = !_shut.Contains(id);
            lines.Add(new Line(id, depth, null, null, title, members.Length, Place.None, open) { Under = depth == 0 ? default : id });
            if (open) foreach (var host in members) lines.Add(new Line(host.Id, depth + 1, null, host, host.Name, 0, now.PlaceOf(host), false) { Under = id });
        }

        void Folder(Guid id, string title, (Guid Id, string Name, Host[] Members)[] inside)
        {
            if (inside.Length == 0) return;
            if (_met.Add(id)) _shut.Add(id);
            var open = !_shut.Contains(id);
            lines.Add(new Line(id, 0, null, null, title, inside.Length, Place.None, open));
            if (open) foreach (var (one, name, members) in inside) Section(one, name, members, shutAtFirst: true, depth: 1);
        }

        int Under(Group group, int depth)
        {
            if (!seen.Add(group.Id)) return 0;
            var at = lines.Count;
            var open = !_shut.Contains(group.Id);
            var place = now.PlaceOf(new Host { Id = Guid.Empty, Name = "", Address = "", Group = group.Id });
            lines.Add(null!);
            var count = 0;
            foreach (var one in inner[group.Id]) count += Under(one, depth + 1);
            foreach (var host in hosts[group.Id]) { lines.Add(new Line(host.Id, depth + 1, null, host, host.Name, 0, place, false)); count++; }
            if (!open) lines.RemoveRange(at + 1, lines.Count - at - 1);
            lines[at] = new Line(group.Id, depth, group, null, group.Name, count, place, open);
            return count;
        }
    }

    private Control Show(Line line)
    {
        var row = new DockPanel { Height = 29, Margin = new Thickness(6 + line.Depth * 15, 0, 8, 0) };
        var right = Look.Text(line.Host is { } h ? Look.Name(h.Protocol) : $"{line.Count}", Look.Quiet, 11);
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);
        if (line.Host is { } host)
        {
            var connected = _states.TryGetValue(host.Id, out var state) && state == TabState.Connected;
            row.Children.Add(Look.Row(9, new Ellipse { Width = 7, Height = 7, Fill = connected ? Look.Of(Place.Development) : null, Stroke = connected ? null : Look.Line, StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Center }, Look.Text(line.Title)));
            ToolTip.SetTip(row, $"{host.Address}{(host.Note.Length > 0 ? "\n" + host.Note : "")}");
        }
        else row.Children.Add(Look.Row(7, Look.Icon(line.Open ? Look.DownIcon : Look.RightIcon, 12, Look.Quiet), Look.Square(line.Place), Look.Text(line.Title, weight: FontWeight.SemiBold)));
        var area = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(5), Child = row };
        area.Tapped += (_, e) =>
        {
            // With Ctrl or Shift the click only chooses.
            if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Meta)) != 0) return;
            if (line.Host is null) Use(line);
            else if (_window.TabOf(line.Host) is { } tab) _window.Select(tab);
        };
        area.DoubleTapped += (_, _) => { if (line.Host is not null) Use(line); };
        return area;
    }

    /// <summary>Where letting go would put what is dragged, or null where it would do nothing.</summary>
    private (Guid? Into, Control? Row)? Target(Point at, (Point At, IReadOnlyList<Guid> Hosts, Guid? Group) press)
    {
        // The top is asked for on purpose: on its own strip, on 「不分組」, or below the last row. Any other miss does nothing.
        var onStrip = _list.TranslatePoint(at, _bottom) is { } there && new Rect(_bottom.Bounds.Size).Contains(there);
        if (!onStrip && (at.X < 0 || at.Y < 0 || at.X > _list.Bounds.Width || at.Y > _list.Bounds.Height)) return null;
        var hit = onStrip ? null : _list.InputHitTest(at) as Visual;
        var row = hit?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (!onStrip && row is null)
        {
            if (hit?.FindAncestorOfType<Avalonia.Controls.Primitives.ScrollBar>(includeSelf: true) is not null) return null;
            if (_list.ContainerFromIndex(_list.ItemCount - 1) is not { } last || last.TranslatePoint(new Point(0, last.Bounds.Height), _list) is not { } end || at.Y <= end.Y) return null;
        }
        Guid? into = null;
        if (row?.DataContext is Line line)
        {
            if (line.Under != default || line.Id is var id && (id == Favorites || id == Recents || id == Tagged || id == Ruled)) return null;
            into = line.Group?.Id ?? line.Host?.Group;
        }
        var now = _window.Book.Now;
        var may = press.Group is { } group
            ? now.MayMoveGroup(group, into) && now.Groups.FirstOrDefault(g => g.Id == group)?.Parent != into
            : now.Hosts.Any(h => press.Hosts.Contains(h.Id) && h.Group != into);
        return may ? (into, row) : null;
    }

    private void Over(Point at)
    {
        // Near an edge the list goes on, so that a group out of sight can be reached.
        if (_list.Scroll is { } scroll && (at.Y < 24 || at.Y > _list.Bounds.Height - 24))
            scroll.Offset = scroll.Offset.WithY(scroll.Offset.Y + (at.Y < 24 ? -20 : 20));
        var target = _press is { } press ? Target(at, press) : null;
        Mark(target?.Row?.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Child is DockPanel));
        _bottom.Background = target is { Row: null } ? Look.Line : null;
        _list.Cursor = new Cursor(target is null ? StandardCursorType.No : StandardCursorType.DragMove);
    }

    private void Mark(Border? row)
    {
        if (_marked is not null) _marked.Background = Brushes.Transparent;
        _marked = row;
        if (row is null) return;
        row.Background = Look.Line;
    }

    /// <summary>All that will move is shown as chosen, and said in words, while it is dragged.</summary>
    private void ShowCarried(IReadOnlyList<Guid> hosts, Guid? group)
    {
        Choose(l => l.Host is { } h ? hosts.Contains(h.Id) : l.Group is { } g && g.Id == group);
        _said = _hint.Text;
        _hint.Text = _carrying = group is null ? $"搬移 {hosts.Count} 台（Esc 取消）" : "搬移群組（Esc 取消）";
        _bottom.Child = _top;
    }

    private void Choose(Func<Line, bool> which)
    {
        if (_list.ItemsSource is not List<Line> lines) return;
        _list.Selection.BeginBatchUpdate();
        _list.Selection.Clear();
        for (var i = 0; i < lines.Count; i++)
            if (which(lines[i])) _list.Selection.Select(i);
        _list.Selection.EndBatchUpdate();
    }

    private void EndDrag(bool keep = false)
    {
        if (_dragging)
        {
            (_bottom.Child, _bottom.Background) = (_buttons, null);
            if (_said is { } said && !keep) _hint.Text = said;
            var was = _was;
            if (!keep) Choose(l => was.Contains((l.Id, l.Under)));
            _said = null;
        }
        var held = _held;
        (_press, _dragging, _held) = (null, false, null);
        held?.Capture(null);
        Mark(null);
        _list.Cursor = Cursor.Default;
    }

    internal void Drop(IReadOnlyList<Guid> hosts, Guid? group, Guid? into) =>
        _ = _window.Change(() => _window.Book.Step(group is null ? $"搬移 {hosts.Count} 台主機" : "搬移群組", i => i.Moved(hosts, group is { } id ? [id] : [], into)));

    /// <summary>The row of a host or a group, not the one among the favorites; -1 when it is not shown.</summary>
    internal int RowOf(Guid id) => (_list.ItemsSource as List<Line>)?.FindIndex(l => l.Id == id && l.Under == default) ?? -1;

    private static Line? LineOf(object? source) => (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as Line;

    /// <summary>The hosts that are chosen, each once, in the order of the list.</summary>
    internal IReadOnlyList<Guid> Chosen => [.. (_list.Selection.SelectedItems.OfType<Line>()).Select(l => l.Host?.Id).OfType<Guid>().Distinct()];

    private MenuFlyout? MenuFor(Line line)
    {
        var chosen = Chosen;
        if (line.Host is { } target && chosen.Count > 1 && chosen.Contains(target.Id))
            return WithCommands(_window.SshAmong(chosen), "執行指令…", Menu(($"搬到群組…（{chosen.Count} 台）", () => ListCommands.Move(_window, chosen)), ("加上標籤…", () => ListCommands.Tag(_window, chosen, add: true)), ("移除標籤…", () => ListCommands.Tag(_window, chosen, add: false)),
                ("放進常用", () => ListCommands.Set(_window, chosen, favorite: true)), ("移出常用", () => ListCommands.Set(_window, chosen, favorite: false)),
                ($"刪除 {chosen.Count} 台…", () => ListCommands.Delete(_window, chosen))));
        if (line.Host is { } host)
            return Menu([("連線", () => { _window.Open(Latest(host)); return Task.CompletedTask; }),
                .. host.Protocol is Protocol.Rdp or Protocol.Ssh ? new (string, Func<Task>)[] { ("用其他帳號連線…", () => _window.OpenAs(Latest(host))) } : [],
                .. host.Protocol == Protocol.Ssh ? new (string, Func<Task>)[] { ("傳送檔案", () => { _window.OpenFiles(Latest(host), another: false); return Task.CompletedTask; }) } : [],
                (host.Favorite ? "移出常用" : "放進常用", () => ListCommands.Set(_window, [host.Id], !host.Favorite)), ("編輯…", () => _window.Edit(Latest(host))),
                .. host.Protocol is Protocol.Rdp or Protocol.Ssh ? new (string, Func<Task>)[] { ("連線設定…", () => _window.EditOptions(Latest(host))) } : [],
                ("搬到群組…", () => ListCommands.Move(_window, [host.Id])), ("加上標籤…", () => ListCommands.Tag(_window, [host.Id], add: true)), ("移除標籤…", () => ListCommands.Tag(_window, [host.Id], add: false)), ("刪除…", () => _window.Remove(host))]);
        if (line.Host is null && _window.Book.Now.SmartGroups.FirstOrDefault(r => r.Id == line.Id) is { } rule)
            return Menu(("編輯規則…", () => _window.EditRule(rule)));
        if (line.Group is { } group)
            return WithCommands(_window.SshInside(group.Id), "在這個群組執行指令…", Menu(("在這裡新增主機…", () => _window.Edit((Host?)null, group.Id)), ("在這裡加入多台主機…", () => _window.AddMany(group.Id)), ("在這裡新增群組…", () => _window.Edit((Group?)null, group.Id)), ("編輯…", () => _window.Edit(group)), ("連線設定…", () => _window.EditOptions(group)), ("搬到群組…", () => ListCommands.Move(_window, [], group.Id)), ("刪除…", () => _window.Remove(group))));
        return null;
    }

    private Host Latest(Host host) => _window.Book.Now.Hosts.FirstOrDefault(h => h.Id == host.Id) ?? host;

    private void Use(Line line)
    {
        if (line.Host is { } host) { _window.Open(Latest(host)); return; }
        if (!_shut.Remove(line.Id)) _shut.Add(line.Id);
        Fill();
    }

    private MenuFlyout WithCommands(IReadOnlyList<Guid> hosts, string name, MenuFlyout menu)
    {
        if (hosts.Count == 0) return menu;
        var item = new MenuItem { Header = $"{name}（SSH {hosts.Count} 台）" };
        item.Click += async (_, _) => await _window.RunCommands(hosts);
        menu.Items.Insert(0, item);
        return menu;
    }

    private static MenuFlyout Menu(params (string Name, Func<Task> Do)[] items)
    {
        var menu = new MenuFlyout();
        foreach (var (name, act) in items)
        {
            var item = new MenuItem { Header = name };
            item.Click += async (_, _) => await act();
            menu.Items.Add(item);
        }
        return menu;
    }
}
