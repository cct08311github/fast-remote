using FastRemote.Core;

namespace FastRemote.Tests;

/// <summary>A server in memory, which can lie, change things meanwhile, refuse and lose the connection.</summary>
internal sealed class FakeFiles : IRemoteFiles
{
    public sealed class Node(RemoteKind kind)
    {
        public RemoteKind Kind = kind;
        public byte[] Data = [];
        public string? LinkTo;
        public int Mode = 420, Owner = 1000, Group = 1000;
        public DateTime Modified = Then;
        /// <summary>A size that the server says and does not keep to.</summary>
        public long? Claims;
        public bool Endless;
    }

    public static readonly DateTime Then = new(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
    private const int Block = 4096;

    public readonly Dictionary<string, Node> Nodes = new(StringComparer.Ordinal) { ["/"] = new(RemoteKind.Folder) };
    /// <summary>Entries that a listing of a folder has besides the real ones.</summary>
    public readonly Dictionary<string, List<RemoteItem>> Lies = [];
    public readonly HashSet<string> Denied = [];
    public readonly HashSet<string> Cut = [];
    public readonly List<string> Changes = [];
    public Action<string, string>? Meanwhile;
    public int Steps, LoseAt = int.MaxValue;
    public bool Gone, LoseAfterRename, CannotReplace, CannotChown, SaysChownAndDoesNot, Full;
    public int MadeOwner = 1000;
    public long Sent, Received;

    public void Reconnect() => (Gone, LoseAt) = (false, int.MaxValue);

    public Node Folder(string path)
    {
        if (path != "/") Folder(RemotePath.Parent(path));
        return Nodes.TryGetValue(path, out var node) ? node : Nodes[path] = new(RemoteKind.Folder);
    }

    public Node File(string path, byte[] data)
    {
        Folder(RemotePath.Parent(path));
        return Nodes[path] = new(RemoteKind.File) { Data = data };
    }

    public Node Link(string path, string to)
    {
        Folder(RemotePath.Parent(path));
        return Nodes[path] = new(RemoteKind.Link) { LinkTo = to };
    }

    public byte[] Bytes(string path) => Nodes[path].Data;

    private void Step(string what, string path, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Meanwhile?.Invoke(what, path);
        if (++Steps >= LoseAt) Gone = true;
        if (Gone) throw new RemoteFault(RemoteProblem.Lost, "lost");
        if (Denied.Contains(path)) throw new RemoteFault(RemoteProblem.Denied, "denied");
    }

    /// <summary>The real path, following every link; null when it leads nowhere.</summary>
    private string? Real(string path, int depth = 0)
    {
        var at = "/";
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            at = RemotePath.Join(at, part);
            if (!Nodes.TryGetValue(at, out var node)) return null;
            if (node.Kind != RemoteKind.Link) continue;
            if (depth > 8 || Real(node.LinkTo!, depth + 1) is not { } end) return null;
            at = end;
        }
        return at;
    }

    /// <summary>The path with the links on the way followed, and the last part as it is.</summary>
    private string? Place(string path) =>
        path == "/" ? "/" : Real(RemotePath.Parent(path)) is { } parent ? RemotePath.Join(parent, RemotePath.Name(path)) : null;

    private Node Existing(string path) => Real(path) is { } real ? Nodes[real] : throw new RemoteFault(RemoteProblem.Gone, "gone");

    private static RemoteItem Item(string path, Node node) => new(RemotePath.Name(path), path, node.Kind,
        node.Claims ?? node.Data.Length, node.Modified, node.Mode, node.Owner, node.Group) { Handle = node };

    public Task<string> Home(CancellationToken stop) => Task.FromResult("/home");

    public Task<RemoteList> List(string path, CancellationToken stop)
    {
        Step("list", path, stop);
        var real = Real(path) ?? throw new RemoteFault(RemoteProblem.Gone, "gone");
        var items = Nodes.Where(node => node.Key != "/" && RemotePath.Parent(node.Key) == real)
            .Select(node => Item(node.Key, node.Value)).Concat(Lies.GetValueOrDefault(real) ?? []).ToArray();
        return Task.FromResult(new RemoteList(real, items, 0, Cut.Contains(real)));
    }

    public Task<RemoteItem?> Find(string path, CancellationToken stop)
    {
        Step("find", path, stop);
        var place = Place(path);
        return Task.FromResult(place is not null && Nodes.TryGetValue(place, out var node) ? Item(place, node) : null);
    }

    public Task<RemoteItem?> Follow(string path, CancellationToken stop)
    {
        Step("follow", path, stop);
        return Task.FromResult(Real(path) is { } real ? Item(real, Nodes[real]) : null);
    }

    private void Change(string what, string path) => Changes.Add($"{what} {path}");

    private string Free(string path)
    {
        var place = Place(path) ?? throw new RemoteFault(RemoteProblem.Gone, "gone");
        return Nodes.ContainsKey(place) ? throw new RemoteFault(RemoteProblem.Exists, "exists") : place;
    }

