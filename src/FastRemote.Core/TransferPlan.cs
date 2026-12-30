namespace FastRemote.Core;

public enum Direction { Download, Upload }

public enum Choice { Skip, Replace, KeepBoth }

/// <summary>What was at the target when the person was asked. Replacing is only for exactly this.</summary>
public sealed record Existing(long Size, DateTime Modified);

public sealed record LeftOut(string Path, string Reason);

/// <summary>Nothing is transferred or deleted. The message is for the person.</summary>
public sealed class PlanRefused(string reason) : Exception(reason);

public sealed record PlannedFolder(string From, string To);

public sealed class PlannedFile
{
    internal PlannedFile(string from, string to, long size, DateTime modified, Existing? conflict, bool renamed) =>
        (From, To, OriginalTo, Size, Modified, Conflict, WasRenamed) = (from, to, to, size, modified, conflict, renamed);

    public string From { get; }
    /// <summary>A local path for a download, a path of the server for an upload.</summary>
    public string To { get; internal set; }
    internal string OriginalTo { get; }
    public long Size { get; }
    public DateTime Modified { get; }
    public Existing? Conflict { get; }
    /// <summary>The name is not the one that the source has.</summary>
    public bool WasRenamed { get; }
    /// <summary>Only counts when there is a conflict. Nothing is replaced unless the person says so.</summary>
    public Choice Choice { get; internal set; }

    public bool WillRun => Conflict is null || Choice != Choice.Skip;
    internal bool Replaces => Conflict is not null && Choice == Choice.Replace;
}

/// <summary>
/// Everything that a transfer would do, found before anything is changed here or there. Links inside of a folder are never
/// followed, and no name from the server is used on this computer as it is.
/// </summary>
public sealed class TransferPlan
{
    internal const int MostDeep = 64, MostEntries = 200_000, MostNamesTried = 100;
    // Of all paths of a plan together, which names from a server could make huge.
    internal const long MostPathCharacters = 64_000_000;

    private readonly List<PlannedFolder> _folders = [];
    private readonly List<PlannedFile> _files = [];
    private readonly List<LeftOut> _leftOut = [];
    private readonly Dictionary<string, HashSet<string>> _taken = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cut = new(StringComparer.Ordinal);
    private Func<string, long?> _freeSpace = FreeSpace;
    private int _entries;
    private long _pathCharacters;

    private TransferPlan(Direction direction, string root) => (Direction, Root) = (direction, root);

    public Direction Direction { get; }
    /// <summary>The chosen folder. Nothing is written outside of it.</summary>
    public string Root { get; }
    /// <summary>Folders to make, those that hold others first.</summary>
    public IReadOnlyList<PlannedFolder> Folders => _folders;
    public IReadOnlyList<PlannedFile> Files => _files;
    public IReadOnlyList<LeftOut> LeftOut => _leftOut;
    public long TotalBytes => _files.Aggregate(0L, (sum, file) => Add(sum, file.Size));

    // A server can claim any size, which must not wrap around to a small one.
    internal static long Add(long one, long other) => one > long.MaxValue - other ? long.MaxValue : one + other;

    /// <summary>
    /// For after the choices are made: everything that will be written here, also over a file that is there, needs its room.
    /// </summary>
    public void RequireRoom()
    {
        if (Direction == Direction.Download) RequireRoom(_files.Where(file => file.WillRun));
    }

    private void RequireRoom(IEnumerable<PlannedFile> files)
    {
        if (_freeSpace(Root) is { } free && files.Aggregate(0L, (sum, file) => Add(sum, file.Size)) > free)
            throw new PlanRefused("本機磁碟空間不足，沒有傳輸任何東西。");
    }

    internal long? FreeAt(string folder) => _freeSpace(folder);

    /// <summary>
    /// For an upload that keeps both, or that was renamed because another file of it has the name, into a folder whose
    /// listing was cut, when the name turns out to be taken: the next one. False when this is not such a file.
    /// </summary>
    internal bool TakeAnotherName(PlannedFile file)
    {
        var folder = RemotePath.Parent(file.OriginalTo);
        var keepsBoth = file.Choice == Choice.KeepBoth;
        if (!(keepsBoth || file.WasRenamed && file.Conflict is null) || !_cut.Contains(folder)) return false;
        // Numbered from the name that was asked for, so that a number does not get a second one.
        var name = FileNames.Free(keepsBoth ? RemotePath.Name(file.OriginalTo) : Path.GetFileName(file.From), _taken[folder].Contains);
        _taken[folder].Add(name);
        file.To = RemotePath.Join(folder, name);
        return true;
    }

