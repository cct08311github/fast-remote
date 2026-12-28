using System.Runtime.CompilerServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace FastRemote.Ssh;

/// <summary>
/// The requests of SFTP that SSH.NET has but does not offer: those for an open file and those that follow no link. The
/// session and its class are internal, so they are reached by name. The checks against a real server fail if a new
/// version of SSH.NET no longer has them.
/// </summary>
internal static class SftpRaw
{
    private const string Session = "Renci.SshNet.Sftp.SftpSession, Renci.SshNet";

    /// <summary>The session of a connected client. Without one the connection has ended.</summary>
    public static object Of(SftpClient client) => Current(client) ?? throw new SshConnectionException("Client not connected.");

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_SftpSession")]
    [return: UnsafeAccessorType("Renci.SshNet.Sftp.ISftpSession, Renci.SshNet")]
    private static extern object? Current(SftpClient client);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern Task<SftpFileAttributes> RequestLStatAsync([UnsafeAccessorType(Session)] object session, string path, CancellationToken stop);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern Task<SftpFileAttributes> RequestFStatAsync([UnsafeAccessorType(Session)] object session, byte[] handle, CancellationToken stop);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern void RequestFSetStat([UnsafeAccessorType(Session)] object session, byte[] handle, SftpFileAttributes attributes);

    /// <summary>Copies the data before it returns. Returns only when the request is on its way, which can block.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern Task RequestWriteAsync([UnsafeAccessorType(Session)] object session, byte[] handle, ulong serverOffset, byte[] data, int offset, int length, CancellationToken stop);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern void RequestPosixRename([UnsafeAccessorType(Session)] object session, string oldPath, string newPath);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern Task RequestRenameAsync([UnsafeAccessorType(Session)] object session, string oldPath, string newPath, CancellationToken stop);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern Task RequestMkDirAsync([UnsafeAccessorType(Session)] object session, string path, CancellationToken stop);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern Task RequestRemoveAsync([UnsafeAccessorType(Session)] object session, string path, CancellationToken stop);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern Task RequestRmDirAsync([UnsafeAccessorType(Session)] object session, string path, CancellationToken stop);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern uint CalculateOptimalWriteLength([UnsafeAccessorType(Session)] object session, uint bufferSize, byte[] handle);
}
