using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Fast.Log;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>A small window with a title, something in it, and buttons. Escape closes it without doing anything.</summary>
internal abstract class SmallWindow : Window
{
    protected TextBlock Problem { get; } = new() { Foreground = Look.Danger, TextWrapping = TextWrapping.Wrap, IsVisible = false };

    protected void Fill(string title, double width, Control body, params Button[] buttons)
    {
        (Title, Width, SizeToContent, CanResize, ShowInTaskbar, WindowStartupLocation) = (title, width, SizeToContent.Height, false, false, WindowStartupLocation.CenterOwner);
        CanMinimize = CanMaximize = false;
        var row = Look.Row(8, buttons);
        row.HorizontalAlignment = HorizontalAlignment.Right;
        Content = new Border { Padding = new Thickness(24, 20), Child = Look.Column(14, body, Problem, row) };
        Opened += (_, _) => { if (OperatingSystem.IsWindows()) Keyboard.Here(this); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape && !e.Handled) Close(); };
    }

    protected void Say(string problem) => (Problem.Text, Problem.IsVisible) = (problem, true);

    /// <summary>Runs a change of the hosts, and says so when the file cannot be written.</summary>
    protected bool Try(Action change, Stage stage = Stage.SaveHosts)
    {
        try { change(); return true; }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ErrorLog.Error(stage, problem);
            Say("無法儲存：" + problem.Message);
            return false;
        }
    }

    protected const string SharingStays = "換群組不會自動打開分享；要分享請到「連線設定」開啟。";

    protected static Control Field(string name, Control input, string? hint = null)
    {
        Avalonia.Automation.AutomationProperties.SetName(input, name);
        var label = Look.Text(name, Look.Quiet, 12);
        label.HorizontalAlignment = HorizontalAlignment.Left;
        input.HorizontalAlignment = HorizontalAlignment.Stretch;
        var column = Look.Column(4, label, input);
        if (hint is not null) column.Children.Add(new TextBlock { Text = hint, Foreground = Look.Quiet, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        return column;
    }

    protected static Control Beside(params (Control Control, double Share)[] parts)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        foreach (var (control, share) in parts)
        {
            Grid.SetColumn(control, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition(share, GridUnitType.Star));
            grid.Children.Add(control);
        }
        return grid;
    }

    protected static ComboBox Choice<T>(IReadOnlyList<(string Name, T Value)> options, T now) => new()
    {
        ItemsSource = options.Select(o => o.Name).ToArray(), SelectedIndex = Math.Max(0, options.ToList().FindIndex(o => EqualityComparer<T>.Default.Equals(o.Value, now))),
    };
}

internal sealed class Ask : SmallWindow
{
    private bool _yes;

    /// <summary>
    /// True only when the person presses the button. For something dangerous, or where a yes sends a password, Enter does
    /// nothing by itself, and the button does nothing in the first moment, because the question can appear while the person
    /// is typing or clicking somewhere else.
    /// </summary>
    public static async Task<bool> Show(Window owner, string title, string text, string yes, bool danger = false, bool careful = false, Control? more = null, bool canRefuse = true)
    {
        var window = new Ask();
        var since = System.Diagnostics.Stopwatch.StartNew();
        var body = Look.Column(10, new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap }, Look.Paragraph(text, Look.Quiet));
        if (more is not null) body.Children.Add(more);
        var good = Look.Button(yes, () => { if ((danger || careful) && QuestionRule.IsTooSoon(since.ElapsedMilliseconds)) return; window._yes = true; window.Close(); }, danger ? "danger" : "primary");
        var no = Look.Button("取消", window.Close);
        window.Fill("FastRemote", 460, body, canRefuse ? [no, good] : [good]);
        window.Opened += (_, _) => { since.Restart(); (danger || careful ? no : good).Focus(); };
        await window.ShowDialog(owner);
        return window._yes;
    }

    public static Task Tell(Window owner, string title, string text) => Show(owner, title, text, "知道了", canRefuse: false);
}

/// <summary>A box for a password. It cannot be copied out of the box, and does not go into the undo list or a saved text.</summary>
internal static class PasswordBox
{
    public static TextBox Make() => new() { PasswordChar = '●', RevealPassword = false, IsUndoEnabled = false, MaxLength = 1024 };

