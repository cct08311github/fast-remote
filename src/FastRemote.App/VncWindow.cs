using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using FastRemote.Core;
using FastRemote.Ssh;

namespace FastRemote.App;

internal sealed class VncSignIn(byte[] password, SshSettings? ssh) : IDisposable
{
    public byte[] Password { get; } = password;
    public SshSettings? Ssh { get; } = ssh;

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(Password);
        if (Ssh?.Password is { } secret) CryptographicOperations.ZeroMemory(secret);
    }
}

/// <summary>Always a one-time sign-in. SSH and VNC have separate credentials.</summary>
internal sealed class VncWindow : SmallWindow
{
    private readonly TextBox _password = PasswordBox.Make(), _sshPassword = PasswordBox.Make();
    private readonly TextBox _user = new() { MaxLength = 200 }, _port = new() { Text = "22", MaxLength = 5 };
    private VncSignIn? _typed;

    public VncWindow(Host host, bool secure)
    {
        var since = Stopwatch.StartNew();
        var body = Look.Column(12,
            Look.Text(secure ? "透過 SSH 連線" : "直接連線，未加密", secure ? Look.Ink : Look.Danger, 16),
            Look.Paragraph($"{host.Name}\n{host.Address}，VNC 連接埠 {host.RealPort}"),
            Look.Paragraph(secure ? "SSH 會連到同一台主機，再開啟該主機上的 VNC 桌面。" :
                "畫面、按鍵與交換的文字都不會加密，也無法核對主機身分。請只在信任的網路使用。", secure ? Look.Quiet : Look.Danger));
        if (secure)
        {
            body.Children.Add(Beside((Field("SSH 帳號", _user), 2), (Field("SSH 連接埠", _port), 1)));
            body.Children.Add(Field("SSH 密碼", _sshPassword));
        }
        body.Children.Add(Field("VNC 密碼", _password, "標準 VNC 使用 1 至 8 個 Latin-1 字元。這次輸入的資料都不會儲存。"));
        var go = Look.Button(secure ? "透過 SSH 連線" : "同意未加密連線", () =>
        {
            if (_typed is not null || QuestionRule.IsTooSoon(since.ElapsedMilliseconds)) return;
            var text = _password.Text ?? "";
            if (text.Length is < 1 or > 8 || !VncSession.CanShare(text)) { Say("請輸入 1 至 8 個 Latin-1 字元。密碼不會自動截短。"); return; }
            SshSettings? settings = null;
            if (secure)
            {
                if (_user.Text?.Trim() is not { Length: > 0 } name || string.IsNullOrEmpty(_sshPassword.Text))
                { Say("請輸入 SSH 帳號與密碼。"); return; }
                if (!int.TryParse(_port.Text, out var port) || port is < 1 or > 65535 || port == host.RealPort)
                { Say("請輸入 1 至 65535 的 SSH 連接埠，不能和 VNC 相同。"); return; }
                settings = new SshSettings { Host = host.Address, Port = port, User = name, Password = PasswordBox.Utf8(_sshPassword) };
            }
            _typed = new VncSignIn(Encoding.Latin1.GetBytes(text), settings);
            Close();
        }, secure ? "primary" : "quiet");
        Fill("VNC 登入", 440, body, Look.Button("取消", Close), go);
        Opened += (_, _) => { since.Restart(); (secure ? _user : _password).Focus(); };
    }

    public async Task<VncSignIn?> AskOnce(Window owner)
    {
        try
        {
            await ShowDialog(owner);
            var result = _typed;
            _typed = null;
            return result;
        }
        finally
        {
            _password.Text = _sshPassword.Text = _user.Text = "";
            _typed?.Dispose();
            _typed = null;
        }
    }
}
