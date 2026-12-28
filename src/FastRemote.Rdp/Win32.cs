using System.Runtime.InteropServices;

namespace FastRemote.Rdp;

internal static unsafe partial class Win32
{
    public const uint WM_DESTROY = 0x2, WM_SIZE = 0x5, WM_SETFOCUS = 0x7, WM_TIMER = 0x113, WM_APP = 0x8000;

    public struct WindowClass
    {
        public uint Size, Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public char* Menu, Name;
        public nint SmallIcon;
    }

    public struct GuiInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, Menu, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    public struct Message
    {
        public nint Window;
        public uint Id;
        public nint W, L;
        public uint Time;
        public int X, Y;
    }

    [LibraryImport("user32", EntryPoint = "RegisterClassExW", SetLastError = true)] public static partial ushort RegisterClassEx(WindowClass* windowClass);
    [LibraryImport("user32", EntryPoint = "CreateWindowExW", SetLastError = true)]
    public static partial nint CreateWindowEx(uint extended, char* windowClass, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] public static partial int GetWindowRect(nint window, int* area);
    [LibraryImport("advapi32", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegOpenKeyEx(nint root, string path, uint options, uint access, nint* key);
    [LibraryImport("advapi32", EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegQueryValueEx(nint key, string name, uint* reserved, uint* type, byte* data, uint* size);
    [LibraryImport("advapi32")] public static partial int RegCloseKey(nint key);
    [LibraryImport("user32")] public static partial int DestroyWindow(nint window);
    [LibraryImport("user32", EntryPoint = "DefWindowProcW")] public static partial nint DefWindowProc(nint window, uint message, nint w, nint l);
    [LibraryImport("user32", EntryPoint = "GetMessageW")] public static partial int GetMessage(Message* message, nint window, uint first, uint last);
    [LibraryImport("user32")] public static partial int TranslateMessage(Message* message);
    [LibraryImport("user32", EntryPoint = "DispatchMessageW")] public static partial nint DispatchMessage(Message* message);
    [LibraryImport("user32", EntryPoint = "PostMessageW")] public static partial int PostMessage(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] public static partial void PostQuitMessage(int code);
    [LibraryImport("user32")] public static partial int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32")] public static partial int SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);
    [LibraryImport("user32")] public static partial int GetCursorPos(int* point);
    [LibraryImport("user32")] public static partial int ShowWindow(nint window, int how);
    [LibraryImport("user32", SetLastError = true)] public static partial nint SetFocus(nint window);
    [LibraryImport("user32")] public static partial nint GetFocus();
    [LibraryImport("user32")] public static partial nint GetAncestor(nint window, uint which);
    [LibraryImport("user32")] public static partial nint SetActiveWindow(nint window);
    [LibraryImport("user32")] public static partial nint GetParent(nint window);
    [LibraryImport("user32")] public static partial int IsWindowEnabled(nint window);
    [LibraryImport("user32")] public static partial int GetGUIThreadInfo(uint thread, GuiInfo* info);
    [LibraryImport("user32")] public static partial nint SetTimer(nint window, nint id, uint milliseconds, nint callback);
    [LibraryImport("user32")] public static partial int KillTimer(nint window, nint id);
    [LibraryImport("user32")] public static partial short GetKeyState(int key);
    [LibraryImport("user32", EntryPoint = "SetWindowsHookExW")] public static partial nint SetWindowsHookEx(int kind, delegate* unmanaged[Stdcall]<int, nint, nint, nint> procedure, nint library, uint thread);
    [LibraryImport("user32")] public static partial nint CallNextHookEx(nint hook, int code, nint w, nint l);
    [LibraryImport("user32")] public static partial int EnumChildWindows(nint window, delegate* unmanaged[Stdcall]<nint, nint, int> each, nint data);
    [LibraryImport("user32")] public static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32", EntryPoint = "IsDialogMessageW")] public static partial int IsDialogMessage(nint window, Message* message);
    [LibraryImport("user32")] public static partial int SetForegroundWindow(nint window);
    [LibraryImport("user32")] public static partial int ClientToScreen(nint window, int* point);
    [LibraryImport("kernel32")] public static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32")] public static partial int GetProcessTimes(nint process, long* created, long* exited, long* kernel, long* user);
    [LibraryImport("ole32")] public static partial int OleInitialize(nint reserved);
}
