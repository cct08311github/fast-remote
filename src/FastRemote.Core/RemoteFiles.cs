namespace FastRemote.Core;

/// <summary>What a name on the server is. A link is never taken for what it leads to.</summary>
public enum RemoteKind { File, Folder, Link, Other }

/// <summary>One name in a folder of the server. Everything here is what the server says, and it can say anything.</summary>
public sealed record RemoteItem(string Name, string Path, RemoteKind Kind, long Size, DateTime Modified, int Mode, int Owner, int Group)
{
    /// <summary>A name that was not UTF-8 on the server cannot be said back to it, and would hit something else or nothing.</summary>
    public bool IsUsable => !Name.Contains('\uFFFD');

    /// <summary>For the connection that made the item only: what it needs to act on exactly this, without following a link.</summary>
    public object? Handle { get; init; }
}

/// <summary>A folder of the server. <see cref="Hidden"/> counts the names that no folder can really hold.</summary>
public sealed record RemoteList(string Path, IReadOnlyList<RemoteItem> Items, int Hidden, bool IsCut);

public enum RemoteProblem { Gone, Denied, Exists, Unsupported, Lost, Other }

/// <summary>The server did not do it. The message has been made safe to show.</summary>
public sealed class RemoteFault(RemoteProblem problem, string message, Exception? inner = null) : Exception(message, inner)
{
    public RemoteProblem Problem => problem;
}

/// <summary>The files of a server. Every method throws <see cref="RemoteFault"/> or <see cref="OperationCanceledException"/>.</summary>
public interface IRemoteFiles
{
    /// <summary>The folder after sign-in.</summary>
    Task<string> Home(CancellationToken stop);
    Task<RemoteList> List(string path, CancellationToken stop);
    /// <summary>One item or null. The last part of the path is never followed.</summary>
    Task<RemoteItem?> Find(string path, CancellationToken stop);
    /// <summary>What a link leads to, or null when it leads nowhere. Only for a link that the person picked.</summary>
    Task<RemoteItem?> Follow(string path, CancellationToken stop);
    Task MakeFolder(string path, CancellationToken stop);
    /// <summary>The link itself, a file, or an empty folder.</summary>
    Task Delete(RemoteItem item, CancellationToken stop);
    /// <summary>In the same folder, and never over something else.</summary>
    Task Rename(RemoteItem item, string newName, CancellationToken stop);
    Task<Stream> OpenRead(string path, CancellationToken stop);
    /// <summary>Makes an empty file that must not exist yet, and gives it its mode.</summary>
    Task Create(string path, int mode, CancellationToken stop);
    /// <summary>All of <paramref name="source"/> into a file that <see cref="Create"/> made. Reports the bytes that have arrived.</summary>
    Task Upload(Stream source, string path, IProgress<long> arrived, CancellationToken stop);
    /// <summary>For going on: writes from <paramref name="offset"/> on. Flush before closing, or an error can be missed.</summary>
    Task<Stream> OpenWrite(string path, long offset, CancellationToken stop);
    Task SetOwner(string path, int owner, int group, CancellationToken stop);
    Task SetMode(string path, int mode, CancellationToken stop);
    /// <summary>Renames. Never replaces.</summary>
    Task MoveNew(string from, string to, CancellationToken stop);
    /// <summary>Puts one file in the place of another in one step. Unsupported when the server cannot.</summary>
    Task Replace(string from, string to, CancellationToken stop);
    /// <summary>Whether the disk that holds this folder has no room left. False when the server cannot say.</summary>
    Task<bool> IsFull(string folder, CancellationToken stop);
}

/// <summary>Paths of the server, which have '/' between the parts whatever this computer uses.</summary>
public static class RemotePath
{
    public static string Join(string folder, string name) => folder.TrimEnd('/') + "/" + name;

    public static string Parent(string path) => path.LastIndexOf('/') is var cut and > 0 ? path[..cut] : "/";

    public static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>Whether this is one part of a path, which can be said to the server as it is.</summary>
    public static bool IsName(string name) =>
        name is not ("" or "." or "..") && !name.Contains('/') && !name.Contains('\0') && !name.Contains('\uFFFD') && !FileNames.HasLoneSurrogate(name);

    /// <summary>Whether a whole path can be said to a server. It cuts at a NUL, and a name that was not UTF-8 cannot be said back.</summary>
    public static bool IsSayable(string path) => path.StartsWith('/') && !path.Contains('\0') && !path.Contains('\uFFFD') && !FileNames.HasLoneSurrogate(path);

    /// <summary>
    /// Whether an entry of a listing can be a name in that folder. The library takes what follows the last '/' as the
    /// name, so a server that sends a name with one shows as a path somewhere else, which must not be acted on.
    /// </summary>
    public static bool IsEntry(string folder, string name, string path) =>
        name is not ("" or "." or "..") && !name.Contains('\0') && path == Join(folder, name);
}