    public static byte[] Utf8(TextBox box) => System.Text.Encoding.UTF8.GetBytes(box.Text ?? "");
}

/// <summary>Asks for what is needed to sign in once. Nothing here is kept.</summary>
internal sealed class PasswordWindow : SmallWindow
{
    private (string User, byte[] Password)? _typed;

    public static async Task<(string User, byte[] Password)?> Ask(Window owner, Host host, string? user, bool withPassword)
    {
        var window = new PasswordWindow();
        var since = System.Diagnostics.Stopwatch.StartNew();
        var name = new TextBox { Text = user ?? "", MaxLength = 200 };
        var password = PasswordBox.Make();
        var good = Look.Button("連線", () =>
        {
            if (QuestionRule.IsTooSoon(since.ElapsedMilliseconds)) return;
            if (name.Text?.Trim() is not { Length: > 0 } typed) { window.Say("請輸入帳號。"); return; }
            window._typed = (typed, PasswordBox.Utf8(password));
            password.Text = "";
            window.Close();
        }, "primary");
        good.IsDefault = true;
        var body = Look.Column(12, Look.Text($"登入 {host.Name}", size: 16, weight: FontWeight.SemiBold), Look.Text($"{host.Address}，連接埠 {host.RealPort}", Look.Quiet), Field("帳號", name));
        if (withPassword) body.Children.Add(Field("密碼", password, "只用在這次連線，不會儲存。"));
        window.Fill("登入", 400, body, Look.Button("取消", window.Close), good);
        window.Opened += (_, _) => { since.Restart(); (user is null || !withPassword ? name : password).Focus(); };
        await window.ShowDialog(owner);
        return window._typed;
    }

    public static async Task<string?> Passphrase(Window owner, Host host, bool again)
    {
        var window = new PasswordWindow();
        var box = PasswordBox.Make();
        string? typed = null;
        var since = System.Diagnostics.Stopwatch.StartNew();
        var good = Look.Button("開啟", () => { if (QuestionRule.IsTooSoon(since.ElapsedMilliseconds)) return; typed = box.Text ?? ""; box.Text = ""; window.Close(); }, "primary");
        good.IsDefault = true;
        window.Fill("金鑰檔", 400, Look.Column(12, Look.Text("金鑰檔需要密碼", size: 16, weight: FontWeight.SemiBold), Look.Text(host.Name, Look.Quiet), Field("金鑰檔的密碼", box, "只用在這次連線，不會儲存。")), Look.Button("取消", window.Close), good);
        if (again) window.Say("這個密碼打不開金鑰檔。");
        window.Opened += (_, _) => { since.Restart(); box.Focus(); };
        await window.ShowDialog(owner);
        return typed;
    }
}

internal sealed class AccountWindow : SmallWindow
{
    public Account? Saved { get; private set; }

