using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Input;
using Fast.Log;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>What was typed for one sign-in. The password is encrypted already, tied to <paramref name="Id"/>.</summary>
internal sealed record TypedSignIn(string User, string Domain, Guid Id, byte[] Secret, bool Keep);

/// <summary>
/// Asks for a user name and a password inside the tab that wants them. It is not a window, so it cannot come to the front
/// while the person types somewhere else, and nothing in it accepts a key unless the keyboard is in it: no button is the
/// default one. So the program asks, and Windows never does.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class CredentialCard
{
    private readonly TaskCompletionSource<TypedSignIn?> _done = new();
    private readonly TextBox _user, _domain, _password = PasswordBox.Make();

    public CredentialCard(Account? account, bool mayKeep = true)
    {
        _user = new TextBox { Text = account?.User ?? "", MaxLength = 200 };
        _domain = new TextBox { Text = account?.Domain ?? "", MaxLength = 200, PlaceholderText = "沒有就留空" };
        var keep = new CheckBox { Content = "加密儲存密碼（只有您的 Windows 帳號能解開）", IsChecked = false, IsVisible = mayKeep };
        var problem = Look.Paragraph("", Look.Danger);
        problem.IsVisible = false;
        void Say(string text) => (problem.Text, problem.IsVisible) = (text, true);
        void Accept()
        {
            if (_done.Task.IsCompleted) return;
            if (_user.Text?.Trim() is not { Length: > 0 } user) { Say("請輸入帳號。"); return; }
            if (_password.Text is not { Length: > 0 } password) { Say("請輸入密碼。"); return; }
            var domain = _domain.Text?.Trim() ?? "";
            if (user.IndexOf('\\') is > 0 and var at) (domain, user) = (user[..at], user[(at + 1)..]);
            var id = Guid.NewGuid();
            byte[] secret;
            try { secret = Secrets.Protect(password, id.ToString()); }
            catch (System.ComponentModel.Win32Exception failure)
            {
                ErrorLog.Error(Stage.ProtectPassword, failure);
                Say($"不能加密密碼：{failure.Message}");
                return;
            }
            // Before the answer: whoever waits for it goes on at once.
            _password.Text = "";
            _done.TrySetResult(new TypedSignIn(user, domain, id, secret, keep.IsChecked == true));
        }
        Connect = Look.Button("連線", Accept, "primary");
        View = Look.Column(10, Field("帳號", _user), Field("網域", _domain), Field("密碼", _password), keep, problem, Look.Row(8, Connect, Look.Button("取消", Drop)));
        View.Width = 400;
        View.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || e.Source is not TextBox) return;
            e.Handled = true;
            Accept();
        };
        static Control Field(string name, Control box) => Look.Column(3, Look.Text(name, Look.Quiet, 12), box);
    }

    public Control View { get; }
    public Button Connect { get; }
    public TextBox User => _user;
    public TextBox Password => _password;

    /// <summary>Null when the person said no, or the question is not wanted any more.</summary>
    public Task<TypedSignIn?> Answer => _done.Task;

    public void Focus() => (_user.Text is { Length: > 0 } ? _password : _user).Focus();

    /// <summary>The question is not wanted any more. What was typed is removed.</summary>
    public void Drop()
    {
        _password.Text = "";
        _done.TrySetResult(null);
    }
}
