using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>
/// What a connection process is kept from, looked at from outside. It is started by the same code as in the program, so
/// nothing in the program is there only for these checks.
/// </summary>
internal static unsafe partial class Isolation
{
    /// <summary>A container as the product makes one for a connection, or none without <paramref name="containers"/>.</summary>
    internal static AppContainer? Container(Containers? containers) => containers is null ? null : AppContainer.Create(containers, Containers.NewName());

    public static void Handles(string program, Action<string> fact, Containers? containers = null)
    {
        // A handle that every process gets that is started with all inheritable ones.
        var security = new SecurityAttributes { Length = (uint)sizeof(SecurityAttributes), Inherit = 1 };
        var marker = CreateEventW(&security, 1, 0, 0);
        Require(marker != 0, "No marker.");
        try
        {
            // To see that the look finds it: a process that is started without the list of handles has it.
            using (var plain = Process.Start(new ProcessStartInfo(program, ["--rdp-session"]) { RedirectStandardInput = true, RedirectStandardOutput = true })!)
            {
                try { Require(Arrived(plain.Handle).Contains(marker), "The marker is not found where it must be, so not finding it says nothing."); }
                finally
                {
                    plain.Kill();
                    plain.WaitForExit();
                }
            }
            using var session = new Session(program, "handles", container: Container(containers));
            session.Ready();
            var arrived = Arrived(session.Process.Handle);
            fact($"handles of this program in a connection process: {arrived.Count}, the marker {(arrived.Contains(marker) ? "AMONG THEM" : "not among them")}");
            Require(arrived.Count == 0, $"{arrived.Count} inheritable handles of this program arrived.");
        }
        finally { CloseHandle(marker); }

        // Every inheritable handle of this process that the other one has too. An inherited handle keeps its number.
        static List<nint> Arrived(nint process)
        {
            List<nint> all = [];
            for (nint handle = 4; handle < 0x40000; handle += 4)
            {
                uint flags;
                if (GetHandleInformation(handle, &flags) == 0 || (flags & 1) == 0) continue;
                nint copy;
                if (DuplicateHandle(process, handle, -1, &copy, 0, 0, 2) == 0) continue;
                if (CompareObjectHandles(handle, copy) != 0) all.Add(handle);
                CloseHandle(copy);
            }
            return all;
        }
    }

    public static void Level(string program, Action<string> fact)
    {
        foreach (var (level, expected) in new[] { (ConnectionLevel.Low, 0x1000), (ConnectionLevel.Medium, 0x2000) })
        {
            using var child = ConnectionProcess.Start(program, ["--rdp-session"], level: level);
            try
            {
                using var process = Process.GetProcessById(child.Id);
                var (integrity, elevated, privileges) = Token(process.Handle);
                fact($"a connection process started as {level}: integrity 0x{integrity:X}, elevated {(elevated ? "YES" : "no")}, privileges {string.Join(" ", privileges)}");
                Require(integrity == expected && !elevated && OnlyEveryonesPrivilege(privileges), "The process has other rights.");
            }
            finally { child.Kill(); }
        }

        static (int Integrity, bool Elevated, string[] Privileges) Token(nint process)
        {
            nint token;
            Require(OpenProcessToken(process, 0x8, &token) != 0, "The token cannot be opened.");
            try
            {
                var label = stackalloc byte[256];
                uint elevated = 0, needed;
                Require(GetTokenInformation(token, 25, label, 256, &needed) != 0 && GetTokenInformation(token, 20, &elevated, sizeof(uint), &needed) != 0, "The token cannot be read.");
                var sid = *(byte**)label;
                return (*(int*)(sid + 8 + 4 * (sid[1] - 1)), elevated != 0, Privileges(token));
            }
            finally { CloseHandle(token); }
        }
    }

    /// <summary>The names of all privileges of a token, enabled or not: a process can enable what it has.</summary>
    internal static string[] Privileges(nint token)
    {
        const int tokenPrivileges = 3;
        var data = stackalloc byte[1024];
        var name = stackalloc char[256];
        uint needed;
        Require(GetTokenInformation(token, tokenPrivileges, data, 1024, &needed) != 0, "The privileges cannot be read.");
        var names = new string[*(uint*)data];
        for (var i = 0; i < names.Length; i++)
        {
            uint length = 256;
            // The count, then for each its LUID (8 bytes) and its attributes (4).
            Require(LookupPrivilegeNameW(0, data + 4 + 12 * i, name, &length) != 0, "A privilege has no name.");
            names[i] = new string(name, 0, (int)length);
        }
        return names;
    }