    public Task MakeFolder(string path, CancellationToken stop)
    {
        Step("mkdir", path, stop);
        Nodes[Free(path)] = new(RemoteKind.Folder);
        Change("mkdir", path);
        return Task.CompletedTask;
    }

    public Task Delete(RemoteItem item, CancellationToken stop)
    {
        Step("delete", item.Path, stop);
        if (!Nodes.ContainsKey(item.Path)) throw new RemoteFault(RemoteProblem.Gone, "gone");
        if (Nodes.Keys.Any(path => path.StartsWith(item.Path + "/", StringComparison.Ordinal))) throw new RemoteFault(RemoteProblem.Other, "not empty");
        Nodes.Remove(item.Path);
        Change("delete", item.Path);
        return Task.CompletedTask;
    }

    public Task Rename(RemoteItem item, string newName, CancellationToken stop) => MoveNew(item.Path, RemotePath.Join(RemotePath.Parent(item.Path), newName), stop);

    public Task<Stream> OpenRead(string path, CancellationToken stop)
    {
        Step("open", path, stop);
        return Task.FromResult<Stream>(new Content(this, path, Existing(path), 0, stop));
    }

    public Task Create(string path, int mode, CancellationToken stop)
    {
        Step("create", path, stop);
        Nodes[Free(path)] = new(RemoteKind.File) { Mode = mode, Owner = MadeOwner };
        Change("create", path);
        Step("created", path, stop);
        return Task.CompletedTask;
    }

    public async Task Upload(Stream source, string path, IProgress<long> arrived, CancellationToken stop)
    {
        Step("upload", path, stop);
        var node = Existing(path);
        node.Data = [];
        var buffer = new byte[Block];
        long at = 0;
        for (int count; (count = await source.ReadAsync(buffer, stop)) > 0;)
        {
            Step("write", path, stop);
            if (Full) throw new RemoteFault(RemoteProblem.Other, "Failure");
            node.Data = [.. node.Data, .. buffer.AsSpan(0, count)];
            Change("write", path);
            Received += count;
            arrived.Report(at += count);
        }
    }

    public Task<Stream> OpenWrite(string path, long offset, CancellationToken stop)
    {
        Step("openwrite", path, stop);
        return Task.FromResult<Stream>(new Content(this, path, Existing(path), offset, stop));
    }

    public Task SetOwner(string path, int owner, int group, CancellationToken stop)
    {
        Step("chown", path, stop);
        if (CannotChown) throw new RemoteFault(RemoteProblem.Denied, "denied");
        if (!SaysChownAndDoesNot) (Existing(path).Owner, Existing(path).Group) = (owner, group);
        Change("chown", path);
        return Task.CompletedTask;
    }

    public Task SetMode(string path, int mode, CancellationToken stop)
    {
        Step("chmod", path, stop);
        Existing(path).Mode = mode;
        Change("chmod", path);
        return Task.CompletedTask;
    }

    public Task MoveNew(string from, string to, CancellationToken stop)
    {
        Step("movenew", to, stop);
        var target = Free(to);
        Move(from, target);
        return Task.CompletedTask;
    }

    public Task Replace(string from, string to, CancellationToken stop)
    {
        Step("replace", to, stop);
        if (CannotReplace) throw new RemoteFault(RemoteProblem.Unsupported, "no");
        Move(from, Real(to) ?? Place(to)!);
        return Task.CompletedTask;
    }

    private void Move(string from, string to)
    {
        var node = Nodes[from];
        Nodes.Remove(from);
        Nodes[to] = node;
        Change("move", to);
        if (!LoseAfterRename) return;
        (LoseAfterRename, Gone) = (false, true);
        throw new RemoteFault(RemoteProblem.Lost, "lost");
    }

    public Task<bool> IsFull(string folder, CancellationToken stop) => Task.FromResult(Full);

    private sealed class Content(FakeFiles files, string path, Node node, long position, CancellationToken opened) : Stream
    {
        private long _position = position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken stop = default)
        {
            await Task.Yield();
            files.Step("read", path, stop);
            var count = Math.Min(buffer.Length, Block);
            if (!node.Endless) count = (int)Math.Clamp(node.Data.Length - _position, 0, count);
            if (node.Endless) buffer.Span[..count].Clear();
            else node.Data.AsSpan((int)Math.Min(_position, node.Data.Length), count).CopyTo(buffer.Span);
            _position += count;
            files.Sent += count;
            return count;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken stop = default)
        {
            for (var at = 0; at < buffer.Length; at += Block)
            {
                files.Step("write", path, stop);
                var part = buffer.Span.Slice(at, Math.Min(Block, buffer.Length - at));
                var data = new byte[Math.Max(node.Data.Length, _position + part.Length)];
                node.Data.CopyTo(data, 0);
                part.CopyTo(data.AsSpan((int)_position));
                node.Data = data;
                _position += part.Length;
                files.Received += part.Length;
                files.Change("write", path);
            }
            return ValueTask.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken stop)
        {
            files.Step("flush", path, opened);
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => node.Data.Length;
        public override long Position { get => _position; set => _position = value; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
