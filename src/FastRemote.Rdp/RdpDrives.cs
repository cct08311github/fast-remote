using System.Runtime.InteropServices;

namespace FastRemote.Rdp;

/// <summary>IMsRdpClientNonScriptable5 and its collection of IMsRdpDrive. The Windows checks compare the slots
/// against the type library. None of the calls below open a drive or read a directory.</summary>
internal sealed unsafe class RdpDrives(nint collection) : IDriveList
{
    internal static readonly Guid CollectionId = new("7ff17599-da2c-4677-ad35-f60c04fe1585");
    internal static readonly Guid DriveId = new("d28b5458-f694-47a8-8e61-40356a767e46");
    internal const int PutDynamic = 25, GetDynamic = 26, GetCollection = 30;
    internal const int Rescan = 3, ByIndex = 4, GetCount = 5;
    internal const int GetName = 3, PutState = 4, GetState = 5;

    private static void Check(int result, DriveStop step)
    {
        if (result != 0) throw DriveSelection.Stop(step, result);
    }

    private static bool Flag(nint target, int slot)
    {
        short value = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, short*, int>)(*(nint**)target)[slot])(target, &value), slot == GetDynamic ? DriveStop.DynamicRead : DriveStop.Read);
        return value switch
        {
            0 => false, -1 => true,
            _ => throw DriveSelection.Stop(value == 1 ? DriveStop.FlagOne : DriveStop.FlagOther),
        };
    }

    private static void Put(nint target, int slot, bool value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, short, int>)(*(nint**)target)[slot])(target, (short)(value ? -1 : 0)),
            slot == PutDynamic ? DriveStop.DynamicWrite : slot == Rescan ? DriveStop.Rescan : value ? DriveStop.Select : DriveStop.Clear);

    // RedirectDrives is already false. Neither a current nor a later drive is selected as a class.
    public static void Apply(nint target, string letters, bool inspect = false)
    {
        nint drives = 0;
        try
        {
            Put(target, PutDynamic, false);
            if (Flag(target, GetDynamic)) throw DriveSelection.Stop(DriveStop.DynamicOn);
            if (letters.Length == 0 && !inspect) return;
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)target)[GetCollection])(target, &drives), DriveStop.Collection);
            if (drives == 0) throw DriveSelection.Stop(DriveStop.MissingCollection);
            Put(drives, Rescan, false);
            DriveSelection.Apply(new RdpDrives(drives), letters);
            if (Flag(target, GetDynamic)) throw DriveSelection.Stop(DriveStop.DynamicOn);
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
#if FASTREMOTE_CHECKS
            if (inspect && problem.InnerException is DriveError failure)
                throw new InvalidOperationException($"Drive check: {(letters.Length == 0 ? "reset" : "choose")} {failure.Step} {failure.Result:X8}.");
#endif
            throw new InvalidOperationException("無法確認磁碟分享設定，已停止連線。請確認勾選的磁碟仍然可用，或關閉磁碟分享後再試。");
        }
        finally { if (drives != 0) Marshal.Release(drives); }
    }

    public int Count
    {
        get
        {
            uint count = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)(*(nint**)collection)[GetCount])(collection, &count), DriveStop.Count);
            return count > int.MaxValue ? throw DriveSelection.Stop(DriveStop.CountRange) : (int)count;
        }
    }

    private nint Drive(int index)
    {
        nint drive = 0;
        var result = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)collection)[ByIndex])(collection, (uint)index, &drive);
        if (result == 0 && drive != 0) return drive;
        if (drive != 0) Marshal.Release(drive);
        throw DriveSelection.Stop(DriveStop.ByIndex, result);
    }

    public string Name(int index)
    {
        var drive = Drive(index);
        nint text = 0;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)drive)[GetName])(drive, &text), DriveStop.Name);
            return text == 0 ? "" : Marshal.PtrToStringBSTR(text);
        }
        finally
        {
            if (text != 0) Marshal.FreeBSTR(text);
            Marshal.Release(drive);
        }
    }

    public void Set(int index, bool selected)
    {
        var drive = Drive(index);
        try { Put(drive, PutState, selected); }
        finally { Marshal.Release(drive); }
    }

    public bool Get(int index)
    {
        var drive = Drive(index);
        try { return Flag(drive, GetState); }
        finally { Marshal.Release(drive); }
    }
}
