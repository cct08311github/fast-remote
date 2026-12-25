using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>All hosts by group. A green dot means that this program is connected; nothing here asks the network.</summary>
internal sealed class Sidebar : Border
{
    private static readonly Guid Favorites = new("00000000-0000-0000-0000-000000000001"), Loose = new("00000000-0000-0000-0000-000000000002");

    private sealed record Line(Guid Id, int Depth, Group? Group, Host? Host, string Title, int Count, Place Place, bool Open);

    private readonly MainWindow _window;
    private readonly ListBox _list;
    private readonly TextBlock _hint = Look.Text("", Look.Quiet);
    private readonly HashSet<Guid> _shut = [];
    private Dictionary<Guid, TabState> _states = [];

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
        _list = new ListBox { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(8, 0), ItemTemplate = new FuncDataTemplate<Line>((line, _) => line is null ? null : Show(line)) };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        _list.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Enter && _list.SelectedItem is Line line) { Use(line); e.Handled = true; } }, RoutingStrategies.Tunnel);
        // Typing on the list starts a search with what was typed.
        _list.TextInput += (_, e) => { if (e.Text is { Length: > 0 } text && !text.Any(char.IsControl) && text != " ") window.Find(text); };

        var more = Look.IconButton(Look.MoreIcon, "更多", () => { });
        more.Flyout = Menu(("新增群組…", () => window.Edit((Group?)null)), ("帳號…", window.ShowAccounts), ("匯入主機…", () => window.AddMany(from: ManyWindow.From.File)), ("匯出清單…", window.ExportHosts), ("試用結果…", window.ShowTrial));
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
        DockPanel.SetDock(find, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Child = new DockPanel { Children = { find, bottom, _list } };

        window.Book.Changed += Fill;
        window.TabsChanged += () =>
        {
            var states = window.Tabs.GroupBy(t => t.Host.Id).ToDictionary(g => g.Key, g => g.First().State);
            var same = states.Count == _states.Count && states.All(s => _states.TryGetValue(s.Key, out var old) && old == s.Value);
            if (!same) { _states = states; Fill(); }
            if (window.Current is { } tab && (_list.SelectedItem as Line)?.Host?.Id != tab.Host.Id) _list.SelectedItem = (_list.ItemsSource as List<Line>)?.FirstOrDefault(l => l.Host?.Id == tab.Host.Id);
        };
        Fill();
    }

    private void Fill()
    {
        var now = _window.Book.Now;
        _hint.Text = now.Hosts.Count == 0 ? "搜尋主機" : $"搜尋 {now.Hosts.Count} 台主機";
        var lines = new List<Line>();
        Section(Favorites, "常用", now.Hosts.Where(h => h.Favorite).ToArray());
        var hosts = now.Hosts.ToLookup(h => h.Group);
        var inner = now.Groups.ToLookup(g => g.Parent);
        var known = now.Groups.Select(g => g.Id).ToHashSet();
        var seen = new HashSet<Guid>();
        foreach (var group in inner[null]) Under(group, 0);
        Section(Loose, "不分組", now.Hosts.Where(h => h.Group is not { } g || !known.Contains(g)).ToArray());

        var selected = (_list.SelectedItem as Line)?.Id;
        _list.ItemsSource = lines;
        if (selected is { } id) _list.SelectedItem = lines.FirstOrDefault(l => l.Id == id);

        void Section(Guid id, string title, Host[] members)
        {
            if (members.Length == 0) return;
            var open = !_shut.Contains(id);
            lines.Add(new Line(id, 0, null, null, title, members.Length, Place.None, open));
            if (open) foreach (var host in members) lines.Add(new Line(host.Id, 1, null, host, host.Name, 0, now.PlaceOf(host), false));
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
        var area = new Border { Background = Brushes.Transparent, Child = row };
        area.ContextFlyout = line.Host is { } target
            ? Menu([("連線", () => { _window.Open(target); return Task.CompletedTask; }), (target.Favorite ? "移出常用" : "放進常用", () => _window.Change(() => _window.Book.Put(Latest(target) with { Favorite = !target.Favorite }))), ("編輯…", () => _window.Edit(Latest(target))),
                .. target.Protocol == Protocol.Rdp ? new (string, Func<Task>)[] { ("連線設定…", () => _window.EditOptions(Latest(target))) } : [], ("刪除…", () => _window.Remove(target))])
            : line.Group is { } group ? Menu(("在這裡新增主機…", () => _window.Edit((Host?)null, group.Id)), ("在這裡加入多台主機…", () => _window.AddMany(group.Id)), ("在這裡新增群組…", () => _window.Edit((Group?)null, group.Id)), ("編輯…", () => _window.Edit(group)), ("連線設定…", () => _window.EditOptions(group)), ("刪除…", () => _window.Remove(group))) : null;
        area.Tapped += (_, _) =>
        {
            if (line.Host is null) Use(line);
            else if (_window.TabOf(line.Host) is { } tab) _window.Select(tab);
        };
        area.DoubleTapped += (_, _) => { if (line.Host is not null) Use(line); };
        return area;
    }

    private Host Latest(Host host) => _window.Book.Now.Hosts.FirstOrDefault(h => h.Id == host.Id) ?? host;

    private void Use(Line line)
    {
        if (line.Host is { } host) { _window.Open(Latest(host)); return; }
        if (!_shut.Remove(line.Id)) _shut.Add(line.Id);
        Fill();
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
