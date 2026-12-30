using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using FastRemote.Core;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace FastRemote.Ssh;

/// <summary>
/// The files of a server over SFTP. SSH.NET follows a link at the end of nearly every path that it is given, so content,
/// mode and owner go through an open file, and names are looked up, renamed and deleted with requests that follow no
/// link at the end (<see cref="SftpRaw"/>).
/// </summary>
public sealed class SftpFiles : IRemoteFiles, IDisposable
{
    internal const int MostListed = 50_000;
    // Of one listing, which a server that lies could make endless or huge.
    private const int LongestName = 4096;
    private const long MostNameCharacters = 16_000_000;
    // Blocks of 32 KiB that are on their way at the same time.
    private const int MostUnderWay = 64;
    private const int Private = 6 * 64; // 0600

    private readonly SftpClient _client;
    private readonly string _home;
    // How long a cancel waits for a server that says nothing, and at most for one that still answers.
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(5), Longest = TimeSpan.FromSeconds(60);

    private int _lost, _disposed;
    // When the last answer to a write came.
    private long _answered;
    // The mode of new files of the server, in the folder that it was last looked up for.
    private sealed record Usual(string Folder, int Mode);
    private Usual? _usual;
    // Closing the client does not end the waits for answers that are under way, so this does.
    private readonly CancellationTokenSource _closed = new();

    private SftpFiles(SftpClient client, string home) => (_client, _home) = (client, home);

    public static Task<SftpFiles> Open(SshSettings settings, HostKeys keys, Func<HostKey, bool> accept, CancellationToken stop = default) =>
        SshConnect.Open(settings, keys, accept, info => new SftpClient(info) { OperationTimeout = TimeSpan.FromSeconds(30) }, client =>
        {
            client.KeepAliveInterval = TimeSpan.FromSeconds(30);
            var files = new SftpFiles(client, client.WorkingDirectory);
            client.ErrorOccurred += (_, _) => files.SetLost();
            if (!files.IsConnected()) files.SetLost();
            return files;
        }, stop);

    /// <summary>Raised once, on a thread of the connection, when the connection has ended by itself.</summary>
    public event Action? Lost;

    public bool IsLost => Volatile.Read(ref _lost) != 0;

    // Closing it oneself is no loss, whatever the library says while it closes.
    private void SetLost()
    {
        if (Volatile.Read(ref _disposed) == 0 && Interlocked.Exchange(ref _lost, 1) == 0) Lost?.Invoke();
    }

