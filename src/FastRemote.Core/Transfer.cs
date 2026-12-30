using System.Security.Cryptography;

namespace FastRemote.Core;

public enum FileState { Waiting, Running, Done, Skipped, Failed, Interrupted }

/// <summary>The note is why it failed, or what to know about a file that is done.</summary>
public sealed record FileStatus(FileState State, string? Note = null);

public sealed class TransferFile
{
    internal TransferFile(PlannedFile plan) => (Plan, Size) = (plan, plan.Size);

    private volatile FileStatus _status = new(FileState.Waiting);

    public PlannedFile Plan { get; }
    public FileStatus Status { get => _status; internal set => _status = value; }

    // What is needed to go on. Only in memory: nothing about a server is written to disk.
    internal long Size, Done;
    /// <summary>The unfinished file that this object made: beside the target, here or there.</summary>
    internal string? Part;
    /// <summary>Size and time of the source when its transfer began.</summary>
    internal long StartSize;
    internal DateTime StartTime;
    /// <summary>The mode that the server gave the unfinished file by itself, which a new file gets in the end.</summary>
    internal int? UsualMode;
    /// <summary>The connection was lost while the finished file was given its name.</summary>
    internal bool Naming;
}

/// <summary>
/// Runs a plan, one file after the other. A file is written beside its target under a name of its own and gets the real
/// name only when it is whole, so that what was there stays as it was whatever happens. A source is never moved or removed.
/// </summary>
public sealed partial class Transfer
{
    private const int Tail = 64 * 1024;
    // How much of an unfinished file there is compared before an upload goes on. The first try sends blocks of about
    // 32 KiB without waiting for the answers, and the library sets no limit on how many: the window that the server
    // grants does, 2 MiB with OpenSSH. A server that writes them out of order can leave a hole that far before the end.
    private const int UnderWay = 8 * 1024 * 1024;
    private const long MostUnsized = 64 * 1024 * 1024;

    private readonly TransferPlan _plan;
    private readonly TransferFile[] _files;
    private long _done, _total;
    private volatile TransferFile? _current;
    private volatile string? _stopped;
    private int _running;

    public Transfer(TransferPlan plan)
    {
        _plan = plan;
        _files = [.. plan.Files.Select(file => new TransferFile(file))];
        _total = _files.Where(file => file.Plan.WillRun).Aggregate(0L, (sum, file) => TransferPlan.Add(sum, file.Size));
    }

    public IReadOnlyList<TransferFile> Files => _files;
    public long DoneBytes => Interlocked.Read(ref _done);
    public long TotalBytes => Interlocked.Read(ref _total);
    public TransferFile? Current => _current;
    /// <summary>Why the whole run has stopped, when not because of the connection or the person.</summary>
    public string? Stopped => _stopped;
    /// <summary>The last run ended before everything was tried: the connection was lost, or it was cancelled.</summary>
    public bool IsInterrupted { get; private set; }
    /// <summary>An unfinished file of this object is still there, here or on the server.</summary>
    public bool HasUnfinished => _files.Any(file => file.Part is not null);
    /// <summary>Folders that could not be made.</summary>
    public IReadOnlyList<LeftOut> FailedFolders { get; private set; } = [];
    /// <summary>Destinations that were made or confirmed to be folders during the latest run.</summary>
    public int CompletedFolders { get; private set; }

    /// <summary>Stands in for the mark that says where a file came from, so that the tests can see when it is written.</summary>
    internal Action<string> MarkDownloaded { get; init; } = Mark;
    /// <summary>For the tests: called before each block is written to this computer.</summary>
    internal Action? BeforeLocalWrite { get; init; }

    /// <summary>An error of one file only: the others go on.</summary>
    private sealed class Failed(string reason) : Exception(reason);

