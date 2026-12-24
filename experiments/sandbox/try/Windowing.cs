using System.Runtime.InteropServices;
using FastRemote.Rdp;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>Moving the window of a connection process in, what a process may do to the parent's window, and what a dialog says.</summary>
internal static unsafe partial class Windowing
{
    /// <summary>
    /// The process made a hidden window of its own, as the product's connection process does. It is checked and moved in
    /// with the product's own functions, as the program does it.
    /// </summary>
    public static (bool In, string Facts) Adopt(nint window, int process, nint holder)
    {
        if (!ConnectionWindow.IsOf(window, process)) return (false, "the reported handle is not the process's own window as it makes it");
        var error = ConnectionWindow.MoveIn(window, holder, 0, 0, 900, 650);
        var inside = GetAncestor(window, 1) == holder && IsWindowVisible(window) != 0;
        return (error == 0 && inside, $"ConnectionWindow.MoveIn returned {error}; the window is {(inside ? "in its place and shown" : "NOT in its place or not shown")}");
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

    /// <summary>The visible button with this text in a window, or 0.</summary>
    public static nint Button(nint window, string text) => Windows(window).FirstOrDefault(w => Class(w) == "Button" && Text(w).Replace("&", "") == text);

    /// <summary>The check box "Don't ask me again for connections to this computer", which is of the class of buttons, or 0.</summary>
    public static nint DontAsk(nint window) => Windows(window).FirstOrDefault(w => Class(w) == "Button" && Text(w).Replace("&", "").StartsWith("Don't ask me again", StringComparison.Ordinal));

    /// <summary>BM_GETCHECK: 1 when the box is checked, 0 when not, -1 when it does not answer.</summary>
    public static int Checked(nint box)
    {
        nint state = 0;
        return SendMessageTimeoutW(box, 0xF0, 0, 0, 0x2, 1000, &state) == 0 ? -1 : (int)state;
    }

    /// <summary>The visible top-level window of a process that asks with "Yes" and "No", or 0.</summary>
    public static nint Question(int process) => Windows().FirstOrDefault(w => ProcessOf(w) == process && Button(w, "Yes") != 0 && Button(w, "No") != 0);

    public static (int X, int Y) Middle(nint window)
    {
        var area = stackalloc int[4];
        GetWindowRect(window, area);
        return ((area[0] + area[2]) / 2, (area[1] + area[3]) / 2);
    }

    public static nint At(int x, int y) => WindowFromPoint((uint)x | (long)y << 32);

    internal static string Class(nint window)
    {
        var text = stackalloc char[128];
        var length = GetClassNameW(window, text, 128);
        return new string(text, 0, length);
    }

    // WM_GETTEXT, which also reaches the controls of another process.
    internal static string Text(nint window)
    {
        var text = stackalloc char[512];
        text[0] = '\0';
        nint length = 0;
        if (SendMessageTimeoutW(window, 0xD, 512, (nint)text, 0x2, 500, &length) == 0) return "";
        return new string(text, 0, (int)Math.Clamp(length, 0, 511));
    }

    [LibraryImport("user32")] public static partial int IsWindowEnabled(nint window);
    [LibraryImport("user32")] public static partial nint GetWindow(nint window, uint which);
    [LibraryImport("user32", SetLastError = true)] private static partial int AttachThreadInput(uint thread, uint to, int attach);
    [LibraryImport("user32", SetLastError = true)] private static partial nint SetFocus(nint window);
    [LibraryImport("user32", SetLastError = true)] private static partial nint SendMessageTimeoutW(nint window, uint message, nint w, nint l, uint flags, uint timeout, nint* result);
    [LibraryImport("user32", SetLastError = true)] private static partial int PostMessageW(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial int PeekMessageW(byte* message, nint window, uint first, uint last, uint how);
    [LibraryImport("user32")] private static partial int GetClassNameW(nint window, char* name, int size);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
}
