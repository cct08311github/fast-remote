using System.Runtime.InteropServices;
using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("windows")]

namespace FastRemote.Identity;

/// <summary>The calls of Windows that the experiment makes itself.</summary>
internal static unsafe partial class Native
{
    public struct SidAndAttributes { public nint Sid; public uint Attributes; }
    public struct UnicodeString { public ushort Length, Maximum; public char* Buffer; }
    public struct ObjectAttributes { public uint Length; public nint Root; public UnicodeString* Name; public uint Attributes; public nint Security, Quality; }
    public struct SecurityAttributes { public uint Length; public nint Descriptor; public int Inherit; }
    public struct SecurityCapabilities { public nint Container; public SidAndAttributes* Capabilities; public uint Count, Reserved; }
    public struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }
    public struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        public ushort Show, Reserved2Size;
        public nint Reserved2, Input, Output, Error;
    }
    public struct StartupInfoEx { public StartupInfo Info; public nint Attributes; }
    public struct ThreadEntry { public uint Size, Usage, Thread, Process; public int BasePriority, DeltaPriority; public uint Flags; }
    public struct Message { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; }
    // INPUT on a 64-bit Windows, for a key.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint Flags;
    }

    /// <summary>Presses and releases a key. How many of the two Windows took.</summary>
    public static uint Key(ushort key)
    {
        var both = stackalloc Input[2];
        // With the scan code, or the control sends the server a key without one.
        var scan = (ushort)MapVirtualKeyW(key, 0);
        both[0] = new Input { Type = 1, Key = key, Scan = scan };
        both[1] = new Input { Type = 1, Key = key, Scan = scan, Flags = 2 };
        return SendInput(2, both, sizeof(Input));
    }

    // Another program can have the clipboard open for a moment.
    private static bool Open(nint window, out int error)
    {
        for (var clock = System.Diagnostics.Stopwatch.StartNew(); ; Thread.Sleep(50))
        {
            var opened = OpenClipboard(window) != 0;
            error = opened ? 0 : Marshal.GetLastPInvokeError();
            if (opened || clock.ElapsedMilliseconds > 1000) return opened;
        }
    }

    public static bool PutClipboard(nint window, string text, out int error)
    {
        var memory = GlobalAlloc(0x2, (nuint)((text.Length + 1) * 2));
        var to = (char*)GlobalLock(memory);
        text.CopyTo(new Span<char>(to, text.Length));
        to[text.Length] = '\0';
        GlobalUnlock(memory);
        if (!Open(window, out error)) return false;
        EmptyClipboard();
        var put = SetClipboardData(13, memory) != 0;
        if (!put) error = Marshal.GetLastPInvokeError();
        CloseClipboard();
        return put;
    }

    /// <summary>The text there, or null with the error when it could not be read.</summary>
    public static string? GetClipboard(out int error)
    {
        if (!Open(0, out error)) return null;
        var memory = GetClipboardData(13);
        var from = memory != 0 ? (char*)GlobalLock(memory) : null;
        if (from == null) error = Marshal.GetLastPInvokeError();
        var text = from != null ? new string(from) : null;
        if (from != null) GlobalUnlock(memory);
        CloseClipboard();
        return text;
    }

    [LibraryImport("kernel32", SetLastError = true)] public static partial int CreatePipe(nint* read, nint* write, SecurityAttributes* security, uint size);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int SetHandleInformation(nint handle, uint mask, uint flags);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int InitializeProcThreadAttributeList(nint list, int count, uint flags, nuint* size);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, void* value, nuint size, nint previous, nint returned);
    [LibraryImport("kernel32")] public static partial void DeleteProcThreadAttributeList(nint list);
    [LibraryImport("advapi32", SetLastError = true)]
    public static partial int CreateProcessAsUserW(nint token, char* application, char* commandLine, SecurityAttributes* process, SecurityAttributes* thread, int inheritHandles, uint flags, nint environment, char* directory, StartupInfoEx* startup, ProcessInformation* information);
    [LibraryImport("advapi32", SetLastError = true)]
    public static partial int CreateProcessWithTokenW(nint token, uint logon, char* application, char* commandLine, uint flags, char* environment, char* directory, StartupInfo* startup, ProcessInformation* information);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint CreateJobObjectW(nint security, nint name);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int SetInformationJobObject(nint job, int kind, void* data, uint size);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int AssignProcessToJobObject(nint job, nint process);
    [LibraryImport("user32", SetLastError = true)] public static partial int UserHandleGrantAccess(nint handle, nint job, int grant);
    [LibraryImport("kernel32", SetLastError = true)] public static partial uint ResumeThread(nint thread);
    [LibraryImport("kernel32")] public static partial int TerminateProcess(nint process, uint code);
    [LibraryImport("kernel32")] public static partial uint WaitForSingleObject(nint handle, uint milliseconds);
    [LibraryImport("kernel32")] public static partial int GetExitCodeProcess(nint process, uint* code);
    [LibraryImport("kernel32")] public static partial int CloseHandle(nint handle);
    [LibraryImport("kernel32")] public static partial nint LocalFree(nint memory);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint OpenProcess(uint access, int inherit, int process);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint OpenThread(uint access, int inherit, int thread);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int ReadProcessMemory(nint process, nint address, void* to, nint size, nint* read);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int DuplicateHandle(nint from, nint value, nint to, nint* copy, uint access, int inherit, uint options);
    [LibraryImport("kernel32")] public static partial nint CreateToolhelp32Snapshot(uint what, uint process);
    [LibraryImport("kernel32")] public static partial int Thread32First(nint snapshot, ThreadEntry* entry);
    [LibraryImport("kernel32")] public static partial int Thread32Next(nint snapshot, ThreadEntry* entry);
    [LibraryImport("kernel32")] public static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint CreateEventW(nint security, int manual, int set, char* name);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint OpenEventW(uint access, int inherit, char* name);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint CreateNamedPipeW(char* name, uint open, uint mode, uint instances, uint outSize, uint inSize, uint timeout, nint security);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint CreateFileW(char* name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint LoadLibraryExW(char* name, nint file, uint flags);
    [LibraryImport("kernel32")] public static partial nint GetProcAddress(nint module, ReadOnlySpan<byte> name);
    [LibraryImport("kernel32")] public static partial nint GetModuleHandleW(nint name);
    [LibraryImport("kernel32")] public static partial nint GlobalAlloc(uint flags, nuint size);
    [LibraryImport("kernel32", SetLastError = true)] public static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32")] public static partial int GlobalUnlock(nint memory);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int OpenProcessToken(nint process, uint access, nint* token);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int GetTokenInformation(nint token, int kind, void* data, uint size, uint* needed);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int SetTokenInformation(nint token, int kind, void* data, uint size);
    [LibraryImport("advapi32", SetLastError = true)]
    public static partial int CreateRestrictedToken(nint token, uint flags, uint disableCount, SidAndAttributes* disable, uint deleteCount, void* delete, uint restrictCount, SidAndAttributes* restrict, nint* result);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int ConvertStringSidToSidW(char* text, nint* sid);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int ConvertSidToStringSidW(nint sid, char** text);
    [LibraryImport("advapi32")] public static partial uint GetLengthSid(nint sid);
    [LibraryImport("advapi32")] public static partial nint FreeSid(nint sid);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int ConvertStringSecurityDescriptorToSecurityDescriptorW(char* text, uint revision, nint* descriptor, nint size);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int GetSecurityDescriptorDacl(nint descriptor, int* present, nint* acl, int* defaulted);
    [LibraryImport("advapi32", SetLastError = true)] public static partial int SetKernelObjectSecurity(nint handle, uint information, nint descriptor);
    [LibraryImport("ntdll")] public static partial int NtOpenEvent(nint* handle, uint access, ObjectAttributes* attributes);
    [LibraryImport("ntdll")] public static partial uint RtlNtStatusToDosError(int status);
    [LibraryImport("kernel32", SetLastError = true)] public static partial int GetAppContainerNamedObjectPath(nint token, nint sid, uint length, char* path, uint* needed);
    [LibraryImport("kernel32")] public static partial int ProcessIdToSessionId(uint process, uint* session);
    [LibraryImport("user32")] public static partial nint FindWindowExW(nint parent, nint after, nint kind, nint title);
    [LibraryImport("userenv")] public static partial int CreateAppContainerProfile(char* name, char* display, char* description, SidAndAttributes* capabilities, uint count, nint* sid);
    [LibraryImport("userenv")] public static partial int DeleteAppContainerProfile(char* name);
    [LibraryImport("user32", SetLastError = true)] public static partial nint CreateWindowExW(uint extended, char* windowClass, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] public static partial int GetMessageW(Message* message, nint window, uint first, uint last);
    [LibraryImport("user32")] public static partial int PeekMessageW(Message* message, nint window, uint first, uint last, uint how);
    [LibraryImport("user32")] public static partial nint DispatchMessageW(Message* message);
    [LibraryImport("user32", SetLastError = true)] public static partial int PostMessageW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] public static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32", SetLastError = true)] public static partial int AttachThreadInput(uint from, uint to, int attach);
    [LibraryImport("user32", SetLastError = true)] public static partial nint SetWindowsHookExW(int kind, nint procedure, nint module, uint thread);
    [LibraryImport("user32")] public static partial int UnhookWindowsHookEx(nint hook);
    [LibraryImport("user32")] public static partial nint CallNextHookEx(nint hook, int code, nint w, nint l);
    [LibraryImport("user32")] private static partial uint MapVirtualKeyW(uint code, uint kind);
    [LibraryImport("user32", SetLastError = true)] private static partial uint SendInput(uint count, Input* inputs, int size);
    [LibraryImport("user32", SetLastError = true)] private static partial int OpenClipboard(nint window);
    [LibraryImport("user32")] private static partial int EmptyClipboard();
    [LibraryImport("user32", SetLastError = true)] private static partial nint SetClipboardData(uint format, nint memory);
    [LibraryImport("user32", SetLastError = true)] private static partial nint GetClipboardData(uint format);
    [LibraryImport("user32")] private static partial int CloseClipboard();
}
