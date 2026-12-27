using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Platform;

namespace FastRemote.App;

/// <summary>An empty window inside the main window. The process of a connection puts its own window into it.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class RemoteView : NativeControlHost
{
    private static readonly Dictionary<nint, RemoteView> All = [];
    private static bool _registered;

    /// <summary>The window is made this wide and high. The layout gives it its real size a moment later.</summary>
    public const int FirstSize = 100;

    public nint Window { get; private set; }
    public (int Width, int Height) Size { get; private set; }
    public event Action? Made, Sized, GotKeyboard;

    /// <summary>Windows gives the keyboard to nothing inside a disabled window, so a connection cannot take it by itself.</summary>
    public void AllowInput(bool allowed)
    {
        if (Window != 0) EnableWindow(Window, allowed ? 1 : 0);
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        const uint childClipped = 0x40000000 | 0x02000000 | 0x04000000;
        fixed (char* name = "FastRemote.Holder")
        {
            if (!_registered)
            {
                var windowClass = new WindowClass { Size = (uint)sizeof(WindowClass), Procedure = &Procedure, Name = name, Background = CreateSolidBrush(0x1E1812) };
                _registered = RegisterClassExW(&windowClass) != 0;
            }
            Window = CreateWindowExW(0, name, name, childClipped, 0, 0, FirstSize, FirstSize, parent.Handle, 0, 0, 0);
        }
        if (Window == 0) throw new InvalidOperationException("Windows gave no place for the connection.");
        All[Window] = this;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Made?.Invoke());
        return new PlatformHandle(Window, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        All.Remove(control.Handle);
        DestroyWindow(control.Handle);
        Window = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint Procedure(nint window, uint message, nint w, nint l)
    {
        const uint size = 0x5, setFocus = 0x7;
        if (message is size or setFocus && All.TryGetValue(window, out var view))
        {
            if (message == size)
            {
                view.Size = ((int)(l & 0xFFFF), (int)(l >> 16 & 0xFFFF));
                view.Sized?.Invoke();
            }
            else view.GotKeyboard?.Invoke();
            return 0;
        }
        return DefWindowProcW(window, message, w, l);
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

    [LibraryImport("user32")] private static partial ushort RegisterClassExW(WindowClass* windowClass);
    [LibraryImport("user32")] private static partial nint CreateWindowExW(uint extended, char* windowClass, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] private static partial int DestroyWindow(nint window);
    [LibraryImport("user32")] private static partial int EnableWindow(nint window, int enable);
    [LibraryImport("user32")] private static partial nint DefWindowProcW(nint window, uint message, nint w, nint l);
    [LibraryImport("gdi32")] private static partial nint CreateSolidBrush(uint color);
}
