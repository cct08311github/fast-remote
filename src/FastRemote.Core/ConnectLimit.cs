namespace FastRemote.Core;

/// <summary>
/// The time limit for a Remote Desktop connection that never gets anywhere. A host that only offers the old security answers
/// the first packet, and then the control of Windows stays silent for good: no end, no code and no window. Only time on a
/// connection that was sent counts, so what the program itself asks before, like a user name, is never part of it.
/// </summary>
public sealed class ConnectLimit
{
    /// <summary>
    /// Long enough for a slow sign-in. The count stops at the first report that shows that the server got beyond the security
    /// negotiation. The control reports nothing while the password is being checked (CredSSP), before "connected", so a check
    /// that alone takes this long is cut.
    /// </summary>
    public const int Milliseconds = 60_000;

    public const string Title = "主機沒有完成連線";
    public const string Text = "等了一分鐘連線仍未完成，FastRemote 已停止這次嘗試。無法確定主機有沒有回應。這台主機可能不支援網路層級驗證（NLA）；FastRemote 需要它，密碼才不會送到無法確認的主機。請主機管理員開啟 NLA，或再試一次。";

    private bool _isSent, _isPast;
    private long? _since;

    public void Report(string kind)
    {
        if (kind is "asked" or "connecting") _isSent = true;
        // "dialog shown" is not one of these: the control says it also when there is nothing to see.
        else if (kind is "connected" or "signed in" or "sign-in error") _isPast = true;
    }

    /// <param name="now">In milliseconds.</param>
    /// <param name="isPromptVisible">Whether there is something that the person can see and answer. Asked only while counting.</param>
    public bool IsOver(long now, Func<bool> isPromptVisible)
    {
        if (!_isSent || _isPast) return false;
        // Nobody is hurried. After a prompt the count starts from zero.
        if (isPromptVisible()) _since = null;
        else if (_since is not { } since) _since = now;
        else return now - since >= Milliseconds;
        return false;
    }
}
