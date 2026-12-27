using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;

namespace FastRemote.WindowsCheck;

/// <summary>Says why a connection process crashed. Only names of modules and functions and numbers go into the log.</summary>
internal static class Crashes
{
    /// <param name="errors">What the process wrote to its error output, where it names a function that it could not load.</param>
    public static void Report(int process, IReadOnlyCollection<string> errors, Action<string> fact)
    {
        foreach (var line in errors) fact($"crash of {process}: {line}");
        if (errors.Count > 0) return;
        try
        {
            // Windows writes the entry a little later.
            Thread.Sleep(4000);
            fact($"crash of {process}, nothing on its error output, event log: {Event(process)}");
        }
        catch (Exception problem) { fact($"crash of {process}: the event log could not be read ({problem.GetType().Name}: {problem.Message})"); }
    }

    private static string Event(int process)
    {
        using var tool = Process.Start(new ProcessStartInfo("wevtutil.exe", ["qe", "Application", "/q:*[System[(EventID=1000) and TimeCreated[timediff(@SystemTime) <= 120000]]]", "/f:xml", "/rd:true", "/c:20"])
            { RedirectStandardOutput = true })!;
        var all = XElement.Parse($"<all>{tool.StandardOutput.ReadToEnd()}</all>");
        tool.WaitForExit();
        foreach (var one in all.Elements())
        {
            // In order: program, version, time, module, its version, its time, exception, offset, process.
            var data = one.Descendants().Where(e => e.Name.LocalName == "Data").Select(e => e.Value).ToList();
            if (data.Count < 9 || !int.TryParse(data[8].Replace("0x", ""), NumberStyles.HexNumber, null, out var id) || id != process) continue;
            return $"exception 0x{data[6].Replace("0x", "")} in {data[3]} {data[4]} at offset 0x{data[7].Replace("0x", "")}";
        }
        return "no entry 1000 for this process";
    }
}
