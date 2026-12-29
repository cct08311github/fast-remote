using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Fast.Log;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>
/// Many hosts at once: from pasted lines, from a pattern or from the files of another program, all shown in one list
/// before anything is saved. What comes from a file is only ever shown as text; neither its path nor its content is kept.
/// </summary>
internal sealed class ManyWindow : SmallWindow
{
    public enum From { Paste, Pattern, File }

    private sealed class Row(PreviewLine line)
    {
        public PreviewLine Line { get; } = line;
        public bool Chosen { get; set; } = line.State == LineState.New;
    }

    private readonly MainWindow _main;
    private readonly TextBox _pasted = new() { AcceptsReturn = true, Height = 82, MaxLength = 1_000_000, PlaceholderText = "從 Excel 複製「名稱、位址」兩欄，貼在這裡", VerticalContentAlignment = VerticalAlignment.Top };
    private readonly TextBox _addresses = new() { MaxLength = 1000, PlaceholderText = "server[01-20].example.local" };
    private readonly TextBox _names = new() { MaxLength = 1000, PlaceholderText = "不填就用位址" };
    private readonly TextBox _port = new() { MaxLength = 5, PlaceholderText = "預設" };
    private readonly ComboBox _group, _protocol;
    private readonly (string Name, Guid? Value)[] _groups;
    private static readonly (string Name, Protocol Value)[] Protocols = [("RDP", Protocol.Rdp), ("SSH", Protocol.Ssh), ("VNC（之後支援）", Protocol.Vnc)];
    private readonly ListBox _list = new() { Height = 240, Background = Look.Card, BorderBrush = Look.Line, BorderThickness = new Thickness(1) };
    private readonly TextBlock _sum = Look.Text("", weight: FontWeight.SemiBold), _file = Look.Text("還沒有選擇檔案。", Look.Quiet);
    private readonly TextBlock _note = new() { Foreground = Look.Quiet, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Button _add, _stop;
    private From _from;
    private Preview _preview, _fromFile;
    private Row[] _rows = [];
    // A newer preview is on its way, so what is on the screen is not to be added.
    private bool _pending, _reading;

    private sealed class TooLarge(string why) : Exception(why);
    // One at a time: a new one ends the one before, and closing the window ends the last.
    private CancellationTokenSource? _work;

    public ManyWindow(MainWindow main, Guid? inGroup = null, From from = From.Paste)
    {
        (_main, _from) = (main, from);
        _preview = _fromFile = Preview.Empty(main.Book.Now);
        _groups = [("不分組", null), .. GroupList.Paths(main.Book.Now).Select(g => (g.Path, (Guid?)g.Group.Id))];
        _group = Choice(_groups, inGroup);
        _protocol = Choice(Protocols, Protocol.Rdp);
        _add = Look.Button("加入", () => _ = Add(), "primary");
        _stop = Look.Button("取消讀取", () => _work?.Cancel());
        _stop.IsVisible = false;

        var paste = Field("貼上清單", _pasted, "第一列是欄位名稱（名稱、位址、協定、連接埠、帳號、備註、標籤、群組）時照欄位讀。");
        var pattern = Look.Column(10, Beside((Field("位址規則", _addresses), 3), (Field("名稱規則", _names), 2), (Field("連接埠", _port), 1)),
            new TextBlock { Text = "[01-20] 會從 01 數到 20，{a,b} 會各做一台。", Foreground = Look.Quiet, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        var choose = Look.Button("選擇檔案…", () => _ = Choose());
        var file = Look.Column(10, new TextBlock { Text = "RDCMan 的 .rdg、mRemoteNG 的 .xml，也可以是 .rdp 或 CSV。", Foreground = Look.Quiet, TextWrapping = TextWrapping.Wrap }, Look.Row(8, choose, _stop), _file);
        choose.HorizontalAlignment = HorizontalAlignment.Left;
        Control[] panels = [paste, pattern, file];
        var group = Field("加到群組", _group);
        var protocol = Field("連線方式", _protocol);
        var options = Beside((group, 2), (protocol, 1));

        var modes = new[] { "貼上清單", "名稱規則", "選擇檔案" }.Select((name, i) => new RadioButton { Content = name, GroupName = "from", IsChecked = i == (int)from }).ToArray();
        foreach (var mode in modes) Avalonia.Automation.AutomationProperties.SetName(mode, (string)mode.Content!);
        void Switch()
        {
            for (var i = 0; i < panels.Length; i++) panels[i].IsVisible = i == (int)_from;
            options.IsVisible = _from != From.File;
        }
        for (var i = 0; i < modes.Length; i++)
        {
            var one = (From)i;
            modes[i].IsCheckedChanged += (sender, e) =>
            {
                if (((RadioButton)sender!).IsChecked != true) return;
                _from = one;
                Switch();
                _ = Look_();
            };
        }
        Switch();

        _pasted.TextChanged += (_, _) => _ = Look_();
        foreach (var box in new[] { _addresses, _names, _port }) box.TextChanged += (_, _) => _ = Look_();
        _group.SelectionChanged += (_, _) => _ = Look_();
        _protocol.SelectionChanged += (_, _) => _ = Look_();

        _list.ItemTemplate = new FuncDataTemplate<Row>((row, _) => row is null ? null : Show(row));
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        _list.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Space || _list.SelectedItem is not Row row) return;
            Toggle(row);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        Avalonia.Automation.AutomationProperties.SetName(_list, "預覽清單，空白鍵選取或取消一列");

        var body = Look.Column(10,
            Look.Text("加入多台主機", size: 16, weight: FontWeight.SemiBold),
            Look.Row(16, modes), new Panel { Height = 128, Children = { paste, pattern, file } }, new Panel { Height = 52, Children = { options } },
            Columns(new Control(), Head("名稱"), Head("位址"), Head("方式"), Head("群組"), Head("帳號"), Head("說明")), _list, _sum, _note);
        Fill("加入多台主機", 900, body, Look.Button("取消", Close), _add);
        Opened += (_, _) =>
        {
            // On a low screen the list gives way, so that the buttons stay on the screen.
            if (Screens.ScreenFromWindow(this) is { } screen && screen.WorkingArea.Height / screen.Scaling < 760) _list.Height = 150;
            modes[(int)_from].Focus();
        };
        Closed += (_, _) => _work?.Cancel();
        _ = Look_();

        static TextBlock Head(string text) => Look.Text(text, Look.Quiet, 12);
    }

    private static Grid Columns(params Control[] cells)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("30,2*,2*,40,1.6*,2*,2*"), ColumnSpacing = 8, Margin = new Thickness(8, 0, 20, 0) };
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        return grid;
    }

