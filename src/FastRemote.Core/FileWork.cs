namespace FastRemote.Core;

/// <param name="Folders">How many folders a delete takes away.</param>
/// <param name="Files">How many files.</param>
/// <param name="Unread">How many could not be looked at or have a name that cannot be used.</param>
public sealed record WorkCount(int Folders, int Files, int Unread = 0)
{
    public string Amount => $"{(Unread > 0 ? "至少 " : "")}{Folders:N0} 個資料夾、{Files:N0} 個檔案";
    public string? Warning => Unread > 0 ? $"另有 {Unread:N0} 個項目讀不到，可能無法刪除。" : null;
}

/// <summary>What was deleted and what was not. <see cref="Stopped"/> says why the rest was not tried.</summary>
public sealed record DeleteReport(int Folders, int Files, IReadOnlyList<LeftOut> Failed, string? Stopped)
{
    /// <summary>Of this computer: meant for the recycle bin, and deleted for good all the same.</summary>
    public IReadOnlyList<string> Destroyed { get; init; } = [];
}

/// <summary>The count and the one operation it describes, bound to the connection on which it was counted.</summary>
public sealed class RemoteDeletion
{
    private Func<CancellationToken, Task<DeleteReport>>? _run;
    public WorkCount Count { get; }

    internal RemoteDeletion(WorkCount count, Func<CancellationToken, Task<DeleteReport>> run) => (Count, _run) = (count, run);

    public Task<DeleteReport> Delete(CancellationToken stop)
    {
        var run = Interlocked.Exchange(ref _run, null) ?? throw new InvalidOperationException("Already used.");
        return run(stop);
    }
}

/// <summary>Deleting on the server. A link is deleted as a link, and what it leads to is never touched.</summary>
public static class FileWork
{
    /// <summary>
    /// Whether a folder above <paramref name="path"/> is a link or a mount point, so that the path leads elsewhere than it
    /// says. What the item itself is does not count. Other marks of Windows on a folder, such as of a cloud, are no links.
    /// </summary>
    public static bool IsThroughLink(string path)
    {
        for (var folder = Path.GetDirectoryName(path); folder is not null; folder = Path.GetDirectoryName(folder))
            if (new DirectoryInfo(folder).LinkTarget is not null) return true;
        return false;
    }

    /// <summary>After Windows has reported neither a refusal nor permanent deletion.</summary>
    public static string? RecycleResult(int result, bool aborted, bool isThere) => isThere
        ? "沒有刪除（已取消、使用中，或沒有權限）"
        : result < 0 || aborted ? "項目已不在原處，但 Windows 回報未正常完成，請檢查資源回收筒" : null;

    /// <summary>For the question before deleting. Refuses what is more than a delete goes through.</summary>
    public static async Task<RemoteDeletion> PrepareDelete(IRemoteFiles remote, IReadOnlyList<RemoteItem> items, CancellationToken stop)
    {
        var roots = items.ToArray();
        var counted = new Dictionary<string, (RemoteItem Item, int Children)>(StringComparer.Ordinal);
        var unread = new HashSet<string>(StringComparer.Ordinal);
        var walk = new Walk(remote, counted, unread, delete: false, stop);
        foreach (var item in roots) await walk.Picked(item).ConfigureAwait(false);
        foreach (var failure in walk.Failed) unread.Add(failure.Path);
        return new(new(walk.Folders, walk.Files, walk.Failed.Count + walk.Hidden),
            token => DeleteTree(remote, roots, counted, unread, token));
    }

    private static async Task<DeleteReport> DeleteTree(IRemoteFiles remote, RemoteItem[] items,
        Dictionary<string, (RemoteItem Item, int Children)> counted, HashSet<string> unread, CancellationToken stop)
    {
        var walk = new Walk(remote, counted, unread, delete: true, stop);
        string? stopped = null;
        try
        {
            foreach (var item in items) await walk.Picked(item).ConfigureAwait(false);
        }
        catch (PlanRefused refused) { stopped = refused.Message; }
        catch (RemoteFault fault) when (fault.Problem == RemoteProblem.Lost) { stopped = "連線中斷"; }
        catch (OperationCanceledException) { stopped = "已取消"; }
        return new(walk.Folders, walk.Files, walk.Failed, stopped);
    }

