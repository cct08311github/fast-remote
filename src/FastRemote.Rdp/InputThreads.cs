using System.Runtime.InteropServices;

namespace FastRemote.Rdp;

/// <summary>What the program and its check both need when the keyboard moves between windows.</summary>
public static unsafe partial class InputThreads
{
    /// <summary>
    /// Waits a moment and handles what other threads have sent to windows of this one. Posted messages stay in the queue.
    /// </summary>
    public static void LetOthersIn()
    {
        const uint leave = 0, onlySent = 0x00400000;
        var message = stackalloc byte[64];
        Thread.Sleep(2);
        PeekMessageW(message, 0, 0, 0, leave | onlySent);
    }

    [LibraryImport("user32")] private static partial int PeekMessageW(byte* message, nint window, uint first, uint last, uint how);
}