    private Control Show(Row row)
    {
        var line = row.Line;
        var isNew = line.State == LineState.New;
        var box = new CheckBox { IsChecked = row.Chosen, IsEnabled = isNew, Focusable = false, MinWidth = 0 };
        Avalonia.Automation.AutomationProperties.SetName(box, "加入 " + line.Name);
        box.IsCheckedChanged += (_, _) => { row.Chosen = box.IsChecked == true; Count(); };
        var usual = new Host { Id = Guid.Empty, Name = "", Address = "", Protocol = line.Protocol }.RealPort;
        var usable = line.State != LineState.Unusable;
        var address = usable && line.Port != usual ? $"{(line.Address.Contains(':') ? $"[{line.Address}]" : line.Address)}:{line.Port}" : line.Address;
        var why = line.State switch
        {
            LineState.InList => "清單裡已經有", LineState.Twice => "和上面某一列重複", LineState.Unusable => "位址或連線方式讀不出來", LineState.Full => "清單已經滿了", _ => "",
        };
        Control Cell(string text, IBrush? brush = null)
        {
            var block = Look.Text(text, brush ?? (isNew ? Look.Ink : Look.Quiet), 12);
            ToolTip.SetTip(block, text.Length > 0 ? new TextBlock { Text = text } : null);
            return block;
        }
        var grid = Columns(box, Cell(line.Name), Cell(address), Cell(usable ? Look.Name(line.Protocol) : ""), Cell(_preview.NewGroup ? Inside(line.Group) : line.Group),
            Cell(line.UserFromGroup ? $"{line.User}（群組的）" : line.User), Cell(why, Look.Danger));
        (grid.Margin, grid.Height) = (new Thickness(8, 0), 28);
        return grid;
    }