    public void Dispose()
    {
        // Once: whoever hears of a loss closes it too, at the same time as the one who saw it.
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _closed.Cancel(); }
        finally
        {
            try { _client.Dispose(); }
            catch (Exception problem) when (problem is SshException or SocketException or IOException or ObjectDisposedException) { }
        }
    }

    public Task<string> Home(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        return Task.FromResult(_home);
    }

    public Task<RemoteList> List(string path, CancellationToken stop) => Do(async () =>
    {
        var folder = (await _client.GetAsync(Checked(path), stop).ConfigureAwait(false)).FullName;
        var items = new List<RemoteItem>();
        var (hidden, seen, characters, cut) = (0, 0, 0L, false);
        await foreach (var file in _client.ListDirectoryAsync(folder, stop).ConfigureAwait(false))
        {
            // Every entry counts, also "." and "..", which a server can send without end.
            if (++seen > MostListed + 2) { cut = true; break; }
            var name = file.Name;
            if ((characters += name.Length) > MostNameCharacters) { cut = true; break; }
            if (name is "." or ".." && file.FullName == RemotePath.Join(folder, name)) continue;
            if (items.Count + hidden >= MostListed) { cut = true; break; }
            if (name.Length > LongestName || file.FullName.Length > LongestName || !RemotePath.IsEntry(folder, name, file.FullName)) hidden++;
            else items.Add(Item(name, file.FullName, file.Attributes));
        }
        return new RemoteList(folder, items, hidden, cut);
    }, stop);

    public Task<RemoteItem?> Find(string path, CancellationToken stop) => Do(() => FindItem(Checked(path), stop), stop);

    public Task<RemoteItem?> Follow(string path, CancellationToken stop) => Do(async () =>
    {
        var end = await Try(Checked(path), stop).ConfigureAwait(false);
        return end is null || end.IsSymbolicLink ? null : Item(end.Name, end.FullName, end.Attributes);
    }, stop);

    public Task MakeFolder(string path, CancellationToken stop) => Do(async () =>
    {
        if (await FindItem(Checked(path), stop).ConfigureAwait(false) is not null) throw Exists();
        // The library would resolve a link that appears at this name, and make the folder where it leads to.
        var folder = await InRealFolder(path, stop).ConfigureAwait(false);
        await SftpRaw.RequestMkDirAsync(SftpRaw.Of(_client), folder, stop).ConfigureAwait(false);
        return true;
    }, stop);

    public Task Delete(RemoteItem item, CancellationToken stop) => Do(async () =>
    {
        var (session, path) = (SftpRaw.Of(_client), Entry(item));
        await (item.Kind == RemoteKind.Folder ? SftpRaw.RequestRmDirAsync(session, path, stop) : SftpRaw.RequestRemoveAsync(session, path, stop)).ConfigureAwait(false);
        return true;
    }, stop);

    public Task Rename(RemoteItem item, string newName, CancellationToken stop) => Do(async () =>
    {
        if (!RemotePath.IsName(newName)) throw Unusable();
        var from = Entry(item);
        await Move(from, RemotePath.Join(RemotePath.Parent(from), newName), stop).ConfigureAwait(false);
        return true;
    }, stop);

    public Task<Stream> OpenRead(string path, CancellationToken stop) => Do<Stream>(async () =>
        new Wrapped(this, await Opened(Checked(path), FileMode.Open, FileAccess.Read, stop).ConfigureAwait(false)), stop);

    public Task<IRemotePart> Create(string path, CancellationToken stop) => Do<IRemotePart>(async () =>
    {
        SftpFileStream made;
        try
        {
            var session = SftpRaw.Of(_client);
            var handle = await SftpRaw.RequestCreateAsync(session, _client.ConnectionInfo.Encoding, Checked(path), Private, stop).ConfigureAwait(false);
            made = SftpRaw.Stream(session, path, FileAccess.ReadWrite, canSeek: true, (int)SftpRaw.CalculateOptimalReadLength(session, _client.BufferSize),
                (int)SftpRaw.CalculateOptimalWriteLength(session, _client.BufferSize, handle), handle, position: 0, reader: null);
        }
        catch (SftpException problem) when (problem.StatusCode == Renci.SshNet.Sftp.StatusCode.Failure)
        {
            // SFTP has no error of its own for this.
            if (await FindItem(path, stop).ConfigureAwait(false) is not null) throw Exists(problem);
            throw;
        }
        var part = new Part(this, made, path);
        try
        {
            // It was made with this mode. A server can pay no attention to that, and a rule of its own can take some away.
            await part.SetMode(Private, stop).ConfigureAwait(false);
            part.UsualMode = await UsualMode(RemotePath.Parent(path), stop).ConfigureAwait(false);
        }
        catch
        {
            await part.DisposeAsync().ConfigureAwait(false);
            // After a cancel the caller, who knows the name, removes it when it can: a server may not answer now.
            if (!stop.IsCancellationRequested) await RemoveMade(path).ConfigureAwait(false);
            throw;
        }
        return part;
    }, stop);

    private async Task<int> UsualMode(string folder, CancellationToken stop)
    {
        if (_usual is { } known && known.Folder == folder) return known.Mode;
        var mode = (await Probe(folder, stop).ConfigureAwait(false)).Mode;
        _usual = new(folder, mode);
        return mode;
    }

    /// <summary>
    /// What a file is like that the server makes in a folder by its own rules: an empty one, under a name that nothing
    /// has, is made, looked at and removed. Nothing is ever written into it.
    /// </summary>
    private async Task<RemoteItem> Probe(string folder, CancellationToken stop)
    {
        var path = RemotePath.Join(folder, $".fastremote-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}.tmp");
        var session = SftpRaw.Of(_client);
        stop.ThrowIfCancellationRequested();
        var mayBeThere = true;
        byte[]? handle = null;
        try
        {
            try { handle = await SftpRaw.RequestCreateAsync(session, _client.ConnectionInfo.Encoding, path, mode: null, stop).ConfigureAwait(false); }
            catch (SftpException)
            {
                mayBeThere = false;
                throw;
            }
            return Item(RemotePath.Name(path), path, await SftpRaw.RequestFStatAsync(session, handle, stop).ConfigureAwait(false));
        }
        finally
        {
            // Also after a cancel: nobody else knows the name. A server that says nothing ends the connection, as anywhere.
            if (mayBeThere)
            {
                try
                {
                    if (handle is not null) await Bounded(SftpRaw.RequestCloseAsync(session, handle, CancellationToken.None), stop).ConfigureAwait(false);
                }
                catch (Exception problem) when (problem is SshException or SocketException or ObjectDisposedException or OperationCanceledException) { }
                try { await Bounded(SftpRaw.RequestRemoveAsync(session, path, CancellationToken.None), stop).ConfigureAwait(false); }
                catch (Exception problem) when (problem is SshException or SocketException or ObjectDisposedException or OperationCanceledException) { }
            }
        }
    }

    // The library would resolve a link that has taken the place of the file, and remove what it leads to.
    private async Task RemoveMade(string path)
    {
        try
        {
            if (await FindItem(path, CancellationToken.None).ConfigureAwait(false) is { Kind: RemoteKind.File } made && made.Path == path)
                await SftpRaw.RequestRemoveAsync(SftpRaw.Of(_client), made.Path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception problem) when (problem is SshException or SocketException or ObjectDisposedException or OperationCanceledException or RemoteFault) { }
    }

    public Task<IRemotePart> Reopen(string path, CancellationToken stop) => Do<IRemotePart>(async () =>
    {
        // A link that takes its place just after is opened through. The caller compares what it reads before it writes.
        await RequireFile(path, stop).ConfigureAwait(false);
        return new Part(this, await Opened(path, FileMode.Open, FileAccess.ReadWrite, stop).ConfigureAwait(false), path);
    }, stop);

    public Task MoveNew(string from, string to, CancellationToken stop) => Do(async () =>
    {
        await Move(Checked(from), await InRealFolder(Checked(to), stop).ConfigureAwait(false), stop).ConfigureAwait(false);
        return true;
    }, stop);

    public Task Replace(string from, string to, CancellationToken stop) => Do(async () =>
    {
        // The server renames over the entry itself: a link at the new name is replaced, not followed.
        var (source, target, session) = (Checked(from), await InRealFolder(Checked(to), stop).ConfigureAwait(false), SftpRaw.Of(_client));
        await Bounded(Task.Run(() => SftpRaw.RequestPosixRename(session, source, target), stop), stop).ConfigureAwait(false);
        return true;
    }, stop);

    public async Task<bool> IsFull(string folder, CancellationToken stop)
    {
        try
        {
            var disk = await _client.GetStatusAsync(Checked(folder), stop).ConfigureAwait(false);
            return FileList.IsFullDisk(disk.BlockSize, disk.TotalBlocks, disk.AvailableBlocks);
        }
        catch (Exception problem) when (problem is SshException or SocketException or ObjectDisposedException or NotSupportedException or RemoteFault) { return false; }
    }

    private static RemoteFault Exists(Exception? inner = null) => new(RemoteProblem.Exists, "There is something with this name.", inner);

    private static string Checked(string path) => RemotePath.IsSayable(path) ? path : throw Unusable();

    private static RemoteFault Unusable() => new(RemoteProblem.Other, "The path cannot be used.") { Reason = RemoteReason.UnusableName };

    /// <summary>The path of an item of a listing, which is used as it is.</summary>
    private static string Entry(RemoteItem item) => item.IsUsable ? Checked(item.Path) : throw Unusable();

    private static short Octal(int mode) => short.Parse(Convert.ToString(mode & 511, 8), CultureInfo.InvariantCulture);

    /// <summary>What the library finds at a path, which is what a link there leads to; null when that is nothing.</summary>
    private async Task<SftpFile?> Try(string path, CancellationToken stop)
    {
        try { return (SftpFile)await _client.GetAsync(path, stop).ConfigureAwait(false); }
        catch (SftpPathNotFoundException) { return null; }
    }

    /// <summary>The links on the way are followed, the last part is not.</summary>
    private async Task<RemoteItem?> FindItem(string path, CancellationToken stop)
    {
        if (path == "/") return await Try(path, stop).ConfigureAwait(false) is { } root ? Item(root.Name, root.FullName, root.Attributes) : null;
        var name = RemotePath.Name(path);
        if (!RemotePath.IsName(name)) throw Unusable();
        if (await Try(RemotePath.Parent(path), stop).ConfigureAwait(false) is not { } parent) return null;
        var wanted = RemotePath.Join(parent.FullName, name);
        try { return Item(name, wanted, await SftpRaw.RequestLStatAsync(SftpRaw.Of(_client), wanted, stop).ConfigureAwait(false)); }
        catch (SftpPathNotFoundException) { return null; }
    }

    /// <summary>The real path of the folder and the name as it is: the server is not left to follow a link at the name.</summary>
    private async Task<string> InRealFolder(string path, CancellationToken stop) =>
        RemotePath.Join((await _client.GetAsync(RemotePath.Parent(path), stop).ConfigureAwait(false)).FullName, RemotePath.Name(path));

    private async Task RequireFile(string path, CancellationToken stop)
    {
        if (await FindItem(Checked(path), stop).ConfigureAwait(false) is not { Kind: RemoteKind.File } found || found.Path != path)
            throw new RemoteFault(RemoteProblem.Other, "This is not a file.") { Reason = RemoteReason.NotAFile };
    }

    /// <summary>Renames the entry itself to exactly this path. The server refuses when something is there.</summary>
    private async Task Move(string from, string to, CancellationToken stop)
    {
        if (await FindItem(from, stop).ConfigureAwait(false) is null) throw new RemoteFault(RemoteProblem.Gone, "There is nothing to rename.");
        // Also for a link that leads nowhere, which some servers would rename over.
        if (await FindItem(to, stop).ConfigureAwait(false) is not null) throw Exists();
        stop.ThrowIfCancellationRequested();
        try
        {
            // Once sent, wait for its answer before handing this connection back to the next operation.
            var session = SftpRaw.Of(_client);
            await Bounded(Task.Run(() => SftpRaw.RequestRenameAsync(session, from, to, CancellationToken.None), stop), stop).ConfigureAwait(false);
        }
        catch (SftpException problem) when (problem.StatusCode == Renci.SshNet.Sftp.StatusCode.Failure)
        {
            if (await FindItem(from, stop).ConfigureAwait(false) is not null && await FindItem(to, stop).ConfigureAwait(false) is not null) throw Exists(problem);
            throw;
        }
    }

    private static RemoteItem Item(string name, string path, SftpFileAttributes attributes)
    {
        var kind = attributes.IsSymbolicLink ? RemoteKind.Link : attributes.IsDirectory ? RemoteKind.Folder : attributes.IsRegularFile ? RemoteKind.File : RemoteKind.Other;
        var mode = 0;
        foreach (var bit in (ReadOnlySpan<bool>)[attributes.OwnerCanRead, attributes.OwnerCanWrite, attributes.OwnerCanExecute, attributes.GroupCanRead,
            attributes.GroupCanWrite, attributes.GroupCanExecute, attributes.OthersCanRead, attributes.OthersCanWrite, attributes.OthersCanExecute])
            mode = mode * 2 + (bit ? 1 : 0);
        return new(name, path, kind, Math.Max(0, attributes.Size), attributes.LastWriteTimeUtc, mode, attributes.UserId, attributes.GroupId);
    }

    /// <summary>A cancel does not leave the file open: what opens after it is closed again.</summary>
    private async Task<SftpFileStream> Opened(string path, FileMode mode, FileAccess access, CancellationToken stop)
    {
        var opening = _client.OpenAsync(path, mode, access, CancellationToken.None);
        try { return await opening.WaitAsync(stop).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            _ = opening.ContinueWith(late => late.IsCompletedSuccessfully ? CloseQuietly(late.Result) : Task.FromResult(late.Exception), TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>A server that stops reading can hold a request for ever. A cancel that is not obeyed ends the connection.</summary>
    private async Task Bounded(Task sending, CancellationToken stop)
    {
        using (stop.Register(() => _ = GiveUp(sending)))
        {
            await sending.WaitAsync(_closed.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// For after a cancel: ends the connection, as lost, when what is waited for has not come and no write has been
    /// answered for <see cref="Silence"/>, or at the latest after <see cref="Longest"/>. A slow line still answers.
    /// </summary>
    private async Task GiveUp(Task waited)
    {
        var from = Stopwatch.GetTimestamp();
        while (!waited.IsCompleted && !_closed.IsCancellationRequested)
        {
            var quiet = Stopwatch.GetElapsedTime(Math.Max(from, Interlocked.Read(ref _answered)));
            var left = TimeSpan.FromTicks(Math.Min((Silence - quiet).Ticks, (Longest - Stopwatch.GetElapsedTime(from)).Ticks));
            if (left <= TimeSpan.Zero)
            {
                SetLost();
                Dispose();
                return;
            }
            await Task.WhenAny(waited, Task.Delay(left, _closed.Token)).ConfigureAwait(false);
        }
    }

    // Closing after an error must not take its place. Successful writes use Part.Complete instead.
    // A server that has stopped answering must not hold up a cancel for as long as closing waits for it.
    private async Task CloseQuietly(SftpFileStream stream)
    {
        var closing = stream.DisposeAsync().AsTask();
        try { await closing.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // Reads that are on their way are answered first, which takes a while on a slow line. So the connection is
            // only given up when the library has waited its whole time for the answer.
            _ = closing.ContinueWith(late =>
            {
                if (late.Exception?.InnerException is not SshOperationTimeoutException) return;
                SetLost();
                Dispose();
            }, TaskScheduler.Default);
        }
        catch (Exception problem) when (problem is SshException or SocketException or IOException or ObjectDisposedException) { }
    }

    private async Task<T> Do<T>(Func<Task<T>> work, CancellationToken stop)
    {
        try
        {
            stop.ThrowIfCancellationRequested();
            if (IsLost || _closed.IsCancellationRequested) throw new RemoteFault(RemoteProblem.Lost, "The connection has ended.");
            return await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException problem) when (!stop.IsCancellationRequested && _closed.IsCancellationRequested)
        {
            throw new RemoteFault(RemoteProblem.Lost, "The connection has ended.", problem);
        }
        catch (Exception problem) when (problem is not (OutOfMemoryException or OperationCanceledException or RemoteFault))
        {
            stop.ThrowIfCancellationRequested();
            var fault = Fault(problem);
            if (ReferenceEquals(fault, problem)) throw;
            throw fault;
        }
    }

    private Exception Fault(Exception problem)
    {
        var what = problem switch
        {
            SftpPathNotFoundException => RemoteProblem.Gone,
            SftpPermissionDeniedException => RemoteProblem.Denied,
            SftpException { StatusCode: Renci.SshNet.Sftp.StatusCode.OperationUnsupported } => RemoteProblem.Unsupported,
            SftpException { StatusCode: Renci.SshNet.Sftp.StatusCode.NoConnection or Renci.SshNet.Sftp.StatusCode.ConnectionLost } => RemoteProblem.Lost,
            SshConnectionException or SshOperationTimeoutException or ObjectDisposedException or SocketException => RemoteProblem.Lost,
            // The library says that the server or the channel has closed with the plain kind of its errors.
            SshException when problem.GetType() == typeof(SshException) => RemoteProblem.Lost,
            _ when !IsConnected() => RemoteProblem.Lost,
            NotSupportedException => RemoteProblem.Unsupported,
            _ => RemoteProblem.Other,
        };
        if (what == RemoteProblem.Lost) SetLost();
        // An error of the local file that is being sent is the caller's.
        if (what == RemoteProblem.Other && problem is IOException) return problem;
        var words = ReportedText.Line(problem.Message, 200);
        // Only an answer of the server carries its words; the rest is what the library says.
        return new RemoteFault(what, words, problem) { Reported = problem is SftpException ? words : null };
    }

    private bool IsConnected()
    {
        try { return _client.IsConnected; }
        catch (ObjectDisposedException) { return false; }
    }

    /// <summary>An open file of the server. The handle of the stream is what every request here is about.</summary>
    private sealed class Part(SftpFiles files, SftpFileStream stream, string path) : IRemotePart
    {
        private bool _wrote, _closing;
        public int UsualMode { get; set; }

        public Task<RemoteItem> Look(CancellationToken stop) => files.Do(async () =>
            Item(RemotePath.Name(path), path, await Attributes(stop).ConfigureAwait(false)), stop);

        public Task SetMode(int mode, CancellationToken stop) => Change(attributes => attributes.SetPermissions(Octal(mode)), stop);

        public Task SetOwner(int owner, int group, CancellationToken stop) => Change(attributes => (attributes.UserId, attributes.GroupId) = (owner, group), stop);

        public Task<int> Read(long offset, Memory<byte> into, CancellationToken stop) => files.Do(async () =>
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            if (into.IsEmpty) return 0;
            if (!_wrote)
            {
                if (stream.Position != offset) stream.Position = offset;
                return await stream.ReadAsync(into, stop).ConfigureAwait(false);
            }

            // The stream can keep old bytes even after a seek. Raw writes go straight to the handle,
            // so all subsequent reads must go to that same handle too, never back through the buffer.
            var session = SftpRaw.Of(files._client);
            var handle = stream.Handle;
            var length = Math.Min((uint)into.Length, SftpRaw.CalculateOptimalReadLength(session, files._client.BufferSize));
            var reading = Task.Run(() => SftpRaw.RequestRead(session, handle, (ulong)offset, length), stop);
            await files.Bounded(reading, stop).ConfigureAwait(false);
            var bytes = await reading.ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            if (bytes.Length > length) throw new IOException("The server sent more than was requested.");
            bytes.AsMemory().CopyTo(into);
            return bytes.Length;
        }, stop);

        public Task Write(Stream source, long offset, IProgress<long> arrived, CancellationToken stop) => files.Do(async () =>
        {
            _wrote = true;
            // In a task of its own: sending blocks when the server takes nothing more.
            await files.Bounded(Task.Run(() => Send(source, offset, arrived, stop), CancellationToken.None), stop).ConfigureAwait(false);
            return true;
        }, stop);

        // Many blocks are on their way at once. A request is not given up: its answer is waited for, unless the connection is closed.
        private async Task Send(Stream source, long offset, IProgress<long> arrived, CancellationToken stop)
        {
            var session = SftpRaw.Of(files._client);
            var buffer = new byte[(int)SftpRaw.CalculateOptimalWriteLength(session, 32 * 1024, stream.Handle)];
            var underWay = new Queue<(Task Answer, int Length)>();
            var (sent, confirmed) = (offset, offset);

            async Task First()
            {
                var (answer, length) = underWay.Peek();
                await answer.ConfigureAwait(false);
                Answered();
                underWay.Dequeue();
                arrived.Report(confirmed += length);
            }

            try
            {
                for (int count; (count = await source.ReadAtLeastAsync(buffer, buffer.Length, false, stop).ConfigureAwait(false)) > 0;)
                {
                    while (underWay.Count >= MostUnderWay || (underWay.TryPeek(out var first) && first.Answer.IsCompleted)) await First().ConfigureAwait(false);
                    stop.ThrowIfCancellationRequested();
                    underWay.Enqueue((SftpRaw.RequestWriteAsync(session, stream.Handle, (ulong)sent, buffer, 0, count, files._closed.Token), count));
                    sent += count;
                }
                while (underWay.Count > 0) await First().ConfigureAwait(false);
            }
            finally
            {
                // After an error or a cancel: nothing is left on its way, and no more is reported.
                foreach (var (answer, _) in underWay)
                {
                    await answer.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (!answer.IsCanceled) Answered();
                }
            }
        }

        private void Answered() => Interlocked.Exchange(ref files._answered, Stopwatch.GetTimestamp());

        private Task<SftpFileAttributes> Attributes(CancellationToken stop) => SftpRaw.RequestFStatAsync(SftpRaw.Of(files._client), stream.Handle, stop);

        // Only what differs from what the server has just said is sent.
        private Task Change(Action<SftpFileAttributes> change, CancellationToken stop) => files.Do(async () =>
        {
            var attributes = await Attributes(stop).ConfigureAwait(false);
            change(attributes);
            var session = SftpRaw.Of(files._client);
            await files.Bounded(Task.Run(() => SftpRaw.RequestFSetStat(session, stream.Handle, attributes), stop), stop).ConfigureAwait(false);
            return true;
        }, stop);

        public Task Complete(CancellationToken stop) => files.Do(async () =>
        {
            // A server may report a write error only in its reply to CLOSE.
            if (_closing) throw new InvalidOperationException("The file is already closing.");
            if (!files.IsConnected()) throw new SshConnectionException("The connection has ended.");
            _closing = true;
            var closing = Task.Run(async () => await stream.DisposeAsync().ConfigureAwait(false));
            await files.Bounded(closing, stop).ConfigureAwait(false);
            if (!files.IsConnected()) throw new SshConnectionException("The connection has ended.");
            return true;
        }, stop);

        public async ValueTask DisposeAsync()
        {
            if (_closing) return;
            _closing = true;
            await files.CloseQuietly(stream).ConfigureAwait(false);
        }
    }

    /// <summary>A file of the server that is read, whose errors are said as all others are.</summary>
    private sealed class Wrapped(SftpFiles files, SftpFileStream inner) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken stop = default) =>
            await files.Do(async () => await inner.ReadAsync(buffer, stop).ConfigureAwait(false), stop).ConfigureAwait(false);

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => false;
        public override bool CanSeek => inner.CanSeek;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync() => await files.CloseQuietly(inner).ConfigureAwait(false);

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