    internal static bool OnlyEveryonesPrivilege(string[] privileges) => privileges.All(p => p == "SeChangeNotifyPrivilege");

    public static void NoChildren(string program, Action<string> fact, Containers? containers = null)
    {
        const int childProcessPolicy = 13, extendedLimits = 9;
        using var session = new Session(program, "children", container: Container(containers));
        session.Ready();
        uint policy = 0, own = 0;
        Require(GetProcessMitigationPolicy(session.Process.Handle, childProcessPolicy, &policy, sizeof(uint)) != 0
            && GetProcessMitigationPolicy(-1, childProcessPolicy, &own, sizeof(uint)) != 0, "The policy cannot be read.");
        var limits = stackalloc byte[144];
        Require(QueryInformationJobObject(session.Child.Job.DangerousGetHandle(), extendedLimits, limits, 144, 0) != 0, "The Job cannot be read.");
        var (flags, most) = (*(uint*)(limits + 16), *(uint*)(limits + 40));
        fact($"child process policy 0x{policy:X} (this program 0x{own:X}), Job limits 0x{flags:X}, at most {most} process");
        Require((policy & 1) != 0 && (own & 1) == 0, "The process may start processes.");
        Require(flags == 0x2008 && most == 1, "The Job has other limits.");
    }

    public static void Jobs(string program, Action<string> fact)
    {
        // The main window may close during startup, before it has assigned any tab or sent "open".
        using (var starting = ConnectionProcess.Start(program, ["--rdp-session"]))
        {
            int assigned;
            Require(IsProcessInJob(starting.Process.DangerousGetHandle(), starting.Job.DangerousGetHandle(), &assigned) != 0
                && assigned != 0, "A starting connection is not in its Job.");
            starting.Job.Dispose();
            Require(starting.WaitForExit(3000), "A starting connection stayed after its Job closed.");
            fact("the process was in its own Job before open and ended on Job close within three seconds");
        }
        using var first = new Session(program, "first job");
        using var second = new Session(program, "second job");
        first.Ready();
        second.Ready();
        Require(IsIn(first, first) && IsIn(second, second), "A connection is not in its Job.");
        Require(!IsIn(first, second) && !IsIn(second, first), "Two connections share a Job.");

        first.Child.Kill();
        Require(first.Process.WaitForExit(5000), "Ending the Job did not end the process.");
        second.Send("ping");
        second.Wait(5, "pong");
        Require(!second.Process.HasExited, "The other connection went down too.");

        // What happens when the program ends in any way: Windows closes its handle of the Job.
        second.Child.Job.Dispose();
        Require(second.Process.WaitForExit(5000), "Closing the Job did not end the process.");

        try
        {
            using var none = ConnectionProcess.Start(program + ".missing", []);
            throw new InvalidOperationException("A program that is not there started.");
        }
        catch (Win32Exception problem) { fact($"a start that fails says: {problem.Message}"); }

        static bool IsIn(Session process, Session job)
        {
            int result;
            Require(IsProcessInJob(process.Process.Handle, job.Child.Job.DangerousGetHandle(), &result) != 0, "The Job cannot be asked.");
            return result != 0;
        }
    }

    private static void Require(bool good, string otherwise)
    {
        if (!good) throw new InvalidOperationException(otherwise);
    }

    private struct SecurityAttributes
    {
        public uint Length;
        public nint Descriptor;
        public int Inherit;
    }

    [LibraryImport("kernel32")] private static partial nint CreateEventW(SecurityAttributes* security, int manual, int set, nint name);
    [LibraryImport("kernel32")] private static partial int GetHandleInformation(nint handle, uint* flags);
    [LibraryImport("kernel32")] private static partial int DuplicateHandle(nint fromProcess, nint handle, nint toProcess, nint* result, uint access, int inherit, uint options);
    [LibraryImport("kernelbase")] private static partial int CompareObjectHandles(nint first, nint second);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
    [LibraryImport("advapi32")] private static partial int OpenProcessToken(nint process, uint access, nint* token);
    [LibraryImport("advapi32")] private static partial int GetTokenInformation(nint token, int kind, void* data, uint size, uint* needed);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)] private static partial int LookupPrivilegeNameW(nint system, void* luid, char* name, uint* length);
    [LibraryImport("kernel32")] private static partial int GetProcessMitigationPolicy(nint process, int policy, void* value, nuint size);
    [LibraryImport("kernel32")] private static partial int QueryInformationJobObject(nint job, int kind, void* data, uint size, nint needed);
    [LibraryImport("kernel32")] private static partial int IsProcessInJob(nint process, nint job, int* result);
}