    public void Decide(PlannedFile file, Choice choice)
    {
        if (file.Conflict is null) return;
        var local = Direction == Direction.Download;
        var folder = local ? Path.GetDirectoryName(file.OriginalTo)! : RemotePath.Parent(file.OriginalTo);
        var taken = _taken[folder];
        if (file.Choice == Choice.KeepBoth) taken.Remove(local ? Path.GetFileName(file.To) : RemotePath.Name(file.To));
        file.Choice = choice;
        file.To = file.OriginalTo;
        if (choice != Choice.KeepBoth) return;
        var name = FileNames.Free(local ? Path.GetFileName(file.To) : RemotePath.Name(file.To), taken.Contains);
        taken.Add(name);
        file.To = local ? Path.Combine(folder, name) : RemotePath.Join(folder, name);
    }

    private void Count(int deep)
    {
        if (deep > MostDeep) throw new PlanRefused($"資料夾超過 {MostDeep} 層，沒有傳輸任何東西。");
        if (++_entries > MostEntries) throw new PlanRefused($"項目超過 {MostEntries:N0} 個，沒有傳輸任何東西。請分批傳輸。");
    }

    private void Weigh(string from, string to = "")
    {
        if ((_pathCharacters += from.Length + to.Length) > MostPathCharacters) throw new PlanRefused("項目的路徑太多太長，沒有傳輸任何東西。請分批傳輸。");
    }

    private void Leave(string path, string reason)
    {
        Weigh(path);
        _leftOut.Add(new(path, reason));
    }

    private void Plan(PlannedFolder folder)
    {
        Weigh(folder.From, folder.To);
        _folders.Add(folder);
    }

    private void Plan(PlannedFile file)
    {
        Weigh(file.From, file.To);
        _files.Add(file);
    }

    public static Task<TransferPlan> Download(IRemoteFiles remote, IReadOnlyList<RemoteItem> items, string localFolder, CancellationToken stop) =>
        Download(remote, items, localFolder, FreeSpace, stop);

