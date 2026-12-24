using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using FastRemote.Core;

namespace FastRemote.App;

internal enum TabState { Connecting, Connected, Ended }

/// <summary>One open host: the remote screen or terminal, and a card in its place while there is none.</summary>
internal abstract class Tab
{
    private readonly Border _card = new() { Background = Look.Panel, IsVisible = false };

    protected Tab(MainWindow window, Host host)
    {
        (Window, Host) = (window, host);
        Content.Children.Add(_card);
    }

    protected MainWindow Window { get; }
    protected HostBook Book => Window.Book;
    public Host Host { get; private set; }
    public Panel Content { get; } = new() { Background = Look.Desk };
    public TabState State { get; private set; }
    public string Detail { get; private set; } = "";
    public event Action? Changed;

    protected abstract Control Screen { get; }

    /// <summary>Signs in, also a second time. Uses the host as it is in the list now.</summary>
    public void Connect()
    {
        Host = Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) ?? Host;
        ConnectNow();
    }

    protected abstract void ConnectNow();
    public abstract void TakeKeyboard();
    public abstract void Close();

    protected void Set(TabState state, string detail = "")
    {
        (State, Detail) = (state, detail);
        Changed?.Invoke();
    }

    protected void ShowScreen()
    {
        _card.IsVisible = false;
        Screen.IsVisible = true;
    }

    /// <summary>The remote screen is a window of its own that covers everything, so it goes away while there is a card.</summary>
    protected void ShowCard(string title, string text, params Control[] buttons)
    {
        Screen.IsVisible = false;
        var row = Look.Row(8, buttons);
        row.Margin = new Thickness(0, 10, 0, 0);
        _card.Child = new Border
        {
            Background = Look.Card, BorderBrush = Look.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(24, 20), Width = 460,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = Look.Column(8, Look.Row(9, Look.Square(Book.Now.PlaceOf(Host)), Look.Text(Host.Name, Look.Quiet)), Look.Text(title, size: 16, weight: Avalonia.Media.FontWeight.SemiBold), Look.Paragraph(text, Look.Quiet), row),
        };
        _card.IsVisible = true;
    }

    protected Button Again(string text = "重新連線") => Look.Button(text, Connect, "primary");

    /// <summary>
    /// The account to sign in with, and whether its saved password may be used. Null when the person said no. Asks when this
    /// address and this account have not been seen together, and when the password was refused before.
    /// </summary>
    protected async Task<(Account? Account, bool SavedPassword)?> Credentials()
    {
        var account = Book.Now.AccountOf(Host);
        if (account?.Secret is null) return (account, false);
        if (Window.RefusedPasswords.Contains(account.Id))
        {
            if (!await Window.EditAccount(account, "主機上次拒絕了這組密碼。為了避免帳號被鎖，請先確認密碼。")) return null;
            return await Credentials();
        }
        if (Book.Now.MaySendPassword(Host)) return (account, true);

        // What the person sees now is all that a yes is for, even when the list changes while the question is open.
        var shown = Book.Now.AllowanceFor(Host);
        var others = Book.Now.Hosts.Where(h => h.Id != Host.Id && h.Group == Host.Group && h.Group is not null && Book.Now.AccountOf(h)?.Id == account.Id && !Book.Now.MaySendPassword(h)).Select(h => (h.Id, h.Address, Allowance: Book.Now.AllowanceFor(h))).ToArray();
        var all = new CheckBox { Content = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Text = $"同一群組的另外 {others.Length} 台也可以（{string.Join("、", others.Select(h => h.Address))}）" }, IsVisible = others.Length > 0 };
        if (!await Ask.Show(Window, "把儲存的密碼送到這台主機？", $"帳號「{account.Name}」還沒有用在 {Host.Address}。請確認位址正確。", "送出並連線", more: all)) return null;
        var yes = others.Where(_ => all.IsChecked == true).Select(h => (h.Id, h.Allowance)).Append((Host.Id, shown)).ToDictionary(p => p.Item1, p => p.Item2);
        Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => yes.TryGetValue(h.Id, out var allowed) && allowed == i.AllowanceFor(h) ? h with { Allowed = allowed } : h)] });
        Host = Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) ?? Host;
        account = Book.Now.AccountOf(Host);
        return (account, account?.Secret is not null && Book.Now.MaySendPassword(Host));
    }
}

/// <summary>VNC comes in a later step.</summary>
internal sealed class LaterTab : Tab
{
    public LaterTab(MainWindow window, Host host) : base(window, host) => Content.Children.Insert(0, Screen);
    protected override Control Screen { get; } = new Panel();
    protected override void ConnectNow()
    {
        ShowCard("VNC 還沒有做好", "試用版先支援 RDP 與 SSH，VNC 會在第 3 步加入。這台主機的設定會保留。");
        Set(TabState.Ended, "尚未支援");
    }
    public override void TakeKeyboard() { }
    public override void Close() { }
}
