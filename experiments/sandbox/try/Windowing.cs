using System.Runtime.InteropServices;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>Moving a window of another process in, what a process may do to the parent's window, and what a dialog says.</summary>
internal static unsafe partial class Windowing
{
    /// <summary>
    /// For a process that may not make a child of a window with higher integrity: it made a window of its own, out of
    /// sight, and the parent makes it a child and moves it in. Every call is named with its result and error code.
    /// </summary>
    public static (bool In, string Facts) Adopt(nint window, nint holder, nint main)
    {
        const uint child = 0x40000000, visible = 0x10000000, clipChildren = 0x02000000;
        var was = SetWindowLongPtrW(window, -16, unchecked((nint)(child | visible | clipChildren)));
        var styled = $"SetWindowLongPtr(WS_CHILD) {(was == 0 ? "failed" : "done")}, error {Marshal.GetLastPInvokeError()}";
        var before = SetParentChecked(window, holder);
        var parented = $"SetParent returned {(before == 0 ? "0" : "the former parent")}, error {Marshal.GetLastPInvokeError()}";
        // No activation, no change of order, and the frame is computed again.
        var sized = MoveWindowChecked(window, 0, 0, 0, 900, 650, 0x10 | 0x4 | 0x20);
        var moved = $"SetWindowPos to the place returned {sized}, error {Marshal.GetLastPInvokeError()}";
        var inside = GetAncestor(window, 1) == holder;

        uint process = 0;
        var theirs = GetWindowThreadProcessId(window, &process);
        var ours = GetWindowThreadProcessId(main, &process);
        var attached = AttachThreadInput(ours, theirs, 1);
        var attach = $"AttachThreadInput(parent, child) returned {attached}, error {Marshal.GetLastPInvokeError()}";
        if (attached != 0) AttachThreadInput(ours, theirs, 0);
        return (inside, $"{styled}; {parented}; {moved}; parent of the window is {(inside ? "the place" : "NOT the place")}; {attach}");
    }

    /// <summary>Run by the probe, so from the child's side and with the rights of the way.</summary>
    public static string FromChild(nint main)
    {
        var message = stackalloc byte[64];
        PeekMessageW(message, 0, 0, 0, 0); // gives this thread a message queue
        uint process = 0;
        var thread = GetWindowThreadProcessId(main, &process);
        List<string> facts = [];
        void Call(string name, Func<nint> call)
        {
            Marshal.SetLastPInvokeError(0);
            var result = call();
            facts.Add($"{name} returned {(result == 0 ? "0" : "not 0")}, error {Marshal.GetLastPInvokeError()}");
        }
        nint answer = 0;
        var to = &answer;
        Call("SendMessageTimeout(WM_NULL)", () => SendMessageTimeoutW(main, 0, 0, 0, 0x2, 2000, to));
        Call("PostMessage(WM_APP)", () => PostMessageW(main, 0x8001, 0, 0));
        Call("PostMessage(WM_KEYDOWN F24)", () => PostMessageW(main, 0x100, 0x87, 0));
        Call("AttachThreadInput(child, parent)", () => AttachThreadInput(GetCurrentThreadId(), thread, 1));
        Call("SetFocus(parent's window)", () => SetFocus(main));
        return string.Join("; ", facts);
    }

    /// <summary>Class and text of the visible windows that are not of this process, with what is in them.</summary>
    public static string Dialogs(uint connection)
    {
        List<string> facts = [];
        var front = GetForegroundWindow();
        foreach (var top in Windows())
        {
            uint process = 0;
            GetWindowThreadProcessId(top, &process);
            if (process != connection && top != front) continue;
            if (process == Environment.ProcessId) continue;
            foreach (var window in Windows(top).Prepend(top).Take(30))
                facts.Add($"{(window == top ? "window" : "  in it")} [{Class(window)}] \"{Text(window)}\"{(window == top ? process == connection ? " of the connection process" : " in front, of another process" : "")}");
        }
        return facts.Count == 0 ? "no visible window of the connection process or in front" : string.Join(" | ", facts);
    }

    private static string Class(nint window)
    {
        var text = stackalloc char[128];
        var length = GetClassNameW(window, text, 128);
        return new string(text, 0, length);
    }

    // WM_GETTEXT, which also reaches the controls of another process.
    private static string Text(nint window)
    {
        var text = stackalloc char[512];
        text[0] = '\0';
        nint length = 0;
        if (SendMessageTimeoutW(window, 0xD, 512, (nint)text, 0x2, 500, &length) == 0) return "";
        return new string(text, 0, (int)Math.Clamp(length, 0, 511));
    }

    [LibraryImport("user32", SetLastError = true)] private static partial nint SetWindowLongPtrW(nint window, int index, nint value);
    [LibraryImport("user32", SetLastError = true, EntryPoint = "SetParent")] private static partial nint SetParentChecked(nint window, nint parent);
    [LibraryImport("user32", SetLastError = true, EntryPoint = "SetWindowPos")] private static partial int MoveWindowChecked(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32", SetLastError = true)] private static partial int AttachThreadInput(uint thread, uint to, int attach);
    [LibraryImport("user32", SetLastError = true)] private static partial nint SetFocus(nint window);
    [LibraryImport("user32", SetLastError = true)] private static partial nint SendMessageTimeoutW(nint window, uint message, nint w, nint l, uint flags, uint timeout, nint* result);
    [LibraryImport("user32", SetLastError = true)] private static partial int PostMessageW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial int PeekMessageW(byte* message, nint window, uint first, uint last, uint how);
    [LibraryImport("user32")] private static partial int GetClassNameW(nint window, char* name, int size);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
}
