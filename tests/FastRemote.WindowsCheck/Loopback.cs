using System.Diagnostics;
using System.Runtime.InteropServices;
using FastRemote.Core;
using Microsoft.Win32;

namespace FastRemote.WindowsCheck;

/// <summary>
/// A process in a container does not reach an address of this computer, where the servers of these checks are. A program
/// that is started with <see cref="Argument"/> uses the fixed container names of the self-tests, and while one of these
/// objects lives Windows lets exactly those few reach this computer. No other exemption is added or removed. Needs an
/// elevated process.
/// </summary>
internal sealed unsafe partial class Loopback : IDisposable
{
    /// <summary>Goes last on the command line of the program.</summary>
    public const string Argument = "--loopback-containers";

    private readonly string[] _sids;

    private Loopback(string[] sids) => _sids = sids;

    public static Loopback Allow()
    {
        var names = new Containers(Path.GetTempPath(), isSelfTest: true);
        var all = Enumerable.Range(1, Containers.TestNames).Select(names.TestName).ToArray();
        var sids = all.Select(SidOf).ToArray();
        // A program that an earlier check ended hard leaves its profile, and the next one, with another folder, would find
        // the name taken. Only these fixed names, which nothing but a self-test uses.
        foreach (var (name, sid) in all.Zip(sids))
            if (IsProfile(name, sid))
            {
                Console.WriteLine($"    the test container {name} was left behind, its profile is deleted");
                _ = DeleteAppContainerProfile(name);
            }
        foreach (var sid in sids)
        {
            // Fails when there is none, which is the usual case.
            _ = Run("-d", $"-p={sid}");
            _ = Run("-a", $"-p={sid}");
        }
        var allowed = new Loopback(sids);
        string listed;
        try { listed = Run("-s"); }
        catch (InvalidOperationException)
        {
            // What was added is still taken back.
            try { allowed.Dispose(); }
            catch (InvalidOperationException) { }
            throw;
        }
        var missing = sids.Where(sid => !listed.Contains(sid, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (missing.Length == 0) return allowed;
        allowed.Dispose();
        throw new InvalidOperationException($"The test containers cannot reach this computer: CheckNetIsolation does not list the exemption of {missing.Length} of {sids.Length}. It needs an elevated process.");
    }

    public void Dispose()
    {
        foreach (var sid in _sids) _ = Run("-d", $"-p={sid}");
        var listed = Run("-s");
        var left = _sids.Count(sid => listed.Contains(sid, StringComparison.OrdinalIgnoreCase));
        if (left > 0) throw new InvalidOperationException($"{left} loopback exemptions of the test containers are still there.");
    }

    /// <summary>Whether Windows lists an exemption for this SID, whoever added it.</summary>
    public static bool IsExempt(string sid) => Run("-s").Contains(sid, StringComparison.OrdinalIgnoreCase);

    /// <summary>The SID that Windows derives from the name of a container, as text.</summary>
    public static string SidOf(string name)
    {
        nint sid = 0;
        var result = DeriveAppContainerSidFromAppContainerName(name, &sid);
        if (result < 0) throw new InvalidOperationException($"No SID for the container {name}, 0x{result:X8}.");
        try
        {
            char* text;
            if (ConvertSidToStringSidW(sid, &text) == 0) throw new InvalidOperationException($"No text for a SID, error {Marshal.GetLastPInvokeError()}.");
            try { return new string(text); }
            finally { LocalFree((nint)text); }
        }
        finally { FreeSid(sid); }
    }

    /// <summary>
    /// Whether this user has a profile of this container: Windows keeps a folder for it under the packages of the person, and
    /// an entry under the mappings of containers. Either one counts.
    /// </summary>
    public static bool IsProfile(string name, string sid)
    {
        if (Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", name))) return true;
        using var mapping = Registry.CurrentUser.OpenSubKey($@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings\{sid}");
        return mapping is not null;
    }

    private static string Run(params string[] arguments)
    {
        using var tool = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "CheckNetIsolation.exe"), ["LoopbackExempt", .. arguments])
        {
            RedirectStandardOutput = true,
        })!;
        var text = tool.StandardOutput.ReadToEnd();
        tool.WaitForExit();
        // What "-a" and "-d" did is read back. A list that was not given says nothing, and would look like an empty one.
        if (arguments is ["-s"] && tool.ExitCode != 0) throw new InvalidOperationException($"CheckNetIsolation LoopbackExempt -s ended with {tool.ExitCode}.");
        return text;
    }

    [LibraryImport("userenv", StringMarshalling = StringMarshalling.Utf16)] private static partial int DeriveAppContainerSidFromAppContainerName(string name, nint* sid);
    [LibraryImport("userenv", StringMarshalling = StringMarshalling.Utf16)] private static partial int DeleteAppContainerProfile(string name);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int ConvertSidToStringSidW(nint sid, char** text);
    [LibraryImport("advapi32")] private static partial nint FreeSid(nint sid);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
}
