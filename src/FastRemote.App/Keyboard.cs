using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace FastRemote.App;

/// <summary>
/// Decides who has the keyboard: a window of this program, or the one connection that the person sees. The Remote Desktop
/// control takes the keyboard on a thread of its own, sometimes a moment after it was given to somebody else. Then text
/// would go to the wrong computer, so this keeps looking and takes it back.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class Keyboard
{
    // Right after a change it looks often. Later it only makes sure that no hidden connection has the keyboard.
    private const int Often = 30, Rarely = 250, OftenFor = 1000;
    private static readonly DispatcherTimer Look = new(TimeSpan.FromMilliseconds(Often), DispatcherPriority.Input, (_, _) => Check());
    private static nint _window;
    private static RdpProcess? _connection;
    private static long _since;

    /// <summary>How often a connection had the keyboard that should not have had it. For the page with the results.</summary>
    public static int TakenBack { get; private set; }

    /// <summary>The keyboard is for a window of this program.</summary>
    public static void Here(TopLevel window)
    {
        if (window.TryGetPlatformHandle() is not { } handle) return;
        (_window, _connection) = (handle.Handle, null);
        SetFocus(_window);
        Watch();
    }

    /// <summary>The keyboard is for the connection in the current tab.</summary>
    public static void There(RdpProcess connection)
    {
        _connection = connection;
        connection.Send("focus");
        Watch();
    }

    /// <summary>The process that has the keyboard now, or 0.</summary>
    public static int Owner() => ProcessOf(Focused());

    /// <summary>The window that has the keyboard now, or 0.</summary>
    private static nint Focused()
    {
        var info = new GuiInfo { Size = (uint)sizeof(GuiInfo) };
        return GetGUIThreadInfo(0, &info) != 0 ? info.Focus : 0;
    }

    private static int ProcessOf(nint window)
    {
        uint process = 0;
        if (window != 0) GetWindowThreadProcessId(window, &process);
        return (int)process;
    }

    private static void Watch()
    {
        _since = Environment.TickCount64;
        Look.Interval = TimeSpan.FromMilliseconds(Often);
        Look.Start();
    }

    private static void Check()
    {
        var isFresh = Environment.TickCount64 - _since < OftenFor;
        if (!isFresh)
        {
            if (!Watchdog.HasAny) { Look.Stop(); return; }
            Look.Interval = TimeSpan.FromMilliseconds(Rarely);
        }
        var focus = Focused();
        var owner = ProcessOf(focus);
        if (owner == 0 || owner == _connection?.Id || !Watchdog.Has(owner)) return;
        // A click into the remote screen that the person sees gives it the keyboard, and that is right.
        // Without a click only while the main window is in front: with a search or a question open, the typing is meant for that.
        // A prompt of Windows for the connection in front is a window of its own, and the person has to be able to answer it.
        var main = (Application.Current as FastRemoteApp)?.Window;
        var isShown = main?.Current is RdpTab tab && tab.ProcessId == owner;
        if (isShown && ((GetAsyncKeyState(1) | GetAsyncKeyState(2)) < 0 || !isFresh && (main!.IsActive || GetAncestor(focus, 2) != main.TryGetPlatformHandle()?.Handle))) { _connection = null; return; }
        TakenBack++;
        if (_connection is { } right) { right.Send("focus"); return; }
        // The window that had the keyboard can be closed or hidden by now. Windows would leave the keyboard where it is.
        if ((IsWindow(_window) == 0 || IsWindowVisible(_window) == 0 || IsWindowEnabled(_window) == 0) && main?.TryGetPlatformHandle() is { } handle) _window = handle.Handle;
        SetFocus(_window);
    }

    private struct GuiInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, Menu, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32")] private static partial nint SetFocus(nint window);
    [LibraryImport("user32")] private static partial int GetGUIThreadInfo(uint thread, GuiInfo* info);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial short GetAsyncKeyState(int key);
    [LibraryImport("user32")] private static partial nint GetAncestor(nint window, uint flags);
    [LibraryImport("user32")] private static partial int IsWindow(nint window);
    [LibraryImport("user32")] private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32")] private static partial int IsWindowEnabled(nint window);
}
