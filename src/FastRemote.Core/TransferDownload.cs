namespace FastRemote.Core;

public sealed partial class Transfer
{
    private const string Changed = "傳輸期間檔案被改過";

    /// <summary>Says to Windows that the file came from elsewhere. Without any host name.</summary>
    internal const string Zone = "[ZoneTransfer]\r\nZoneId=3\r\n";

    private static void Mark(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        // A file system without streams is no reason to fail.
        try { File.WriteAllText(path + ":Zone.Identifier", Zone); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    private async Task<string?> DownloadFile(IRemoteFiles remote, TransferFile file, CancellationToken stop)
    {
        var to = file.Plan.To;
        var folder = Path.GetDirectoryName(to)!;
        RequireLocalFolder(folder);
        var item = await remote.Find(file.Plan.From, stop).ConfigureAwait(false) ?? throw new Failed("主機上找不到這個檔案");
        if (item.Kind != RemoteKind.File) throw new Failed("這個項目已經不是一般檔案");
        RequireSamePlace(item, file);
        var size = Math.Max(0, item.Size);
        long have;

        await using (var part = await Continued(remote, file, item, stop).ConfigureAwait(false) ?? NewPart(file, folder))
        {
            have = part.Length;
            part.Position = have;
            // The room was counted for what was planned.
            if (size > file.Plan.Size && _plan.FreeAt(folder) is { } free && size - have > free) throw DiskFull();
            (file.StartSize, file.StartTime) = (size, item.Modified);
            // A size of 0 can be a file whose size nobody knows, such as those in /proc. It is read to its end.
            if (size > 0) Resize(file, size);
            Progress(file, have);
            var most = size > 0 ? size : MostUnsized;
            var buffer = new byte[Tail];
            await using var source = await remote.OpenRead(item.Path, stop).ConfigureAwait(false);
            source.Position = have;
            while (have < most)
            {
                var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, most - have)), stop).ConfigureAwait(false);
                if (count == 0) break;
                BeforeLocalWrite?.Invoke();
                await part.WriteAsync(buffer.AsMemory(0, count), stop).ConfigureAwait(false);
                have += count;
                Progress(file, have);
            }
            if (size == 0 && have == most && await source.ReadAsync(buffer.AsMemory(0, 1), stop).ConfigureAwait(false) != 0)
                throw new Failed("大小不明的檔案超過 64 MB，沒有下載");
            part.Flush(true);
        }

        var now = await remote.Find(file.Plan.From, stop).ConfigureAwait(false);
        if (now is not null) RequireSamePlace(now, file);
        if (now is not { Kind: RemoteKind.File } || now.Size < size || (now.Size == size && now.Modified != item.Modified)) throw new Failed(Changed);
        // Only the start of it has come, which must not take the place of a whole file.
        if (file.Plan.Replaces && now.Size > size) throw new Failed(Changed);
        // Before the unfinished file is looked at: through a link it would only seem to be gone.
        RequireLocalFolder(folder);
        var written = new FileInfo(file.Part!);
        if (written.LinkTarget is not null || written.Length != have || (size > 0 && have != size)) throw new Failed("收到的內容不完整");
        if (size == 0) Resize(file, have);

        MarkDownloaded(file.Part!);
        if (item.Modified.Year is >= 1980 and < 2100)
        {
            try { File.SetLastWriteTimeUtc(file.Part!, item.Modified); }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
        }

        RequireLocalFolder(folder);
        if (file.Plan.Replaces)
        {
            var there = new FileInfo(to);
            var seen = file.Plan.Conflict!;
            if (there.LinkTarget is not null || !there.Exists || there.Length != seen.Size || there.LastWriteTimeUtc != seen.Modified)
                throw new Failed("原本的檔案已經改變，沒有覆寫");
            File.Move(file.Part!, to, overwrite: true);
        }
        else
        {
            try { File.Move(file.Part!, to, overwrite: false); }
            catch (IOException) when (File.Exists(to) || Directory.Exists(to) || new FileInfo(to).LinkTarget is not null) { throw new Failed("同名檔案剛剛出現"); }
        }
        file.Part = null;
        // A file of size 0 was read to its end, not cut at the size that it had.
        return size > 0 && now.Size > size ? "傳輸期間檔案變大，內容只到開始時的大小" : null;
    }

    // Another path than planned means that a folder on the way has become a link.
    private static void RequireSamePlace(RemoteItem item, TransferFile file)
    {
        if (item.Path != file.Plan.From) throw new Failed("主機上的資料夾變成了連結");
    }

    private static IOException DiskFull() => new("The disk is full.", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);

    private static FileStream NewPart(TransferFile file, string folder)
    {
        var name = Path.GetFileName(file.Plan.To);
        for (var attempt = 0; ; attempt++)
        {
            var path = Path.Combine(folder, PartName(name, hidden: false));
            try
            {
                var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
                file.Part = path;
                return stream;
            }
            catch (IOException) when (attempt < 3 && File.Exists(path)) { }
        }
    }

    /// <summary>
    /// The unfinished file of an earlier try, when the source has the size and time that it had then and the last bytes here
    /// are still those there. Otherwise it is removed and null is returned.
    /// </summary>
    private async Task<FileStream?> Continued(IRemoteFiles remote, TransferFile file, RemoteItem item, CancellationToken stop)
    {
        if (file.Part is not { } path) return null;
        var info = new FileInfo(path);
        // A source that has grown may also have been written anew, which its end cannot tell.
        if (info.Exists && info.LinkTarget is null && item.Size >= info.Length && item.Size == file.StartSize && item.Modified == file.StartTime)
        {
            var part = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var same = false;
            try { same = await SameEnd(remote, item.Path, part, part.Length, Tail, stop).ConfigureAwait(false); }
            finally { if (!same) await part.DisposeAsync().ConfigureAwait(false); }
            if (same) return part;
        }
        File.Delete(path);
        file.Part = null;
        Progress(file, 0);
        return null;
    }
}
