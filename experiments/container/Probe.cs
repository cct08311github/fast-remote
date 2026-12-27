using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using Microsoft.Win32;

namespace ContainerTry;

/// <summary>What the process inside the container tries. Each mode prints one line that starts with "probe:".</summary>
internal static class Probe
{
    /// <summary>Loads each library of the folder, by its full path, and reads a file that no entry was added to.</summary>
    public static int Files(string unrelated, string[] libraries)
    {
        var failed = new List<string>();
        foreach (var library in libraries)
        {
            if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, library), out _)) failed.Add(library);
        }
        string other;
        try
        {
            File.ReadAllBytes(unrelated);
            other = "read";
        }
        catch (UnauthorizedAccessException) { other = "refused"; }
        catch (Exception problem) { other = problem.GetType().Name; }
        Console.WriteLine($"probe: loaded {libraries.Length - failed.Count} of {libraries.Length} libraries{(failed.Count == 0 ? "" : $" (not {string.Join(", ", failed)})")}; unrelated file: {other}");
        return 0;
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

    private static string Write(string path)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path, RegistryRights.SetValue);
            if (key is null) return "no-key";
            key.SetValue("CertHash", new byte[32], RegistryValueKind.Binary);
            return "written";
        }
        catch (Exception problem) when (problem is SecurityException or UnauthorizedAccessException) { return "refused"; }
        catch (Exception problem) { return problem.GetType().Name; }
    }
}