    private sealed class Walk(IRemoteFiles remote, Dictionary<string, (RemoteItem Item, int Children)> counted, HashSet<string> unread, bool delete, CancellationToken stop)
    {
        private const string Changed = "項目已經改變，請重新確認";
        public int Folders, Files, Hidden;
        public readonly List<LeftOut> Failed = [];
        private int _entries;
        private long _pathCharacters;

        public async Task Picked(RemoteItem item)
        {
            stop.ThrowIfCancellationRequested();
            if (!item.IsUsable || !RemotePath.IsName(item.Name)) { Failed.Add(new(item.Path, "名稱無法使用")); return; }
            RemoteItem? now;
            try { now = await remote.Find(item.Path, stop).ConfigureAwait(false); }
            catch (RemoteFault fault) when (fault.Problem != RemoteProblem.Lost) { Failed.Add(new(item.Path, fault.ForPerson())); return; }
            // The person agreed to delete what was on the screen, not what has taken its place.
            if (now != item) { Failed.Add(new(item.Path, Changed)); return; }
            await One(now, 1).ConfigureAwait(false);
        }

        /// <summary>False when the item or something inside of it is left, which <see cref="Failed"/> then says why.</summary>
        private async Task<bool> One(RemoteItem item, int deep)
        {
            stop.ThrowIfCancellationRequested();
            if (deep > TransferPlan.MostDeep) throw new PlanRefused($"資料夾超過 {TransferPlan.MostDeep} 層。");
            if (++_entries > TransferPlan.MostEntries) throw new PlanRefused($"項目超過 {TransferPlan.MostEntries:N0} 個，請分批刪除。");
            if ((_pathCharacters += (long)item.Path.Length + item.Name.Length) > TransferPlan.MostPathCharacters)
                throw new PlanRefused("項目的路徑太多太長，請分批刪除。");
            // Only names and revisions counted before the question may be removed. Unreadable branches stay out
            // even if they become readable while the person is deciding.
            var (children, expectedChildren) = (0, 0);
            if (delete)
            {
                if (!counted.Remove(item.Path, out var confirmed) || confirmed.Item != item)
                {
                    Failed.Add(new(item.Path, unread.Contains(item.Path) ? "確認前無法讀取這個項目" : Changed));
                    return false;
                }
                expectedChildren = confirmed.Children;
            }
            try
            {
                if (item.Kind == RemoteKind.Folder)
                {
                    var list = await remote.List(item.Path, stop).ConfigureAwait(false);
                    // Another path means that it has become a link since its folder listed it.
                    if (list.Path != item.Path) { Failed.Add(new(item.Path, "資料夾變成了連結")); return false; }
                    if (list.IsCut) throw new PlanRefused("資料夾裡的項目太多。");
                    children = list.Hidden == 0 ? list.Items.Count : -1;
                    if (delete && (list.Hidden != 0 || children != expectedChildren))
                    {
                        Failed.Add(new(item.Path, list.Hidden != 0 ? "含有名稱無法使用的項目" : Changed));
                        return false;
                    }
                    Hidden += list.Hidden;
                    var emptied = true;
                    foreach (var child in list.Items)
                    {
                        if (child.IsUsable && RemotePath.IsName(child.Name) && child.Path == RemotePath.Join(list.Path, child.Name))
                            emptied &= await One(child, deep + 1).ConfigureAwait(false);
                        else
                        {
                            Failed.Add(new(child.Path, "名稱無法使用"));
                            emptied = false;
                        }
                    }
                    // The server would only say that it is not empty, which is no reason of its own.
                    if (delete && !emptied) return false;
                }
                // The listing of a large folder may already be old by the time we reach a file in it.
                else if (delete && deep > 1 && await remote.Find(item.Path, stop).ConfigureAwait(false) != item)
                {
                    Failed.Add(new(item.Path, Changed));
                    return false;
                }
                if (delete) await remote.Delete(item, stop).ConfigureAwait(false);
                else if (!counted.TryAdd(item.Path, (item, children)))
                    throw new PlanRefused("同一個項目出現多次，請重新選取。");
                if (item.Kind == RemoteKind.Folder) Folders++;
                else Files++;
                return true;
            }
            catch (RemoteFault fault) when (fault.Problem != RemoteProblem.Lost)
            {
                Failed.Add(new(item.Path, fault.ForPerson()));
                return false;
            }
        }
    }
}
