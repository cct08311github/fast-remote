using System.Buffers.Binary;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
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
    private const string Subsystem = "Renci.SshNet.SubsystemSession, Renci.SshNet";
    private const string OpenRequest = "Renci.SshNet.Sftp.Requests.SftpOpenRequest, Renci.SshNet";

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

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern byte[] RequestRead([UnsafeAccessorType(Session)] object session, byte[] handle, ulong offset, uint length);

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

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern uint CalculateOptimalReadLength([UnsafeAccessorType(Session)] object session, uint bufferSize);

    /// <summary>A stream of the library over a handle that is open, as its own opening would make it.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    public static extern SftpFileStream Stream([UnsafeAccessorType("Renci.SshNet.Sftp.ISftpSession, Renci.SshNet")] object session,
        string path, FileAccess access, bool canSeek, int readBufferSize, int writeBufferSize, byte[] handle, long position,
        [UnsafeAccessorType("Renci.SshNet.Sftp.SftpFileStream+SftpFileReader, Renci.SshNet")] object? reader);

    /// <summary>
    /// Makes a file that must not be there, for reading and writing, and gives its handle. With <paramref name="mode"/> it
    /// has that mode, less what the server takes away, from the moment that it is there; the library can only open without
    /// saying any. So the message is put together here, and answered as any open of the session is. A handle that comes
    /// after the wait has ended is closed. The file may then be there, as after any error here.
    /// </summary>
    public static async Task<byte[]> RequestCreateAsync(object session, Encoding encoding, string path, int? mode, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var opened = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = NextRequestId(session);
        Expect(session, id, path, encoding,
            answer => { if (!opened.TrySetResult(Handle(answer))) CloseLate(session, Handle(answer)); },
            refusal => opened.TrySetException(Refusal(null, refusal, path) ?? new SshException("The file was not opened.")));
        SendData(session, CreateMessage(id, encoding.GetBytes(path), mode));
        try
        {
            var handle = await WaitOnHandleAsync(session, opened, OperationTimeout(session), stop).ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            return handle;
        }
        catch
        {
            if (!opened.TrySetCanceled(CancellationToken.None) && opened.Task.IsCompletedSuccessfully) CloseLate(session, opened.Task.Result);
            throw;
        }
    }

    // SSH_FXP_OPEN of version 3: the length of what follows, the kind, the request, the path, how to open, the attributes.
    private static byte[] CreateMessage(uint id, byte[] path, int? mode)
    {
        const byte Open = 3;
        const uint Read = 0x01, Write = 0x02, Create = 0x08, MustBeNew = 0x20, HasPermissions = 0x04;
        var message = new byte[4 + 1 + 4 + 4 + path.Length + 4 + 4 + (mode is null ? 0 : 4)];
        var at = message.AsSpan();
        BinaryPrimitives.WriteInt32BigEndian(at, message.Length - 4);
        at[4] = Open;
        BinaryPrimitives.WriteUInt32BigEndian(at[5..], id);
        BinaryPrimitives.WriteInt32BigEndian(at[9..], path.Length);
        path.CopyTo(at[13..]);
        at = at[(13 + path.Length)..];
        BinaryPrimitives.WriteUInt32BigEndian(at, Read | Write | Create | MustBeNew);
        BinaryPrimitives.WriteUInt32BigEndian(at[4..], mode is null ? 0 : HasPermissions);
        if (mode is { } permissions) BinaryPrimitives.WriteInt32BigEndian(at[8..], permissions);
        return message;
    }

    /// <summary>
    /// Puts an open request of the library where the session looks for the one that an answer is for. Its class, and the
    /// type of one of the values that make it, are internal, so this is done by reflection, for which both are kept.
    /// </summary>
    [DynamicDependency("_requests", "Renci.SshNet.Sftp.SftpSession", "Renci.SshNet")]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, "Renci.SshNet.Sftp.Requests.SftpOpenRequest", "Renci.SshNet")]
    private static void Expect(object session, uint id, string path, Encoding encoding, Action<object> answered, Action<object> refused)
    {
        var make = Type.GetType(OpenRequest, throwOnError: true)!.GetConstructors()[0];
        // How it opens is only used to send it, which is not done with this one.
        var flags = Enum.ToObject(make.GetParameters()[4].ParameterType, 0);
        var request = make.Invoke([ProtocolVersion(session), id, path, encoding, flags, answered, refused]);
        var requests = (IDictionary)Type.GetType(Session, throwOnError: true)!.GetField("_requests", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(session)!;
        lock (requests) requests.Add(id, request);
    }

    // Not on the thread that receives, which is the one that brought the handle.
    private static void CloseLate(object session, byte[] handle) => _ = Task.Run(async () =>
    {
        try { await RequestCloseAsync(session, handle, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception problem) when (problem is SshException or System.Net.Sockets.SocketException or ObjectDisposedException) { }
    });

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    public static extern Task RequestCloseAsync([UnsafeAccessorType(Session)] object session, byte[] handle, CancellationToken stop);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_NextRequestId")]
    private static extern uint NextRequestId([UnsafeAccessorType(Session)] object session);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ProtocolVersion")]
    private static extern uint ProtocolVersion([UnsafeAccessorType(Session)] object session);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_OperationTimeout")]
    private static extern int OperationTimeout([UnsafeAccessorType(Subsystem)] object session);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void SendData([UnsafeAccessorType(Subsystem)] object session, byte[] data);

    /// <summary>Waits as the library does: also ends when the connection or its channel does.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern Task<T> WaitOnHandleAsync<T>([UnsafeAccessorType(Subsystem)] object session, TaskCompletionSource<T> answer, int milliseconds, CancellationToken stop);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Handle")]
    private static extern byte[] Handle([UnsafeAccessorType("Renci.SshNet.Sftp.Responses.SftpHandleResponse, Renci.SshNet")] object answer);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetSftpException")]
    private static extern SftpException? Refusal([UnsafeAccessorType(Session)] object? type,
        [UnsafeAccessorType("Renci.SshNet.Sftp.Responses.SftpStatusResponse, Renci.SshNet")] object answer, string? path);
}
