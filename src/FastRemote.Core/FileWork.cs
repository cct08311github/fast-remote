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

    /// <summary>For the question before deleting. Refuses what is more than a delete goes through.</summary>
    public static async Task<WorkCount> Count(IRemoteFiles remote, IReadOnlyList<RemoteItem> items, CancellationToken stop)
    {
        var walk = new Walk(remote, delete: false, stop);
        foreach (var item in items) await walk.Picked(item).ConfigureAwait(false);
        return new(walk.Folders, walk.Files, walk.Failed.Count + walk.Hidden);
    }

    public static async Task<DeleteReport> DeleteTree(IRemoteFiles remote, IReadOnlyList<RemoteItem> items, CancellationToken stop)
    {
        var walk = new Walk(remote, delete: true, stop);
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

    private sealed class Walk(IRemoteFiles remote, bool delete, CancellationToken stop)
    {
        public int Folders, Files, Hidden;
        public readonly List<LeftOut> Failed = [];
        private int _entries;

        public async Task Picked(RemoteItem item)
        {
            stop.ThrowIfCancellationRequested();
            if (!item.IsUsable || !RemotePath.IsName(item.Name)) { Failed.Add(new(item.Path, "名稱無法使用")); return; }
            RemoteItem? now;
            try { now = await remote.Find(item.Path, stop).ConfigureAwait(false); }
            catch (RemoteFault fault) when (fault.Problem != RemoteProblem.Lost) { Failed.Add(new(item.Path, fault.ForPerson())); return; }
            // The person agreed to delete what was on the screen, not what has taken its place.
            if (now is null || now.Kind != item.Kind || now.Path != item.Path) { Failed.Add(new(item.Path, "這個項目已經改變")); return; }
            await One(now, 1).ConfigureAwait(false);
        }

        /// <summary>False when the item or something inside of it is left, which <see cref="Failed"/> then says why.</summary>
        private async Task<bool> One(RemoteItem item, int deep)
        {
            stop.ThrowIfCancellationRequested();
            if (deep > TransferPlan.MostDeep) throw new PlanRefused($"資料夾超過 {TransferPlan.MostDeep} 層。");
            if (++_entries > TransferPlan.MostEntries) throw new PlanRefused($"項目超過 {TransferPlan.MostEntries:N0} 個，請分批刪除。");
            try
            {
                if (item.Kind == RemoteKind.Folder)
                {
                    var list = await remote.List(item.Path, stop).ConfigureAwait(false);
                    // Another path means that it has become a link since its folder listed it.
                    if (list.Path != item.Path) { Failed.Add(new(item.Path, "資料夾變成了連結")); return false; }
                    if (list.IsCut && !delete) throw new PlanRefused("資料夾裡的項目太多。");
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
                if (delete) await remote.Delete(item, stop).ConfigureAwait(false);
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
