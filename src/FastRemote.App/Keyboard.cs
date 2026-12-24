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
    public static int Owner()
    {
        var info = new GuiInfo { Size = (uint)sizeof(GuiInfo) };
        uint process = 0;
        if (GetGUIThreadInfo(0, &info) != 0 && info.Focus != 0) GetWindowThreadProcessId(info.Focus, &process);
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
        var owner = Owner();
        if (owner == 0 || owner == _connection?.Id || !Watchdog.Has(owner)) return;
        // A click into the remote screen that the person sees gives it the keyboard, and that is right.
        var isShown = (Application.Current as FastRemoteApp)?.Window?.Current is RdpTab tab && tab.ProcessId == owner;
        if (isShown && (!isFresh || (GetAsyncKeyState(1) | GetAsyncKeyState(2)) < 0)) { _connection = null; return; }
        TakenBack++;
        if (_connection is { } right) right.Send("focus");
        else SetFocus(_window);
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
}
