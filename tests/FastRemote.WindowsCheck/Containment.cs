using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Looks from outside at every connection process that one start of the program says it put into a container: at the
/// moment its line arrives, while the process waits for what to connect to. The handles are kept, so that it is known which
/// processes live at the same time. <paramref name="also"/> is the token of another user, to look at that user's processes where an
/// administrator may not.
/// </summary>
internal sealed unsafe partial class Containment(Action<string> fact, SafeAccessTokenHandle? also = null) : IDisposable
{
    public sealed record Seen(string Name, string Sid, int Process);

    private readonly List<(Seen Seen, nint Handle)> _all = [];
    private readonly Lock _gate = new();
    private readonly List<string> _problems = [];

    /// <summary>The time of every container of this run of the checks, of all starts of the program.</summary>
    public static System.Collections.Concurrent.ConcurrentQueue<int> Times { get; } = new();

    /// <summary>How many connection processes were found as they have to be.</summary>
    public int Confirmed { get { lock (_gate) return _all.Count; } }

    public string[] Problems { get { lock (_gate) return [.. _problems]; } }

    /// <summary>The most processes in containers that lived at one moment, each as it has to be.</summary>
    public int MostAtOnce { get; private set; }

    /// <summary>The one that was found as it has to be, or null.</summary>
    public Seen? Of(int process) { lock (_gate) return _all.FirstOrDefault(a => a.Seen.Process == process).Seen; }

    /// <summary>Takes every line that the program writes, and looks at the process that one of them names.</summary>
    public void Line(string line)
    {
        if (ContainerVerdict.Made(line) is not var (name, milliseconds, process)) return;
        Times.Enqueue(milliseconds);
        Observe(name, process);
    }

    /// <summary>The release writes no test lines. The parent already knows the name and process it started.</summary>
    public void Observe(string name, int process)
    {
        lock (_gate)
        {
            const uint queryLimited = 0x1000, synchronize = 0x100000;
            var handle = OpenProcess(queryLimited | synchronize, 0, process);
            var error = Marshal.GetLastPInvokeError();
            if (handle == 0 && also is not null)
                (handle, error) = WindowsIdentity.RunImpersonated(also, () => (OpenProcess(queryLimited | synchronize, 0, process), Marshal.GetLastPInvokeError()));
            if (handle == 0)
            {
                // One that has ended by now is not looked at, and counts for nothing.
                if (IsRunning(process)) _problems.Add($"the connection process {process} cannot be opened, error {error}");
                else fact($"the connection process {process} had ended before it could be looked at");
                return;
            }
            try
            {
                var sid = Loopback.SidOf(name);
                (bool IsAppContainer, string? Sid, string[] Capabilities, int Integrity, string[] Privileges) token;
                try { token = Token(handle); }
                catch (InvalidOperationException) when (also is not null) { token = WindowsIdentity.RunImpersonated(also, () => Token(handle)); }
                var (isAppContainer, own, capabilities, integrity, privileges) = token;
                if ((ContainerVerdict.Wrong(isAppContainer, own, capabilities, integrity, sid)
                    ?? (Isolation.OnlyEveryonesPrivilege(privileges) ? null : $"it has the privileges {string.Join(" ", privileges)}")) is { } why)
                {
                    _problems.Add($"the connection process {process} of the container {name}: {why}");
                    CloseHandle(handle);
                    return;
                }
                var alive = _all.Where(a => WaitForSingleObject(a.Handle, 0) != 0).ToArray();
                if (alive.Any(a => a.Seen.Sid == sid)) _problems.Add($"two connection processes that live at once have the container {sid}");
                _all.Add((new Seen(name, sid, process), handle));
                MostAtOnce = Math.Max(MostAtOnce, alive.Length + 1);
                fact($"connection process {process}: AppContainer {name}, integrity 0x{integrity:X}, capabilities {string.Join(" ", capabilities)}, its SID the one of its name, privileges {string.Join(" ", privileges)}, {alive.Length} other in containers alive");
            }
            catch (InvalidOperationException problem)
            {
                _problems.Add($"the connection process {process} could not be looked at: {problem.Message}");
                CloseHandle(handle);
            }
        }

        static bool IsRunning(int id)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                return !process.HasExited;
            }
            catch (Exception problem) when (problem is ArgumentException or InvalidOperationException) { return false; }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var (_, handle) in _all) CloseHandle(handle);
            _all.Clear();
        }
    }

    private static (bool IsAppContainer, string? Sid, string[] Capabilities, int Integrity, string[] Privileges) Token(nint process)
    {
        const uint query = 0x8;
        const int integrityLevel = 25, isAppContainer = 29, capabilities = 30, appContainerSid = 31, size = 1024;
        nint token = 0;
        Require(OpenProcessToken(process, query, &token) != 0, "OpenProcessToken");
        try
        {
            var data = stackalloc byte[size];
            uint needed = 0, inside = 0;
            Require(GetTokenInformation(token, isAppContainer, &inside, sizeof(uint), &needed) != 0, "TokenIsAppContainer");
            // One pointer to the SID, null outside a container.
            Require(GetTokenInformation(token, appContainerSid, data, size, &needed) != 0, "TokenAppContainerSid");
            var own = *(nint*)data == 0 ? null : Text(*(nint*)data);
            // TOKEN_GROUPS: a number, then pairs of two pointers each.
            Require(GetTokenInformation(token, capabilities, data, size, &needed) != 0, "TokenCapabilities");
            var held = new string[*(uint*)data];
            for (var i = 0; i < held.Length; i++) held[i] = Text(*(nint*)(data + sizeof(nint) + i * 2 * sizeof(nint)));
            Require(GetTokenInformation(token, integrityLevel, data, size, &needed) != 0, "TokenIntegrityLevel");
            var level = *(byte**)data;
            var integrity = *(int*)(level + 8 + 4 * (level[1] - 1));
            return (inside != 0, own, held, integrity, Isolation.Privileges(token));
        }
        finally { CloseHandle(token); }

        static string Text(nint sid)
        {
            char* text;
            Require(ConvertSidToStringSidW(sid, &text) != 0, "ConvertSidToStringSid");
            try { return new string(text); }
            finally { LocalFree((nint)text); }
        }

        static void Require(bool done, string step)
        {
            if (!done) throw new InvalidOperationException($"{step}, error {Marshal.GetLastPInvokeError()}");
        }
    }

    [LibraryImport("kernel32", SetLastError = true)] private static partial nint OpenProcess(uint access, int inherit, int process);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
    [LibraryImport("kernel32")] private static partial int WaitForSingleObject(nint handle, uint milliseconds);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int OpenProcessToken(nint process, uint access, nint* token);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int GetTokenInformation(nint token, int kind, void* data, uint size, uint* needed);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int ConvertSidToStringSidW(nint sid, char** text);
}
