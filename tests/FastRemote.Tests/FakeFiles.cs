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
    public readonly HashSet<string> Hidden = [];
    public readonly HashSet<string> Cut = [];
    public readonly List<string> Changes = [];
    public Action<string, string>? Meanwhile;
    public int Steps, LoseAt = int.MaxValue;
    public bool Gone, LoseAfterRename, CannotReplace, CannotChown, SaysChownAndDoesNot, Full, CannotReopen, FailClose;
    /// <summary>The mode that a new file gets by the rules of this server, before it is made private.</summary>
    public int MadeOwner = 1000, UsualMode = 420;
    /// <summary>Files that are open now, and every file that content was written into.</summary>
    public int Open;
    public readonly HashSet<Node> Written = [];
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
        node.Claims ?? node.Data.Length, node.Modified, node.Mode, node.Owner, node.Group);

    public Task<string> Home(CancellationToken stop) => Task.FromResult("/home");

    public Task<RemoteList> List(string path, CancellationToken stop)
    {
        Step("list", path, stop);
        var real = Real(path) ?? throw new RemoteFault(RemoteProblem.Gone, "gone");
        var items = Nodes.Where(node => node.Key != "/" && RemotePath.Parent(node.Key) == real)
            .Select(node => Item(node.Key, node.Value)).Concat(Lies.GetValueOrDefault(real) ?? []).ToArray();
        return Task.FromResult(new RemoteList(real, items, Hidden.Contains(real) ? 1 : 0, Cut.Contains(real)));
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
        if (Place(item.Path) is not { } actual || !Nodes.ContainsKey(actual)) throw new RemoteFault(RemoteProblem.Gone, "gone");
        if (Nodes.Keys.Any(path => path.StartsWith(actual + "/", StringComparison.Ordinal))) throw new RemoteFault(RemoteProblem.Other, "not empty");
        Nodes.Remove(actual);
        Change("delete", actual);
        return Task.CompletedTask;
    }

    public Task Rename(RemoteItem item, string newName, CancellationToken stop) => MoveNew(item.Path, RemotePath.Join(RemotePath.Parent(item.Path), newName), stop);

    public Task<Stream> OpenRead(string path, CancellationToken stop)
    {
        Step("open", path, stop);
        var node = Existing(path);
        Open++;
        return Task.FromResult<Stream>(new Content(this, path, node, counted: true));
    }

    public Task<IRemotePart> Create(string path, CancellationToken stop)
    {
        Step("create", path, stop);
        var node = Nodes[Free(path)] = new(RemoteKind.File) { Mode = UsualMode, Owner = MadeOwner };
        Change("create", path);
        Step("created", path, stop);
        node.Mode = 384;
        return Task.FromResult<IRemotePart>(new Part(this, path, node) { UsualMode = UsualMode });
    }

    /// <summary>Follows links, as a real server does when it opens: looking before is the only guard there, and it can be beaten.</summary>
    public Task<IRemotePart> Reopen(string path, CancellationToken stop)
    {
        Step("reopen", path, stop);
        if (CannotReopen) throw new RemoteFault(RemoteProblem.Denied, "denied");
        return Task.FromResult<IRemotePart>(new Part(this, path, Existing(path)));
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
        Move(from, Place(to) ?? throw new RemoteFault(RemoteProblem.Gone, "gone"));
        return Task.CompletedTask;
    }

    private void Move(string from, string to)
    {
        if (Place(from) is not { } actual || !Nodes.Remove(actual, out var node)) throw new RemoteFault(RemoteProblem.Gone, "gone");
        Nodes[to] = node;
        Change("move", to);
        if (!LoseAfterRename) return;
        (LoseAfterRename, Gone) = (false, true);
        throw new RemoteFault(RemoteProblem.Lost, "lost");
    }

    public Task<bool> IsFull(string folder, CancellationToken stop) => Task.FromResult(Full);

    /// <summary>An open file: it stays the same one, whatever happens to its path.</summary>
    private sealed class Part : IRemotePart
    {
        private readonly FakeFiles _files;
        private readonly string _path;
        private readonly Node _node;

        public Part(FakeFiles files, string path, Node node)
        {
            (_files, _path, _node) = (files, path, node);
            files.Open++;
        }

        public int UsualMode { get; init; }

        public Task<RemoteItem> Look(CancellationToken stop)
        {
            _files.Step("look", _path, stop);
            return Task.FromResult(Item(_path, _node));
        }

        public Task SetMode(int mode, CancellationToken stop)
        {
            _files.Step("chmod", _path, stop);
            _node.Mode = mode;
            _files.Change("chmod", _path);
            return Task.CompletedTask;
        }

        public Task SetOwner(int owner, int group, CancellationToken stop)
        {
            _files.Step("chown", _path, stop);
            if (_files.CannotChown) throw new RemoteFault(RemoteProblem.Denied, "denied");
            if (!_files.SaysChownAndDoesNot) (_node.Owner, _node.Group) = (owner, group);
            _files.Change("chown", _path);
            return Task.CompletedTask;
        }

        public async Task<int> Read(long offset, Memory<byte> into, CancellationToken stop)
        {
            await using var content = new Content(_files, _path, _node) { Position = offset };
            return await content.ReadAsync(into, stop);
        }

        public async Task Write(Stream source, long offset, IProgress<long> arrived, CancellationToken stop)
        {
            var buffer = new byte[Block];
            var at = offset;
            for (int count; (count = await source.ReadAsync(buffer, stop)) > 0;)
            {
                _files.Step("write", _path, stop);
                if (_files.Full) throw new RemoteFault(RemoteProblem.Other, "Failure");
                var data = new byte[Math.Max(_node.Data.Length, at + count)];
                _node.Data.CopyTo(data, 0);
                buffer.AsSpan(0, count).CopyTo(data.AsSpan((int)at));
                _node.Data = data;
                _files.Written.Add(_node);
                _files.Change("write", _path);
                _files.Received += count;
                arrived.Report(at += count);
            }
        }

        private bool _closed;

        public Task Complete(CancellationToken stop)
        {
            _files.Step("close", _path, stop);
            if (_files.FailClose) throw new RemoteFault(RemoteProblem.Other, "close failed");
            return DisposeAsync().AsTask();
        }

        public ValueTask DisposeAsync()
        {
            if (!_closed) _files.Open--;
            _closed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Content(FakeFiles files, string path, Node node, bool counted = false) : Stream
    {
        private long _position;
        private bool _closed;

        protected override void Dispose(bool disposing)
        {
            if (disposing && counted && !_closed) files.Open--;
            _closed = true;
            base.Dispose(disposing);
        }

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

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => node.Data.Length;
        public override long Position { get => _position; set => _position = value; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
