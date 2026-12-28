using System.Runtime.InteropServices;
using FastRemote.Core;

namespace FastRemote.Rdp;

/// <summary>
/// Moves the keyboard between the places of connections inside a main window. The program and its check both do it with
/// this, so that a fault here fails the check.
/// </summary>
public static unsafe partial class KeyboardMove
{
    /// <summary>
    /// Closes the places to input, takes the keyboard out of them and then opens one, in the order of <see cref="HandOver"/>.
    /// Messages that are handed over meanwhile can ask for a newer move, see <see cref="Moves"/>: then this one ends and the
    /// newer one runs, and false is returned to whoever asked for that.
    /// </summary>
    /// <param name="main">The main window.</param>
    /// <param name="open">The place that stays open, or 0.</param>
    /// <param name="closeOthers">Closes every other place to input, and stops when told that the move is overtaken.</param>
    /// <param name="openTheOne">Opens that place.</param>
    /// <param name="to">Where the keyboard goes when it has to be taken back.</param>
    /// <param name="record">What happened at each step, for the traces of the self-test.</param>
    /// <param name="done">
    /// How the move ended and whether taking back once was not enough. Only for a move that no newer one has overtaken.
    /// </param>
    /// <param name="failed">A move failed and none was made after it, see <see cref="Moves.Run"/>.</param>
    public static bool Do(nint main, nint open, Action<Func<bool>> closeOthers, Action openTheOne, Func<nint> to, Action<string>? record, Action<Moved, bool> done, Action? failed = null) => Latest.Run(isOvertaken =>
    {
        var retried = false;
        // The keyboard is inside the main window but not in the window itself, and not in the place that stays open.
        bool IsInClosed()
        {
            var focus = Focus();
            return focus != 0 && focus != main && GetAncestor(focus, 2) == main && focus != open && IsChild(open, focus) == 0;
        }
        void TakeBack(int tries)
        {
            if (tries > 1)
            {
                retried = true;
                // Waits a moment and handles what other threads, which share the input of this window, have sent to it.
                // Posted messages stay in the queue.
                const uint leave = 0, onlySent = 0x00400000;
                var message = stackalloc byte[64];
                Thread.Sleep(2);
                PeekMessageW(message, 0, 0, 0, leave | onlySent);
                if (isOvertaken()) return;
            }
            // A window that is closed to input while it has the keyboard can leave the keyboard nowhere.
            uint process = 0;
            var front = GetForegroundWindow();
            if (front != 0) GetWindowThreadProcessId(front, &process);
            if (!IsInClosed() && !(Focus() == 0 && (front == 0 || process == Environment.ProcessId))) return;
            var was = SetFocus(to());
            // Tells a call that failed from one that was undone at once.
            var error = Marshal.GetLastPInvokeError();
            record?.Invoke($"taking back when closing, try {tries}: SetFocus returned {(was == 0 ? "0" : "the window before")}, error {error}");
        }
        var moved = HandOver.Do(isOvertaken, () => closeOthers(isOvertaken), TakeBack, IsInClosed, openTheOne);
        if (moved != Moved.Overtaken) done(moved, retried);
    }, failed);

    /// <summary>For what needs the move to be carried out, like asking a connection to take the keyboard.</summary>
    public static void After(Action action) => Latest.Then(action);

    // One main window in a process, and only its thread moves the keyboard.
    private static readonly Moves Latest = new();

    private static nint Focus()
    {
        var info = new GuiInfo { Size = (uint)sizeof(GuiInfo) };
        return GetGUIThreadInfo(0, &info) != 0 ? info.Focus : 0;
    }

    private struct GuiInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, Menu, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32", SetLastError = true)] private static partial nint SetFocus(nint window);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial int GetGUIThreadInfo(uint thread, GuiInfo* info);
    [LibraryImport("user32")] private static partial nint GetAncestor(nint window, uint which);
    [LibraryImport("user32")] private static partial int IsChild(nint parent, nint window);
    [LibraryImport("user32")] private static partial int PeekMessageW(byte* message, nint window, uint first, uint last, uint how);
}
