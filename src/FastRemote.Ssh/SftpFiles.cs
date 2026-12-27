using System.Globalization;
using System.Net.Sockets;
using FastRemote.Core;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace FastRemote.Ssh;

/// <summary>
/// The files of a server over SFTP. SSH.NET follows a link at the end of nearly every path that it is given, so what is
/// there is renamed and deleted through the entry of the listing, whose path is used as it is.
/// </summary>
public sealed class SftpFiles : IRemoteFiles, IDisposable
{
    internal const int MostListed = 50_000;
    // How far a folder is searched for one name, before nothing can be said.
    private const int MostSearched = 200_000;

    private readonly SftpClient _client;
    private readonly string _home;
    private int _lost;

    private SftpFiles(SftpClient client, string home) => (_client, _home) = (client, home);

    public static Task<SftpFiles> Open(SshSettings settings, HostKeys keys, Func<HostKey, bool> accept, CancellationToken stop = default) =>
        SshConnect.Open(settings, keys, accept, info => new SftpClient(info) { OperationTimeout = TimeSpan.FromSeconds(30) }, client =>
        {
            client.KeepAliveInterval = TimeSpan.FromSeconds(30);
            var files = new SftpFiles(client, client.WorkingDirectory);
            client.ErrorOccurred += (_, _) => files.SetLost();
            return files;
        }, stop);

    /// <summary>Raised once, on a thread of the connection, when the connection has ended by itself.</summary>
    public event Action? Lost;

    public bool IsLost => _lost != 0;

    private void SetLost()
    {
        if (Interlocked.Exchange(ref _lost, 1) == 0) Lost?.Invoke();
    }

