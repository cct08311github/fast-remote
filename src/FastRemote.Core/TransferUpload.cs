namespace FastRemote.Core;

public sealed partial class Transfer
{
    private const int Private = 6 * 64; // 0600
    // Less than this is sent again: a match of so little says too little about what was opened.
    private const int LeastContinued = 64 * 1024;
    private const string VerifyRename = "連線在改名時中斷，請確認主機上的檔案";
    private const string Appeared = "同名檔案剛剛出現", NotReplaced = "原本的檔案已經改變，沒有覆寫", Owner = "會改變這個檔案的擁有者，所以沒有覆寫";

    private async Task<string?> UploadFile(IRemoteFiles remote, TransferFile file, CancellationToken stop)
    {
        var (from, to) = (file.Plan.From, file.Plan.To);
        var folder = RemotePath.Parent(to);
        var info = new FileInfo(from);
        if (info.LinkTarget is not null) throw new Failed("本機的來源變成了連結");
        if (!info.Exists) throw new Failed("本機找不到這個檔案");
        await using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var (length, time) = (source.Length, File.GetLastWriteTimeUtc(from));
        await RequireRemoteFolder(remote, folder, stop).ConfigureAwait(false);

        if (file.Naming)
        {
            // The connection was lost while the file got its name. Only a whole comparison can tell that it is there.
            if (await remote.Find(to, stop).ConfigureAwait(false) is { Kind: RemoteKind.File } named && named.Size == length
                && await SameEnd(remote, to, source, length, long.MaxValue, stop).ConfigureAwait(false))
            {
                await Remove(remote, file, stop).ConfigureAwait(false);
                Progress(file, length);
                file.Naming = false;
                return file.Part is null ? null : "檔案內容相符，但暫存檔未能移除";
            }
            if (file.Part is not null && await remote.Find(file.Part, stop).ConfigureAwait(false) is null)
            {
                file.Part = null;
                throw new Failed(VerifyRename);
            }
            file.Naming = false;
        }

        if (file.Plan.Replaces) Unchanged(await remote.Find(to, stop).ConfigureAwait(false), file.Plan.Conflict!);
        else to = await FreeName(remote, file, stop).ConfigureAwait(false);

        var (part, have) = await ContinuedUpload(remote, file, source, length, time, stop).ConfigureAwait(false);
        if (part is null)
        {
            part = await NewRemotePart(remote, file, folder, stop).ConfigureAwait(false);
            (file.StartSize, file.StartTime, file.UsualMode) = (length, time, part.UsualMode);
        }
        // Everything from here to the rename is done on the open file, not on what its path leads to.
        await using (part.ConfigureAwait(false))
        {
            // Before the content goes up: an owner that cannot be kept is found while nothing has been sent.
            if (file.Plan.Replaces) await KeepOwner(remote, part, to, stop).ConfigureAwait(false);
            Resize(file, length);
            Progress(file, have);

            if (have < length)
            {
                source.Position = have;
                // A source that grows meanwhile is read no further than it was at the start.
                await using var limited = new Limited(source, length - have);
                await part.Write(limited, have, new Arrived(this, file, length), stop).ConfigureAwait(false);
            }

            var sent = await part.Look(stop).ConfigureAwait(false);
            info.Refresh();
            if (sent.Kind != RemoteKind.File || sent.Size != length || !info.Exists || info.Length != length || source.Length != length
                || info.LastWriteTimeUtc != time) throw new Failed(Changed);
            Progress(file, length);

            // The content is whole, and only now can others be let in.
            if (file.Plan.Replaces)
            {
                var there = Unchanged(await remote.Find(to, stop).ConfigureAwait(false), file.Plan.Conflict!);
                await KeepOwner(remote, part, to, stop).ConfigureAwait(false);
                await part.SetMode(there.Mode, stop).ConfigureAwait(false);
            }
            else await part.SetMode(file.UsualMode!.Value, stop).ConfigureAwait(false);
            await part.Complete(stop).ConfigureAwait(false);
        }

        // The rename goes by path, so what is at the path now must still be a file like the one that was written.
        await RequireRemoteFolder(remote, folder, stop).ConfigureAwait(false);
        if (await remote.Find(file.Part!, stop).ConfigureAwait(false) is not { Kind: RemoteKind.File } last ||
            last.Path != file.Part || last.Size != length) throw new Failed(Changed);
        if (file.Plan.Replaces)
        {
            // Looked at again, as close to the step as can be.
            Unchanged(await remote.Find(to, stop).ConfigureAwait(false), file.Plan.Conflict!);
            file.Naming = true;
            try { await remote.Replace(file.Part!, to, stop).ConfigureAwait(false); }
            catch (RemoteFault fault) when (fault.Problem == RemoteProblem.Unsupported) { throw new Failed("這台主機不支援安全的覆寫，原本的檔案沒有改"); }
        }
        else
        {
            file.Naming = true;
            try { await remote.MoveNew(file.Part!, to, stop).ConfigureAwait(false); }
            catch (RemoteFault fault) when (fault.Problem == RemoteProblem.Exists) { throw new Failed(Appeared); }
        }
        file.Part = null;
        file.Naming = false;
        return null;
    }

