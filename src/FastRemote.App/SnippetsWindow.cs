using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>The saved commands: the list on the left, the one that is chosen on the right.</summary>
internal sealed class SnippetsWindow : SmallWindow
{
    private const string Kept = "內容會存在主機清單檔裡，沒有加密。請不要放密碼。";

    private readonly HostBook _book;
    private readonly ListBox _list = new() { Height = 330, Background = Look.Card, BorderBrush = Look.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5) };
    private readonly TextBox _name = new() { MaxLength = Snippet.LongestName, PlaceholderText = "例如：看磁碟空間" };
    // No limit in the box, which would cut a paste without a word. Saving says what is too long.
    private readonly TextBox _text = new() { AcceptsReturn = true, Height = 170, FontFamily = Look.Fixed, TextWrapping = TextWrapping.NoWrap, VerticalContentAlignment = VerticalAlignment.Top };
    private readonly ComboBox _scope = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _runNow = new() { Content = "選取後直接執行" };
    private readonly Button _remove;
    private (string Name, Guid? Value)[] _scopes = [];
    // What the rows of the list are of: the commands as they were when it was last filled.
    private Snippet[] _listed = [];
    // The one in the fields, null for a new one.
    private Snippet? _edited;
    private bool _filling, _mayClose, _asking;

    public SnippetsWindow(MainWindow main)
    {
        _book = main.Book;
        _remove = Look.Button("刪除", Remove);
        var add = Look.Button("新增", async () => { if (await MayLeave()) Show(null); });
        add.HorizontalAlignment = HorizontalAlignment.Stretch;
        var left = Look.Column(8, _list, add);
        var right = Look.Column(10, Field("名稱", _name), Field("內容", _text), Field("用在", _scope), _runNow,
            new TextBlock { Text = Kept, Foreground = Look.Quiet, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        Avalonia.Automation.AutomationProperties.SetName(_list, "常用指令");
        _list.SelectionChanged += async (_, _) =>
        {
            if (_filling || _list.SelectedIndex < 0 || _list.SelectedIndex >= _listed.Length) return;
            var chosen = _listed[_list.SelectedIndex];
            if (chosen.Id == _edited?.Id) return;
            if (await MayLeave()) Show(chosen);
            else Choose();
        };
        var save = Look.Button("儲存", Save, "primary");
        Fill("常用指令", 760, Look.Column(12, Look.Text("常用指令", size: 16, weight: FontWeight.SemiBold), Beside((left, 1), (right, 2))),
            _remove, Look.Button("關閉", Close), save);
        Show(_book.Now.Snippets.FirstOrDefault());
        Opened += (_, _) => _name.Focus();
    }

    // Escape and the close button lose nothing without a word.
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_mayClose || !IsChanged || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown or WindowCloseReason.OwnerWindowClosing) return;
        e.Cancel = true;
        if (!await MayLeave()) return;
        _mayClose = true;
        Close();
    }

    private Guid? Scope => _scope.SelectedIndex >= 0 && _scope.SelectedIndex < _scopes.Length ? _scopes[_scope.SelectedIndex].Value : _edited?.Group;

    private bool IsTooLong => (_text.Text ?? "").ReplaceLineEndings("\n").Length > Snippet.LongestText;

    private bool IsChanged => IsTooLong || (_name.Text ?? "") != (_edited?.Name ?? "") || Snippet.Cleaned(_text.Text ?? "") != (_edited?.Text ?? "")
        || Scope != _edited?.Group || (_runNow.IsChecked == true) != (_edited?.RunNow ?? false);

    private async Task<bool> MayLeave()
    {
        if (!IsChanged) return true;
        if (_asking) return false;
        _asking = true;
        try { return await Ask.Show(this, "放棄尚未儲存的修改？", "右邊改過的內容還沒有儲存。", "放棄", danger: true); }
        finally { _asking = false; }
    }

    private void Show(Snippet? snippet)
    {
        _edited = snippet;
        _filling = true;
        _listed = [.. _book.Now.Snippets];
        _list.ItemsSource = _listed.Select(s => new TextBlock { Text = s.Name, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(10, 7) }).ToArray();
        Choose();
        _scopes = [("所有 SSH 主機", null), .. GroupList.Paths(_book.Now).Select(g => (g.Path, (Guid?)g.Group.Id))];
        // A group that is not in the list stays what it is: saving must not widen where the command counts.
        if (snippet?.Group is { } group && _scopes.All(s => s.Value != group)) _scopes = [.. _scopes, ("（找不到的群組）", group)];
        _scope.ItemsSource = _scopes.Select(s => s.Name).ToArray();
        _scope.SelectedIndex = Array.FindIndex(_scopes, s => s.Value == snippet?.Group);
        (_name.Text, _text.Text, _runNow.IsChecked) = (snippet?.Name ?? "", snippet?.Text ?? "", snippet?.RunNow ?? false);
        _remove.IsEnabled = snippet is not null;
        Problem.IsVisible = false;
        _filling = false;
    }

    private void Choose()
    {
        var was = _filling;
        _filling = true;
        _list.SelectedIndex = Array.FindIndex(_listed, s => s.Id == _edited?.Id);
        _filling = was;
    }

    /// <summary>Whether what is in the fields was taken from a command that is still the same.</summary>
    private bool IsStillThere()
    {
        if (_edited is not { } was || _book.Now.IsAsItWas(was)) return true;
        Say("這個指令在別處改過了，沒有儲存。請關閉視窗後再開一次。");
        return false;
    }

    private void Save()
    {
        if (!IsStillThere()) return;
        if (IsTooLong) { Say($"內容最多 {Snippet.LongestText:N0} 個字元。"); return; }
        var text = Snippet.Cleaned(_text.Text ?? "");
        if (text.Trim().Length == 0) { Say("請輸入內容。"); return; }
        if (_edited is null && _book.Now.Snippets.Count >= Snippet.Most) { Say($"最多只能存 {Snippet.Most} 個常用指令。"); return; }
        var name = (_name.Text ?? "").Trim();
        if (name.Length == 0) name = text.Trim().Split('\n')[0];
        var next = new Snippet { Id = _edited?.Id ?? Guid.NewGuid(), Name = name, Text = text, Group = Scope, RunNow = _runNow.IsChecked == true };
        if (Try(() => _book.Step($"儲存常用指令「{next.Name}」",
            i => i with { Snippets = i.Snippets.Any(s => s.Id == next.Id) ? [.. i.Snippets.Select(s => s.Id == next.Id ? next : s)] : [.. i.Snippets, next] }))) Show(next);
    }

    private async void Remove()
    {
        if (_edited is not { } gone || !await Ask.Show(this, $"刪除常用指令「{gone.Name}」？", "只刪除這個常用指令，不影響任何主機。", "刪除", danger: true) || !IsStillThere()) return;
        if (Try(() => _book.Step($"刪除常用指令「{gone.Name}」", i => i with { Snippets = [.. i.Snippets.Where(s => s.Id != gone.Id)] }))) Show(_book.Now.Snippets.FirstOrDefault());
    }
}
