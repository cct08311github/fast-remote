using System.Runtime.InteropServices;
using FastRemote.App;
using FastRemote.Rdp;

namespace FastRemote.Identity;

/// <summary>
/// The connection process: the product's own, with a few things beside it for the attacker to reach for. A buffer with a
/// made-up text, a named event, a named pipe and a hidden window that says which messages arrived.
/// </summary>
internal static unsafe class Connection
{
    public const string Marker = "made-up-marker-0123";
    public const uint Probe = 0x8001, SetClipboard = 0x8002;

    /// <param name="local">In an AppContainer, where a pipe can only be made under LOCAL.</param>
    public static int Run(bool local)
    {
        ProcessHardening.Apply(isConnection: true);
        var exit = 1;
        var thread = new Thread(() => exit = SessionHost.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), forTests: false));
        thread.SetApartmentState(ApartmentState.STA);
        new Thread(() => Targets(local, line =>
        {
            Console.Error.WriteLine(line);
            Console.Error.Flush();
        })) { IsBackground = true }.Start();
        thread.Start();
        thread.Join();
        return exit;
    }

    /// <summary>
    /// Makes the things, says each in a line "name value", and then takes the messages of the window on this thread. The
    /// attacker makes the same for itself, to see that its ways work at all.
    /// </summary>
    public static void Targets(bool local, Action<string> say)
    {
        try
        {
            var marker = (char*)Marshal.StringToHGlobalUni(Marker);
            say($"marker {(nint)marker}");
            var name = $"frid-{Environment.ProcessId}";
            nint made;
            fixed (char* text = $@"Local\{name}") made = Native.CreateEventW(0, 1, 0, text);
            say(made != 0 ? "event made" : $"note no event, error {Marshal.GetLastPInvokeError()}");
            fixed (char* text = $@"\\.\pipe\{(local ? @"LOCAL\" : "")}{name}") made = Native.CreateNamedPipeW(text, 3, 0, 4, 512, 512, 0, 0);
            say(made != -1 ? "pipe made" : $"note no named pipe, error {Marshal.GetLastPInvokeError()}");
            nint window;
            fixed (char* kind = "Static", title = "frid-probe")
                window = Native.CreateWindowExW(0, kind, title, 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
            if (window == 0) { say($"note no probe window, error {Marshal.GetLastPInvokeError()}"); return; }
            say($"thread {Native.GetCurrentThreadId()}");
            say($"window {window}");
            Native.Message message;
            while (Native.GetMessageW(&message, 0, 0, 0) > 0)
            {
                if (message.Id == Probe) say($"got {message.W}");
                else if (message.Id == SetClipboard) say(Native.PutClipboard(window, Marker, out var error) ? "clipboard set" : $"note clipboard not set, error {error}");
                else Native.DispatchMessageW(&message);
            }
        }
        catch (Exception problem) { say($"note targets: {problem.GetType().Name}: {problem.Message}"); }
    }
}
