using System.Diagnostics;
using Avalonia.Controls;
using FastRemote.Core;

namespace FastRemote.App;

internal sealed partial class RdpTab
{
    private RdpReturn? _waiting;
    private CancellationTokenSource? _pause;
    private readonly Stopwatch _waitTime = new();
    private bool _cameBack;

    private bool Current(RdpReturn request) =>
        Window.CanReconnect(this) && request.Current(Book.Now, Window.SignIns.IsRefused);

    private Button WaitButton()
    {
        var turn = _turn;
        var request = new RdpReturn(Host, Another ? null : Book.Now.AccountOf(Host), automatic: false, another: Another);
        return Look.Button("等它回來", () =>
        {
            if (turn != _turn) return;
            if (!Current(request)) { StopWait("主機或帳號已變更，請重新確認後再連線。"); return; }
            if (PrepareAttempt()) StartAttempt(request);
        });
    }

    private void Offer(string title, string text, bool canWait)
    {
        if (canWait) ShowCard(title, text, Again(), WaitButton());
        else ShowCard(title, text, Again());
    }

    private Button StopButton(int turn) => Look.Button("停止等待", () =>
    {
        if (turn == _turn && _waiting is not null) StopWait("已停止等待。");
    });

    private void StopWait(string why)
    {
        CancelAttempt();
        _asking?.Drop();
        ShowCard("沒有重新連線", why + "這次等候沒有送出帳號或密碼。", Again());
        Set(TabState.Ended, "已停止等待");
    }

    private void EndWait()
    {
        _waiting = null;
        _pause?.Cancel();
        _waitTime.Stop();
    }

    protected override void AfterListChanged()
    {
        if (_waiting is { } request && !Current(request)) StopWait("清單或連線設定已變更，請重新確認。");
    }

    // The ordinary sign-in queue can restart after editing an account. A return request is for the old
    // destination and identity only, even after the certificate was checked and while another tab signs in.
    protected override void RestartAfterChange()
    {
        if (_waiting is null) base.RestartAfterChange();
        else StopWait("連線資料已變更，請重新確認。");
    }

    private bool Wanted(int turn) => turn == _turn && (_waiting is not { } request || StillWaiting(turn, request));

    private bool StillWaiting(int turn, RdpReturn request)
    {
        if (turn != _turn || _waiting != request) return false;
        if (Current(request) && _waitTime.Elapsed < RdpReturn.Limit) return true;
        StopWait("等候時間已到，或連線設定已變更。");
        return false;
    }

    // The next step is always the same certificate check as for a new connection. This wait never starts
    // an RDP process or holds a turn for an account.
    private async Task<bool> WaitBeforeCheck(int turn, RdpReturn request)
    {
        if (!StillWaiting(turn, request)) return false;
        if (request.Delay(_waitTime.Elapsed) is not { } delay)
        {
            StopWait("主機仍然沒有回應。");
            return false;
        }
        using var pause = _pause = new CancellationTokenSource();
        try
        {
            ShowCard("等它回來", $"只等這台主機，{delay.TotalSeconds:0} 秒後再試，最多等 10 分鐘。主機可用時會依原有設定連線。", StopButton(turn));
            Set(TabState.Connecting, "等待主機");
            await Task.Delay(delay, pause.Token);
            return StillWaiting(turn, request);
        }
        catch (OperationCanceledException) when (pause.IsCancellationRequested) { return false; }
        finally { if (_pause == pause) _pause = null; }
    }

#if FASTREMOTE_CHECKS
    // Exercise Keep and its synchronous Changed event, stopping before sign-in.
    internal bool CheckKeptOnly(TypedSignIn typed)
    {
        if (!Program.IsSelfTest || _waiting is not null || ProcessId != 0 || !NothingSent) throw new InvalidOperationException();
        _waiting = new RdpReturn(Host, Book.Now.AccountOf(Host), automatic: false);
        var turn = ++_turn;
        return Keep(typed) is { } saved && Wanted(turn) && Book.Now.AccountOf(Host)?.Id == saved.Id && Book.Now.MaySendPassword(Host);
    }

    // The real first-sign-in queue, stopping before any credentials are sent.
    internal Task<bool> CheckReturnTurnOnly(Account account)
    {
        if (!Program.IsSelfTest || _waiting is not null || ProcessId != 0 || !NothingSent) throw new InvalidOperationException();
        _waiting = new RdpReturn(Host, account, automatic: true);
        if (!Current(_waiting)) throw new InvalidOperationException("The synthetic wait has no approval.");
        var turn = ++_turn;
        return MayTry(account, () => Wanted(turn), waitingForProcess: true);
    }

    // Ends at the delay. No address lookup or login follows it, even if the test fails to press Stop.
    internal Task<bool> CheckWaitOnly()
    {
        if (!Program.IsSelfTest || _waiting is not null || ProcessId != 0 || !NothingSent) throw new InvalidOperationException();
        _waiting = new RdpReturn(Host, null, automatic: false);
        _waitTime.Restart();
        return WaitBeforeCheck(++_turn, _waiting);
    }
#endif

    public override Task Finish()
    {
        if (_waiting is not null || _cameBack && State == TabState.Connecting)
        {
            CancelAttempt();
            _asking?.Drop();
        }
        return Task.CompletedTask;
    }
}
