namespace FastRemote.Core;

/// <summary>What a name on the server is. A link is never taken for what it leads to.</summary>
public enum RemoteKind { File, Folder, Link, Other }

/// <summary>One name in a folder of the server. Everything here is what the server says, and it can say anything.</summary>
public sealed record RemoteItem(string Name, string Path, RemoteKind Kind, long Size, DateTime Modified, int Mode, int Owner, int Group)
{
    /// <summary>A name that was not UTF-8 on the server cannot be said back to it, and would hit something else or nothing.</summary>
    public bool IsUsable => !Name.Contains('\uFFFD');
}

/// <summary>A folder of the server. <see cref="Hidden"/> counts the names that no folder can really hold.</summary>
public sealed record RemoteList(string Path, IReadOnlyList<RemoteItem> Items, int Hidden, bool IsCut);

public enum RemoteProblem { Gone, Denied, Exists, Unsupported, Lost, Other }

/// <summary>Which of the refusals of this program a fault is, so that it can be said in the person's language.</summary>
public enum RemoteReason { None, NotAFile, UnusableName }

/// <summary>The server did not do it. The message is for developers; <see cref="ForPerson"/> is what is shown.</summary>
public sealed class RemoteFault(RemoteProblem problem, string message, Exception? inner = null) : Exception(message, inner)
{
    public RemoteProblem Problem => problem;
    public RemoteReason Reason { get; init; }
    /// <summary>The words of the server itself, made safe to show, or null. Nothing else is shown untranslated.</summary>
    public string? Reported { get; init; }

    /// <summary>Why, in Chinese and without a full stop.</summary>
    public string ForPerson() => Reason switch
    {
        RemoteReason.NotAFile => "這不是一般檔案",
        RemoteReason.UnusableName => "名稱或路徑無法使用",
        _ => Problem switch
        {
            RemoteProblem.Lost => "連線中斷",
            RemoteProblem.Denied => "沒有權限",
            RemoteProblem.Gone => "主機上找不到",
            RemoteProblem.Exists => "已經有同名的項目",
            _ when Reported is { Length: > 0 } words => $"主機回報：{words}",
            RemoteProblem.Unsupported => "主機不支援這個操作",
            _ => "主機上的操作沒有成功",
        },
    };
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
    /// <summary>Makes an empty file that must not exist yet, and opens it. Its mode is 0600 before this returns.</summary>
    Task<IRemotePart> Create(string path, CancellationToken stop);
    /// <summary>Opens an unfinished file again, for reading and writing. Never a link at the time of looking.</summary>
    Task<IRemotePart> Reopen(string path, CancellationToken stop);
    /// <summary>Renames. Never replaces.</summary>
    Task MoveNew(string from, string to, CancellationToken stop);
    /// <summary>Puts one file in the place of another in one step. Unsupported when the server cannot.</summary>
    Task Replace(string from, string to, CancellationToken stop);
    /// <summary>Whether the disk that holds this folder has no room left. False when the server cannot say.</summary>
    Task<bool> IsFull(string folder, CancellationToken stop);
}

/// <summary>
/// An open file of the server. Everything acts on the file that was opened, whatever its path leads to by now.
/// Disposing closes it.
/// </summary>
public interface IRemotePart : IAsyncDisposable
{
    /// <summary>The mode that the server gave the new file by its own rules, before it was made private. Only after Create.</summary>
    int UsualMode { get; }
    Task<RemoteItem> Look(CancellationToken stop);
    Task SetMode(int mode, CancellationToken stop);
    Task SetOwner(int owner, int group, CancellationToken stop);
    /// <summary>Reads by offset, including after a write has completed.</summary>
    Task<int> Read(long offset, Memory<byte> into, CancellationToken stop);
    /// <summary>
    /// All of <paramref name="source"/> from <paramref name="offset"/> on. Reports how far the file has arrived without a
    /// gap, and nothing after it has returned. Nothing is still being sent when it returns.
    /// </summary>
    Task Write(Stream source, long offset, IProgress<long> arrived, CancellationToken stop);
    /// <summary>Waits for the server to acknowledge the close. A failed close must prevent the rename.</summary>
    Task Complete(CancellationToken stop);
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