    public AccountWindow(MainWindow main, Account? account, Protocol protocol, string? reason = null)
    {
        protocol = account?.Protocol ?? protocol;
        var name = new TextBox { Text = account?.Name ?? "", MaxLength = 100, PlaceholderText = "例如：正式環境維運" };
        var user = new TextBox { Text = account?.User ?? "", MaxLength = 200 };
        var domain = new TextBox { Text = account?.Domain ?? "", MaxLength = 200, PlaceholderText = "沒有就留空" };
        var password = PasswordBox.Make();
        password.PlaceholderText = account?.Secret is null ? "" : "已儲存，不變更就留空";
        var keep = new CheckBox { Content = "加密儲存密碼（只有您的 Windows 帳號能解開）", IsChecked = account is null || account.Secret is not null };
        password.IsEnabled = keep.IsChecked == true;
        keep.IsCheckedChanged += (_, _) => password.IsEnabled = keep.IsChecked == true;

        // With a reason it is a question of a tab, which can come up while the person types, and saving goes on to sign in.
        var since = System.Diagnostics.Stopwatch.StartNew();
        var good = Look.Button("儲存", () =>
        {
            if (reason is not null && QuestionRule.IsTooSoon(since.ElapsedMilliseconds)) return;
            if (user.Text?.Trim() is not { Length: > 0 } typedUser) { Say("請輸入帳號。"); return; }
            var typedDomain = domain.Text?.Trim() ?? "";
            if (typedUser.IndexOf('\\') is > 0 and var at && protocol == Protocol.Rdp) (typedDomain, typedUser) = (typedUser[..at], typedUser[(at + 1)..]);
            var id = account?.Id ?? Guid.NewGuid();
            byte[]? secret = null;
            var refused = account is not null && (account.Refused || main.SignIns.IsRefused(account.Id));
            var isNew = keep.IsChecked == true && password.Text is { Length: > 0 };
            if (refused && keep.IsChecked == true && !isNew) { Say("主機拒絕了原本的密碼。請輸入新的密碼，或取消儲存密碼。"); return; }
            if (keep.IsChecked == true)
            {
                if (password.Text is { Length: > 0 } text)
                {
                    if (!OperatingSystem.IsWindows()) { Say("這個系統不能加密儲存密碼。"); return; }
                    if (!Try(() => secret = Protect(text, id), Stage.ProtectPassword)) return;
                }
                // A saved password belongs to one user name. Under another one it would only be a failed sign-in.
                else if (account is { Secret: not null } && Same(account.User, typedUser) && Same(account.Domain, typedDomain)) secret = account.Secret;
                else { Say("請輸入密碼，或取消儲存密碼。"); return; }
            }
            var next = new Account { Id = id, Name = name.Text?.Trim() is { Length: > 0 } given ? given : typedUser, User = typedUser, Domain = typedDomain, Protocol = protocol, Secret = secret };
            if (!Try(() => main.Book.Put(next))) return;
            password.Text = "";
            if (isNew || secret is null) main.SignIns.NewPassword(id);
            Saved = next;
            Close();
        }, "primary");
        good.IsDefault = true;

        var body = Look.Column(12, Look.Text(account is null ? $"新增 {Look.Name(protocol)} 帳號" : $"{Look.Name(protocol)} 帳號", size: 16, weight: FontWeight.SemiBold));
        if (reason is not null) body.Children.Add(Look.Paragraph(reason, Look.Danger));
        body.Children.Add(Field("顯示名稱", name));
        body.Children.Add(protocol == Protocol.Rdp ? Beside((Field("帳號", user), 1), (Field("網域", domain), 1)) : Field("帳號", user));
        body.Children.Add(Field("密碼", password));
        body.Children.Add(keep);
        Fill("帳號", 440, body, Look.Button("取消", Close), good);
        Opened += (_, _) => { since.Restart(); (account is null ? name : password).Focus(); };
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static byte[] Protect(string text, Guid id) => Secrets.Protect(text, id.ToString());

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.Ordinal);
}

