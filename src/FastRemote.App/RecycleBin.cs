using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using FastRemote.Core;

namespace FastRemote.App;

[GeneratedComInterface, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
internal partial interface IFileOperation
{
    // All members up to the last one used, in the order of shobjidl_core.h.
    [PreserveSig] int Advise(nint sink, out uint cookie);
    [PreserveSig] int Unadvise(uint cookie);
    [PreserveSig] int SetOperationFlags(uint flags);
    [PreserveSig] int SetProgressMessage(nint message);
    [PreserveSig] int SetProgressDialog(nint dialog);
    [PreserveSig] int SetProperties(nint properties);
    [PreserveSig] int SetOwnerWindow(nint window);
    [PreserveSig] int ApplyPropertiesToItem(nint item);
    [PreserveSig] int ApplyPropertiesToItems(nint items);
    [PreserveSig] int RenameItem(nint item, nint name, nint sink);
    [PreserveSig] int RenameItems(nint items, nint name);
    [PreserveSig] int MoveItem(nint item, nint folder, nint name, nint sink);
    [PreserveSig] int MoveItems(nint items, nint folder);
    [PreserveSig] int CopyItem(nint item, nint folder, nint name, nint sink);
    [PreserveSig] int CopyItems(nint items, nint folder);
    [PreserveSig] int DeleteItem(nint item, IFileOperationProgressSink sink);
    [PreserveSig] int DeleteItems(nint items);
    [PreserveSig] int NewItem(nint folder, uint attributes, nint name, nint template, nint sink);
    [PreserveSig] int PerformOperations();
    [PreserveSig] int GetAnyOperationsAborted(out int aborted);
}

[GeneratedComInterface, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
internal partial interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int result);
    [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
    [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int result, nint made);
    [PreserveSig] int PreMoveItem(uint flags, nint item, nint folder, nint name);
    [PreserveSig] int PostMoveItem(uint flags, nint item, nint folder, nint name, int result, nint made);
    [PreserveSig] int PreCopyItem(uint flags, nint item, nint folder, nint name);
    [PreserveSig] int PostCopyItem(uint flags, nint item, nint folder, nint name, int result, nint made);
    [PreserveSig] int PreDeleteItem(uint flags, nint item);
    [PreserveSig] int PostDeleteItem(uint flags, nint item, int result, nint made);
    [PreserveSig] int PreNewItem(uint flags, nint folder, nint name);
    [PreserveSig] int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int result, nint made);
    [PreserveSig] int UpdateProgress(uint total, uint done);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}

/// <summary>
/// Refuses every delete that Windows does not even mean to put into the recycle bin, and sees what did not arrive there.
/// "If possible" is no promise: for a file that is too large for the bin, Windows is also asked to warn (see Flags).
/// </summary>
[GeneratedComClass]
internal sealed partial class OnlyRecycle : IFileOperationProgressSink
{
    private const uint RecycleIfPossible = 0x80;
    private const int Abort = unchecked((int)0x80004004);
    // COPYENGINE_S_USER_IGNORED and COPYENGINE_S_NOT_HANDLED: successes of an item that was left where it is.
    private const int Ignored = 0x00270005, NotHandled = 0x00270003;

    public bool Refused { get; private set; }
    /// <summary>Something was deleted and is not in the bin.</summary>
    public bool Destroyed { get; private set; }
#if FASTREMOTE_CHECKS
    // What Windows said, for the self-test.
    public uint? LastFlags { get; private set; }
    public int? ItemResult { get; private set; }
    public int? Performed { get; set; }
#endif

    public int PreDeleteItem(uint flags, nint item)
    {
#if FASTREMOTE_CHECKS
        LastFlags = flags;
#endif
        if ((flags & RecycleIfPossible) != 0) return 0;
        Refused = true;
        return Abort;
    }

    public int StartOperations() => 0;
    public int FinishOperations(int result) => 0;
    public int PreRenameItem(uint flags, nint item, nint name) => 0;
    public int PostRenameItem(uint flags, nint item, nint name, int result, nint made) => 0;
    public int PreMoveItem(uint flags, nint item, nint folder, nint name) => 0;
    public int PostMoveItem(uint flags, nint item, nint folder, nint name, int result, nint made) => 0;
    public int PreCopyItem(uint flags, nint item, nint folder, nint name) => 0;
    public int PostCopyItem(uint flags, nint item, nint folder, nint name, int result, nint made) => 0;
    public int PostDeleteItem(uint flags, nint item, int result, nint made)
    {
#if FASTREMOTE_CHECKS
        ItemResult = result;
#endif
        // What went into the bin is named as made there; nothing is named for what is gone for good.
        if (result >= 0 && result is not (Ignored or NotHandled) && made == 0) Destroyed = true;
        return 0;
    }

    public int PreNewItem(uint flags, nint folder, nint name) => 0;
    public int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int result, nint made) => 0;
    public int UpdateProgress(uint total, uint done) => 0;
    public int ResetTimer() => 0;
    public int PauseTimer() => 0;
    public int ResumeTimer() => 0;
}

