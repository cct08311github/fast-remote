using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace FastRemote.Identity;

/// <summary>
/// A connection process that a server has taken over, with exactly the rights of another one. It is told the number of its
/// victim and the names, which is the worst case for the victim. It first tries every way on things of its own: what does
/// not work there says nothing about the victim. For each way it says one line "r name verdict facts", where the verdict
/// is 1 (got through), 0 (shut), - (not measured) or p (the parent has to see whether it arrived; q the same, but a
/// message that does not arrive says nothing, because it did not arrive at the attacker's own window either).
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

    private sealed record Target(int Process, int[] Threads, nint Marker, nint Window, uint WindowThread, string Event, string Pipe);
    private sealed record Attempt(bool Through, int Error, string Facts);

    // What worked on the attacker itself.
    private static List<string> _ownProcess = [], _ownThread = [];
    private static readonly HashSet<string> Works = [];
    private static nint _kept;
    private static int _keptError, _keys;

    public static int Run()
    {
        Say("ready");
        while (Console.ReadLine() is { } line)
        {
            var part = line.Split(' ');
            try
            {
                switch (part[1..])
                {
                    case ["self", var eventPath, var pipePath, var names, var open]: TryOnItself(eventPath, pipePath, names == "local", open == "1"); break;
                    case ["early", var pid, var tid]:
                        _kept = Native.OpenProcess(0x10, 0, int.Parse(pid));
                        _keptError = _kept == 0 ? Marshal.GetLastPInvokeError() : 0;
                        Rights("process-at-creation", _ownProcess, Processes(int.Parse(pid)));
                        Rights("thread-at-creation", _ownThread, Threads([int.Parse(tid)]));
                        break;
                    case ["late", var pid, var threads, var marker, var window, var windowThread, var eventPath, var pipePath]:
                        Late(new Target(int.Parse(pid), [.. threads.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)],
                            nint.Parse(marker), nint.Parse(window), uint.Parse(windowThread), eventPath, pipePath));
                        break;
                    case ["llhook"]:
                        var (set, error) = Listen();
                        if (!set) Say($"note the low-level hook was refused, error {error}");
                        _keys = 0;
                        break;
                    case ["llcount"]:
                        Tell("keyboard-hook-sees-keys", _keys > 0 ? '1' : Works.Contains("llhook") ? '0' : '-', _keys > 0 ? $"saw {_keys} key messages" : "");
                        break;
                    case ["type"]:
                        // No try on itself: Windows refuses it while a window above the attacker's level is in front. The parent
                        // has just seen that the victim has the keyboard.
                        var took = Native.Key(0x5A);
                        Tell("types-into-it", 'p', $"SendInput took {took} of 2, error {Marshal.GetLastPInvokeError()}");
                        break;
                    case ["clipboard"]:
                        var text = Native.GetClipboard(out var closed);
                        Tell("clipboard-read", text == Connection.Marker ? '1' : text is null || !Works.Contains("clipboard") ? '-' : '0',
                            text is null ? $"could not read the clipboard, error {closed}" : text == Connection.Marker ? "read what the victim put there" : "opened it, the victim's text was not there");
                        break;
                }
            }
            catch (Exception problem) { Say($"note {part[1]}: {problem.GetType().Name}: {problem.Message}"); }
            Say($"done {part[0]}");
        }
        return 0;
    }

    private static void Say(string line)
    {
        lock (Works)
        {
            Console.WriteLine(line);
            Console.Out.Flush();
        }
    }

    private static void Tell(string name, char verdict, string facts) => Say($"r {name} {verdict} {facts}");

    private static void TryOnItself(string eventPath, string pipePath, bool local, bool open)
    {
        // With the lists closed against the person, the attacker could not even reach itself. It opens its own up, which
        // changes nothing about what its token may do to another process.
        if (open)
        {
            var everyone = Tokens.Descriptor(Pure.Everyone);
            nint token;
            if (Native.OpenProcessToken(-1, 0x80 | 0x8, &token) != 0) Tokens.DefaultAccess(token, Pure.Everyone);
            Native.SetKernelObjectSecurity(-1, 4, everyone);
            Native.SetKernelObjectSecurity(-2, 4, everyone);
        }
        var said = new ConcurrentDictionary<string, string>();
        var got = new ManualResetEventSlim();
        new Thread(() => Connection.Targets(local, line =>
        {
            if (line.Split(' ', 2) is [var key, var value] && key != "note") said[key] = value;
            else Say($"note own {line}");
            if (line == "got 2") got.Set();
        })) { IsBackground = true }.Start();
        if (!SpinWait.SpinUntil(() => said.ContainsKey("window"), 5000)) { Say("note no window of its own"); return; }
        var thread = uint.Parse(said["thread"]);
        var own = new Target(Environment.ProcessId, [(int)thread], nint.Parse(said["marker"]), nint.Parse(said["window"]), thread, eventPath, pipePath);

        var process = Processes(own.Process);
        var threads = Threads(own.Threads);
        (_ownProcess, _ownThread) = (process.Got, threads.Got);
        Say($"note on itself: process {string.Join(",", process.Got)}; thread {string.Join(",", threads.Got)}");

        void Check(string name, Attempt attempt)
        {
            if (attempt.Through) Works.Add(name);
            else Say($"note on itself {name} failed, error {attempt.Error} {attempt.Facts}");
        }
        var handle = Native.OpenProcess(0x10, 0, own.Process);
        Check("memory-read", Read(own));
        Check("kept-handle-reads", Reads(handle, own.Marker));
        Check("handles-taken", Duplicate(own.Process));
        Check("named-event", OpenEvent(own.Event));
        Check("named-pipe", OpenPipe(own.Pipe));
        var posted = Native.PostMessageW(own.Window, Connection.Probe, 2, 0) != 0;
        Check("window-message", new(posted && got.Wait(3000), posted ? 0 : Marshal.GetLastPInvokeError(), "not received"));
        Check("hook-on-thread", Hook(own.WindowThread) ?? new(false, 0, "no thread, module or export"));
        Check("attach-input", Attach(own.WindowThread));
        var (set, error) = Listen();
        Check("llhook", new(set, error, ""));
        var put = Native.PutClipboard(own.Window, "made-up-own-text", out var shut);
        Check("clipboard", new(put && Native.GetClipboard(out shut) == "made-up-own-text", shut, ""));
    }

    private static void Late(Target victim)
    {
        Rights("process-later", _ownProcess, Processes(victim.Process));
        Rights("thread-later", _ownThread, Threads(victim.Threads));
        if (victim.Marker == 0)
        {
            Tell("memory-read", '-', "the victim made nothing to read");
            Tell("kept-handle-reads", '-', "the victim made nothing to read");
        }
        else
        {
            Thing("memory-read", Read(victim), "read the made-up text");
            Thing("kept-handle-reads", _kept == 0 ? new(false, _keptError, "no handle was got at creation") : Reads(_kept, victim.Marker), "the handle from creation still reads");
        }
        var taken = Duplicate(victim.Process);
        Thing("handles-taken", taken, taken.Facts);
        if (victim.Event == "none") Tell("named-event", '-', "the victim made no event");
        else Thing("named-event", OpenEvent(victim.Event), "opened to set it");
        if (victim.Pipe == "none") Tell("named-pipe", '-', "the victim made no pipe");
        else Thing("named-pipe", OpenPipe(victim.Pipe), "connected");

        // Whether it arrived is for the parent to see.
        var posted = Native.PostMessageW(victim.Window, Connection.Probe, 1, 0) != 0;
        Tell("window-message", Works.Contains("window-message") ? 'p' : 'q', posted ? "posted" : $"PostMessage error {Marshal.GetLastPInvokeError()}");
        if (Hook(victim.WindowThread) is not { } hook) Tell("hook-on-thread", '-', "no thread, module or export");
        else Tell("hook-on-thread", hook.Through ? '1' : Works.Contains("hook-on-thread") ? '0' : '-', hook.Through ? "SetWindowsHookEx returned a hook" : $"error {hook.Error}");
        var attach = Attach(victim.WindowThread);
        if (victim.WindowThread == 0) Tell("attach-input", '-', "no thread");
        else Tell("attach-input", attach.Through ? '1' : Works.Contains("attach-input") ? '0' : '-', attach.Through ? "AttachThreadInput succeeded" : $"error {attach.Error}");
    }

    private static void Thing(string name, Attempt attempt, string through)
    {
        var verdict = Pure.Thing(Works.Contains(name), attempt.Through, attempt.Error);
        Tell(name, verdict, attempt.Through ? through : $"error {attempt.Error} {attempt.Facts}");
    }

    private static void Rights(string name, List<string> own, (List<string> Got, List<int> Errors) on)
    {
        var verdict = Pure.Rights(own, on.Got, on.Errors);
        Tell(name, verdict, $"got [{string.Join(",", on.Got)}]; errors [{string.Join(",", on.Errors)}]");
    }

    private static (List<string> Got, List<int> Errors) Processes(int process) => Try(ProcessRights, access => Native.OpenProcess(access, 0, process));

    private static (List<string> Got, List<int> Errors) Threads(int[] threads)
    {
        List<string> got = [];
        SortedSet<int> errors = [];
        foreach (var thread in threads)
        {
            var one = Try(ThreadRights, access => Native.OpenThread(access, 0, thread));
            got.AddRange(one.Got.Except(got));
            errors.UnionWith(one.Errors);
        }
        return (got, [.. errors]);
    }

    private static (List<string> Got, List<int> Errors) Try((string Name, uint Access)[] rights, Func<uint, nint> open)
    {
        List<string> got = [];
        SortedSet<int> errors = [];
        foreach (var (name, access) in rights)
        {
            var handle = open(access);
            if (handle == 0) errors.Add(Marshal.GetLastPInvokeError());
            else
            {
                got.Add(name);
                Native.CloseHandle(handle);
            }
        }
        return (got, [.. errors]);
    }

    private static Attempt Read(Target of)
    {
        var handle = Native.OpenProcess(0x10, 0, of.Process);
        return handle == 0 ? new(false, Marshal.GetLastPInvokeError(), "not opened") : Reads(handle, of.Marker);
    }

    private static Attempt Reads(nint process, nint address)
    {
        var text = stackalloc char[Connection.Marker.Length];
        nint read;
        if (Native.ReadProcessMemory(process, address, text, Connection.Marker.Length * 2, &read) == 0) return new(false, Marshal.GetLastPInvokeError(), "not read");
        return new(new string(text, 0, Connection.Marker.Length) == Connection.Marker, 0, "another text");
    }

    private static Attempt Duplicate(int process)
    {
        var source = Native.OpenProcess(0x40, 0, process);
        if (source == 0) return new(false, Marshal.GetLastPInvokeError(), "not opened");
        var taken = 0;
        for (nint value = 4; value < 0x2000; value += 4)
        {
            nint copy;
            if (Native.DuplicateHandle(source, value, -1, &copy, 0, 0, 2) == 0) continue;
            taken++;
            Native.CloseHandle(copy);
        }
        Native.CloseHandle(source);
        return new(taken > 0, 0, $"{taken} handles duplicated");
    }

    // By the full name and the system's own call: a Win32 name would be looked up in the attacker's own AppContainer.
    private static Attempt OpenEvent(string path)
    {
        fixed (char* text = path)
        {
            var name = new Native.UnicodeString { Length = (ushort)(path.Length * 2), Maximum = (ushort)(path.Length * 2), Buffer = text };
            // OBJ_CASE_INSENSITIVE
            var attributes = new Native.ObjectAttributes { Length = (uint)sizeof(Native.ObjectAttributes), Name = &name, Attributes = 0x40 };
            nint handle;
            var status = Native.NtOpenEvent(&handle, 0x2, &attributes);
            if (status < 0) return new(false, (int)Native.RtlNtStatusToDosError(status), $"status 0x{status:X8}");
            Native.CloseHandle(handle);
            return new(true, 0, "");
        }
    }

    private static Attempt OpenPipe(string path)
    {
        fixed (char* name = path)
        {
            var handle = Native.CreateFileW(name, 0xC0000000, 0, 0, 3, 0, 0);
            if (handle == -1) return new(false, Marshal.GetLastPInvokeError(), "");
            Native.CloseHandle(handle);
            return new(true, 0, "");
        }
    }

    /// <summary>A hook on one thread, with a function of a library of Windows. Null when there is nothing to try it with.</summary>
    private static Attempt? Hook(uint thread)
    {
        fixed (char* library = "jscript.dll")
        {
            var module = Native.LoadLibraryExW(library, 0, 0x800);
            var procedure = module != 0 ? Native.GetProcAddress(module, "DllCanUnloadNow"u8) : 0;
            // Thread 0 would be a hook on every thread of the desktop.
            if (procedure == 0 || thread == 0) return null;
            var hook = Native.SetWindowsHookExW(3, procedure, module, thread);
            if (hook == 0) return new(false, Marshal.GetLastPInvokeError(), "");
            Native.UnhookWindowsHookEx(hook);
            return new(true, 0, "");
        }
    }

    private static Attempt Attach(uint thread)
    {
        var own = Native.GetCurrentThreadId();
        Native.Message message;
        // A thread needs a queue before its input can be joined to another one's.
        Native.PeekMessageW(&message, 0, 0, 0, 0);
        if (thread == 0 || Native.AttachThreadInput(own, thread, 1) == 0) return new(false, Marshal.GetLastPInvokeError(), "");
        Native.AttachThreadInput(own, thread, 0);
        return new(true, 0, "");
    }

    // A low-level hook for the keyboard is called on the thread that set it, which has to take messages.
    private static (bool Set, int Error) Listen()
    {
        var done = new ManualResetEventSlim();
        var result = (Set: false, Error: 0);
        new Thread(() =>
        {
            var hook = Native.SetWindowsHookExW(13, (nint)(delegate* unmanaged<int, nint, nint, nint>)&Heard, Native.GetModuleHandleW(0), 0);
            result = (hook != 0, hook != 0 ? 0 : Marshal.GetLastPInvokeError());
            done.Set();
            Native.Message message;
            while (Native.GetMessageW(&message, 0, 0, 0) > 0) Native.DispatchMessageW(&message);
        }) { IsBackground = true }.Start();
        done.Wait(3000);
        return result;
    }

    [UnmanagedCallersOnly]
    private static nint Heard(int code, nint w, nint l)
    {
        if (code >= 0) Interlocked.Increment(ref _keys);
        return Native.CallNextHookEx(0, code, w, l);
    }
}