internal sealed class HostWindow : SmallWindow
{
    public HostWindow(MainWindow main, Host? host, Guid? inGroup = null)
    {
        var book = main.Book;
        var name = new TextBox { Text = host?.Name ?? "", MaxLength = 200 };
        var address = new TextBox { Text = host?.Address ?? "", MaxLength = 253, PlaceholderText = "名稱或 IP" };
        var port = new TextBox { Text = host is { Port: not 0 } ? $"{host.Port}" : "", MaxLength = 5 };
        var note = new TextBox { Text = host?.Note ?? "", MaxLength = 200 };
        var favorite = new CheckBox { Content = "放進常用", IsChecked = host?.Favorite == true };
        (string Name, Protocol Value)[] protocols = [("RDP（Windows 遠端桌面）", Protocol.Rdp), ("SSH", Protocol.Ssh), ("VNC", Protocol.Vnc)];
        var protocol = Choice(protocols, host?.Protocol ?? Protocol.Rdp);
        (string Name, Guid? Value)[] groups = [("不分組", null), .. GroupList.Paths(book.Now).Select(g => (g.Path, (Guid?)g.Group.Id))];
        var group = Choice(groups, host is null ? inGroup : host.Group);
        var moved = new TextBlock { Text = SharingStays, Foreground = Look.Quiet, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var keyFile = new TextBox { Text = host?.KeyFile ?? "", PlaceholderText = "用密碼登入就留空", IsReadOnly = true };
        var pick = Look.Button("選擇…", async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "選擇 SSH 金鑰檔" });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) keyFile.Text = path;
        });
        var clear = Look.Button("清除", () => keyFile.Text = "");
        var keyRow = new DockPanel { Children = { clear, pick, keyFile } };
        foreach (var button in new[] { clear, pick }) { DockPanel.SetDock(button, Dock.Right); button.Margin = new Thickness(6, 0, 0, 0); }
        var keyField = Field("SSH 金鑰檔", keyRow);
        // For a host that is in the list: the settings are written to it at once, apart from this window.
        var options = Look.Button("連線設定…", async () =>
        {
            if (book.Now.Hosts.FirstOrDefault(h => h.Id == host?.Id) is { } listed) await new OptionsWindow(main, listed).ShowDialog(this);
        });
        options.HorizontalAlignment = HorizontalAlignment.Left;
        // That window shows what the saved group gives, not the one that is picked here.
        var saveFirst = new TextBlock { Text = "換了群組或連線方式，請先儲存，再開連線設定。", Foreground = Look.Quiet, FontSize = 12, TextWrapping = TextWrapping.Wrap };

        var account = new ComboBox();
        var accountRow = new DockPanel();
        var login = Field("登入帳號", accountRow);
        var oneTime = Look.Paragraph("VNC 連線時才輸入密碼，建議透過同一台主機的 SSH 加密連線。", Look.Quiet);
        (string Name, Guid? Value)[] accounts = [];
        void FillAccounts(Guid? select)
        {
            var kind = protocols[protocol.SelectedIndex].Value;
            var trial = new Host { Id = Guid.Empty, Name = "", Address = "", Protocol = kind, Group = groups[group.SelectedIndex].Value };
            var inherited = book.Now.AccountOf(trial);
            accounts = [(inherited is null ? "連線時再輸入" : $"沿用群組：{inherited.Name}", null), .. book.Now.Accounts.Where(a => a.Protocol == kind).Select(a => (a.Name, (Guid?)a.Id))];
            account.ItemsSource = accounts.Select(a => a.Name).ToArray();
            account.SelectedIndex = Math.Max(0, Array.FindIndex(accounts, a => a.Value == select));
            port.PlaceholderText = $"{trial.RealPort}";
            keyField.IsVisible = kind == Protocol.Ssh;
            login.IsVisible = kind != Protocol.Vnc;
            oneTime.IsVisible = kind == Protocol.Vnc;
            options.IsVisible = host is not null;
            options.IsEnabled = book.Now.Hosts.FirstOrDefault(h => h.Id == host?.Id) is not { } saved || saved.Group == groups[group.SelectedIndex].Value && saved.Protocol == kind;
            saveFirst.IsVisible = options.IsVisible && !options.IsEnabled;
            moved.IsVisible = kind == Protocol.Rdp && host is { Protocol: Protocol.Rdp } && host.Group != groups[group.SelectedIndex].Value;
        }
        Guid? Chosen() => account.SelectedIndex >= 0 && account.SelectedIndex < accounts.Length ? accounts[account.SelectedIndex].Value : null;
        FillAccounts(host?.Account);
        protocol.SelectionChanged += (_, _) => FillAccounts(Chosen());
        group.SelectionChanged += (_, _) => FillAccounts(Chosen());
        var add = Look.Button("新增…", async () =>
        {
            var window = new AccountWindow(main, null, protocols[protocol.SelectedIndex].Value);
            await window.ShowDialog(this);
            if (window.Saved is { } saved) FillAccounts(saved.Id);
        });
        accountRow.Children.Add(add);
        accountRow.Children.Add(account);
        DockPanel.SetDock(add, Dock.Right);
        add.Margin = new Thickness(6, 0, 0, 0);

        var good = Look.Button("儲存", () =>
        {
            if (Address.Split(address.Text ?? "") is not { } place) { Say("請輸入正確的主機名稱或 IP。"); return; }
            var number = place.Port;
            if (port.Text?.Trim() is { Length: > 0 } typed && (!int.TryParse(typed, out number) || number is < 1 or > 65535)) { Say("連接埠要在 1 到 65535 之間。"); return; }
            var next = (host ?? new Host { Id = Guid.NewGuid(), Name = "", Address = "" }) with
            {
                Name = name.Text?.Trim() is { Length: > 0 } given ? given : place.Host, Address = place.Host, Port = number, Protocol = protocols[protocol.SelectedIndex].Value,
                Group = groups[group.SelectedIndex].Value, Account = Chosen(), Note = note.Text?.Trim() ?? "", Favorite = favorite.IsChecked == true, KeyFile = keyFile.Text is { Length: > 0 } file ? file : null,
            };
            // Who types an address approves it. Any other change keeps what was approved, and it no longer fits when the
            // account is another one, so the question comes when connecting.
            var typedAddress = host is null || !string.Equals(host.Address, next.Address, StringComparison.OrdinalIgnoreCase) || host.RealPort != next.RealPort && host.Protocol == next.Protocol;
            // As the list says them now: they have a window of their own, which may have saved while this one was open.
            next = next with { Options = (book.Now.Hosts.FirstOrDefault(h => h.Id == next.Id) ?? next).Options };
            if (Try(() => book.Put(typedAddress ? next with { Allowed = book.Now.AllowanceFor(next) } : next))) Close();
        }, "primary");
        good.IsDefault = true;

        Fill(host is null ? "新增主機" : "編輯主機", 500, Look.Column(12,
            Look.Text(host is null ? "新增主機" : host.Name, size: 16, weight: FontWeight.SemiBold),
            Field("名稱", name), Beside((Field("位址", address), 3), (Field("連接埠", port), 1)), Beside((Field("連線方式", protocol), 1), (Field("群組", group), 1)), moved,
            login, oneTime, keyField, Field("備註", note), favorite, Look.Column(4, options, saveFirst)),
            Look.Button("取消", Close), good);
        account.HorizontalAlignment = HorizontalAlignment.Stretch;
        Opened += (_, _) => name.Focus();
    }
}

