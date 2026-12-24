using System.Runtime.InteropServices;

namespace SandboxTry;

/// <summary>The functions of Windows that the experiment uses. Sizes are checked by --selfcheck.</summary>
internal static unsafe partial class Native
{
    public struct SecurityAttributes { public uint Length; public nint Descriptor; public int Inherit; }
    public struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        public ushort Show, Reserved2Size;
        public nint Reserved2, Input, Output, Error;
    }
    public struct StartupInfoEx { public StartupInfo Info; public nint Attributes; }
    public struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }
    public struct SidAndAttributes { public nint Sid; public uint Attributes; }
    public struct SecurityCapabilities { public nint AppContainerSid; public SidAndAttributes* Capabilities; public uint CapabilityCount, Reserved; }
    public struct Credential
    {
        public uint Flags, Type;
        public nint TargetName, Comment;
        public long LastWritten;
        public uint BlobSize;
        public nint Blob;
        public uint Persist, AttributeCount;
        public nint Attributes, TargetAlias, UserName;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct LuidAndAttributes { public long Luid; public uint Attributes; }

    public const uint Suspended = 0x4, Detached = 0x8, ExtendedStartup = 0x00080000, BreakAway = 0x01000000;

    [LibraryImport("kernel32")] public static partial nint GetCurrentProcess();
    [LibraryImport("kernel32")] public static partial nint GetStdHandle(int which);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int CloseHandle(nint handle);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint OpenProcess(uint access, int inherit, uint process);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int CreatePipe(nint* read, nint* write, SecurityAttributes* security, uint size);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int SetHandleInformation(nint handle, uint mask, uint flags);
    [LibraryImport("kernel32", SetLastError = true)] public static partial uint ResumeThread(nint thread);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int TerminateProcess(nint process, uint code);
    [LibraryImport("kernel32", SetLastError = true)] public static partial uint WaitForSingleObject(nint handle, uint milliseconds);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int GetExitCodeProcess(nint process, uint* code);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int InitializeProcThreadAttributeList(nint list, int count, uint flags, nuint* size);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, void* value, nuint size, nint previous, nint returned);
    [LibraryImport("kernel32")] public static partial void DeleteProcThreadAttributeList(nint list);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int GetProcessMitigationPolicy(nint process, int policy, void* value, nuint size);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint CreateJobObjectW(nint security, nint name);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int SetInformationJobObject(nint job, int kind, void* data, uint size);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int AssignProcessToJobObject(nint job, nint process);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int IsProcessInJob(nint process, nint job, int* result);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint LocalFree(nint memory);
    [LibraryImport("kernel32", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] public static partial nint GetModuleHandle(string name);
    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)] public static partial nint GetProcAddress(nint module, string name);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint GlobalAlloc(uint flags, nuint size);
    [LibraryImport("kernel32")] public static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32")] public static partial int GlobalUnlock(nint memory);

    [LibraryImport("advapi32", SetLastError = true)] public static partial int OpenProcessToken(nint process, uint access, nint* token);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int DuplicateTokenEx(nint token, uint access, nint security, int level, int type, nint* result);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int GetTokenInformation(nint token, int kind, void* data, uint size, uint* needed);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int SetTokenInformation(nint token, int kind, void* data, uint size);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int AdjustTokenPrivileges(nint token, int disableAll, void* state, uint size, nint previous, nint needed);
    [LibraryImport("advapi32", SetLastError = true)]
    public static partial int CreateRestrictedToken(nint token, uint flags, uint disableCount, SidAndAttributes* disable, uint deleteCount, LuidAndAttributes* delete, uint restrictCount, SidAndAttributes* restrict, nint* result);
    [LibraryImport("advapi32", EntryPoint = "ConvertStringSidToSidW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] public static partial int ConvertStringSidToSid(string text, nint* sid);
    [LibraryImport("advapi32", EntryPoint = "ConvertSidToStringSidW", SetLastError = true)] public static partial int ConvertSidToStringSid(nint sid, char** text);
    [LibraryImport("advapi32")] public static partial uint GetLengthSid(nint sid);
    [LibraryImport("advapi32", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial int ConvertStringSecurityDescriptor(string text, uint revision, nint* descriptor, nint size);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int GetSecurityDescriptorDacl(nint descriptor, int* present, nint* acl, int* defaulted);
    [LibraryImport("advapi32", EntryPoint = "LookupPrivilegeNameW", SetLastError = true)] public static partial int LookupPrivilegeName(nint system, long* luid, char* name, uint* length);
    [LibraryImport("advapi32", SetLastError = true)]
    public static partial int CreateProcessAsUserW(nint token, char* application, char* commandLine, nint process, nint thread, int inherit, uint flags, nint environment, char* directory, StartupInfoEx* startup, ProcessInformation* information);

    [LibraryImport("kernel32", SetLastError = true)] public static partial int ReadProcessMemory(nint process, nint from, void* to, nuint size, nuint* read);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int DuplicateHandle(nint fromProcess, nint handle, nint toProcess, nint* result, uint access, int inherit, uint options);
    [LibraryImport("kernel32", SetLastError = true)] public static partial uint GetFileType(nint file);
    [LibraryImport("kernel32", SetLastError = true)] public static partial uint GetFinalPathNameByHandleW(nint file, char* path, uint size, uint flags);
    [LibraryImport("ntdll")] public static partial int NtQueryInformationProcess(nint process, int kind, void* data, uint size, uint* needed);
    [LibraryImport("ntdll")] public static partial int NtQueryObject(nint handle, int kind, void* data, uint size, uint* needed);

    [LibraryImport("userenv", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CreateAppContainerProfile(string name, string displayName, string description, SidAndAttributes* capabilities, uint count, nint* sid);
    [LibraryImport("userenv", StringMarshalling = StringMarshalling.Utf16)] public static partial int DeriveAppContainerSidFromAppContainerName(string name, nint* sid);
    [LibraryImport("userenv", StringMarshalling = StringMarshalling.Utf16)] public static partial int DeleteAppContainerProfile(string name);
    [LibraryImport("kernelbase", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial int DeriveCapabilitySidsFromName(string name, nint** groups, uint* groupCount, nint** capabilities, uint* capabilityCount);

    [LibraryImport("advapi32", SetLastError = true)] public static partial int CredWriteW(Credential* credential, uint flags);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] public static partial int CredReadW(string target, uint type, uint flags, Credential** credential);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] public static partial int CredEnumerateW(string filter, uint flags, uint* count, Credential*** credentials);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] public static partial int CredDeleteW(string target, uint type, uint flags);
    [LibraryImport("advapi32")] public static partial void CredFree(void* memory);

    [LibraryImport("user32", SetLastError = true)] public static partial int UserHandleGrantAccess(nint handle, nint job, int grant);
    [LibraryImport("user32", SetLastError = true)] public static partial nint SetParent(nint child, nint parent);
    [LibraryImport("user32")] public static partial nint GetAncestor(nint window, uint which);
    [LibraryImport("user32")] public static partial int IsWindowVisible(nint window);
    [LibraryImport("user32")] public static partial int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32")] public static partial nint FindWindowExW(nint parent, nint after, nint windowClass, nint title);
    [LibraryImport("user32")] public static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] public static partial int GetWindowTextW(nint window, char* text, int size);
    [LibraryImport("user32")] public static partial int GetWindowRect(nint window, int* area);
    [LibraryImport("user32")] public static partial nint WindowFromPoint(long point);
    [LibraryImport("user32", SetLastError = true)] public static partial nint SendMessageTimeoutW(nint window, uint message, nint w, nint l, uint flags, uint milliseconds, nint* result);
    [LibraryImport("user32", SetLastError = true)] public static partial int PostMessageW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] public static partial uint RegisterWindowMessageW(string name);
    [LibraryImport("user32", SetLastError = true)] public static partial nint SetWindowsHookExW(int kind, nint procedure, nint module, uint thread);
    [LibraryImport("user32")] public static partial int UnhookWindowsHookEx(nint hook);
    [LibraryImport("user32", SetLastError = true)] public static partial uint SendInput(uint count, byte* inputs, int size);
    [LibraryImport("user32", SetLastError = true)] public static partial int OpenClipboard(nint owner);
    [LibraryImport("user32", SetLastError = true)] public static partial int CloseClipboard();
    [LibraryImport("user32", SetLastError = true)] public static partial int EmptyClipboard();
    [LibraryImport("user32", SetLastError = true)] public static partial nint SetClipboardData(uint format, nint memory);
    [LibraryImport("user32", SetLastError = true)] public static partial nint GetClipboardData(uint format);
    [LibraryImport("user32")] public static partial nint GetDC(nint window);
    [LibraryImport("user32")] public static partial int ReleaseDC(nint window, nint dc);
    [LibraryImport("gdi32", SetLastError = true)] public static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32", SetLastError = true)] public static partial nint CreateCompatibleBitmap(nint dc, int width, int height);
    [LibraryImport("gdi32")] public static partial nint SelectObject(nint dc, nint thing);
    [LibraryImport("gdi32", SetLastError = true)] public static partial int BitBlt(nint to, int x, int y, int width, int height, nint from, int fromX, int fromY, uint how);

    public static string Text(nint window)
    {
        var text = stackalloc char[200];
        return new string(text, 0, GetWindowTextW(window, text, 200));
    }

    public static uint ProcessOf(nint window)
    {
        uint process = 0;
        GetWindowThreadProcessId(window, &process);
        return process;
    }

    /// <summary>The visible top-level windows, or all descendants of one window.</summary>
    public static List<nint> Windows(nint parent = 0)
    {
        List<nint> all = [];
        for (var window = FindWindowExW(parent, 0, 0, 0); window != 0 && all.Count < 2000; window = FindWindowExW(parent, window, 0, 0))
        {
            if (IsWindowVisible(window) == 0) continue;
            all.Add(window);
            if (parent != 0) all.AddRange(Windows(window));
        }
        return all;
    }
}
