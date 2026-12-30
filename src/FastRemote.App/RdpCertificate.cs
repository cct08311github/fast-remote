using System.Diagnostics;
using System.Net;
using Avalonia.Controls;
using Fast.Log;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>
/// The check of the certificate of a host, before any password is handed out or any process is assigned to the tab. What it
/// cannot see is written at <see cref="CertificateProbe"/>.
/// </summary>
internal sealed partial class RdpTab
{
#if FASTREMOTE_CHECKS
    /// <summary>For the self-tests of other things, which connect to servers that say nothing or have a wrong certificate.</summary>
    public static bool SkipsCertificateForTests { get => field && Program.IsSelfTest; set; }
#endif

    private CancellationTokenSource? _looking;
    // What was checked for this attempt: where, and the certificate that the person accepted for it, if there is one.
    private (string Address, int Port, string? Accepted)? _checked;

    /// <summary>False when the attempt ends here, with a card that says why, or has been replaced or cancelled.</summary>
    private async Task<bool> CheckCertificate(int turn)
    {
        _checked = null;
#if FASTREMOTE_CHECKS
        if (SkipsCertificateForTests) return _waiting is not { } pending || await WaitBeforeCheck(turn, pending);
#endif
        var (address, port) = (Host.Address, Host.RealPort);
        ProbeResult found;
        string? recorded;
        IReadOnlyList<IPAddress> addresses = [];
        while (true)
        {
            if (_waiting is { } request && !await WaitBeforeCheck(turn, request)) return false;
            if (turn != _turn) return false;
            const string checking = "正在確認這台主機的身分，還沒有送出任何帳號或密碼。";
            if (_waiting is null) ShowCard("核對主機憑證", checking);
            else ShowCard("核對主機憑證", checking, StopButton(turn));
            Set(TabState.Connecting, "核對憑證中");
            if (turn != _turn) return false;
            recorded = Book.Now.CertificateAt(address, port);
            var limit = _waiting is null ? CertificateProbe.Limit : RdpReturn.CheckLimit(_waitTime.Elapsed);
            if (limit <= TimeSpan.Zero) { StopWait("已到等候時間上限。"); return false; }
            using var looking = _looking = new CancellationTokenSource();
            try { found = await CertificateProbe.Look(address, port, recorded, looking.Token, limit, lookedUp: found => addresses = found); }
            catch (OperationCanceledException) { return false; }
            finally { if (_looking == looking) _looking = null; }
            if (turn != _turn || _waiting is { } pendingRequest && !StillWaiting(turn, pendingRequest)) return false;
            if (!IsStillAt(address, port)) return false;
            if (IsContained && LoopbackRule.IsAll(addresses)) break;
            if (_waiting is not null && RdpReturn.MayWait(found.End)) continue;
            // Another tab can have written one in the meantime.
            if (recorded == Book.Now.CertificateAt(address, port)) break;
        }

        // A name can lead here too. Before anything is asked: no connection would reach it.
        if (IsContained && LoopbackRule.IsAll(addresses))
        {
            SayLoopback();
            return false;
        }

        if (found.End != ProbeEnd.Shown)
        {
            // Its name says what was wrong, such as "TlsFailed".
            ErrorLog.Error(found.End, 0);
            var why = found.End switch
            {
                ProbeEnd.Unreachable => $"無法連到 {address} 的連接埠 {port}。請確認主機已開機、網路暢通，位址和連接埠沒有打錯。",
                ProbeEnd.TimedOut => $"主機在 {CertificateProbe.Limit.TotalSeconds:0} 秒內沒有回應。",
                ProbeEnd.NotRdp => "主機的回應不像遠端桌面，請確認連接埠。",
                ProbeEnd.NoTls => "這台主機沒有提供加密連線（TLS），無法確認它的身分。",
                ProbeEnd.NoCredSsp => "這台主機沒有提供網路層級驗證（NLA）。",
                _ => "和主機建立加密連線失敗，無法確認它的身分。",
            };
            Offer("沒有連線", why + "沒有送出任何帳號或密碼。", RdpReturn.MayWait(found.End));
            Set(TabState.Ended, "無法核對憑證");
            return false;
        }

        if (!found.MayGo)
        {
            var yes = found.Answer == CertificateAnswer.AskChanged ? await ReplaceRecord(address, port, recorded, found.Fingerprint)
                : await Choose("第一次連到這台主機，請核對憑證",
                    $"{Host.Name}\n位址 {address}，連接埠 {port}\n憑證指紋（SHA-256）：\n{Grouped(found.Fingerprint)}\nWindows 無法自行確認這張憑證。請向管理員核對指紋。還沒有送出任何帳號或密碼。",
                    "取消", "連線並記住");
            if (turn != _turn || !IsStillAt(address, port)) return false;
            // The answer was about the record as it was then. Another tab can have written one since.
            if (yes && Book.Now.CertificateAt(address, port) != recorded) return await CheckCertificate(turn);
            // Not saved, not connected: the next time would ask again, or compare with what is out of date.
            if (yes) yes = await Window.Change(() => Book.Change(i => i.WithCertificate(address, port, found.Fingerprint))) && Book.Now.CertificateAt(address, port) == found.Fingerprint;
            if (turn != _turn) return false;
            if (!yes)
            {
                ShowCard("尚未連線", "沒有送出任何帳號或密碼。", Again("連線"));
                Set(TabState.Ended, "尚未連線");
                return false;
            }
        }
        // Only a certificate that the person accepted is written for the control. With a valid chain and no record it
        // makes its own check.
        _checked = (address, port, found.MayGo && recorded is null ? null : found.Fingerprint);
        Set(TabState.Connecting, "連線中");
        return true;
    }