    public void Dispose()
    {
        try { _client.Dispose(); }
        catch (Exception problem) when (problem is SshException or SocketException or IOException or ObjectDisposedException) { }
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
        var hidden = 0;
        var cut = false;
        await foreach (var file in _client.ListDirectoryAsync(folder, stop).ConfigureAwait(false))
        {
            var name = file.Name;
            if (name is "." or ".." && file.FullName == RemotePath.Join(folder, name)) continue;
            if (items.Count + hidden >= MostListed) { cut = true; break; }
            if (!RemotePath.IsEntry(folder, name, file.FullName)) hidden++;
            else items.Add(Item(file));
        }
        return new RemoteList(folder, items, hidden, cut);
    }, stop);

    public Task<RemoteItem?> Find(string path, CancellationToken stop) => Do(() => FindItem(Checked(path), stop), stop);

    public Task<RemoteItem?> Follow(string path, CancellationToken stop) => Do(async () =>
    {
        var end = await Try(Checked(path), stop).ConfigureAwait(false);
        return end is null || end.IsSymbolicLink ? null : Item(end);
    }, stop);

    public Task MakeFolder(string path, CancellationToken stop) => Do(async () =>
    {
        // The library would make the folder where a link at this name leads to.
        if (await FindItem(Checked(path), stop).ConfigureAwait(false) is not null) throw Exists();
        await _client.CreateDirectoryAsync(path, stop).ConfigureAwait(false);
        return true;
    }, stop);

    public Task Delete(RemoteItem item, CancellationToken stop) => Do(async () =>
    {
        await Handle(item).DeleteAsync(stop).ConfigureAwait(false);
        return true;
    }, stop);

    public Task Rename(RemoteItem item, string newName, CancellationToken stop) => Do(async () =>
    {
        if (!RemotePath.IsName(newName)) throw new RemoteFault(RemoteProblem.Other, "The name cannot be used.") { Reason = RemoteReason.UnusableName };
        var handle = Handle(item);
        await Move(handle, RemotePath.Join(RemotePath.Parent(handle.FullName), newName), stop).ConfigureAwait(false);
        return true;
    }, stop);

    public Task<Stream> OpenRead(string path, CancellationToken stop) => Do<Stream>(async () =>
        new Wrapped(this, await _client.OpenAsync(Checked(path), FileMode.Open, FileAccess.Read, stop).ConfigureAwait(false)), stop);

    public Task Create(string path, int mode, CancellationToken stop) => Do(async () =>
    {
        SftpFileStream made;
        try { made = await _client.OpenAsync(Checked(path), FileMode.CreateNew, FileAccess.Write, stop).ConfigureAwait(false); }
        catch (SftpException problem) when (problem.StatusCode == Renci.SshNet.Sftp.StatusCode.Failure)
        {
            // SFTP has no error of its own for this.
            if (await FindItem(path, stop).ConfigureAwait(false) is not null) throw Exists(problem);
            throw;
        }
        await made.DisposeAsync().ConfigureAwait(false);
        try { await Change(path, attributes => attributes.SetPermissions(Octal(mode)), stop).ConfigureAwait(false); }
        catch
        {
            try { await _client.DeleteFileAsync(path, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception problem) when (problem is SshException or SocketException or ObjectDisposedException or OperationCanceledException) { }
            throw;
        }
        return true;
    }, stop);

    public Task Upload(Stream source, string path, IProgress<long> arrived, CancellationToken stop) => Do(async () =>
    {
        await RequireFile(path, stop).ConfigureAwait(false);
        var sending = Task.Run(() => _client.UploadFileAsync(source, path, canOverride: true, new Report(arrived), stop), CancellationToken.None);
        // A server that stops reading can hold a write for ever. A cancel that is not obeyed ends the connection.
        using (stop.Register(() => _ = Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None).ContinueWith(_ =>
        {
            if (!sending.IsCompleted) Dispose();
        }, TaskScheduler.Default)))
        {
            await sending.ConfigureAwait(false);
        }
        return true;
    }, stop);

    public Task<Stream> OpenWrite(string path, long offset, CancellationToken stop) => Do<Stream>(async () =>
    {
        await RequireFile(path, stop).ConfigureAwait(false);
        var stream = await _client.OpenAsync(path, FileMode.Open, FileAccess.Write, stop).ConfigureAwait(false);
        try { stream.Position = offset; }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return new Wrapped(this, stream);
    }, stop);

    public Task SetOwner(string path, int owner, int group, CancellationToken stop) => Do(async () =>
    {
        await RequireNoLink(path, stop).ConfigureAwait(false);
        await Change(path, attributes => (attributes.UserId, attributes.GroupId) = (owner, group), stop).ConfigureAwait(false);
        return true;
    }, stop);

    public Task SetMode(string path, int mode, CancellationToken stop) => Do(async () =>
    {
        await RequireNoLink(path, stop).ConfigureAwait(false);
        await Change(path, attributes => attributes.SetPermissions(Octal(mode)), stop).ConfigureAwait(false);
        return true;
    }, stop);

    public Task MoveNew(string from, string to, CancellationToken stop) => Do(async () =>
    {
        var source = await FindItem(Checked(from), stop).ConfigureAwait(false) ?? throw new RemoteFault(RemoteProblem.Gone, "There is nothing to rename.");
        // The real path of the folder and the name as it is: the server is not left to follow a link at the new name.
        var folder = (await _client.GetAsync(RemotePath.Parent(Checked(to)), stop).ConfigureAwait(false)).FullName;
        await Move(Handle(source), RemotePath.Join(folder, RemotePath.Name(to)), stop).ConfigureAwait(false);
        return true;
    }, stop);

    public Task Replace(string from, string to, CancellationToken stop) => Do(async () =>
    {
        await RequireFile(from, stop).ConfigureAwait(false);
        // The library follows a link at the new name, so it is looked at just before. SFTP cannot do both in one step.
        await RequireFile(to, stop).ConfigureAwait(false);
        await Task.Run(() => _client.RenameFile(from, to, isPosix: true), stop).ConfigureAwait(false);
        return true;
    }, stop);

    public async Task<bool> IsFull(string folder, CancellationToken stop)
    {
        try
        {
            var disk = await _client.GetStatusAsync(Checked(folder), stop).ConfigureAwait(false);
            return (double)disk.AvailableBlocks * disk.BlockSize < 1024 * 1024;
        }
        catch (Exception problem) when (problem is SshException or SocketException or ObjectDisposedException or NotSupportedException or RemoteFault) { return false; }
    }

    private static RemoteFault Exists(Exception? inner = null) => new(RemoteProblem.Exists, "There is something with this name.", inner);

    private static string Checked(string path) => RemotePath.IsSayable(path) ? path : throw new RemoteFault(RemoteProblem.Other, "The path cannot be used.") { Reason = RemoteReason.UnusableName };

    private static SftpFile Handle(RemoteItem item) =>
        item.IsUsable && item.Handle is SftpFile file ? file : throw new RemoteFault(RemoteProblem.Other, "The item cannot be used.") { Reason = RemoteReason.UnusableName };

    private static short Octal(int mode) => short.Parse(Convert.ToString(mode & 511, 8), CultureInfo.InvariantCulture);

    /// <summary>What the library finds at a path, which is what a link there leads to; null when that is nothing.</summary>
    private async Task<SftpFile?> Try(string path, CancellationToken stop)
    {
        try { return (SftpFile)await _client.GetAsync(path, stop).ConfigureAwait(false); }
        catch (SftpPathNotFoundException) { return null; }
    }

    private async Task<RemoteItem?> FindItem(string path, CancellationToken stop)
    {
        if (path == "/") return await Try(path, stop).ConfigureAwait(false) is { } root ? Item(root) : null;
        var name = RemotePath.Name(path);
        if (!RemotePath.IsName(name)) throw new RemoteFault(RemoteProblem.Other, "The path cannot be used.") { Reason = RemoteReason.UnusableName };
        if (await Try(RemotePath.Parent(path), stop).ConfigureAwait(false) is not { } parent) return null;
        var wanted = RemotePath.Join(parent.FullName, name);
        if (await Try(wanted, stop).ConfigureAwait(false) is { } file && file.FullName == wanted) return Item(file);
        // It led elsewhere, or nowhere: a link, a link to nothing, or nothing. Only the listing of the folder can tell.
        var seen = 0;
        try
        {
            await foreach (var entry in _client.ListDirectoryAsync(parent.FullName, stop).ConfigureAwait(false))
            {
                if (entry.Name == name && entry.FullName == wanted) return Item((SftpFile)entry);
                if (++seen > MostSearched) throw new RemoteFault(RemoteProblem.Other, "The folder has too many items to look through.") { Reason = RemoteReason.TooManyToSearch };
            }
        }
        catch (SftpPathNotFoundException) { }
        return null;
    }

    private async Task RequireFile(string path, CancellationToken stop)
    {
        if (await FindItem(Checked(path), stop).ConfigureAwait(false) is not { Kind: RemoteKind.File })
            throw new RemoteFault(RemoteProblem.Other, "This is not a file.") { Reason = RemoteReason.NotAFile };
    }

    private async Task RequireNoLink(string path, CancellationToken stop)
    {
        var item = await FindItem(Checked(path), stop).ConfigureAwait(false) ?? throw new RemoteFault(RemoteProblem.Gone, "There is nothing there.");
        if (item.Kind == RemoteKind.Link) throw new RemoteFault(RemoteProblem.Unsupported, "A link is not changed.") { Reason = RemoteReason.LinkNotChanged };
    }

    private async Task Change(string path, Action<SftpFileAttributes> change, CancellationToken stop)
    {
        var attributes = await _client.GetAttributesAsync(path, stop).ConfigureAwait(false);
        change(attributes);
        await Task.Run(() => _client.SetAttributes(path, attributes), stop).ConfigureAwait(false);
    }

    /// <summary>Renames the entry itself to exactly this path. The server refuses when something is there.</summary>
    private async Task Move(SftpFile file, string to, CancellationToken stop)
    {
        if (await FindItem(to, stop).ConfigureAwait(false) is not null) throw Exists();
        var from = file.FullName;
        try { await Task.Run(() => file.MoveTo(to), stop).ConfigureAwait(false); }
        catch (SftpException problem) when (problem.StatusCode == Renci.SshNet.Sftp.StatusCode.Failure)
        {
            if (await FindItem(from, stop).ConfigureAwait(false) is not null && await FindItem(to, stop).ConfigureAwait(false) is not null) throw Exists(problem);
            throw;
        }
    }

    private static RemoteItem Item(ISftpFile file)
    {
        var kind = file.IsSymbolicLink ? RemoteKind.Link : file.IsDirectory ? RemoteKind.Folder : file.IsRegularFile ? RemoteKind.File : RemoteKind.Other;
        var mode = 0;
        foreach (var bit in (ReadOnlySpan<bool>)[file.OwnerCanRead, file.OwnerCanWrite, file.OwnerCanExecute, file.GroupCanRead,
            file.GroupCanWrite, file.GroupCanExecute, file.OthersCanRead, file.OthersCanWrite, file.OthersCanExecute])
            mode = mode * 2 + (bit ? 1 : 0);
        return new(file.Name, file.FullName, kind, Math.Max(0, file.Length), file.LastWriteTimeUtc, mode, file.UserId, file.GroupId) { Handle = file };
    }

    private async Task<T> Do<T>(Func<Task<T>> work, CancellationToken stop)
    {
        try
        {
            stop.ThrowIfCancellationRequested();
            if (IsLost) throw new RemoteFault(RemoteProblem.Lost, "The connection has ended.");
            return await work().ConfigureAwait(false);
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

    private sealed class Report(IProgress<long> to) : IProgress<UploadFileProgressReport>
    {
        void IProgress<UploadFileProgressReport>.Report(UploadFileProgressReport value) => to.Report((long)value.TotalBytesUploaded);
    }

    /// <summary>A file of the server, whose errors are said as all others are.</summary>
    private sealed class Wrapped(SftpFiles files, SftpFileStream inner) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken stop = default) =>
            await files.Do(async () => await inner.ReadAsync(buffer, stop).ConfigureAwait(false), stop).ConfigureAwait(false);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken stop = default) =>
            await files.Do(async () =>
            {
                await inner.WriteAsync(buffer, stop).ConfigureAwait(false);
                return true;
            }, stop).ConfigureAwait(false);

        public override Task FlushAsync(CancellationToken stop) => files.Do(async () =>
        {
            await inner.FlushAsync(stop).ConfigureAwait(false);
            return true;
        }, stop);

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => inner.CanSeek;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();

        // Closing after an error must not take its place. What is written has been flushed, and its size is looked at.
        // A server that has stopped answering must not hold up a cancel for as long as closing waits for it.
        public override async ValueTask DisposeAsync()
        {
            var closing = inner.DisposeAsync().AsTask();
            try { await closing.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { _ = closing.ContinueWith(late => late.Exception, TaskScheduler.Default); }
            catch (Exception problem) when (problem is SshException or SocketException or IOException or ObjectDisposedException) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