    /// <summary>The path below the new group, which the note under the list names.</summary>
    private static string Inside(string path) => path.IndexOf(" / ", StringComparison.Ordinal) is >= 0 and var at ? path[(at + 3)..] : "";

    private void Toggle(Row row)
    {
        if (row.Line.State != LineState.New) return;
        // The box on the screen says it, when the row is on the screen.
        if (_list.ContainerFromItem(row)?.GetVisualDescendants().OfType<CheckBox>().FirstOrDefault() is { } box) box.IsChecked = !row.Chosen;
        else { row.Chosen = !row.Chosen; Count(); }
    }

    private void Count()
    {
        var chosen = _rows.Count(r => r.Chosen);
        _sum.Text = $"將加入 {chosen} 台，略過 {_rows.Length - chosen} 台";
        _add.IsEnabled = !_pending && chosen > 0;
    }

    private void Put(Preview preview, string? problem = null)
    {
        _preview = preview;
        _pending = false;
        // What is left out comes first, so that the reasons are seen without looking for them.
        _rows = [.. preview.Lines.OrderBy(l => l.State == LineState.New).Select(l => new Row(l))];
        _list.ItemsSource = _rows;
        Count();
        var notes = new List<string>();
        var tops = preview.Lines.Where(l => l.Group.Length > 0).Select(l => l.Group.Split(" / ")[0]).Distinct().ToList();
        if (preview.NewGroup && tops.Count > 0) notes.Add($"這些主機放在新的群組「{string.Join("」「", tops)}」裡；「群組」欄是裡面原本的分組。");
        notes.Add(Import.NotTaken);
        _note.Text = string.Join('\n', notes);
        problem ??= preview.Refused.Length > 0 ? preview.Refused : null;
        (Problem.Text, Problem.IsVisible) = (problem ?? "", problem is not null);
    }

    /// <summary>Makes the preview again from what is in the window now. Nothing can be added until it is there.</summary>
    private async Task Look_()
    {
        _work?.Cancel();
        var cancel = (_work = new CancellationTokenSource()).Token;
        _pending = true;
        _add.IsEnabled = false;
        _stop.IsVisible = false;
        // A reading that this ends does not come back to say so.
        if (_reading) (_reading, _file.Text) = (false, "已取消讀取。");
        var now = _main.Book.Now;
        var into = _groups[Math.Max(0, _group.SelectedIndex)].Value;
        var protocol = Protocols[Math.Max(0, _protocol.SelectedIndex)].Value;
        if (_from == From.File) Put(_fromFile);
        else if (_from == From.Pattern)
        {
            var port = 0;
            if (_port.Text?.Trim() is { Length: > 0 } typed && (!int.TryParse(typed, out port) || port is < 1 or > 65535)) { Put(Preview.Empty(now), Why(BatchProblem.BadPort)); return; }
            var (preview, problem) = Import.Patterned(now, _names.Text ?? "", _addresses.Text ?? "", protocol, port, into);
            Put(preview, problem is BatchProblem.None or BatchProblem.Empty ? null : Why(problem));
        }
        else
        {
            var text = _pasted.Text ?? "";
            try
            {
                // Not for every letter that is typed.
                await Task.Delay(150, cancel);
                var preview = await Task.Run(() => Import.Pasted(now, text, protocol, into, cancel: cancel), cancel);
                if (!cancel.IsCancellationRequested) Put(preview, preview.Problem == ImportProblem.None ? null : "貼上的內容太多。請分幾次貼。");
            }
            catch (OperationCanceledException) { }
        }
    }