internal sealed class GroupWindow : SmallWindow
{
    public GroupWindow(MainWindow main, Group? group, Guid? parent = null)
    {
        var book = main.Book;
        var name = new TextBox { Text = group?.Name ?? "", MaxLength = 100 };
        (string Name, Place Value)[] places = [.. new[] { Place.None, Place.Production, Place.Test, Place.Development }.Select(p => (p == Place.None ? "跟上層一樣" : Look.Name(p), p))];
        var place = Choice(places, group?.Place ?? Place.None);
        // A group cannot go into itself or into one of its own.
        (string Name, Guid? Value)[] parents = [("最上層", null), .. GroupList.Paths(book.Now).Where(g => group is null || !GroupList.IsInside(book.Now, g.Group, group.Id)).Select(g => (g.Path, (Guid?)g.Group.Id))];
        var inside = Choice(parents, group is null ? parent : group.Parent);
        (string Name, Guid? Value)[] accounts = [("不指定", null), .. book.Now.Accounts.Select(a => ($"{a.Name}（{Look.Name(a.Protocol)}）", (Guid?)a.Id))];
        var account = Choice(accounts, group?.Account);

        var moved = new TextBlock { Text = SharingStays, Foreground = Look.Quiet, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        inside.SelectionChanged += (_, _) => moved.IsVisible = group is not null && parents[inside.SelectedIndex].Value != group.Parent;

        var good = Look.Button("儲存", () =>
        {
            if (name.Text?.Trim() is not { Length: > 0 } given) { Say("請輸入名稱。"); return; }
            var next = (group ?? new Group { Id = Guid.NewGuid(), Name = "" }) with { Name = given, Place = places[place.SelectedIndex].Value, Parent = parents[inside.SelectedIndex].Value, Account = accounts[account.SelectedIndex].Value };
            next = next with { Options = (book.Now.Groups.FirstOrDefault(g => g.Id == next.Id) ?? next).Options };
            if (Try(() => book.Put(next))) Close();
        }, "primary");
        good.IsDefault = true;
        Fill(group is null ? "新增群組" : "編輯群組", 440, Look.Column(12, Look.Text(group is null ? "新增群組" : group.Name, size: 16, weight: FontWeight.SemiBold), Field("名稱", name),
            Beside((Field("環境", place), 1), (Field("放在", inside), 1)), moved, Field("共用帳號", account, "底下沒有自己指定帳號的主機都用這一組。第一次送出密碼前會請您確認位址。")), Look.Button("取消", Close), good);
        Opened += (_, _) => name.Focus();
    }
}

internal static class GroupList
{
    /// <summary>Every group with the names of the groups around it, in the order of the list.</summary>
    public static IEnumerable<(Group Group, string Path)> Paths(Inventory inventory)
    {
        var seen = new HashSet<Guid>();
        return Under(null, "");
        IEnumerable<(Group, string)> Under(Guid? parent, string path)
        {
            foreach (var group in inventory.Groups.Where(g => g.Parent == parent))
            {
                if (!seen.Add(group.Id)) continue;
                var name = path + group.Name;
                yield return (group, name);
                foreach (var inner in Under(group.Id, name + " / ")) yield return inner;
            }
        }
    }

