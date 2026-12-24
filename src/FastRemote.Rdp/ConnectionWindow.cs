using System.Runtime.InteropServices;

namespace FastRemote.Rdp;

/// <summary>
/// A connection process of low integrity may not make a window inside one of the program. So it makes a hidden window of its
/// own, and the program moves it in. The program and the checks both do it with this.
/// </summary>
public static unsafe partial class ConnectionWindow
{
    public const string ClassName = "FastRemote.Session";

    /// <summary>
    /// Whether the handle that a process reported is its window as it made it: not a window of another process, which the
    /// program would then move and show for it.
    /// </summary>
    public static bool IsOf(nint window, int process)
    {
        const uint parent = 1;
        uint owner = 0;
        if (window == 0 || GetWindowThreadProcessId(window, &owner) == 0 || owner != (uint)process) return false;
        var name = stackalloc char[64];
        return new string(name, 0, GetClassNameW(window, name, 64)) == ClassName && GetAncestor(window, parent) == GetDesktopWindow();
    }

    /// <summary>
    /// Makes it a child of <paramref name="holder"/> and shows it there. It is hidden until it is inside, so nothing flashes.
    /// With no holder it is shown where it is, above the other windows, which only the checks do.
    /// </summary>
    /// <returns>0, or the error of Windows that stopped it.</returns>
    public static int MoveIn(nint window, nint holder, int x, int y, int width, int height)
    {
        const int style = -16, extendedStyle = -20;
        const nint child = 0x40000000, clip = 0x02000000, popup = int.MinValue, noParentNotify = 0x4;
        const uint noOrder = 0x4, noActivate = 0x10, frameChanged = 0x20, show = 0x40;
        if (holder != 0)
        {
            // Before SetParent, as Windows asks for it. And no messages to the holder, which a low process may not send.
            SetWindowLongPtrW(window, style, child | clip);
            SetWindowLongPtrW(window, extendedStyle, noParentNotify);
            if (SetParent(window, holder) == 0) return Marshal.GetLastPInvokeError();
        }
        else SetWindowLongPtrW(window, style, popup | clip);
        const nint topmost = -1;
        return SetWindowPos(window, holder != 0 ? 0 : topmost, x, y, width, height, noActivate | frameChanged | show | (holder != 0 ? noOrder : 0)) != 0
            ? 0 : Marshal.GetLastPInvokeError();
    }

    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial int GetClassNameW(nint window, char* name, int size);
    [LibraryImport("user32")] private static partial nint GetAncestor(nint window, uint which);
    [LibraryImport("user32")] private static partial nint GetDesktopWindow();
    [LibraryImport("user32", SetLastError = true)] private static partial nint SetWindowLongPtrW(nint window, int index, nint value);
    [LibraryImport("user32", SetLastError = true)] private static partial nint SetParent(nint window, nint parent);
    [LibraryImport("user32", SetLastError = true)] private static partial int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
