using System.ComponentModel;
using System.Runtime.InteropServices;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>
/// Mandatory integrity labels, set by a process of medium integrity on things of its own user. A label with NR, NW or NX
/// says that a process of lower integrity may not read, write or execute the thing.
/// </summary>
internal static unsafe partial class Labels
{
    // For a folder (inherited by what is made in it), for a file, and for a process.
    public const string ForFolder = "S:(ML;OICI;NRNW;;;ME)", ForFile = "S:(ML;;NRNW;;;ME)", ForProcess = "S:(ML;;NRNWNX;;;ME)";
    private const uint LabelInformation = 0x10;

    /// <summary>Returns the Windows error code, 0 when the label is set.</summary>
    public static int Set(string path, string sddl)
    {
        var descriptor = Descriptor(sddl);
        try
        {
            nint acl;
            int present, defaulted;
            Tokens.Win(GetSecurityDescriptorSacl(descriptor, &present, &acl, &defaulted), "GetSecurityDescriptorSacl");
            return (int)SetNamedSecurityInfoW(path, 1, LabelInformation, 0, 0, 0, acl); // SE_FILE_OBJECT
        }
        finally { LocalFree(descriptor); }
    }

    public static int SetOwnProcess(string sddl)
    {
        var descriptor = Descriptor(sddl);
        try { return SetKernelObjectSecurity(GetCurrentProcess(), LabelInformation, descriptor) != 0 ? 0 : Marshal.GetLastPInvokeError(); }
        finally { LocalFree(descriptor); }
    }

    /// <summary>The label of a file or folder as it is now, in the form of SDDL.</summary>
    public static string Read(string path)
    {
        nint acl, descriptor, text;
        var error = GetNamedSecurityInfoW(path, 1, LabelInformation, null, null, null, &acl, &descriptor);
        if (error != 0) return $"error {error}";
        try
        {
            if (ConvertSecurityDescriptorToStringSecurityDescriptorW(descriptor, 1, LabelInformation, &text, null) == 0) return $"error {Marshal.GetLastPInvokeError()}";
            var label = Marshal.PtrToStringUni(text) ?? "";
            LocalFree(text);
            return label is "" or "S:" ? "NO label" : label;
        }
        finally { LocalFree(descriptor); }
    }

    private static nint Descriptor(string sddl)
    {
        nint descriptor;
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, &descriptor, null) == 0) throw new Win32Exception();
        return descriptor;
    }

    [LibraryImport("advapi32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, nint* descriptor, uint* size);
    [LibraryImport("advapi32", SetLastError = true)]
    private static partial int ConvertSecurityDescriptorToStringSecurityDescriptorW(nint descriptor, uint revision, uint information, nint* text, uint* size);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int GetSecurityDescriptorSacl(nint descriptor, int* present, nint* acl, int* defaulted);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint SetNamedSecurityInfoW(string name, int type, uint information, nint owner, nint group, nint dacl, nint sacl);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetNamedSecurityInfoW(string name, int type, uint information, nint* owner, nint* group, nint* dacl, nint* sacl, nint* descriptor);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int SetKernelObjectSecurity(nint handle, uint information, nint descriptor);
}
