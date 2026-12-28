using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>Asks about every name that is taken at the target, all in one window. Closing it means that nothing is transferred.</summary>
internal sealed class ConflictWindow : SmallWindow
{
    private static readonly (string Name, Choice Value)[] Choices = [("略過", Core.Choice.Skip), ("覆寫", Core.Choice.Replace), ("兩個都留", Core.Choice.KeepBoth)];

    private readonly Conflicts _conflicts;
    private readonly ListBox _list = new() { Height = 200, Background = Look.Card, BorderBrush = Look.Line, BorderThickness = new Thickness(1), Padding = new Thickness(4) };
    private readonly Button _start;
    private bool _yes;

    private ConflictWindow(Conflicts conflicts, string? note, bool isUpload)
    {
        _conflicts = conflicts;
        var since = System.Diagnostics.Stopwatch.StartNew();
        _start = Look.Button(conflicts.StartText, () =>
        {
            // It can come up while the person is typing or clicking somewhere else.
            if (QuestionRule.IsTooSoon(since.ElapsedMilliseconds)) return;
            _yes = true;
            Close();
        }, "primary");
        var cancel = Look.Button("取消", Close);
        _list.ItemTemplate = new FuncDataTemplate<Conflict>((conflict, _) => conflict is null ? null : Row(conflict));
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        _list.ItemsSource = conflicts.Items;

        var all = Look.Row(8, Look.Text("全部：", Look.Quiet));
        foreach (var (name, value) in Choices)
        {
            var button = Look.Button(name, () =>
            {
                conflicts.All(value);
                _list.ItemsSource = null;
                _list.ItemsSource = conflicts.Items;
                Count();
            });
            button.Height = 26;
            all.Children.Add(button);
        }
        var body = Look.Column(10, Look.Text($"目的地已有 {conflicts.Items.Count} 個同名檔案", size: 16, weight: FontWeight.SemiBold));
        if (note is not null) body.Children.Add(Look.Paragraph(note, Look.Danger));
        if (isUpload) body.Children.Add(Look.Paragraph("覆寫會沿用原檔的擁有者與基本權限；另外設定的存取清單（ACL）不會保留。", Look.Ink));
        body.Children.Add(all);
        body.Children.Add(_list);
        Fill("傳送檔案", 560, body, cancel, _start);
        Opened += (_, _) => { since.Restart(); cancel.Focus(); };
    }

    public static async Task<bool> Ask(Window owner, Conflicts conflicts, string? note, bool isUpload)
    {
        var window = new ConflictWindow(conflicts, note, isUpload);
        await window.ShowDialog(owner);
        return window._yes;
    }

    private void Count()
    {
        _start.Content = _conflicts.StartText;
        _start.Classes.Set("primary", _conflicts.Replacing == 0);
        _start.Classes.Set("danger", _conflicts.Replacing > 0);
    }

    private Control Row(Conflict conflict)
    {
        var choice = new ComboBox { ItemsSource = Choices.Select(c => c.Name).ToArray(), SelectedIndex = Array.FindIndex(Choices, c => c.Value == conflict.Choice), Width = 108, MinHeight = 0, Height = 28, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(choice, $"{conflict.Name} 的處理方式");
        choice.SelectionChanged += (_, _) =>
        {
            if (choice.SelectedIndex < 0) return;
            conflict.Choice = Choices[choice.SelectedIndex].Value;
            Count();
        };
        DockPanel.SetDock(choice, Dock.Right);
        TextBlock Side(string where, long size, DateTime time, bool newer)
        {
            var text = Look.Text($"{where}　{FileList.Size(size)}　{FileList.Time(time)}{(newer ? "　較新" : "")}", newer ? Look.Ink : Look.Quiet, 12, newer ? FontWeight.SemiBold : FontWeight.Normal);
            return text;
        }
        var name = Look.Text(conflict.Name, weight: FontWeight.SemiBold);
        var row = new DockPanel
        {
            Margin = new Thickness(8, 4, 14, 4),
            Children = { choice, Look.Column(2, name, Side("這台電腦", conflict.HereSize, conflict.HereTime, conflict.IsHereNewer), Side("主機　　", conflict.ThereSize, conflict.ThereTime, conflict.IsThereNewer)) },
        };
        ToolTip.SetTip(name, conflict.Name);
        return row;
    }
}

/// <summary>One name, for renaming and for a new folder.</summary>
internal sealed class NameWindow : SmallWindow
{
    private string? _typed;

    /// <param name="owner">The window that asks.</param>
    /// <param name="title">What is asked.</param>
    /// <param name="now">The name as it is, or nothing.</param>
    /// <param name="problem">Why a name cannot be used, or null.</param>
    /// <param name="warning">What the person is to see before saying yes, or null.</param>
    public static async Task<string?> Ask(Window owner, string title, string now, Func<string, string?> problem, string? warning = null)
    {
        var window = new NameWindow();
        var shown = FileNames.Shown(now);
        var box = MarkedCopy.Watch(new TextBox { Text = shown, MaxLength = Math.Max(255, shown.Length) });
        var good = Look.Button("確定", () =>
        {
            // Left as it was offered, it is the name itself.
            var name = FileNames.Meant(box.Text ?? "", now);
            if ((name != now || now.Length == 0) && problem(name) is { } why) { window.Say(why); return; }
            window._typed = name;
            window.Close();
        }, "primary");
        good.IsDefault = true;
        var body = Look.Column(12, Look.Text(title, size: 16, weight: FontWeight.SemiBold), Field("名稱", box));
        if (warning is not null) body.Children.Insert(1, Look.Paragraph(warning, Look.Danger));
        window.Fill("FastRemote", 420, body, Look.Button("取消", window.Close), good);
        window.Opened += (_, _) =>
        {
            box.Focus();
            // Typing replaces the name and leaves what says which kind of file it is.
            box.SelectionStart = 0;
            box.SelectionEnd = shown.LastIndexOf('.') is var dot and > 0 ? dot : shown.Length;
        };
        await window.ShowDialog(owner);
        return window._typed;
    }
}

/// <summary>Every name with what happened to it. The text can be selected and copied; it is nowhere written.</summary>
internal sealed class ListWindow : SmallWindow
{
    private const int MostShown = 2000;

    public ListWindow(string title, IReadOnlyList<string> lines)
    {
        var text = string.Join('\n', lines.Take(MostShown));
        if (lines.Count > MostShown) text += $"\n另有 {lines.Count - MostShown:N0} 行沒有顯示。";
        var box = MarkedCopy.Watch(new SelectableTextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 8), LineHeight = 19 });
        var close = Look.Button("關閉", Close, "primary");
        Fill("傳送檔案", 600, Look.Column(10, Look.Text(title, size: 16, weight: FontWeight.SemiBold),
            new Border { Background = Look.Card, BorderBrush = Look.Line, BorderThickness = new Thickness(1), Child = new ScrollViewer { Height = 260, Content = box } }), close);
        Opened += (_, _) => close.Focus();
    }
}
