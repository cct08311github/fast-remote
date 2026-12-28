using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastRemote.WindowsCheck;

/// <summary>
/// The processes of the program that are still there when its main process has ended. Its connections are in Jobs, which
/// Windows ends when the last handle of each closes. That is at the end of the main process, and each connection then takes
/// a moment of its own to go.
/// </summary>
internal static unsafe partial class LeftProcesses
{
    /// <summary>As long as the program itself gives a connection to go, see RdpProcess.Dispose.</summary>
    private const int Most = 3000;

    /// <summary>Waits until all are gone, for no longer than <see cref="Most"/>, and writes down each that it saw.</summary>
    /// <param name="main">The main process, which has ended.</param>
    /// <returns>Those that stayed.</returns>
    public static List<string> After(Process main, Action<string> fact)
    {
        var clock = Stopwatch.StartNew();
        // Each handle is kept, so that no other process can get the number, and the time of its end can be read.
        var seen = new Dictionary<int, (SafeProcessHandle Handle, string What)>();
        // What Windows says to opening one that is listed. It can be ending just now, or be out of reach.
        var refused = new Dictionary<int, int>();
        int[] listed;
        while (true)
        {
            var isLast = clock.ElapsedMilliseconds >= Most;
            // The main one has ended, and could still be listed for the handle that this has of it.
            listed = [.. Listed().Where(id => id != main.Id)];
            foreach (var id in listed)
            {
                if (seen.ContainsKey(id)) continue;
                const uint limited = 0x1000, synchronize = 0x100000;
                var handle = OpenProcess(limited | synchronize, 0, (uint)id);
                if (!handle.IsInvalid) seen[id] = (handle, Describe(id, handle, main));
                else
                {
                    refused[id] = Marshal.GetLastPInvokeError();
                    handle.Dispose();
                }
            }
            if (isLast || seen.Values.All(s => HasEnded(s.Handle)) && listed.All(seen.ContainsKey)) break;
            Thread.Sleep(10);
        }
        var stayed = new List<string>();
        foreach (var (handle, what) in seen.Values)
        {
            var isGone = HasEnded(handle);
            if (!isGone) stayed.Add(what);
            fact($"when the program had ended there was still {what}: {(isGone ? $"it ended {(Times(handle).Ended - main.ExitTime).TotalMilliseconds:0} ms after the program" : $"it was STILL THERE {(DateTime.Now - main.ExitTime).TotalMilliseconds:0} ms after the program")}");
            handle.Dispose();
        }
        foreach (var (id, error) in refused.Where(r => !seen.ContainsKey(r.Key)))
        {
            var what = $"process {id}, which cannot be opened, error {error}";
            var isGone = !listed.Contains(id);
            if (!isGone) stayed.Add(what);
            fact($"when the program had ended there was still {what}: {(isGone ? "it went in time" : "it was STILL THERE")}");
        }
        if (seen.Count + refused.Count == 0) fact("when the program had ended no other process of it was there");
        return stayed;
    }

    private static int[] Listed()
    {
        var all = Process.GetProcessesByName("FastRemote");
        int[] ids = [.. all.Select(p => p.Id)];
        foreach (var process in all) process.Dispose();
        return ids;
    }

    private static bool HasEnded(SafeProcessHandle process) => WaitForSingleObject(process, 0) == 0;

    private static (DateTime Started, DateTime Ended) Times(SafeProcessHandle process)
    {
        long created = 0, exited = 0, kernel, user;
        GetProcessTimes(process, &created, &exited, &kernel, &user);
        return (DateTime.FromFileTime(created), DateTime.FromFileTime(exited));
    }

    private static string Describe(int id, SafeProcessHandle process, Process main)
    {
        var (started, parent) = (Times(process).Started, ParentOf(process));
        return $"process {id}, started {started:HH:mm:ss.fff}, {(main.ExitTime - started).TotalMilliseconds:0} ms before the program ended, "
            + $"by {(parent == main.Id ? "the program" : $"process {parent?.ToString() ?? "unknown"}, which is NOT the program")}, command line {CommandLineOf(process) ?? "unknown"}";
    }

    private static long? ParentOf(SafeProcessHandle process)
    {
        // PROCESS_BASIC_INFORMATION, with the parent as the last of its six fields.
        const int basic = 0;
        var fields = stackalloc nint[6];
        return NtQueryInformationProcess(process, basic, fields, (uint)(6 * sizeof(nint)), null) >= 0 ? fields[5] : null;
    }

    private static string? CommandLineOf(SafeProcessHandle process)
    {
        // A UNICODE_STRING, its length in bytes at 0 and its address at 8, with the text behind it.
        const int commandLine = 60, most = 8192;
        var text = stackalloc nint[most / sizeof(nint)];
        return NtQueryInformationProcess(process, commandLine, text, most, null) >= 0 ? new string((char*)text[1], 0, *(ushort*)text / 2) : null;
    }

    [LibraryImport("kernel32", SetLastError = true)] private static partial SafeProcessHandle OpenProcess(uint access, int inherit, uint id);
    [LibraryImport("kernel32")] private static partial uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [LibraryImport("kernel32")] private static partial int GetProcessTimes(SafeProcessHandle process, long* created, long* exited, long* kernel, long* user);
    [LibraryImport("ntdll")] private static partial int NtQueryInformationProcess(SafeProcessHandle process, int kind, void* data, uint size, uint* needed);
}