    internal static async Task<TransferPlan> Download(IRemoteFiles remote, IReadOnlyList<RemoteItem> items, string localFolder, Func<string, long?> freeSpace, CancellationToken stop)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localFolder));
        if (!Directory.Exists(root)) throw new PlanRefused("找不到本機的目的資料夾。");
        var plan = new TransferPlan(Direction.Download, root) { _freeSpace = freeSpace };
        await plan.Into(remote, items, plan.Here(root, exists: true), 1, stop).ConfigureAwait(false);
        // What is there may be skipped, so only what is certain to be written counts before the person is asked.
        plan.RequireRoom(plan._files.Where(file => file.Conflict is null));
        return plan;
    }

    private static long? FreeSpace(string folder)
    {
        try { return new DriveInfo(folder).AvailableFreeSpace; }
        catch (Exception problem) when (problem is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A local folder that files go to: what it holds now, and the names that the plan has given out.</summary>
    private sealed record Local(string Path, Dictionary<string, FileSystemInfo> There, HashSet<string> Claimed, HashSet<string> Taken, Dictionary<string, int> Numbers);

    private Local Here(string path, bool exists)
    {
        var there = new Dictionary<string, FileSystemInfo>(StringComparer.OrdinalIgnoreCase);
        if (exists)
            try
            {
                foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                    there.TryAdd(entry.Name, entry);
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { throw new PlanRefused("無法讀取本機的目的資料夾。"); }
        var taken = new HashSet<string>(there.Keys, StringComparer.OrdinalIgnoreCase);
        _taken[path] = taken;
        return new(path, there, new(StringComparer.OrdinalIgnoreCase), taken, new(StringComparer.OrdinalIgnoreCase));
    }

    private static bool IsLink(FileSystemInfo entry) => entry.LinkTarget is not null;

    private async Task Into(IRemoteFiles remote, IReadOnlyList<RemoteItem> items, Local target, int deep, CancellationToken stop)
    {
        // Names that need no change come first, so that a changed one never takes the place of a real one.
        foreach (var item in items.OrderBy(item => FileNames.Local(item.Name) != item.Name)
            .ThenBy(item => !(target.There.TryGetValue(item.Name, out var same) && same.Name == item.Name)).ThenBy(item => item.Name, StringComparer.Ordinal))
        {
            stop.ThrowIfCancellationRequested();
            Count(deep);
            if (!item.IsUsable || !RemotePath.IsName(item.Name) || FileNames.Local(item.Name) is not { } name)
            {
                Leave(item.Path, "名稱無法使用");
                continue;
            }
            var source = item;
            if (item.Kind == RemoteKind.Link)
            {
                // Inside of a folder a link stays where it is. One that the person picked is followed once, to a file only.
                if (deep > 1) { Leave(item.Path, "資料夾裡的連結不會跟隨"); continue; }
                RemoteItem? end;
                try { end = await remote.Follow(item.Path, stop).ConfigureAwait(false); }
                catch (RemoteFault fault) when (fault.Problem != RemoteProblem.Lost) { Leave(item.Path, fault.ForPerson()); continue; }
                if (end is not { Kind: RemoteKind.File }) { Leave(item.Path, end is { Kind: RemoteKind.Folder } ? "指向資料夾的連結不會跟隨" : "連結指向的不是檔案"); continue; }
                source = end;
            }
            if (source.Kind == RemoteKind.Other) { Leave(item.Path, "不是一般檔案"); continue; }

            var renamed = name != item.Name;
            FileSystemInfo? found = null;
            if (target.Claimed.Contains(name))
            {
                name = FileNames.Free(name, taken => target.Claimed.Contains(taken) || target.There.ContainsKey(taken), target.Numbers);
                renamed = true;
            }
            else if (!target.There.TryGetValue(name, out found))
            {
                // Windows has second names for long ones, which the listing does not show.
                var path = Path.Combine(target.Path, name);
                found = Directory.Exists(path) ? new DirectoryInfo(path) : File.Exists(path) || new FileInfo(path).LinkTarget is not null ? new FileInfo(path) : null;
            }

            if (source.Kind == RemoteKind.Folder)
            {
                if (found is not null && IsLink(found)) { Leave(item.Path, "本機的同名項目是連結"); continue; }
                if (found is FileInfo) { Leave(item.Path, "本機的同名項目是檔案"); continue; }
                if (await Walk(remote, item.Path, stop).ConfigureAwait(false) is not { } list) continue;
                var folder = Path.Combine(target.Path, found?.Name ?? name);
                target.Claimed.Add(found?.Name ?? name);
                target.Taken.Add(found?.Name ?? name);
                if (found is null) Plan(new PlannedFolder(item.Path, folder));
                await Into(remote, list, Here(folder, found is not null), deep + 1, stop).ConfigureAwait(false);
                continue;
            }

            if (found is not null && IsLink(found)) { Leave(item.Path, "本機的同名項目是連結"); continue; }
            if (found is DirectoryInfo) { Leave(item.Path, "本機的同名項目是資料夾"); continue; }
            var file = found as FileInfo;
            var final = file?.Name ?? name;
            target.Claimed.Add(final);
            target.Taken.Add(final);
            Plan(new PlannedFile(source.Path, Path.Combine(target.Path, final), Math.Max(0, source.Size), source.Modified,
                file is null ? null : new(file.Length, file.LastWriteTimeUtc), renamed));
        }
    }

    /// <summary>The items of a folder that its parent has just listed as one, or null when it is left out.</summary>
    private async Task<IReadOnlyList<RemoteItem>?> Walk(IRemoteFiles remote, string path, CancellationToken stop)
    {
        RemoteList list;
        try { list = await remote.List(path, stop).ConfigureAwait(false); }
        catch (RemoteFault fault) when (fault.Problem != RemoteProblem.Lost) { Leave(path, fault.ForPerson()); return null; }
        // Another path means that it has become a link since.
        if (list.Path != path) { Leave(path, "資料夾變成了連結"); return null; }
        if (list.IsCut) throw new PlanRefused("資料夾裡的項目太多，沒有傳輸任何東西。");
        if (list.Hidden > 0) Leave(path, $"有 {list.Hidden} 個項目的名稱無法使用");
        return list.Items;
    }

    /// <summary>A folder of the server that files go to.</summary>
    private sealed record Remote(string Path, Dictionary<string, RemoteItem> There, bool IsCut, HashSet<string> Claimed, HashSet<string> Taken, Dictionary<string, int> Numbers);

    private Remote There(string path, RemoteList? list)
    {
        var there = new Dictionary<string, RemoteItem>(StringComparer.Ordinal);
        foreach (var item in list?.Items ?? []) there.TryAdd(item.Name, item);
        var taken = new HashSet<string>(there.Keys, StringComparer.Ordinal);
        _taken[path] = taken;
        if (list?.IsCut == true) _cut.Add(path);
        return new(path, there, list?.IsCut ?? false, new(StringComparer.Ordinal), taken, new(StringComparer.Ordinal));
    }

    public static async Task<TransferPlan> Upload(IRemoteFiles remote, IReadOnlyList<string> localPaths, string remoteFolder, CancellationToken stop)
    {
        // The person picked this folder, so it may be reached through a link. From here on the real path is used.
        var list = await remote.List(remoteFolder, stop).ConfigureAwait(false);
        var plan = new TransferPlan(Direction.Upload, list.Path);
        var entries = localPaths.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Select(path => Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path));
        await plan.From(remote, entries, plan.There(list.Path, list), 1, stop).ConfigureAwait(false);
        return plan;
    }

    /// <summary>
    /// A name for the second of two sources with the same one, under which nothing is. What a cut listing did not reach is
    /// asked for. Null when every name that was tried is taken.
    /// </summary>
    private static async Task<string?> NewName(IRemoteFiles remote, string name, Remote target, CancellationToken stop)
    {
        for (var tried = 0; tried < MostNamesTried; tried++)
        {
            var free = FileNames.Free(name, taken => target.Claimed.Contains(taken) || target.There.ContainsKey(taken), target.Numbers);
            if (!target.IsCut || await remote.Find(RemotePath.Join(target.Path, free), stop).ConfigureAwait(false) is not { } found) return free;
            target.There.TryAdd(free, found);
            target.Taken.Add(free);
        }
        return null;
    }

    /// <summary>Why a local name is not sent, or null. Windows would open another file under such a name.</summary>
    internal static string? RefusedName(string name, bool windows) =>
        windows && FileNames.LosesItsEnd(name) ? "名稱結尾有點或空白，Windows 會當成另一個檔案" : null;

    private async Task From(IRemoteFiles remote, IEnumerable<FileSystemInfo> entries, Remote target, int deep, CancellationToken stop)
    {
        foreach (var entry in entries)
        {
            stop.ThrowIfCancellationRequested();
            Count(deep);
            // A cloud file is a reparse point too, but it leads nowhere else.
            if (IsLink(entry)) { Leave(entry.FullName, "連結不會上傳"); continue; }
            if (!entry.Exists) { Leave(entry.FullName, "本機找不到"); continue; }
            var name = entry.Name;
            if (!RemotePath.IsName(name)) { Leave(entry.FullName, "名稱無法使用"); continue; }
            if (RefusedName(name, OperatingSystem.IsWindows()) is { } refused) { Leave(entry.FullName, refused); continue; }

            var renamed = false;
            RemoteItem? found = null;
            if (target.Claimed.Contains(name))
            {
                if (await NewName(remote, name, target, stop).ConfigureAwait(false) is not { } other) { Leave(entry.FullName, "主機上找不到可用的名稱"); continue; }
                name = other;
                renamed = true;
            }
            else if (!target.There.TryGetValue(name, out found) && target.IsCut)
                found = await remote.Find(RemotePath.Join(target.Path, name), stop).ConfigureAwait(false);
            var to = RemotePath.Join(target.Path, name);
            if (found is { Kind: RemoteKind.Link }) { Leave(entry.FullName, "主機上的同名項目是連結"); continue; }
            if (found is { Kind: RemoteKind.Other }) { Leave(entry.FullName, "主機上的同名項目不是一般檔案"); continue; }

            if (entry is DirectoryInfo directory)
            {
                if (found is { Kind: RemoteKind.File }) { Leave(entry.FullName, "主機上的同名項目是檔案"); continue; }
                List<FileSystemInfo> inside;
                try { inside = [.. directory.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).Take(MostEntries + 1).OrderBy(child => child.Name, StringComparer.Ordinal)]; }
                catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { Leave(entry.FullName, "無法讀取"); continue; }
                RemoteList? list = null;
                if (found is not null)
                {
                    try { list = await remote.List(to, stop).ConfigureAwait(false); }
                    catch (RemoteFault fault) when (fault.Problem != RemoteProblem.Lost) { Leave(entry.FullName, fault.ForPerson()); continue; }
                    if (list.Path != to) { Leave(entry.FullName, "主機上的同名項目是連結"); continue; }
                }
                else Plan(new PlannedFolder(entry.FullName, to));
                target.Claimed.Add(name);
                target.Taken.Add(name);
                await From(remote, inside, There(to, list), deep + 1, stop).ConfigureAwait(false);
                continue;
            }

            if (found is { Kind: RemoteKind.Folder }) { Leave(entry.FullName, "主機上的同名項目是資料夾"); continue; }
            var file = (FileInfo)entry;
            target.Claimed.Add(name);
            target.Taken.Add(name);
            Plan(new PlannedFile(file.FullName, to, file.Length, file.LastWriteTimeUtc, found is null ? null : new(found.Size, found.Modified), renamed));
        }
    }
}
