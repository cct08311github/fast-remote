using System.Diagnostics;

namespace FastRemote.WindowsCheck;

internal static class Network
{
    /// <summary>The addresses outside this computer that a process of the program is connected to, or tries to.</summary>
    public static IEnumerable<string> FarAddresses()
    {
        var ours = Process.GetProcessesByName("FastRemote").Select(p => p.Id.ToString()).ToHashSet();
        using var list = Process.Start(new ProcessStartInfo("netstat", ["-ano"]) { RedirectStandardOutput = true })!;
        var text = list.StandardOutput.ReadToEnd();
        list.WaitForExit();
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts is not ["TCP", _, var to, var state, var id] || state == "LISTENING" || !ours.Contains(id)) continue;
            if (!to.StartsWith("127.", StringComparison.Ordinal) && !to.StartsWith("[::1]", StringComparison.Ordinal)) yield return to;
        }
    }
}
