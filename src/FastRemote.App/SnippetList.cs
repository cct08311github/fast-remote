using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>The saved commands of a host, in a small list over its terminal, filtered by what is typed.</summary>
internal sealed class SnippetList : Border
{
    private readonly Func<IReadOnlyList<Snippet>> _offered;
    private readonly Action<Snippet> _choose;
    private readonly Action _edit, _close;
    private readonly TextBox _filter = new() { PlaceholderText = "用名稱或內容篩選" };
    private readonly ListBox _list = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), Focusable = false, MaxHeight = 330 };
    private readonly TextBlock _note = new() { Foreground = Look.Quiet, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 0), IsVisible = false };
    private Snippet?[] _shown = [];

    public SnippetList(Func<IReadOnlyList<Snippet>> offered, Action<Snippet> choose, Action edit, Action close)
    {
        (_offered, _choose, _edit, _close) = (offered, choose, edit, close);
        (Background, BorderBrush, BorderThickness, CornerRadius, Padding, Margin) = (Look.Card, Look.Line, new Thickness(1), new CornerRadius(8), new Thickness(8), new Thickness(8));
        (HorizontalAlignment, VerticalAlignment, IsVisible, Width) = (HorizontalAlignment.Right, VerticalAlignment.Top, false, 420);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        Avalonia.Automation.AutomationProperties.SetName(_filter, "篩選常用指令");
        Avalonia.Automation.AutomationProperties.SetName(_list, "常用指令");
        // Shrinks with a low window instead of being cut.
        var body = new DockPanel { Children = { _filter, _note, _list } };
        DockPanel.SetDock(_filter, Dock.Top);
        DockPanel.SetDock(_note, Dock.Bottom);
        _list.Margin = new Thickness(0, 6, 0, 0);
        Child = body;
        _filter.TextChanged += (_, _) => { if (IsVisible) Fill(0); };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) _close();
            else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) Choose();
            else if (e.Key is Key.Up or Key.Down && _shown.Length > 0)
            {
                _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + (e.Key == Key.Up ? -1 : 1), 0, _shown.Length - 1);
                _list.ScrollIntoView(_list.SelectedIndex);
            }
            // Away from the box is the terminal, and what is typed next would go to the server.
            else if (e.Key != Key.Tab) return;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    public void Open()
    {
        _filter.Text = "";
        Say(null);
        IsVisible = true;
        Fill(0);
        FocusBox();
    }

    public void FocusBox() => _filter.Focus();

    public void Close() => IsVisible = false;

    /// <summary>After a change of the list of hosts, which the commands are part of.</summary>
    public void Refresh()
    {
        // What was chosen stays chosen, or nothing is: an Enter on its way must not run another command.
        if (IsVisible) Fill(null);
    }

    public void Say(string? note) => (_note.Text, _note.IsVisible) = (note ?? "", note is not null);

    private void Fill(int? choose)
    {
        var (before, chosen) = (_shown, _list.SelectedIndex);
        var wanted = (_filter.Text ?? "").Trim();
        bool Has(string text) => text.Contains(wanted, StringComparison.OrdinalIgnoreCase);
        var all = _offered();
        // The last entry, without a command, opens the editor.
        _shown = [.. all.Where(s => wanted.Length == 0 || Has(s.Name) || Has(s.Text)), null];
        _list.ItemsSource = _shown.Select(Item).ToArray();
        _list.SelectedIndex = choose ?? Snippet.ChosenAfter(before, chosen, _shown);
    }

    private ListBoxItem Item(Snippet? snippet)
    {
        Control content;
        if (snippet is null) content = Look.Text("編輯常用指令…", Look.Focus);
        else
        {
            var head = new DockPanel();
            if (snippet.RunNow)
            {
                var runs = Look.Text("直接執行", Look.Danger, 11, FontWeight.SemiBold);
                runs.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(runs, Dock.Right);
                head.Children.Add(runs);
            }
            var name = Look.Text(snippet.Name, weight: FontWeight.SemiBold);
            name.HorizontalAlignment = HorizontalAlignment.Left;
            head.Children.Add(name);
            var lines = snippet.Text.Split('\n');
            var first = Look.Text(lines.Length > 1 ? $"{lines[0]}　…共 {lines.Length} 行" : lines[0], Look.Quiet, 12);
            first.FontFamily = Look.Fixed;
            first.HorizontalAlignment = HorizontalAlignment.Left;
            content = Look.Column(2, head, first);
        }
        var item = new ListBoxItem { Content = new Border { Padding = new Thickness(8, 6), Background = Brushes.Transparent, Child = content }, Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        item.Tapped += (_, _) =>
        {
            _list.SelectedItem = item;
            Choose();
        };
        Avalonia.Automation.AutomationProperties.SetName(item, snippet?.Name ?? "編輯常用指令");
        return item;
    }

    private void Choose()
    {
        if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _shown.Length) return;
        if (_shown[_list.SelectedIndex] is { } snippet) _choose(snippet);
        else _edit();
    }

#if FASTREMOTE_CHECKS
    /// <summary>For the self-test.</summary>
    public TextBox Box => _filter;
    public IReadOnlyList<Snippet?> Shown => _shown;
    public int Chosen => _list.SelectedIndex;
#endif
}
