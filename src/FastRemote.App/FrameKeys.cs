using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Input;

namespace FastRemote.App;

/// <summary>
/// The keys of full screen. Ctrl+Alt+Break is registered with Windows only while a window of the program is full screen and
/// in front, so that it arrives also while the remote screen has the keyboard. It is no hook.
/// </summary>
internal sealed partial class MainWindow
{
    private const uint HotKeyMessage = 0x0312, AltControlOnce = 0x1 | 0x2 | 0x4000;
    private Window? _hotKeys;
    private bool _isHotKeyRefused;
    // The key that switched full screen last and is still held down.
    private Key _held;

    public void ForgetHeldKey() => _held = Key.None;

    /// <summary>For the Windows checks: whether Windows did not let the key of full screen be registered.</summary>
    public bool IsHotKeyRefused => _isHotKeyRefused;

    private void WireKeys(Window frame)
    {
        frame.AddHandler(KeyUpEvent, (_, e) => { if (e.Key == _held) _held = Key.None; }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        frame.Deactivated += (_, _) =>
        {
            _held = Key.None;
            UpdateHotKeys();
        };
        frame.Activated += (_, _) => UpdateHotKeys();
        if (!OperatingSystem.IsWindows()) return;
        Win32Properties.AddWndProcHookCallback(frame, (IntPtr _, uint message, IntPtr _, IntPtr _, ref bool handled) =>
        {
            if (message != HotKeyMessage || _hotKeys != frame) return IntPtr.Zero;
            handled = true;
            if (frame is TabWindow apart) apart.ToggleFullScreen();
            else Show(Core.FullScreenRule.Toggle(FullScreen));
            return IntPtr.Zero;
        });
    }

    private bool IsFull(Window frame) =>
        frame.WindowState != WindowState.Minimized && (frame is TabWindow ? frame.WindowState == WindowState.FullScreen : FullScreen != Core.FullScreenMode.Off);

    /// <summary>Registers for the window that is full screen and in front, and unregisters for every other one.</summary>
    private void UpdateHotKeys()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Frames.FirstOrDefault(f => f.IsActive && IsFull(f));
        if (target == _hotKeys) return;
        if (_hotKeys?.TryGetPlatformHandle() is { } old) Register(old.Handle, false);
        _hotKeys = null;
        if (target?.TryGetPlatformHandle() is { } handle)
        {
            _isHotKeyRefused = !Register(handle.Handle, true);
            if (!_isHotKeyRefused) _hotKeys = target;
        }
        ShowBar();
        foreach (var window in _apart.Values) window.ShowFull();
    }

    // The Pause key is named Break while Ctrl is down, and both names are taken.
    [SupportedOSPlatform("windows")]
    private static bool Register(nint window, bool on)
    {
        const uint cancel = 0x03, pause = 0x13;
        if (!on)
        {
            UnregisterHotKey(window, 1);
            UnregisterHotKey(window, 2);
            return true;
        }
        if (RegisterHotKey(window, 1, AltControlOnce, cancel) != 0 && RegisterHotKey(window, 2, AltControlOnce, pause) != 0) return true;
        Register(window, false);
        return false;
    }

    [LibraryImport("user32")] private static partial int RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [LibraryImport("user32")] private static partial int UnregisterHotKey(nint window, int id);
}