    private async Task Choose()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "選擇主機清單", AllowMultiple = true, FileTypeFilter = [new FilePickerFileType("CSV、.rdp、.rdg 或 mRemoteNG 的 .xml") { Patterns = ["*.csv", "*.txt", "*.rdp", "*.rdg", "*.xml"] }],
        });
        if (files.Count == 0) return;
        await Read([.. files.Select(f => (f.Name, (Func<Task<Stream>>)f.OpenReadAsync))]);
    }

    /// <summary>Reads the files away from the thread of the window, within the limits of the readers.</summary>
    internal async Task Read(IReadOnlyList<(string Name, Func<Task<Stream>> Open)> files)
    {
        _work?.Cancel();
        var cancel = (_work = new CancellationTokenSource()).Token;
        var now = _main.Book.Now;
        _fromFile = Preview.Empty(now);
        Put(_fromFile);
        if (Import.TooMuch(files.Count, 0, 0) is { } many)
        {
            (_reading, _file.Text, _stop.IsVisible) = (false, many, false);
            return;
        }
        (_reading, _file.Text, _stop.IsVisible) = (true, "讀取中…", true);
        try
        {
            var preview = await Task.Run(async () =>
            {
                var contents = new List<(string Name, byte[] Bytes)>();
                var together = 0L;
                foreach (var (name, open) in files)
                {
                    await using var stream = await open();
                    using var bytes = new MemoryStream();
                    var part = new byte[81920];
                    while (await stream.ReadAsync(part, cancel) is > 0 and var count)
                    {
                        if (Import.TooMuch(files.Count, bytes.Length + count, together + count) is { } why) throw new TooLarge(why);
                        together += count;
                        bytes.Write(part, 0, count);
                    }
                    contents.Add((name, bytes.ToArray()));
                }
                return Import.Files(now, contents, cancel: cancel);
            }, cancel);
            if (cancel.IsCancellationRequested) return;
            (_reading, _fromFile, _file.Text, _stop.IsVisible) = (false, preview, $"已讀入 {files.Count} 個檔案。", false);
            Put(preview);
        }
        catch (OperationCanceledException)
        {
            // Ended by a newer look, which has set the window itself, or by the person.
            if (_work?.Token == cancel) (_reading, _file.Text, _stop.IsVisible) = (false, "已取消讀取。", false);
        }
        // The message of the system can have the path in it, so it is not shown.
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or TooLarge)
        {
            if (problem is not TooLarge) ErrorLog.Error(Stage.ReadImport, problem);
            if (_work?.Token == cancel) (_reading, _file.Text, _stop.IsVisible) = (false, problem is TooLarge ? problem.Message : "無法讀取這個檔案。", false);
        }
    }

    private async Task Add()
    {
        if (_pending) return;
        var chosen = _rows.Where(r => r.Chosen).Select(r => r.Line.Id).ToHashSet();
        var preview = _preview;
        Saved? saved = null;
        if (!Try(() => _main.Book.Change(now => (saved = Import.Save(now, preview, chosen)).Inventory))) return;
        if (saved!.Problem != SaveProblem.None)
        {
            Say(saved.Problem == SaveProblem.GroupGone ? "選的群組已經不在清單中。請重新開啟這個視窗。" : "清單裡的群組會超過上限，沒有加入任何主機。請先整理群組，或取消一部分主機。");
            return;
        }
        _add.IsEnabled = false;
        if (_main.Book.Problem is not null && saved.Added > 0) await Ask.Tell(this, "沒有加入任何主機", "主機清單沒有儲存，這次加入的主機沒有保留下來。");
        else if (saved.Already > 0) await Ask.Tell(this, $"加入了 {saved.Added} 台主機", $"另外 {saved.Already} 台剛才已經在清單中，或清單已滿，沒有加入。");
        Close();
    }

    private static string Why(BatchProblem problem) => problem switch
    {
        BatchProblem.TooLong => "規則太長。", BatchProblem.Unclosed => "括號沒有成對。", BatchProblem.Nested => "括號裡不能再有括號。",
        BatchProblem.BadRange => "範圍要寫成 [01-20] 這樣。", BatchProblem.Backwards => "範圍的第一個數字要比較小。",
        BatchProblem.TooMany => $"一次最多 {Batch.Most} 台，清單也有總數上限。", BatchProblem.CountsDiffer => "名稱規則和位址規則做出的數量不一樣。",
        BatchProblem.BadAddress => "做出來的位址不是正確的主機名稱或 IP。", BatchProblem.BadPort => "連接埠要在 1 到 65535 之間。", _ => "",
    };
}
