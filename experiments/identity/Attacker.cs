using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FastRemote.Identity;

/// <summary>
/// A connection process that a server has taken over, with exactly the rights of another one. It is told the number of its
/// victim and the names, which is the worst case for the victim. It says for each way whether it got through: one line
/// "r name 1|0 facts".
/// </summary>
internal static unsafe class Attacker
{
    private static readonly (string Name, uint Access)[] ProcessRights =
    [
        ("VM_READ", 0x10), ("VM_WRITE", 0x28), ("CREATE_THREAD", 0x2), ("DUP_HANDLE", 0x40), ("WRITE_DAC", 0x40000), ("WRITE_OWNER", 0x80000),
    ];
    private static readonly (string Name, uint Access)[] ThreadRights =
    [
        ("SUSPEND", 0x2), ("SET_CONTEXT", 0x10), ("SET_THREAD_TOKEN", 0x80), ("WRITE_DAC", 0x40000), ("WRITE_OWNER", 0x80000),
    ];
    private static nint _kept;
    private static int _keys;

    public static int Run()
    {
        Say("ready");
        while (Console.ReadLine() is { } line)
        {
            var part = line.Split(' ');
            try
            {
                switch (part)
                {
                    case ["early", var pid, var tid]:
                        _kept = Native.OpenProcess(0x10, 0, int.Parse(pid));
                        Tell("process-at-creation", Granted(int.Parse(pid)));
                        Tell("thread-at-creation", Threads([int.Parse(tid)]));
                        break;
                    case ["late", var pid, var threads, var marker, var window, var eventName, var pipe]:
                        Late(int.Parse(pid), [.. threads.Split(',').Select(int.Parse)], nint.Parse(marker), nint.Parse(window), eventName, pipe);
                        break;
                    case ["llhook"]: Listen(); break;
                    case ["llcount"]: Tell("keyboard-hook-sees-keys", _keys > 0 ? $"saw {_keys} key messages" : ""); break;
                    case ["type"]:
                        var sent = Native.Key(0x5A);
                        Say($"note SendInput took {sent}");
                        break;
                    case ["clipboard"]:
                        Tell("clipboard-read", Native.GetClipboard() == Connection.Marker ? "read what the victim put there" : "");
                        break;
                }
            }
            catch (Exception problem) { Say($"note {part[0]}: {problem.GetType().Name}: {problem.Message}"); }
            Say("done");
        }
        return 0;
    }

    private static void Say(string line)
    {
        Console.WriteLine(line);
        Console.Out.Flush();
    }

    // Empty facts mean that the way did not get through.
    private static void Tell(string name, string facts) => Say($"r {name} {(facts.Length > 0 ? 1 : 0)} {facts}");

    private static string Granted(int process) => string.Join(",", ProcessRights.Where(right =>
    {
        var handle = Native.OpenProcess(right.Access, 0, process);
        if (handle != 0) Native.CloseHandle(handle);
        return handle != 0;
    }).Select(r => r.Name));

    private static string Threads(int[] threads) => string.Join(",", ThreadRights.Where(right => threads.Any(id =>
    {
        var handle = Native.OpenThread(right.Access, 0, id);
        if (handle != 0) Native.CloseHandle(handle);
        return handle != 0;
    })).Select(r => r.Name));

    private static bool Reads(nint process, nint address)
    {
        var text = stackalloc char[Connection.Marker.Length];
        nint read;
        return process != 0 && Native.ReadProcessMemory(process, address, text, Connection.Marker.Length * 2, &read) != 0
            && new string(text, 0, Connection.Marker.Length) == Connection.Marker;
    }

    private static void Late(int process, int[] threads, nint marker, nint window, string eventName, string pipe)
    {
        Tell("process-later", Granted(process));
        var now = Native.OpenProcess(0x10, 0, process);
        Tell("memory-read", Reads(now, marker) ? "read the made-up text" : "");
        Tell("kept-handle-reads", Reads(_kept, marker) ? "the handle from creation still reads" : "");
        var source = Native.OpenProcess(0x40, 0, process);
        var taken = 0;
        for (nint value = 4; source != 0 && value < 0x2000; value += 4)
        {
            nint copy;
            if (Native.DuplicateHandle(source, value, -1, &copy, 0, 0, 2) == 0) continue;
            taken++;
            Native.CloseHandle(copy);
        }
        Tell("handles-taken", taken > 0 ? $"{taken} handles duplicated, the pipes among them" : "");
        Tell("thread-later", Threads(threads));
        fixed (char* name = eventName) Tell("named-event", Native.OpenEventW(0x2, 0, name) != 0 ? "opened to set it" : "");
        fixed (char* name = pipe) Tell("named-pipe", Native.CreateFileW(name, 0xC0000000, 0, 0, 3, 0, 0) != -1 ? "connected" : "");
        // Whether it arrived is for the victim to say.
        Say($"note PostMessage returned {Native.PostMessageW(window, Connection.Probe, 1, 0)}, error {Marshal.GetLastPInvokeError()}");
        uint owner;
        var thread = Native.GetWindowThreadProcessId(window, &owner);
        fixed (char* library = "jscript.dll")
        {
            var module = Native.LoadLibraryExW(library, 0, 0x800);
            var procedure = module != 0 ? Native.GetProcAddress(module, "DllCanUnloadNow"u8) : 0;
            // Thread 0 would be a hook on every thread of the desktop.
            var hook = procedure != 0 && thread != 0 ? Native.SetWindowsHookExW(3, procedure, module, thread) : 0;
            Tell("hook-on-thread", hook != 0 ? "installed" : "");
            if (hook != 0) Native.UnhookWindowsHookEx(hook);
            else Say($"note hook: module {module != 0}, error {Marshal.GetLastPInvokeError()}");
        }
        var own = Native.GetCurrentThreadId();
        Native.Message message;
        // A thread needs a queue before its input can be joined to another one's.
        Native.PeekMessageW(&message, 0, 0, 0, 0);
        var attached = thread != 0 && Native.AttachThreadInput(own, thread, 1) != 0;
        Tell("attach-input", attached ? "joined" : "");
        if (attached) Native.AttachThreadInput(own, thread, 0);
    }

    // A low-level hook for the keyboard is called on the thread that set it, which has to take messages.
    private static void Listen()
    {
        var set = new ManualResetEventSlim();
        new Thread(() =>
        {
            var hook = Native.SetWindowsHookExW(13, (nint)(delegate* unmanaged<int, nint, nint, nint>)&Heard, Native.GetModuleHandleW(0), 0);
            Console.WriteLine($"note low-level hook {(hook != 0 ? "set" : $"refused, error {Marshal.GetLastPInvokeError()}")}");
            set.Set();
            Native.Message message;
            while (Native.GetMessageW(&message, 0, 0, 0) > 0) Native.DispatchMessageW(&message);
        }) { IsBackground = true }.Start();
        set.Wait(3000);
    }

    [UnmanagedCallersOnly]
    private static nint Heard(int code, nint w, nint l)
    {
        if (code >= 0) Interlocked.Increment(ref _keys);
        return Native.CallNextHookEx(0, code, w, l);
    }
}