    /// <summary>
    /// The name to write to, where nothing is: looked at before any content is sent. Where the person wanted to keep both
    /// or two sources had one name, and the listing of the folder was cut, a name that is taken gives way to the next one.
    /// </summary>
    private async Task<string> FreeName(IRemoteFiles remote, TransferFile file, CancellationToken stop)
    {
        for (var tried = 0; ; tried++)
        {
            if (await remote.Find(file.Plan.To, stop).ConfigureAwait(false) is null) return file.Plan.To;
            if (tried >= TransferPlan.MostNamesTried || !_plan.TakeAnotherName(file.Plan)) throw new Failed(Appeared);
        }
    }

    private static RemoteItem Unchanged(RemoteItem? there, Existing seen) =>
        there is { Kind: RemoteKind.File } && there.Size == seen.Size && there.Modified == seen.Modified ? there : throw new Failed(NotReplaced);

    private static async Task KeepOwner(IRemoteFiles remote, IRemotePart part, string to, CancellationToken stop)
    {
        var there = await remote.Find(to, stop).ConfigureAwait(false) ?? throw new Failed(NotReplaced);
        var made = await part.Look(stop).ConfigureAwait(false);
        if (made.Owner == there.Owner && made.Group == there.Group) return;
        try { await part.SetOwner(there.Owner, there.Group, stop).ConfigureAwait(false); }
        catch (RemoteFault fault) when (fault.Problem != RemoteProblem.Lost) { throw new Failed(Owner); }
        // Some servers say yes and do nothing.
        made = await part.Look(stop).ConfigureAwait(false);
        if (made.Owner != there.Owner || made.Group != there.Group) throw new Failed(Owner);
    }

    private static async Task<IRemotePart> NewRemotePart(IRemoteFiles remote, TransferFile file, string folder, CancellationToken stop)
    {
        var name = RemotePath.Name(file.Plan.To);
        file.UsualMode = null;
        for (var attempt = 0; ; attempt++)
        {
            var path = RemotePath.Join(folder, PartName(name, hidden: true));
            // Remembered before it is made: when the connection is lost here, it may be there. The name is random, so it is ours.
            file.Part = path;
            try { return await remote.Create(path, stop).ConfigureAwait(false); }
            catch (RemoteFault fault) when (fault.Problem == RemoteProblem.Exists)
            {
                file.Part = null;
                if (attempt >= 3) throw;
            }
        }
    }

    /// <summary>
    /// The unfinished file of an earlier try, open, and how much of it can be kept. Otherwise it is removed, and null is
    /// returned with 0.
    /// </summary>
    private async Task<(IRemotePart? Part, long Have)> ContinuedUpload(IRemoteFiles remote, TransferFile file, FileStream source, long length, DateTime time, CancellationToken stop)
    {
        if (file.Part is not { } path) return (null, 0);
        if ((file.UsualMode is not null || file.Plan.Replaces) && length == file.StartSize && time == file.StartTime)
        {
            IRemotePart? part = null;
            var keep = false;
            try
            {
                if (await remote.Find(path, stop).ConfigureAwait(false) is not { Kind: RemoteKind.File } before || before.Path != path)
                    throw new RemoteFault(RemoteProblem.Gone, "The unfinished file changed.");
                part = await remote.Reopen(path, stop).ConfigureAwait(false);
                // Only what the open file says and holds counts, since the path can lead elsewhere by now.
                var there = await part.Look(stop).ConfigureAwait(false);
                if (there.Kind == RemoteKind.File && there.Size >= LeastContinued && there.Size <= length
                    && await SameEnd(part.Read, source, there.Size, UnderWay, stop).ConfigureAwait(false)
                    && await remote.Find(path, stop).ConfigureAwait(false) == before)
                {
                    // It may have had its last mode already.
                    await part.SetMode(Private, stop).ConfigureAwait(false);
                    keep = true;
                    return (part, there.Size);
                }
            }
            // Gone, a link, or a mode that no longer lets it be opened: it starts over.
            catch (RemoteFault fault) when (fault.Problem != RemoteProblem.Lost) { }
            finally
            {
                if (!keep && part is not null) await part.DisposeAsync().ConfigureAwait(false);
            }
        }
        if (await remote.Find(path, stop).ConfigureAwait(false) is { } old)
        {
            if (old.Path != path || old.Kind == RemoteKind.Folder) throw new Failed(Changed);
            await remote.Delete(old, stop).ConfigureAwait(false);
        }
        await RequireRemoteFolder(remote, RemotePath.Parent(path), stop).ConfigureAwait(false);
        file.Part = null;
        Progress(file, 0);
        return (null, 0);
    }

    private sealed class Arrived(Transfer transfer, TransferFile file, long length) : IProgress<long>
    {
        public void Report(long value) => transfer.Progress(file, Math.Clamp(value, 0, length));
    }

    /// <summary>The next so many bytes of a stream. Does not close it.</summary>
    private sealed class Limited(Stream inner, long left) : Stream
    {
        private long _left = left, _position;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) => Took(inner.Read(buffer[..(int)Math.Min(buffer.Length, _left)]));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken stop = default) =>
            Took(await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _left)], stop).ConfigureAwait(false));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken stop) => ReadAsync(buffer.AsMemory(offset, count), stop).AsTask();

        private int Took(int count)
        {
            _left -= count;
            _position += count;
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _position + _left;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
