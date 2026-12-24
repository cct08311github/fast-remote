using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FastRemote.Core;

/// <summary>
/// Sets and reads the mandatory labels of <see cref="LabelRule"/>. Only the label: the access list is never touched. Every
/// label is read back, because a disk without them, like FAT32, takes one without an error and keeps nothing. Nothing here
/// throws: without labels the program works as before.
/// </summary>
[SupportedOSPlatform("windows")]
public static unsafe partial class Labels
{
    private const uint Label = 0x10;
    private const int FileObject = 1;

    /// <summary>The folder and every file in it. True when all of them are protected now, or there is no folder.</summary>
    public static bool ProtectFolder(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return true;
            // The folder first: what is made in it from now on has the label from the start.
            var all = Protect(folder, isFolder: true);
            foreach (var file in Directory.GetFiles(folder))
                // One that was renamed or removed meanwhile is not one that is unprotected.
                all &= Protect(file, isFolder: false) || !File.Exists(file);
            return all;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The process of the program itself, so that a connection process cannot read its memory.</summary>
    public static bool ProtectProcess()
    {
        var level = Level();
        if (!LabelRule.Protects(ReadObject(-1), false, true) && LabelRule.MayReplace(ReadObject(-1), level))
        {
            var descriptor = Descriptor(LabelRule.Sddl(false, true, level));
            if (descriptor == 0) return false;
            SetKernelObjectSecurity(-1, Label, descriptor);
            LocalFree(descriptor);
        }
        return LabelRule.Protects(ReadObject(-1), false, true);
    }

    /// <summary>
    /// A process or thread that this program has just made with fewer rights: a label of the program's own level, which the
    /// others of its kind cannot open it past. True only when it is there when read back.
    /// </summary>
    public static bool ProtectObject(nint handle)
    {
        var descriptor = Descriptor(LabelRule.Sddl(false, true, Level()));
        if (descriptor == 0) return false;
        var isSet = SetKernelObjectSecurity(handle, Label, descriptor) != 0;
        LocalFree(descriptor);
        return isSet && LabelRule.Protects(ReadObject(handle), false, true);
    }

    private static bool Protect(string path, bool isFolder)
    {
        var now = Read(path);
        if (LabelRule.Protects(now, isFolder, false)) return true;
        if (!LabelRule.MayReplace(now, LabelRule.Medium)) return false;
        var descriptor = Descriptor(LabelRule.Sddl(isFolder, false, LabelRule.Medium));
        if (descriptor == 0) return false;
        nint acl;
        int present, defaulted;
        if (GetSecurityDescriptorSacl(descriptor, &present, &acl, &defaulted) != 0) SetNamedSecurityInfoW(path, FileObject, Label, 0, 0, 0, acl);
        LocalFree(descriptor);
        return LabelRule.Protects(Read(path), isFolder, false);
    }

    /// <summary>The label of a file or folder as it is, in the form of SDDL, or null when it cannot be read.</summary>
    public static string? Read(string path)
    {
        nint acl, descriptor;
        if (GetNamedSecurityInfoW(path, FileObject, Label, 0, 0, 0, &acl, &descriptor) != 0) return null;
        try { return Text(descriptor); }
        finally { LocalFree(descriptor); }
    }

    private static string? ReadObject(nint handle)
    {
        var data = stackalloc byte[512];
        uint needed;
        return GetKernelObjectSecurity(handle, Label, data, 512, &needed) != 0 ? Text((nint)data) : null;
    }

    private static string? Text(nint descriptor)
    {
        char* text;
        if (ConvertSecurityDescriptorToStringSecurityDescriptorW(descriptor, 1, Label, &text, 0) == 0) return null;
        var result = new string(text);
        LocalFree((nint)text);
        return result;
    }

    private static nint Descriptor(string sddl)
    {
        nint descriptor;
        return ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, &descriptor, 0) != 0 ? descriptor : 0;
    }

    /// <summary>The integrity of the program, medium when it cannot be told. An elevated program keeps its higher one.</summary>
    private static int Level()
    {
        const uint query = 0x8;
        const int integrity = 25;
        nint token;
        if (OpenProcessToken(-1, query, &token) == 0) return LabelRule.Medium;
        var label = stackalloc byte[256];
        uint needed;
        var level = LabelRule.Medium;
        if (GetTokenInformation(token, integrity, label, 256, &needed) != 0)
        {
            var sid = *(byte**)label;
            level = Math.Max(level, *(int*)(sid + 8 + 4 * (sid[1] - 1)));
        }
        CloseHandle(token);
        return level;
    }

    [LibraryImport("advapi32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, nint* descriptor, nint size);
    [LibraryImport("advapi32", SetLastError = true)]
    private static partial int ConvertSecurityDescriptorToStringSecurityDescriptorW(nint descriptor, uint revision, uint information, char** text, nint size);
    [LibraryImport("advapi32")] private static partial int GetSecurityDescriptorSacl(nint descriptor, int* present, nint* acl, int* defaulted);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint SetNamedSecurityInfoW(string name, int type, uint information, nint owner, nint group, nint dacl, nint sacl);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetNamedSecurityInfoW(string name, int type, uint information, nint owner, nint group, nint dacl, nint* sacl, nint* descriptor);
    [LibraryImport("advapi32")] private static partial int SetKernelObjectSecurity(nint handle, uint information, nint descriptor);
    [LibraryImport("advapi32")] private static partial int GetKernelObjectSecurity(nint handle, uint information, void* descriptor, uint size, uint* needed);
    [LibraryImport("advapi32")] private static partial int OpenProcessToken(nint process, uint access, nint* token);
    [LibraryImport("advapi32")] private static partial int GetTokenInformation(nint token, int kind, void* data, uint size, uint* needed);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
}