    /// <summary>Whether the connection process will be in a container, which reaches no address of this computer alone.</summary>
#if FASTREMOTE_CHECKS
    private static bool IsContained => !RdpProcess.SignsInHere && !Program.LoopbackContainers;
#else
    private static bool IsContained => true;
#endif

    private void SayLoopback()
    {
        const string title = "連不到這台電腦上的位址";
        NothingSent = true;
        ShowCard(title, "為了安全，每條連線都和其他程式隔開，因此連不到這台電腦自己的位址，例如 127.0.0.1，也包括其他程式在這裡轉接的連接埠。請改填要連的那台主機本身的位址。", Again());
        Set(TabState.Ended, title);
    }

    /// <summary>
    /// False when what is about to start is not what was checked: it leads elsewhere, or the accepted certificate of that
    /// place is another one by now.
    /// </summary>
    private bool IsChecked(string address, int port) =>
#if FASTREMOTE_CHECKS
        SkipsCertificateForTests ||
#endif
        _checked is { } done && done.Address == address && done.Port == port && (done.Accepted is null || Book.Now.CertificateAt(address, port) == done.Accepted);

    /// <summary>A changed certificate takes two answers, and not connecting is the marked one both times.</summary>
    private async Task<bool> ReplaceRecord(string address, int port, string? recorded, string shown)
    {
        var old = recorded is { Length: > 0 } one ? Grouped(one) : "（清單裡有兩個不同的紀錄）";
        var prints = $"原本記住的指紋：\n{old}\n這次看到的指紋：\n{Grouped(shown)}";
        return await Choose("警告：這台主機的憑證和之前不同",
                $"{Host.Name}（{address}，連接埠 {port}）\n可能是主機重灌或換了憑證，也可能是有人冒充這台主機。沒有送出任何帳號或密碼。\n{prints}",
                "不連線", "管理員已確認更換…")
            && await Choose("用新的憑證取代原本的紀錄？", $"只有在管理員確認 {address} 換過憑證時才這樣做。\n{prints}", "不連線", "取代並連線", "danger");
    }

    /// <summary>
    /// A question as a card inside the tab. It takes no keyboard, and a click in its first moment does not count as yes. One
    /// that is never answered, because the tab was closed or connected again, is simply left.
    /// </summary>
    private Task<bool> Choose(string title, string text, string no, string yes, string kind = "quiet")
    {
        var answer = new TaskCompletionSource<bool>();
        var since = Stopwatch.StartNew();
        ShowCard(title, text, Look.Button(no, () => answer.TrySetResult(false), "primary"),
            Look.Button(yes, () => { if (!QuestionRule.IsTooSoon(since.ElapsedMilliseconds)) answer.TrySetResult(true); }, kind));
        Set(TabState.Ended, "等待確認憑證");
        return answer.Task;
    }

    /// <summary>False for a removed or changed target. Return requests stop instead of following the change.</summary>
    private bool IsStillAt(string address, int port)
    {
        if (Book.Now.Hosts.FirstOrDefault(h => h.Id == Host.Id) is not { } now) SayDeleted();
        else if (now.Protocol != Host.Protocol || now.Address != address || now.RealPort != port) RestartAfterChange();
        else return true;
        return false;
    }

    private static string Grouped(string fingerprint) => string.Join(' ', fingerprint.Chunk(4).Select(four => new string(four)));
}
