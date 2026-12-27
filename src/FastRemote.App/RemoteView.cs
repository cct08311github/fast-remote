using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Platform;

namespace FastRemote.App;

/// <summary>An empty window inside the main window. The process of a connection puts its own window into it.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class RemoteView : NativeControlHost
{
    // Both windows of each view: the outer one, which Avalonia places, and the holder inside it.
    private static readonly Dictionary<nint, RemoteView> All = [];
    private static bool _registered, _registeredPlace;
    private nint _outer;
    private bool _keepsSize;

    /// <summary>The window is made this wide and high. The layout gives it its real size a moment later.</summary>
    public const int FirstSize = 100;

    /// <summary>The holder: the window that the connection puts its own into, and that is closed to input.</summary>
    public nint Window { get; private set; }
    public (int Width, int Height) Size { get; private set; }
    public event Action? Made, Sized, GotKeyboard;
    /// <summary>A mouse button went down on the picture while it was closed to input.</summary>
    public event Action? Pressed;

    /// <summary>Windows gives the keyboard to nothing inside a disabled window, so a connection cannot take it by itself.</summary>
    public void AllowInput(bool allowed)
    {
        if (Window != 0) EnableWindow(Window, allowed ? 1 : 0);
    }

    /// <summary>While on, the holder keeps its size when the place around it changes, and takes that of the place after.</summary>
    public bool KeepsSize
    {
        get => _keepsSize;
        set
        {
            _keepsSize = value;
            var area = stackalloc int[4];
            if (!value && _outer != 0 && GetClientRect(_outer, area) != 0) Fill(area[2], area[3]);
        }
    }

    private void Fill(int width, int height)
    {
        const uint noZOrder = 0x4, noActivate = 0x10;
        if (Window != 0) SetWindowPos(Window, 0, 0, 0, width, height, noZOrder | noActivate);
    }

    /// <summary>
    /// Two windows. The holder can be disabled, and a disabled window gives its mouse messages to the one around it: the
    /// outer one, which is always enabled and is ours, so that a press on a picture that takes no input is seen.
    /// </summary>
    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        // WS_CHILD, WS_CLIPCHILDREN and WS_CLIPSIBLINGS. The holder is visible from the start: Avalonia shows only the outer one.
        const uint childClipped = 0x40000000 | 0x02000000 | 0x04000000, visible = 0x10000000;
        fixed (char* place = "FastRemote.Place", holder = "FastRemote.Holder")
        {
            if (!_registeredPlace)
            {
                var windowClass = new WindowClass { Size = (uint)sizeof(WindowClass), Procedure = &PlaceProcedure, Name = place, Background = CreateSolidBrush(0x1E1812) };
                _registeredPlace = RegisterClassExW(&windowClass) != 0;
            }
            if (!_registered)
            {
                var windowClass = new WindowClass { Size = (uint)sizeof(WindowClass), Procedure = &Procedure, Name = holder, Background = CreateSolidBrush(0x1E1812) };
                _registered = RegisterClassExW(&windowClass) != 0;
            }
            _outer = CreateWindowExW(0, place, place, childClipped, 0, 0, FirstSize, FirstSize, parent.Handle, 0, 0, 0);
            if (_outer != 0) Window = CreateWindowExW(0, holder, holder, childClipped | visible, 0, 0, FirstSize, FirstSize, _outer, 0, 0, 0);
        }
        if (Window == 0)
        {
            if (_outer != 0) DestroyWindow(_outer);
            _outer = 0;
            throw new InvalidOperationException("Windows gave no place for the connection.");
        }
        All[_outer] = All[Window] = this;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Made?.Invoke());
        return new PlatformHandle(_outer, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        All.Remove(control.Handle);
        All.Remove(Window);
        // The holder, a child of it, goes with it.
        DestroyWindow(control.Handle);
        (_outer, Window) = (0, 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint PlaceProcedure(nint window, uint message, nint w, nint l)
    {
        const uint size = 0x5;
        // Down and double click, of the left, right, middle and extra buttons; and their releases.
        var isDown = message is 0x201 or 0x203 or 0x204 or 0x206 or 0x207 or 0x209 or 0x20B or 0x20D;
        var isUp = message is 0x202 or 0x205 or 0x208 or 0x20C;
        if ((message == size || isDown || isUp) && All.TryGetValue(window, out var view))
        {
            if (message == size)
            {
                if (!view._keepsSize) view.Fill((int)(l & 0xFFFF), (int)(l >> 16 & 0xFFFF));
                return 0;
            }
            if (isDown)
            {
                // The press only chooses this place. Its release must not go to the connection, which is open to input by
                // then, so all of the mouse stays here until no button is down.
                SetCapture(window);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => view.Pressed?.Invoke(), Avalonia.Threading.DispatcherPriority.Send);
                return 0;
            }
            // MK_LBUTTON, MK_RBUTTON, MK_MBUTTON, MK_XBUTTON1 and MK_XBUTTON2.
            if ((w & (0x1 | 0x2 | 0x10 | 0x20 | 0x40)) == 0 && GetCapture() == window) ReleaseCapture();
            return 0;
        }
        return DefWindowProcW(window, message, w, l);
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
    [LibraryImport("user32")] private static partial int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32")] private static partial int GetClientRect(nint window, int* area);
    [LibraryImport("user32")] private static partial nint SetCapture(nint window);
    [LibraryImport("user32")] private static partial nint GetCapture();
    [LibraryImport("user32")] private static partial int ReleaseCapture();
    [LibraryImport("user32")] private static partial nint DefWindowProcW(nint window, uint message, nint w, nint l);
    [LibraryImport("gdi32")] private static partial nint CreateSolidBrush(uint color);
}