/// <summary>Deleting on this computer, which only ever means into the recycle bin. What cannot go there stays.</summary>
[SupportedOSPlatform("windows")]
internal static partial class RecycleBin
{
    // FOF_SILENT, NOCONFIRMATION, ALLOWUNDO, NOCONFIRMMKDIR, NOERRORUI, WANTNUKEWARNING (Windows itself asks before it
    // destroys, whatever NOCONFIRMATION says); FOFX_RECYCLEONDELETE, EARLYFAILURE, NOCOPYHOOKS, ADDUNDORECORD.
    private const uint Flags = 0x0004 | 0x0010 | 0x0040 | 0x0200 | 0x0400 | 0x4000 | 0x00080000 | 0x00100000 | 0x00800000 | 0x20000000;
    private const string NoBin = "這個位置沒有資源回收筒（例如網路磁碟或隨身碟），沒有刪除";

#if FASTREMOTE_CHECKS
    /// <summary>For the self-test: what was seen of the last item that reached Windows.</summary>
    public static OnlyRecycle? Last { get; private set; }
#endif

    /// <summary>One after the other on a thread of its own, which this part of Windows needs.</summary>
    /// <param name="paths">What to move.</param>
    /// <param name="owner">The window that a question of Windows stands in front of.</param>
    /// <param name="stop">Ends it between two of them.</param>
    public static Task<DeleteReport> Move(IReadOnlyList<string> paths, nint owner, CancellationToken stop)
    {
        var done = new TaskCompletionSource<DeleteReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var (folders, files, failed, stopped, destroyed) = (0, 0, new List<LeftOut>(), (string?)null, new List<string>());
            foreach (var path in paths)
            {
                if (stop.IsCancellationRequested) { stopped = "已取消"; break; }
                var isFolder = Directory.Exists(path);
                string? why;
                var isDestroyed = false;
                try { why = One(path, owner, out isDestroyed); }
                catch (Exception problem) when (problem is not OutOfMemoryException) { why = $"沒有刪除（{problem.GetType().Name}）"; }
                if (isDestroyed) destroyed.Add(path);
                else if (why is not null) failed.Add(new(path, why));
                else if (isFolder) folders++;
                else files++;
            }
            done.SetResult(new(folders, files, failed, stopped) { Destroyed = destroyed });
        }) { IsBackground = true, Name = "Recycle bin" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    /// <returns>Why it was not moved, or null.</returns>
    private static string? One(string path, nint owner, out bool destroyed)
    {
        destroyed = false;
        // Windows drops such an ending on the way, and would delete whatever has the shorter name.
        if (FileNames.AnyLosesItsEnd(path)) return "名稱結尾有點或空白，Windows 會當成另一個檔案，沒有刪除";
        var full = Path.GetFullPath(path);
        if (Path.GetPathRoot(full) is not { Length: > 0 } root || root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType != DriveType.Fixed) return NoBin;
        if (FileWork.IsThroughLink(full)) return "路徑經過連結，無法確定會放進資源回收筒，沒有刪除";
        var (kind, wanted) = (new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"), typeof(IFileOperation).GUID);
        Marshal.ThrowExceptionForHR(CoCreateInstance(in kind, 0, 1, in wanted, out var operation));
        var item = nint.Zero;
        try
        {
            var itemId = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(full, 0, in itemId, out item));
            var sink = new OnlyRecycle();
            Marshal.ThrowExceptionForHR(operation.SetOperationFlags(Flags));
            if (owner != 0) Marshal.ThrowExceptionForHR(operation.SetOwnerWindow(owner));
            Marshal.ThrowExceptionForHR(operation.DeleteItem(item, sink));
            var result = operation.PerformOperations();
#if FASTREMOTE_CHECKS
            (sink.Performed, Last) = (result, sink);
#endif
            var aborted = operation.GetAnyOperationsAborted(out var any) >= 0 && any != 0;
            var isThere = File.Exists(full) || Directory.Exists(full);
            if (sink.Destroyed)
            {
                destroyed = !isThere;
                return destroyed ? null : "沒有刪除完；裡面有些項目已刪除，但沒有進資源回收筒";
            }
            if (sink.Refused) return "放不進資源回收筒，沒有刪除";
            return result < 0 || aborted || isThere ? "沒有刪除（已取消、使用中，或沒有權限）" : null;
        }
        finally
        {
            try
            {
                if (item != 0) Marshal.Release(item);
            }
            // Here, on the thread that made it, and not some time later on the thread of the finalizer.
            finally { ((ComObject)(object)operation).FinalRelease(); }
        }
    }

    [LibraryImport("ole32")] private static partial int CoCreateInstance(in Guid kind, nint outer, uint context, in Guid wanted,
        // Its own wrapper, which alone can be released by hand.
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IFileOperation>))] out IFileOperation result);
    [LibraryImport("shell32", StringMarshalling = StringMarshalling.Utf16)] private static partial int SHCreateItemFromParsingName(string path, nint context, in Guid wanted, out nint item);
}
