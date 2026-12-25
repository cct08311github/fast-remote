using System.Runtime.InteropServices;
using FastRemote.App;
using FastRemote.Rdp;
using FastRemote.Identity;

// One program with several parts. "outer" is what the script starts; the others are started by it.
return args switch
{
    ["outer", var results] => Outer.Run(results),
    ["drive", var results] => Driver.Run(results),
    ["connection", var pipePrefix] => Connection.Run(pipePrefix),
    ["attack"] => Attacker.Run(),
    _ => 2,
};

namespace FastRemote.Identity
{
    /// <summary>
    /// The connection process: the product's own, with a few things beside it for the attacker to reach for. A buffer with a
    /// made-up text, a named event, a named pipe and a hidden window that says which messages arrived.
    /// </summary>
    internal static unsafe class Connection
    {
        public const string Marker = "made-up-marker-0123";
        public const uint Probe = 0x8001, SetClipboard = 0x8002;

        public static int Run(string pipePrefix)
        {
            ProcessHardening.Apply(isConnection: true);
            var exit = 1;
            var thread = new Thread(() => exit = SessionHost.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), forTests: false));
            thread.SetApartmentState(ApartmentState.STA);
            new Thread(() => Targets(pipePrefix)) { IsBackground = true }.Start();
            thread.Start();
            thread.Join();
            return exit;
        }

        private static void Say(string line)
        {
            Console.Error.WriteLine(line);
            Console.Error.Flush();
        }

        private static void Targets(string pipePrefix)
        {
            try
            {
                var marker = (char*)Marshal.StringToHGlobalUni(Marker);
                Say($"marker {(nint)marker}");
                var id = Environment.ProcessId;
                nint made;
                fixed (char* name = $@"Local\frid-{id}") made = Native.CreateEventW(0, 1, 0, name);
                Say(made != 0 ? $@"event Local\frid-{id}" : $"note no event, error {Marshal.GetLastPInvokeError()}");
                var path = $@"\\.\pipe\{pipePrefix}frid-{id}";
                fixed (char* name = path) made = Native.CreateNamedPipeW(name, 3, 0, 4, 512, 512, 0, 0);
                Say(made != -1 ? $"pipe {path}" : $"note no named pipe, error {Marshal.GetLastPInvokeError()}");
                nint window;
                fixed (char* kind = "Static", title = "frid-probe")
                    window = Native.CreateWindowExW(0, kind, title, 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
                if (window == 0) { Say($"note no probe window, error {Marshal.GetLastPInvokeError()}"); return; }
                Say($"window {window}");
                Native.Message message;
                while (Native.GetMessageW(&message, 0, 0, 0) > 0)
                {
                    if (message.Id == Probe) Say($"got {message.W}");
                    else if (message.Id == SetClipboard) Say(Native.PutClipboard(window, Marker) ? "clipboard set" : $"note clipboard not set, error {Marshal.GetLastPInvokeError()}");
                    else Native.DispatchMessageW(&message);
                }
            }
            catch (Exception problem) { Say($"note targets: {problem.GetType().Name}: {problem.Message}"); }
        }
    }
}
