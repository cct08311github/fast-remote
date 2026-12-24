using System.Runtime.InteropServices;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>A window of the parent that the process inside tries to reach. It counts what arrives.</summary>
internal sealed unsafe partial class Target
{
    private const uint PutClipboard = 0x8001;
    private static uint _registered;
    private static string _put = "";
    public static volatile int Sent, Posted, Keys;
    public nint Window { get; private set; }
    public uint Thread { get; private set; }
    public uint Message => _registered;

    public Target()
    {
        _registered = RegisterWindowMessageW("SandboxTry.Harmless");
        var open = new ManualResetEventSlim();
        new System.Threading.Thread(() =>
        {
            Thread = GetCurrentThreadId();
            fixed (char* name = "SandboxTry.Target", title = "Target")
            {
                var windowClass = new WindowClass { Size = (uint)sizeof(WindowClass), Procedure = &Procedure, Name = name, Background = 6 };
                RegisterClassExW(&windowClass);
                // Made but not shown. Show does that.
                Window = CreateWindowExW(0x8, name, title, 0x00CF0000, 620, 480, 320, 160, 0, 0, 0, 0);
            }
            open.Set();
            Msg message;
            while (GetMessageW(&message, 0, 0, 0) > 0) DispatchMessageW(&message);
        }) { IsBackground = true }.Start();
        open.Wait();
    }

    public void Show(bool shown) => ShowWindow(Window, shown ? 5 : 0);

    /// <summary>Puts text on the clipboard. The owner is this window, whose thread answers what the clipboard asks.</summary>
    public void SetClipboard(string text)
    {
        _put = text;
        var error = SendMessageW(Window, PutClipboard, 0, 0);
        if (error != 0) throw new System.ComponentModel.Win32Exception((int)error, "Putting text on the clipboard");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint Procedure(nint window, uint message, nint w, nint l)
    {
        if (message == PutClipboard)
        {
            for (var i = 0; ; i++)
            {
                if (OpenClipboard(window) != 0) break;
                if (i == 40) return Marshal.GetLastPInvokeError();
                System.Threading.Thread.Sleep(50);
            }
            var bytes = (_put.Length + 1) * 2;
            var memory = GlobalAlloc(0x2, (nuint)bytes);
            var to = (char*)GlobalLock(memory);
            _put.CopyTo(new Span<char>(to, _put.Length));
            to[_put.Length] = '\0';
            GlobalUnlock(memory);
            var error = EmptyClipboard() != 0 && SetClipboardData(13, memory) != 0 ? 0 : Marshal.GetLastPInvokeError();
            CloseClipboard();
            return error;
        }
        // The probe sends with 1 and posts with 2.
        if (message == _registered && _registered != 0)
        {
            if (w == 1) Interlocked.Increment(ref Sent);
            else if (w == 2) Interlocked.Increment(ref Posted);
            return 1;
        }
        if (message == 0x100) Interlocked.Increment(ref Keys);
        return DefWindowProcW(window, message, w, l);
    }

    public static string ReadClipboard()
    {
        if (OpenClipboard(0) == 0) return "";
        try
        {
            var memory = GetClipboardData(13);
            if (memory == 0) return "";
            var text = new string((char*)GlobalLock(memory));
            GlobalUnlock(memory);
            return text;
        }
        finally { CloseClipboard(); }
    }

    private struct WindowClass
    {
        public uint Size, Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public char* Menu, Name;
        public nint SmallIcon;
    }

    private struct Msg
    {
        public nint Window;
        public uint Id;
        public nint W, L;
        public uint Time;
        public int X, Y;
    }

    [LibraryImport("user32")] private static partial ushort RegisterClassExW(WindowClass* windowClass);
    [LibraryImport("user32")] private static partial nint CreateWindowExW(uint extended, char* windowClass, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] private static partial nint DefWindowProcW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial int GetMessageW(Msg* message, nint window, uint first, uint last);
    [LibraryImport("user32")] private static partial nint DispatchMessageW(Msg* message);
    [LibraryImport("user32")] private static partial nint SendMessageW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial int ShowWindow(nint window, int how);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
}
