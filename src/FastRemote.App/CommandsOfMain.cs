using Avalonia.Controls;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>What the main window has to do with running one command on several hosts.</summary>
internal sealed partial class MainWindow
{
    private CommandWindow? _commands;

#if FASTREMOTE_CHECKS
    /// <summary>For the self-test.</summary>
    public CommandWindow? Commands => _commands;
#endif

    /// <summary>
    /// Opens the window that runs a command, or brings it up. There is one at a time.
    /// </summary>
    /// <param name="hosts">The hosts that the person chose, or null for all SSH hosts with none of them checked.</param>
    public async Task RunCommands(IReadOnlyList<Guid>? hosts)
    {
        if (_commands is { } open)
        {
            open.Activate();
            if (!open.TryAdd(hosts)) await Ask.Tell(open, "已經有一次執行開著", "看完結果後按「再執行」，或關閉那個視窗再選主機。");
            return;
        }
        var window = _commands = new CommandWindow(this);
        window.Closed += (_, _) => { if (_commands == window) _commands = null; };
        window.TryPrepare(hosts);
        window.Show(this);
    }

    public IReadOnlyList<Guid> SshAmong(IReadOnlyList<Guid> hosts)
    {
        var wanted = hosts.ToHashSet();
        return [.. Book.Now.Hosts.Where(h => h.Protocol == Protocol.Ssh && wanted.Contains(h.Id)).Select(h => h.Id)];
    }

    public IReadOnlyList<Guid> SshInside(Guid group) =>
        [.. Book.Now.Hosts.Where(h => h.Protocol == Protocol.Ssh && Book.Now.GroupsOf(h).Any(g => g.Id == group)).Select(h => h.Id)];

    // The window of a command is not a question, so tabs may ask theirs while it is open, unless it is asking itself.
    private bool IsQuestion(Window window) => window != _search && window.IsVisible && window is not CommandWindow { IsAsking: false };

    /// <summary>
    /// A server has refused the saved password of an attempt, in a tab or in a run of a command. The account is marked and
    /// every other attempt with that password stops. A password that was typed since is not the refused one.
    /// </summary>
    public void RefuseEverywhere(Account tried, Tab? asking)
    {
        // Never mark a replacement. Other attempts with the old password still have to stop.
        try
        {
            if (Book.Now.IsStillSaved(tried.Id, tried.Secret)) Refuse(tried.Id);
        }
        finally
        {
            foreach (var other in _tabs.ToArray())
                if (other != asking) other.StopRefused(tried);
            _commands?.StopRefused(tried);
        }
    }

    private const string FileStopNotice = "會停止檔案傳輸或刪除。已傳完的檔案會保留。程式會嘗試清除暫存檔。若連線中斷或逾時，上傳的暫存檔可能留在主機上。";

    private static (string Title, string Text) CloseQuestion(int open, int unfinished, bool busy)
    {
        var parts = new List<string>();
        if (busy) parts.Add("關閉 FastRemote " + FileStopNotice);
        if (open > 0) parts.Add("遠端桌面上開著的程式會留在主機上。SSH 裡正在執行的指令可能會停止。");
        if (unfinished > 0) parts.Add($"還有 {unfinished} 台的指令沒有完成，結果不會保留。已經送出的指令可能還在主機上執行。");
        var title = busy ? "傳輸或刪除還沒完成" : open > 0 ? $"關閉並中斷 {open} 條連線？" : "中斷指令並關閉？";
        return (title, string.Join('\n', parts));
    }
}