    /// <summary>
    /// Returns when everything has been tried, or with what was reached when the connection is lost or the person cancels.
    /// Can then be called again, also with a new connection: what is finished is not done again.
    /// </summary>
    public async Task Run(IRemoteFiles remote, CancellationToken stop)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException("The transfer is running.");
        try
        {
            (_stopped, IsInterrupted) = (null, false);
            foreach (var file in _files.Where(file => file.Status.State == FileState.Waiting && !file.Plan.WillRun)) file.Status = new(FileState.Skipped);
            var broken = new List<LeftOut>();
            try { await MakeFolders(remote, broken, stop).ConfigureAwait(false); }
            catch (Exception problem) when (IsInterruption(problem, stop))
            {
                IsInterrupted = true;
                return;
            }
            finally { FailedFolders = broken; }

            foreach (var file in _files)
            {
                if (file.Status.State is not (FileState.Waiting or FileState.Interrupted)) continue;
                if (stop.IsCancellationRequested)
                {
                    IsInterrupted = true;
                    return;
                }
                _current = file;
                var checkingRename = file.Naming;
                file.Status = new(FileState.Running);
                try
                {
                    var note = _plan.Direction == Direction.Download
                        ? await DownloadFile(remote, file, stop).ConfigureAwait(false)
                        : await UploadFile(remote, file, stop).ConfigureAwait(false);
                    file.Status = new(FileState.Done, note);
                }
                catch (Exception problem) when (IsInterruption(problem, stop))
                {
                    file.Status = new(FileState.Interrupted);
                    IsInterrupted = true;
                    return;
                }
                catch (Exception problem) when (problem is not OutOfMemoryException) // The boundary: whatever it is, it is told.
                {
                    var full = await IsFull(remote, file, problem, stop).ConfigureAwait(false);
                    var reason = full ? "磁碟空間不足" : problem switch
                    {
                        Failed => problem.Message,
                        // Said with the side, since this computer can refuse too.
                        RemoteFault { Problem: RemoteProblem.Denied } => "主機上沒有權限",
                        RemoteFault fault => fault.ForPerson(),
                        UnauthorizedAccessException => "本機沒有權限",
                        IOException => "本機檔案讀寫失敗",
                        _ => $"發生未預期的錯誤（{problem.GetType().Name}）",
                    };
                    if (checkingRename && file.Naming && reason != VerifyRename) reason += "。" + VerifyRename;
                    await Remove(remote, file, stop).ConfigureAwait(false);
                    file.Status = new(FileState.Failed, reason);
                    if (!full) continue;
                    _stopped = "磁碟空間不足，已停止傳輸。";
                    return;
                }
            }
        }
        finally
        {
            _current = null;
            Volatile.Write(ref _running, 0);
        }
    }

    // A time limit inside of the connection shows as a cancel that nobody asked for, which is a lost connection too.
    private static bool IsInterruption(Exception problem, CancellationToken stop) =>
        problem is OperationCanceledException or RemoteFault { Problem: RemoteProblem.Lost } || (stop.IsCancellationRequested && problem is not OutOfMemoryException);

    internal static bool IsLocalDiskFull(IOException problem) =>
        OperatingSystem.IsWindows() ? (problem.HResult & 0xFFFF) is 112 or 39 : problem.HResult == 28;

    private async Task<bool> IsFull(IRemoteFiles remote, TransferFile file, Exception problem, CancellationToken stop)
    {
        if (problem is IOException local) return IsLocalDiskFull(local);
        // SFTP has no error of its own for a full disk, so the server is asked, while the unfinished file still takes its room.
        if (_plan.Direction != Direction.Upload || problem is not RemoteFault { Problem: RemoteProblem.Other }) return false;
        try { return await remote.IsFull(RemotePath.Parent(file.Plan.To), stop).ConfigureAwait(false); }
        catch (Exception other) when (other is RemoteFault or OperationCanceledException) { return false; }
    }

    private void Progress(TransferFile file, long done)
    {
        // Reports can arrive from several threads, and each change is counted once.
        var before = Interlocked.Exchange(ref file.Done, done);
        Interlocked.Add(ref _done, done - before);
    }

    private void Resize(TransferFile file, long size)
    {
        Interlocked.Add(ref _total, size - file.Size);
        file.Size = size;
    }

    private async Task MakeFolders(IRemoteFiles remote, List<LeftOut> broken, CancellationToken stop)
    {
        CompletedFolders = 0;
        foreach (var folder in _plan.Folders)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                if (_plan.Direction == Direction.Download)
                {
                    RequireLocalFolder(Path.GetDirectoryName(folder.To)!);
                    if (!Directory.Exists(folder.To)) Directory.CreateDirectory(folder.To);
                    RequireLocalFolder(folder.To);
                }
                else
                {
                    await RequireRemoteFolder(remote, RemotePath.Parent(folder.To), stop).ConfigureAwait(false);
                    var there = await remote.Find(folder.To, stop).ConfigureAwait(false);
                    if (there is null) await remote.MakeFolder(folder.To, stop).ConfigureAwait(false);
                    else if (there.Kind != RemoteKind.Folder) throw new Failed("主機上的同名項目不是資料夾");
                }
                CompletedFolders++;
            }
            catch (Exception problem) when (problem is Failed or IOException or UnauthorizedAccessException || (problem is RemoteFault fault && fault.Problem != RemoteProblem.Lost))
            {
                broken.Add(new(folder.To, problem switch { Failed => problem.Message, RemoteFault remoteFault => remoteFault.ForPerson(), _ => "無法建立資料夾" }));
            }
        }
    }

    /// <summary>Other programs can change things meanwhile: every folder below the chosen one must still be a real one.</summary>
    private void RequireLocalFolder(string folder)
    {
        for (var at = folder; at != _plan.Root; at = Path.GetDirectoryName(at)!)
        {
            if (at is null || !at.StartsWith(_plan.Root, StringComparison.Ordinal)) throw new Failed("目的地不在選擇的資料夾裡");
            var info = new DirectoryInfo(at);
            if (info.LinkTarget is not null) throw new Failed("本機的資料夾是連結");
            if (!info.Exists) throw new Failed("本機的目的資料夾不存在");
        }
    }

    private async Task RequireRemoteFolder(IRemoteFiles remote, string folder, CancellationToken stop)
    {
        // Another path than asked for means that a folder on the way there has become a link.
        var there = await remote.Find(folder, stop).ConfigureAwait(false);
        if (there is not { Kind: RemoteKind.Folder } || there.Path != folder) throw new Failed("主機上的目的資料夾不存在或是連結");
    }

    private static string PartName(string name, bool hidden)
    {
        var tail = $".{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.part";
        var dot = hidden ? "." : "";
        return dot + FileNames.Start(name, FileNames.MostUnits - 1 - tail.Length - dot.Length, 255 - tail.Length - dot.Length) + tail;
    }

    /// <summary>Removes the unfinished file, only by the name that this object made. Keeps the name when that fails.</summary>
    private async Task Remove(IRemoteFiles? remote, TransferFile file, CancellationToken stop)
    {
        if (file.Part is not { } part) return;
        try
        {
            if (_plan.Direction == Direction.Download)
            {
                File.Delete(part);
            }
            else
            {
                if (remote is null) return;
                if (await remote.Find(part, stop).ConfigureAwait(false) is { } there)
                {
                    if (there.Path != part || there.Kind == RemoteKind.Folder) return;
                    await remote.Delete(there, stop).ConfigureAwait(false);
                }
            }
        }
        catch (DirectoryNotFoundException) when (_plan.Direction == Direction.Download) { /* Already gone. */ }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or RemoteFault or OperationCanceledException) { return; }
        file.Part = null;
        file.Naming = false;
        if (file.Status.State != FileState.Done) Progress(file, 0);
    }

    /// <summary>For when the person gives up: removes the unfinished files, those on the server only with a connection.</summary>
    public async Task Clean(IRemoteFiles? remote, CancellationToken stop = default)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException("The transfer is running.");
        try
        {
            foreach (var file in _files) await Remove(remote, file, stop).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private delegate Task<int> ReadAt(long offset, Memory<byte> into, CancellationToken stop);

    private static async Task<bool> SameEnd(IRemoteFiles remote, string path, Stream local, long end, long most, CancellationToken stop)
    {
        await using var there = await remote.OpenRead(path, stop).ConfigureAwait(false);
        there.Position = Math.Max(0, end - most);
        return await SameEnd((_, into, stop) => there.ReadAsync(into, stop).AsTask(), local, end, most, stop).ConfigureAwait(false);
    }

    /// <summary>Whether the last bytes before <paramref name="end"/> are the same here and there.</summary>
    private static async Task<bool> SameEnd(ReadAt there, Stream local, long end, long most, CancellationToken stop)
    {
        var from = Math.Max(0, end - most);
        local.Position = from;
        byte[] mine = new byte[Tail], theirs = new byte[Tail];
        while (from < end)
        {
            var count = (int)Math.Min(Tail, end - from);
            if (await local.ReadAtLeastAsync(mine.AsMemory(0, count), count, false, stop).ConfigureAwait(false) < count) return false;
            for (var read = 0; read < count;)
            {
                var more = await there(from + read, theirs.AsMemory(read, count - read), stop).ConfigureAwait(false);
                if (more <= 0) return false;
                read += more;
            }
            if (!mine.AsSpan(0, count).SequenceEqual(theirs.AsSpan(0, count))) return false;
            from += count;
        }
        return true;
    }
}
