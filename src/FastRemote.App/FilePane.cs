using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using FastRemote.Core;
using Path = Avalonia.Controls.Shapes.Path;

namespace FastRemote.App;

/// <summary>
/// One side of the file tab: a path, and the folder that it names. What is shown is one folder that was read to its end;
/// while another is read, and when that fails, it stays, and everything done here is done to what is shown.
/// </summary>
internal sealed class FilePane : Border
{
    /// <summary>Below this width size and time go under the name, so that nothing is cut off.</summary>
    private const int NarrowBelow = 380;
    private const int SizeWidth = 76, TimeWidth = 118;

    private static readonly Geometry FolderShape = Geometry.Parse("M2.5,5 H8 L10,7 H17.5 V15.5 H2.5 Z"), FileShape = Geometry.Parse("M5,2.5 H12 L15.5,6 V17.5 H5 Z M12,2.5 V6 H15.5"),
        LinkShape = Geometry.Parse("M5,2.5 H12 L15.5,6 V17.5 H5 Z M7.5,13.5 L12,9 M8.5,9 H12 V12.5");
    private const string UpIcon = "M10,16 V4.5 M5.5,9 L10,4.5 L14.5,9", RefreshIcon = "M15.5,10 A5.5,5.5 0 1 1 13.5,5.8 M14,2.8 L14,6.2 L10.6,6.2";

    private readonly TextBox _path = new() { MinHeight = 0, Height = 28, Padding = new Thickness(8, 4), FontSize = 12, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ListBox _list = new() { SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(4, 0), IsTextSearchEnabled = true };
    private readonly TextBlock _note = new() { Foreground = Look.Quiet, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 4), IsVisible = false };
    private readonly TextBlock _empty = Look.Text("", Look.Quiet, 12);
    private readonly Button[] _heads = new Button[3];
    private readonly Grid _header = new() { Height = 26 };
    private readonly Button _up, _refresh;
    private readonly StackPanel _buttons;
    private readonly DockPanel _head, _line;
    private FolderList? _shown;
    private FileColumn _column = FileColumn.Name;
    private bool _descending, _narrow;
    private CancellationTokenSource? _reading;
    // The read under way, and what it is of.
    private string? _goingTo;
    private Task _going = Task.CompletedTask;
    // What was last written into the path box, which tells it from what the person has typed.
    private string _pathShown = "";
    private string? _problem, _working;