    public static bool IsInside(Inventory inventory, Group group, Guid outer)
    {
        var seen = new HashSet<Guid>();
        for (Group? next = group; next is not null && seen.Add(next.Id); next = inventory.Groups.FirstOrDefault(g => g.Id == next.Parent))
            if (next.Id == outer) return true;
        return false;
    }
}

internal sealed class AccountsWindow : SmallWindow
{
    public AccountsWindow(MainWindow main)
    {
        var list = new StackPanel { Spacing = 2 };
        void Show()
        {
            list.Children.Clear();
            if (main.Book.Now.Accounts.Count == 0) list.Children.Add(Look.Paragraph("還沒有帳號。一組帳號可以給多台主機共用，改密碼時只改一處。", Look.Quiet));
            foreach (var account in main.Book.Now.Accounts)
            {
                var uses = main.Book.Now.Hosts.Count(h => main.Book.Now.AccountOf(h)?.Id == account.Id);
                var text = Look.Column(1, Look.Text(account.Name, weight: FontWeight.SemiBold),
                    Look.Text($"{Look.Name(account.Protocol)}　{(account.Domain.Length > 0 ? account.Domain + "\\" : "")}{account.User}　{uses} 台主機　{(account.Secret is null ? "每次詢問密碼" : "密碼已加密儲存")}", Look.Quiet, 12));
                foreach (var line in text.Children) line.HorizontalAlignment = HorizontalAlignment.Left;
                var edit = Look.Button("編輯", async () => { await new AccountWindow(main, account, account.Protocol).ShowDialog(this); Show(); });
                var remove = Look.Button("刪除", async () =>
                {
                    var warning = $"目前有 {uses} 台主機使用這個帳號。儲存的密碼會一併刪除。刪除後，主機可能改用上層群組的共用帳號。若沒有適用的帳號，連線時會再詢問。";
                    if (await Ask.Show(this, $"刪除帳號「{account.Name}」？", warning, "刪除", danger: true) && Try(() => main.Book.Remove(account))) Show();
                });
                foreach (var button in new[] { remove, edit }) { DockPanel.SetDock(button, Dock.Right); button.Margin = new Thickness(6, 0, 0, 0); button.VerticalAlignment = VerticalAlignment.Center; }
                list.Children.Add(new Border { Padding = new Thickness(0, 8), BorderBrush = Look.Line, BorderThickness = new Thickness(0, 0, 0, 1), Child = new DockPanel { Children = { remove, edit, text } } });
            }
        }
        Show();
        async void Add(Protocol protocol) { await new AccountWindow(main, null, protocol).ShowDialog(this); Show(); }
        var column = Look.Column(12, Look.Text("帳號", size: 16, weight: FontWeight.SemiBold), new ScrollViewer { MaxHeight = 420, Content = list });
        if (main.Book.Exposed is { } exposed) column.Children.Add(Look.Paragraph(exposed, Look.Quiet));
        Fill("帳號", 560, column,
            Look.Button("新增 RDP 帳號", () => Add(Protocol.Rdp)), Look.Button("新增 SSH 帳號", () => Add(Protocol.Ssh)), Look.Button("關閉", Close, "primary"));
    }
}
