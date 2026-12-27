namespace FastRemote.Core;

public sealed partial class Transfer
{
    private const int Private = 6 * 64, NewFile = 6 * 64 + 4 * 8 + 4; // 0600 and 0644
    private const string NotReplaced = "原本的檔案已經改變，沒有覆寫", Owner = "會改變這個檔案的擁有者，所以沒有覆寫";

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
                return null;
            }
            if (file.Part is not null && await remote.Find(file.Part, stop).ConfigureAwait(false) is null)
            {
                file.Part = null;
                throw new Failed("連線在改名時中斷，請確認主機上的檔案");
            }
            file.Naming = false;
        }

        if (file.Plan.Replaces) Unchanged(await remote.Find(to, stop).ConfigureAwait(false), file.Plan.Conflict!);

        var have = await ContinuedUpload(remote, file, source, length, time, stop).ConfigureAwait(false);
        if (have < 0)
        {
            await NewRemotePart(remote, file, folder, stop).ConfigureAwait(false);
            (file.StartSize, file.StartTime) = (length, time);
        }
        var part = file.Part!;
        // Before the content goes up: an owner that cannot be kept is found while nothing has been sent.
        if (file.Plan.Replaces) await KeepOwner(remote, part, to, stop).ConfigureAwait(false);
        Resize(file, length);
        Progress(file, Math.Max(0, have));

        source.Position = Math.Max(0, have);
        // A source that grows meanwhile is read no further than it was at the start.
        await using var limited = new Limited(source, length - source.Position);
        if (have < 0)
        {
            await remote.Upload(limited, part, new Arrived(this, file, length), stop).ConfigureAwait(false);
        }
        else if (have < length)
        {
            await using var target = await remote.OpenWrite(part, have, stop).ConfigureAwait(false);
            var buffer = new byte[Tail];
            for (int count; (count = await limited.ReadAsync(buffer, stop).ConfigureAwait(false)) > 0;)
            {
                await target.WriteAsync(buffer.AsMemory(0, count), stop).ConfigureAwait(false);
                have += count;
                Progress(file, have);
            }
            await target.FlushAsync(stop).ConfigureAwait(false);
        }

        var sent = await remote.Find(part, stop).ConfigureAwait(false);
        info.Refresh();
        if (sent is not { Kind: RemoteKind.File } || sent.Size != length || !info.Exists || info.Length != length || source.Length != length
            || info.LastWriteTimeUtc != time) throw new Failed(Changed);
        Progress(file, length);

        if (file.Plan.Replaces)
        {
            var there = Unchanged(await remote.Find(to, stop).ConfigureAwait(false), file.Plan.Conflict!);
            await KeepOwner(remote, part, to, stop).ConfigureAwait(false);
            await remote.SetMode(part, there.Mode, stop).ConfigureAwait(false);
            // Looked at again, as close to the step as can be.
            Unchanged(await remote.Find(to, stop).ConfigureAwait(false), file.Plan.Conflict!);
            file.Naming = true;
            try { await remote.Replace(part, to, stop).ConfigureAwait(false); }
            catch (RemoteFault fault) when (fault.Problem == RemoteProblem.Unsupported) { throw new Failed("這台主機不支援安全的覆寫，原本的檔案沒有改"); }
        }
        else
        {
            await remote.SetMode(part, NewFile, stop).ConfigureAwait(false);
            // MoveNew looks first and never replaces. Looking here too would read a large folder twice.
            file.Naming = true;
            try { await remote.MoveNew(part, to, stop).ConfigureAwait(false); }
            catch (RemoteFault fault) when (fault.Problem == RemoteProblem.Exists) { throw new Failed("同名檔案剛剛出現"); }
        }
        file.Naming = false;
        return null;
    }

    private static RemoteItem Unchanged(RemoteItem? there, Existing seen) =>
        there is { Kind: RemoteKind.File } && there.Size == seen.Size && there.Modified == seen.Modified ? there : throw new Failed(NotReplaced);

    private static async Task KeepOwner(IRemoteFiles remote, string part, string to, CancellationToken stop)
    {
        var there = await remote.Find(to, stop).ConfigureAwait(false) ?? throw new Failed(NotReplaced);
        var made = await remote.Find(part, stop).ConfigureAwait(false) ?? throw new Failed(Changed);
        if (made.Owner == there.Owner && made.Group == there.Group) return;
        try { await remote.SetOwner(part, there.Owner, there.Group, stop).ConfigureAwait(false); }
        catch (RemoteFault fault) when (fault.Problem != RemoteProblem.Lost) { throw new Failed(Owner); }
        // Some servers say yes and do nothing.
        made = await remote.Find(part, stop).ConfigureAwait(false) ?? throw new Failed(Changed);
        if (made.Owner != there.Owner || made.Group != there.Group) throw new Failed(Owner);
    }

    private static async Task NewRemotePart(IRemoteFiles remote, TransferFile file, string folder, CancellationToken stop)
    {
        var name = RemotePath.Name(file.Plan.To);
        for (var attempt = 0; ; attempt++)
        {
            var path = RemotePath.Join(folder, PartName(name, hidden: true));
            // Remembered before it is made: when the connection is lost here, it may be there. The name is random, so it is ours.
            file.Part = path;
            try
            {
                await remote.Create(path, Private, stop).ConfigureAwait(false);
                return;
            }
            catch (RemoteFault fault) when (fault.Problem == RemoteProblem.Exists)
            {
                file.Part = null;
                if (attempt >= 3) throw;
            }
        }
    }

    /// <summary>How much of an earlier try can be kept, or -1 to start over, after removing what was there.</summary>
    private async Task<long> ContinuedUpload(IRemoteFiles remote, TransferFile file, FileStream source, long length, DateTime time, CancellationToken stop)
    {
        if (file.Part is not { } part) return -1;
        var there = await remote.Find(part, stop).ConfigureAwait(false);
        if (there is { Kind: RemoteKind.File } && there.Size >= 0 && there.Size <= length && length == file.StartSize && time == file.StartTime
            && await SameEnd(remote, part, source, there.Size, UnderWay, stop).ConfigureAwait(false)) return there.Size;
        if (there is not null && there.Kind != RemoteKind.Folder) await remote.Delete(there, stop).ConfigureAwait(false);
        file.Part = null;
        Progress(file, 0);
        return -1;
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