    public FilePane(string title, Control? places = null)
    {
        Title = Look.Text(title, weight: FontWeight.SemiBold);
        Title.Margin = new Thickness(10, 8, 10, 4);
        Avalonia.Automation.AutomationProperties.SetName(_path, $"{title}的路徑");
        Avalonia.Automation.AutomationProperties.SetName(_list, $"{title}的檔案");
        _up = Look.IconButton(UpIcon, "上一層（Backspace）", Up);
        _refresh = Look.IconButton(RefreshIcon, "重新整理（F5）", () => _ = Reload());
        _buttons = Look.Row(0, _up, _refresh);
        if (places is not null) _buttons.Children.Add(places);
        DockPanel.SetDock(_buttons, Dock.Left);
        _head = new DockPanel { Children = { Title } };
        _line = new DockPanel { Margin = new Thickness(4, 0, 8, 4), Children = { _buttons, _path } };

        for (var i = 0; i < _heads.Length; i++)
        {
            var column = (FileColumn)i;
            var head = _heads[i] = new Button { Classes = { "bar" }, Focusable = false, FontSize = 12, Foreground = Look.Quiet, Padding = new Thickness(2, 0), MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            head.Height = 24;
            head.Click += (_, _) => Sort(column, _column == column && !_descending);
        }
        var header = new Border { BorderBrush = Look.Line, BorderThickness = new Thickness(0, 1), Padding = new Thickness(4, 0), Child = _header };
        // The chosen colour stays on the row with the keyboard, which has a thin outline besides.
        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(Control.FocusAdornerProperty, new FuncTemplate<Control>(() => new Border { BorderBrush = Look.Focus, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5) })) },
        });
        _list.ItemTemplate = new FuncDataTemplate<FileEntry>((entry, _) => entry is null ? null : Row(entry));
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        _list.SelectionChanged += (_, _) => ChoiceChanged?.Invoke();
        (_empty.HorizontalAlignment, _empty.VerticalAlignment, _empty.IsHitTestVisible) = (HorizontalAlignment.Center, VerticalAlignment.Center, false);

        DockPanel.SetDock(_head, Dock.Top);
        DockPanel.SetDock(_line, Dock.Top);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(_note, Dock.Bottom);
        Child = new DockPanel { Children = { _head, _line, header, _note, new Panel { Children = { _list, _empty } } } };
        (Background, BorderBrush, BorderThickness) = (Look.Card, Look.Line, new Thickness(1));
        MarkedCopy.Watch(_path);

        _path.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                // Untouched, it means the folder it stands for and not the marks that show what is in its name.
                var typed = _path.Text ?? "";
                var to = _shown is { } now && typed == FileNames.Shown(now.Folder) ? now.Folder : Resolve?.Invoke(typed);
                if (to is not null) _ = Go(to);
                else Say("這不是可以開啟的路徑。");
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                ShowPath();
                _list.Focus();
            }
        };
        _list.AddHandler(DoubleTappedEvent, (_, e) =>
        {
            if (EntryOf(e.Source) is { } entry) Open(entry);
        });
        SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < NarrowBelow;
            if (narrow == _narrow) return;
            _narrow = narrow;
            ArrangeButtons();
            ShowHeader();
            // The rows are made anew; the folder and what is chosen stay.
            var template = _list.ItemTemplate;
            _list.ItemTemplate = null;
            _list.ItemTemplate = template;
        };
        ShowHeader();
    }

    /// <summary>A narrow side has no room for buttons beside the path, so they go beside the name and the path gets the whole line.</summary>
    private void ArrangeButtons()
    {
        var (from, to) = _narrow ? (_line, _head) : (_head, _line);
        from.Children.Remove(_buttons);
        // Before what fills the rest of the line, which is the last child.
        to.Children.Insert(0, _buttons);
        DockPanel.SetDock(_buttons, _narrow ? Dock.Right : Dock.Left);
        _buttons.Margin = new Thickness(0, _narrow ? 2 : 0, _narrow ? 4 : 0, 0);
        _line.Margin = new Thickness(_narrow ? 8 : 4, 0, 8, 4);
        Title.Margin = new Thickness(10, _narrow ? 2 : 8, 4, _narrow ? 2 : 4);
        Title.VerticalAlignment = VerticalAlignment.Center;
    }

    /// <summary>Reads a folder. Called away from the thread of the window, since a share or a server can take long.</summary>
    public required Func<string, CancellationToken, Task<FolderList>> Read { get; init; }
    /// <summary>What a typed text means as a path, or null.</summary>
    public Func<string, string?>? Resolve { get; set; }
    /// <summary>The folder above, or null when there is none.</summary>
    public required Func<string, string?> Above { get; init; }
    public event Action? ChoiceChanged;

    public TextBlock Title { get; }
    public ListBox List => _list;
    public TextBox PathBox => _path;
    public string? Folder => _shown?.Folder;
    public bool IsReading => _reading is not null;
    public string Note => _note.Text ?? "";
    public IReadOnlyList<FileEntry> Items => _list.ItemsSource as FileEntry[] ?? [];
    /// <summary>The chosen ones that can be acted on.</summary>
    public IReadOnlyList<FileEntry> Chosen => [.. _list.Selection.SelectedItems.OfType<FileEntry>().Where(entry => entry.IsUsable)];

    public static FileEntry? EntryOf(object? source) => (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as FileEntry;

    public void Open(FileEntry entry)
    {
        // A link is tried as a folder. No file is ever opened by this program.
        if (entry.IsUsable && entry.Kind is EntryKind.Folder or EntryKind.Link) _ = Go(entry.Path);
    }

    public void Up()
    {
        if (_shown is { } now && Above(now.Folder) is { } parent && parent != now.Folder) _ = Go(parent);
    }

    /// <summary>Reads what is shown again. A folder that is being opened meanwhile is left to arrive instead.</summary>
    public Task Reload() =>
        _reading is not null && _goingTo != _shown?.Folder ? _going : _shown is { } now ? Go(now.Folder, keep: true) : Task.CompletedTask;

    /// <param name="folder">The folder to show.</param>
    /// <param name="keep">The same folder again: the scroll place and what is chosen, by name, stay.</param>
    public Task Go(string folder, bool keep = false)
    {
        _reading?.Cancel();
        var reading = _reading = new CancellationTokenSource();
        _goingTo = folder;
        return _going = Load(folder, keep, reading);
    }

    private async Task Load(string folder, bool keep, CancellationTokenSource reading)
    {
        _problem = null;
        ShowNote();
        var (column, descending) = (_column, _descending);
        FolderList? list = null;
        FileEntry[] sorted = [];
        string? problem = null;
        try
        {
            (list, sorted) = await Task.Run(async () =>
            {
                var read = await Read(folder, reading.Token).ConfigureAwait(false);
                return (read, FileList.Sort(read.Items, column, descending));
            }, reading.Token);
        }
        catch (OperationCanceledException) { problem = "讀取中斷，沒有讀到這個資料夾。"; }
        catch (RemoteFault fault)
        {
            problem = fault.Problem switch { RemoteProblem.Lost => "連線中斷。", RemoteProblem.Denied => "沒有權限讀取這個資料夾。", RemoteProblem.Gone => "找不到這個資料夾。", _ => $"無法讀取：{fault.ForPerson()}。" };
        }
        catch (UnauthorizedAccessException) { problem = "沒有權限讀取這個資料夾。"; }
        catch (PlanRefused refused) { problem = refused.Message; }
        catch (DirectoryNotFoundException) { problem = "找不到這個資料夾。"; }
        catch (IOException) { problem = "無法讀取這個資料夾。"; }
        catch (Exception other) when (other is not OutOfMemoryException) { problem = $"無法讀取（{other.GetType().Name}）。"; }
        // An answer that comes after the person went elsewhere says nothing about where they are now.
        if (_reading != reading) return;
        _reading = null;
        if (list is null)
        {
            _problem = problem;
            if (!keep || !IsTypingPath) ShowPath();
            ShowNote();
            return;
        }
        var chosen = keep && _shown?.Folder == list.Folder ? _list.Selection.SelectedItems.OfType<FileEntry>().Select(e => e.Name).ToHashSet(StringComparer.Ordinal) : null;
        var at = _list.Scroll?.Offset ?? default;
        // A folder that was only read again leaves what is being typed.
        var typing = keep && _shown?.Folder == list.Folder && IsTypingPath;
        _shown = list;
        if (!typing) ShowPath();
        // The list can have been sorted another way while the folder was read.
        if ((column, descending) != (_column, _descending)) sorted = FileList.Sort(list.Items, _column, _descending);
        Show(sorted, chosen);
        if (_list.Scroll is { } scroll) scroll.Offset = chosen is null ? default : at;
        ShowNote();
    }

    /// <summary>For a server that is signed in to anew: what the old connection said cannot be acted on.</summary>
    public void Forget()
    {
        _reading?.Cancel();
        _reading = null;
        _shown = null;
        _problem = null;
        Show([], null);
        ShowPath();
        ShowNote();
    }

    private bool IsTypingPath => _path.IsFocused && (_path.Text ?? "") != _pathShown;

    /// <summary>The path of what is shown, with characters that change how it reads made visible.</summary>
    private void ShowPath()
    {
        var path = FileNames.Shown(_shown?.Folder ?? "");
        _path.Text = _pathShown = path;
        _path.CaretIndex = path.Length;
        ToolTip.SetTip(_path, _shown is null ? null : path);
    }

    public void Say(string problem)
    {
        _problem = problem;
        ShowNote();
    }

    /// <summary>Something is being done with this folder, for the line under the list. Null when that is over.</summary>
    public void Working(string? text)
    {
        _working = text;
        ShowNote();
    }

    private void Show(FileEntry[] items, HashSet<string>? chosen)
    {
        // First, or the list looks for each chosen one among the new ones, which with thousands takes many seconds.
        _list.Selection.Clear();
        _list.ItemsSource = items;
        if (chosen is { Count: > 0 })
        {
            _list.Selection.BeginBatchUpdate();
            for (var i = 0; i < items.Length; i++)
                if (chosen.Contains(items[i].Name)) _list.Selection.Select(i);
            _list.Selection.EndBatchUpdate();
        }
        ChoiceChanged?.Invoke();
    }

    private void ShowNote()
    {
        var missing = _shown is null ? null : FileList.Missing(_shown);
        var text = string.Join('\n', new[] { _working, IsReading ? "讀取中…" : null, _problem, missing }.OfType<string>());
        _note.Text = text;
        _note.Foreground = _problem is null ? Look.Quiet : Look.Danger;
        _note.IsVisible = text.Length > 0;
        _empty.Text = _shown is { Items.Count: 0 } && !IsReading ? "這個資料夾是空的" : "";
    }

    public void Sort(FileColumn column, bool descending)
    {
        (_column, _descending) = (column, descending);
        ShowHeader();
        if (_shown is null) return;
        var chosen = _list.Selection.SelectedItems.OfType<FileEntry>().Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        Show(FileList.Sort(_shown.Items, column, descending), chosen);
    }

    private void ShowHeader()
    {
        string[] names = ["名稱", "大小", "時間"];
        for (var i = 0; i < _heads.Length; i++)
        {
            _heads[i].Content = (int)_column == i ? $"{names[i]} {(_descending ? "▼" : "▲")}" : names[i];
            _heads[i].HorizontalContentAlignment = i == 1 ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
        _header.Children.Clear();
        // The same columns as the rows, with the room of their icon before the name.
        // Where size and time are under the name, their heads only sort and stand together at the right.
        _header.ColumnDefinitions = _narrow ? new ColumnDefinitions("*,Auto,12,Auto") : new ColumnDefinitions($"*,{SizeWidth},12,{TimeWidth}");
        for (var i = 0; i < _heads.Length; i++)
        {
            Grid.SetColumn(_heads[i], i < 2 ? i : 3);
            _header.Children.Add(_heads[i]);
        }
        _heads[0].Margin = new Thickness(26, 0, 0, 0);
        _header.Margin = new Thickness(0, 0, _narrow ? 6 : 12, 0);
    }

    private Control Row(FileEntry entry)
    {
        var brush = entry.IsUsable ? Look.Ink : Look.Quiet;
        var shape = entry.Kind switch { EntryKind.Folder => FolderShape, EntryKind.Link => LinkShape, _ => FileShape };
        var icon = new Viewbox
        {
            Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center,
            Child = new Canvas
            {
                Width = 20, Height = 20,
                Children = { new Path { Data = shape, Stroke = entry.Kind == EntryKind.Folder && entry.IsUsable ? Look.Focus : Look.Quiet, StrokeThickness = 1.4, StrokeJoin = PenLineJoin.Round, Fill = entry.Kind == EntryKind.Folder && entry.IsUsable ? Look.Selected : null } },
            },
        };
        var name = Look.Text(entry.Shown, brush);
        var size = entry.Kind == EntryKind.File ? FileList.Size(entry.Size) : "";
        var time = FileList.Time(entry.Modified);
        var row = new Grid { Margin = new Thickness(6, 0, _narrow ? 6 : 12, 0), Background = Brushes.Transparent };
        if (_narrow)
        {
            row.Height = 36;
            row.ColumnDefinitions = new ColumnDefinitions("26,*");
            var under = Look.Text(string.Join("　", new[] { size, time }.Where(t => t.Length > 0)), Look.Quiet, 11);
            var both = Look.Column(1, name, under);
            both.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(both, 1);
            row.Children.Add(icon);
            row.Children.Add(both);
        }
        else
        {
            row.Height = 25;
            row.ColumnDefinitions = new ColumnDefinitions($"26,*,{SizeWidth},12,{TimeWidth}");
            var sizeText = Look.Text(size, Look.Quiet, 12);
            sizeText.HorizontalAlignment = HorizontalAlignment.Right;
            var timeText = Look.Text(time, Look.Quiet, 12);
            Grid.SetColumn(name, 1);
            Grid.SetColumn(sizeText, 2);
            Grid.SetColumn(timeText, 4);
            row.Children.Add(icon);
            row.Children.Add(name);
            row.Children.Add(sizeText);
            row.Children.Add(timeText);
        }
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        ToolTip.SetTip(row, entry.IsUsable ? string.Join('\n', new[] { entry.Shown, size, time }.Where(t => t.Length > 0)) : "檔名不是 UTF-8，無法處理");
        return row;
    }
}
