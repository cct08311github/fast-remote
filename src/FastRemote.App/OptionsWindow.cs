using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FastRemote.Core;
using FastRemote.Terminal;

namespace FastRemote.App;

/// <summary>
/// "連線設定" of a host or a group. The first entry takes the value from above, the others set it here. With drives each
/// letter has its own check box. Beside the option stands who says the value in force. Nothing is written before "儲存".
/// </summary>
internal sealed class OptionsWindow : SmallWindow
{
    // Only what the person changed, so that saving leaves the rest as it is by then.
    private readonly Dictionary<Option, OptionEdit> _edits = [];
    private readonly Inventory _now;
    private readonly HostOptions _own;
    private readonly Guid? _above;
    private readonly StackPanel _body = new() { Spacing = 8, Margin = new Thickness(0, 0, 16, 0) };
    private ComboBox? _first;

    public OptionsWindow(MainWindow main, Host host) : this(main, host.Id, false) { }

    public OptionsWindow(MainWindow main, Group group) : this(main, group.Id, true) { }

    private OptionsWindow(MainWindow main, Guid id, bool isGroup)
    {
        var book = main.Book;
        _now = book.Now;
        var host = isGroup ? null : _now.Hosts.FirstOrDefault(h => h.Id == id);
        var group = isGroup ? _now.Groups.FirstOrDefault(g => g.Id == id) : null;
        (_own, _above) = ((isGroup ? group?.Options : host?.Options) ?? new HostOptions(), isGroup ? group?.Parent : host?.Group);

        static string OnOff(bool value) => value ? "開" : "關";
        bool[] both = [true, false];

        // A group can have hosts of all three kinds. VNC only shares plain text on an explicit request.
        var forDesktop = isGroup || host?.Protocol == Protocol.Rdp;
        var forTerminal = isGroup || host?.Protocol == Protocol.Ssh;
        if (forDesktop)
        {
            Section("畫面");
            var size = default(Control);
            Add(Option.Screen, "遠端畫面大小", s => s.Screen, (o, v) => o with { Screen = v }, [ScreenMode.FollowWindow, ScreenMode.Fixed],
                v => v == ScreenMode.Fixed ? "固定大小" : "跟著視窗調整", changed: v => size!.IsEnabled = v == ScreenMode.Fixed);
            size = Add(Option.Size, "固定的寬 × 高", s => s.Size, (o, v) => o with { Size = v },
                [new(1280, 720), new(1366, 768), new(1600, 900), new(1920, 1080), new(2560, 1440), new(3840, 2160)], v => $"{v.Width} × {v.Height}");
            size.IsEnabled = Current(Option.Screen, s => s.Screen).Value == ScreenMode.Fixed;
            Add(Option.Scaling, "文字與圖示大小", s => s.Scaling is var x ? new Setting<int>(x.Value ?? 0, x.Layer, x.Group) : default, (o, v) => o with { Scaling = v },
                [0, 100, 125, 150, 175, 200, 250, 300], v => v == 0 ? "跟這台電腦一樣" : $"{v}%");
            Add(Option.ColorDepth, "色彩", s => s.ColorDepth, (o, v) => o with { ColorDepth = v }, [16, 24, 32],
                v => v switch { 16 => "16 位元，較省頻寬", 32 => "32 位元，顏色最完整", _ => $"{v} 位元" });
            Add(Option.SmartSizing, "放不下時縮小畫面", s => s.SmartSizing, (o, v) => o with { SmartSizing = v }, both, OnOff);

            Section("聲音");
            Add(Option.Sound, "遠端的聲音", s => s.Sound, (o, v) => o with { Sound = v }, [Sound.Here, Sound.There, Sound.Off],
                v => v switch { Sound.Here => "在這台電腦播放", Sound.There => "在遠端電腦播放", _ => "不播放" });

            Section("分享本機資源", "哪裡都沒有設定時，只分享剪貼簿。只分享給您信任的主機。");
            Add(Option.Clipboard, "剪貼簿", s => s.Clipboard, (o, v) => o with { Clipboard = v }, both, OnOff, "遠端電腦可以讀到您在這台電腦複製的內容，也能放內容進來。");
            Add(Option.Printers, "印表機", s => s.Printers, (o, v) => o with { Printers = v }, both, OnOff, "遠端電腦可以用這台電腦的印表機列印。");
            Add(Option.SerialPorts, "序列埠", s => s.SerialPorts, (o, v) => o with { SerialPorts = v }, both, OnOff, "遠端電腦可以和接在序列埠上的裝置收送資料。");
            Add(Option.SmartCards, "智慧卡", s => s.SmartCards, (o, v) => o with { SmartCards = v }, both, OnOff, "遠端電腦可以使用插在這台電腦的智慧卡，例如用來登入或簽章。");

            Drives();

            Section("效能", "關掉這些，慢的網路上會比較順。畫面快取只放在記憶體，不寫入磁碟。");
            Add(Option.Wallpaper, "桌面背景圖", s => s.Wallpaper, (o, v) => o with { Wallpaper = v }, both, OnOff);
            Add(Option.Themes, "視窗佈景樣式", s => s.Themes, (o, v) => o with { Themes = v }, both, OnOff);
            Add(Option.DragContents, "拖曳時顯示視窗內容", s => s.DragContents, (o, v) => o with { DragContents = v }, both, OnOff);
            Add(Option.MenuAnimation, "選單動畫", s => s.MenuAnimation, (o, v) => o with { MenuAnimation = v }, both, OnOff);

            Section("進階");
            Add(Option.Reconnect, "斷線後自動重連", s => s.Reconnect, (o, v) => o with { Reconnect = v }, both, OnOff,
                "只在已用儲存的帳號登入後，遇上網路中斷或主機重開時等候。最多等十分鐘，登入被拒就停止。");
            Add(Option.AdminSession, "管理工作階段", s => s.AdminSession, (o, v) => o with { AdminSession = v }, both, OnOff, "用於伺服器維護；在遠端桌面工作階段主機上，時區與隨插即用裝置轉向等功能會停用。");
        }
        if (host?.Protocol == Protocol.Vnc)
        {
            Section("分享文字", "關閉會立刻停止交換文字。重新開啟後，下次連線才可使用。");
            Add(Option.Clipboard, "剪貼簿", s => s.Clipboard, (o, v) => o with { Clipboard = v }, both, OnOff,
                "只在按下按鈕時收送純文字。標準 VNC 剪貼簿支援 Latin-1，不支援中文。");
        }
        if (forTerminal) Terminal();

        var name = host?.Name ?? group?.Name ?? "";
        var top = Look.Column(4, new TextBlock { Text = $"{name} 的連線設定", FontSize = 16, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
            Look.Paragraph(isGroup ? "群組裡沒有自己設定的主機與群組都沿用這裡。「終端機」用在 SSH，「剪貼簿」適用於 RDP 和 VNC，其他用在 RDP。" : "「沿用」表示跟著群組或預設值。", Look.Quiet));
        var connected = main.Tabs.Any(t => t.State != TabState.Ended && t.Host.Protocol == Protocol.Rdp
            && (isGroup ? _now.GroupsOf(_now.Hosts.FirstOrDefault(h => h.Id == t.Host.Id) ?? t.Host).Any(g => g.Id == id) : t.Host.Id == id));
        if (connected) top.Children.Add(Look.Paragraph(isGroup ? "目前有遠端桌面正在連線。它的改動從下一次連線起生效。" : "目前正在連線。改動從下一次連線起生效。"));

        var area = main.Screens.ScreenFromWindow(main) ?? main.Screens.Primary;
        var height = area is null ? 520 : Math.Clamp(area.WorkingArea.Height / area.Scaling - 240, 240, 520);
        var good = Look.Button("儲存", () =>
        {
            if (_edits.Count == 0) { Close(); return; }
            if (isGroup ? book.Now.Groups.All(g => g.Id != id) : book.Now.Hosts.All(h => h.Id != id)) { Say(isGroup ? "這個群組已經刪除。" : "這台主機已經從清單刪除。"); return; }
            OptionEdit[] edits = [.. _edits.Values];
            if (Try(() => book.Change(i => isGroup ? i.WithGroupOptions(id, edits) : i.WithHostOptions(id, edits)))) Close();
        }, "primary");
        good.IsDefault = true;
        Fill("連線設定", 640, Look.Column(12, top, new ScrollViewer { MaxHeight = height, Content = _body }), Look.Button("取消", Close), good);
        Opened += (_, _) => _first?.Focus();
    }

    private void Drives()
    {
        var now = Current(Option.Drives, s => s.Drives);
        var inherited = _now.SettingsInside(_above, _own.Without(Option.Drives)).Drives;
        var own = now.Layer == Layer.Host;
        var mode = new ComboBox
        {
            ItemsSource = new[] { "沿用", "關閉", "逐一選擇" },
            SelectedIndex = !own ? 0 : now.Value.Length == 0 ? 1 : 2,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        Avalonia.Automation.AutomationProperties.SetName(mode, "磁碟分享");
        var source = Look.Text("", size: 12);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("150,*,150"), ColumnSpacing = 12 };
        Grid.SetColumn(mode, 1);
        Grid.SetColumn(source, 2);
        row.Children.AddRange([Look.Text("磁碟分享"), mode, source]);
        var choices = new WrapPanel { Margin = new Thickness(162, 0, 0, 0) };
        var selected = Small("");
        selected.Margin = choices.Margin;
        // The list may also be opened on another computer. Keep a saved letter even when it is absent here.
        // Do not open the volumes or ask a mapped drive for a label.
        var letters = new List<(char Letter, CheckBox Box)>();
        var present = new HashSet<char>();
        try
        {
            foreach (var root in Environment.GetLogicalDrives())
                if (root.Length >= 2 && root[1] == ':' && char.IsAsciiLetter(root[0])) present.Add(char.ToUpperInvariant(root[0]));
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
        foreach (var letter in present.Concat(now.Value).Concat(inherited.Value).Distinct().Order())
        {
            var box = new CheckBox
            {
                Content = present.Contains(letter) ? $"{letter}:" : $"{letter}:（未掛載）",
                IsChecked = own && now.Value.Contains(letter), MinWidth = 68,
            };
            letters.Add((letter, box));
            choices.Children.Add(box);
            box.IsCheckedChanged += (_, _) => Show();
        }
        var note = Small("遠端電腦可以讀寫勾選的磁碟。代號相同時可能是另一個磁碟，連線前請核對。連線後插入的磁碟不會自動分享。");
        note.Margin = choices.Margin;
        _body.Children.Add(Look.Column(3, row, choices, selected, note));
        mode.SelectionChanged += (_, _) => Show();
        Show();

        void Show()
        {
            if (mode.SelectedIndex < 0) return;
            var here = mode.SelectedIndex != 0;
            choices.IsVisible = mode.SelectedIndex == 2;
            var value = !here ? inherited.Value : choices.IsVisible ? string.Concat(letters.Where(item => item.Box.IsChecked == true).Select(item => item.Letter)) : "";
            selected.Text = $"磁碟分享：{SettingText.DriveNames(value)}";
            if (choices.IsVisible && letters.Count == 0) selected.Text += "（目前找不到磁碟）";
            source.Text = here ? SettingText.Source(Layer.Host, null) : SettingText.Source(inherited.Layer, inherited.Group);
            (source.Foreground, source.FontWeight) = here ? (Look.Ink, FontWeight.SemiBold) : (Look.Quiet, FontWeight.Normal);
            ToolTip.SetTip(source, source.Text);
            Avalonia.Automation.AutomationProperties.SetHelpText(mode, $"{source.Text}。{selected.Text}");
            if (here == own && (!here || value == now.Value)) _edits.Remove(Option.Drives);
            else _edits[Option.Drives] = here ? o => o with { Drives = value } : o => o.Without(Option.Drives) ?? new HostOptions();
        }
    }

    private void Terminal()
    {
        Section("終端機", "只用在 SSH。儲存後，開著的分頁立刻改變。");
        var (family, size, scheme) = (Current(Option.FontFamily, s => s.FontFamily).Value, Current(Option.FontSize, s => s.FontSize).Value, Current(Option.ColorScheme, s => s.ColorScheme).Value);
        var sample = new TextBlock { TextWrapping = TextWrapping.NoWrap };
        var paper = new Border { CornerRadius = new CornerRadius(5), Padding = new Thickness(12, 8), Margin = new Thickness(162, 0, 162, 0), Child = sample, BorderBrush = Look.Line, BorderThickness = new Thickness(1), ClipToBounds = true };
        void Preview()
        {
            var colors = ColorScheme.Named(scheme);
            Avalonia.Controls.Documents.Run Part(string text, int? color = null) => new(text) { Foreground = Look.Rgb(color is { } c ? colors.Colors[c] : colors.Front) };
            (paper.Background, sample.FontFamily, sample.FontSize) = (Look.Rgb(colors.Back), TerminalLooks.Family(family), size);
            sample.Inlines = [Part("ops@web01", 10), Part(":"), Part("~", 12), Part("$ ls 報表\n"), Part("正常 ", 2), Part("警告 ", 3), Part("錯誤 ", 1), Part("連結 ", 6), Part("封存", 5)];
        }
        string Font(string name) => name is "" or "auto" ? "自動" : TerminalLooks.CanUse(name) ? name : $"{name}（這台電腦不能用，改用自動）";
        Add(Option.FontFamily, "字型", s => s.FontFamily, (o, v) => o with { FontFamily = v }, ["auto", .. TerminalLooks.Fonts], Font, changed: v => { family = v; Preview(); });
        Add(Option.FontSize, "字型大小", s => s.FontSize, (o, v) => o with { FontSize = v }, [10, 11, 12, 13, 14, 15, 16, 18, 20, 24], v => $"{v}", changed: v => { size = v; Preview(); });
        Add(Option.ColorScheme, "配色", s => s.ColorScheme, (o, v) => o with { ColorScheme = v }, [.. ColorScheme.All.Select(c => c.Name)],
            v => ColorScheme.All.FirstOrDefault(c => c.Name == v)?.Label ?? $"{v}（不認得，使用預設）", changed: v => { scheme = v; Preview(); });
        Preview();
        _body.Children.Add(paper);
    }

    private Setting<T> Current<T>(Option option, Func<Settings, Setting<T>> read) => read(_now.SettingsInside(_above, _own));

    private void Section(string title, string? note = null)
    {
        _body.Children.Add(new Border
        {
            BorderBrush = Look.Line, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, _body.Children.Count == 0 ? 0 : 10, 0, 4),
            Child = Look.Text(title, weight: FontWeight.SemiBold),
        });
        if (note is not null) _body.Children.Add(Small(note));
    }

    private static TextBlock Small(string text) => new() { Text = text, Foreground = Look.Quiet, FontSize = 12, TextWrapping = TextWrapping.Wrap };

    private Control Add<T>(Option option, string name, Func<Settings, Setting<T>> read, Func<HostOptions, T, HostOptions> write, T[] offered, Func<T, string> say,
        string? hint = null, Action<T>? changed = null)
    {
        var now = Current(option, read);
        // What counts when nothing is set here.
        var inherited = read(_now.SettingsInside(_above, _own.Without(option)));
        var isSet = now.Layer == Layer.Host;
        // A value from a file or an import can be one that is not offered. It stays what it is.
        var values = offered.ToList();
        foreach (var value in new[] { inherited.Value, now.Value })
            if (!values.Contains(value) && (isSet || inherited.Layer != Layer.BuiltIn)) values.Add(value);

        var list = new ComboBox
        {
            ItemsSource = new[] { $"沿用（{say(inherited.Value)}）" }.Concat(values.Select(say)).ToArray(),
            SelectedIndex = isSet ? 1 + values.IndexOf(now.Value) : 0, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        Avalonia.Automation.AutomationProperties.SetName(list, name);
        var source = Look.Text("", size: 12);
        void Show()
        {
            var here = list.SelectedIndex > 0;
            source.Text = here ? SettingText.Source(Layer.Host, null) : SettingText.Source(inherited.Layer, inherited.Group);
            (source.Foreground, source.FontWeight) = here ? (Look.Ink, FontWeight.SemiBold) : (Look.Quiet, FontWeight.Normal);
            ToolTip.SetTip(source, source.Text);
            Avalonia.Automation.AutomationProperties.SetHelpText(list, source.Text);
        }
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex < 0) return;
            var here = list.SelectedIndex > 0;
            var value = here ? values[list.SelectedIndex - 1] : inherited.Value;
            if (here == isSet && (!here || EqualityComparer<T>.Default.Equals(value, now.Value))) _edits.Remove(option);
            else _edits[option] = here ? own => write(own, value) : own => own.Without(option) ?? new HostOptions();
            Show();
            changed?.Invoke(value);
        };
        Show();
        _first ??= list;

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("150,*,150"), ColumnSpacing = 12 };
        var label = Look.Text(name);
        Grid.SetColumn(list, 1);
        Grid.SetColumn(source, 2);
        row.Children.AddRange([label, list, source]);
        if (hint is null) { _body.Children.Add(row); return row; }
        var note = Small(hint);
        note.Margin = new Thickness(162, 0, 0, 0);
        var both = Look.Column(2, row, note);
        _body.Children.Add(both);
        return both;
    }
}
