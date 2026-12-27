using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using Microsoft.Win32;

namespace ContainerTry;

/// <summary>What the process inside the container tries. Each mode prints one line that starts with "probe:".</summary>
internal static class Probe
{
    /// <summary>
    /// Reads the bytes of the program's file, of its own file and of an unrelated file, and loads each library of the folder
    /// by its full path. All of them are in the folder of this program.
    /// </summary>
    public static int Files(string unrelated, string[] libraries)
    {
        var failed = new List<string>();
        foreach (var library in libraries)
        {
            if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, library), out _)) failed.Add(library);
        }
        var program = Bytes(Path.Combine(AppContext.BaseDirectory, "FastRemote.exe"));
        Console.WriteLine($"probe: program file: {program}; own file: {Bytes(Environment.ProcessPath!)}; loaded {libraries.Length - failed.Count} of {libraries.Length} libraries{(failed.Count == 0 ? "" : $" (not {string.Join(", ", failed)})")}; unrelated file: {Bytes(unrelated)}");
        return 0;
    }

    private static string Bytes(string path)
    {
        try
        {
            File.ReadAllBytes(path);
            return "read";
        }
        catch (UnauthorizedAccessException) { return "refused"; }
        catch (Exception problem) { return problem.GetType().Name; }
    }

    /// <summary>Reads CertHash of one key below HKEY_CURRENT_USER and tries to write another one over it.</summary>
    public static int Registry(string path, string expected)
    {
        Console.WriteLine($"probe: read={Read(path, expected)} write={Write(path)}");
        return 0;
    }

    private static string Read(string path, string expected)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path);
            if (key is null) return "no-key";
            if (key.GetValue("CertHash") is not byte[] value) return "no-value";
            return Convert.ToHexString(value) == expected ? "same" : "other";
        }
        catch (SecurityException) { return "refused"; }
        catch (Exception problem) { return problem.GetType().Name; }
    }

    /// <summary>"refused" only when Windows refuses to open the key for writing a value.</summary>
    private static string Write(string path)
    {
        RegistryKey? opened;
        try
        {
            // Without ReadWriteSubTree .NET takes the key as read-only and refuses the write itself, before Windows is asked.
            opened = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.SetValue);
        }
        catch (Exception problem) when (problem is SecurityException or UnauthorizedAccessException) { return "refused"; }
        catch (Exception problem) { return problem.GetType().Name; }
        using var key = opened;
        if (key is null) return "no-key";
        try
        {
            key.SetValue("CertHash", new byte[32], RegistryValueKind.Binary);
            return "written";
        }
        catch (Exception problem) { return problem.GetType().Name; }
    }
}
