using System.Globalization;

namespace FastRemote.WindowsCheck;

/// <summary>
/// What is decided about the containers from what was read. Nothing here calls Windows, so the unit tests reach it.
/// </summary>
internal static class ContainerVerdict
{
    /// <summary>internetClient and privateNetworkClientServer, written out here and not taken from the product.</summary>
    private static readonly string[] Capabilities = ["S-1-15-3-1", "S-1-15-3-3"];

    /// <summary>The line of the program "container NAME made in N ms for process ID", or null for another line.</summary>
    public static (string Name, int Milliseconds, int Process)? Made(string line) =>
        line.Split(' ') is ["container", var name, "made", "in", var time, "ms", "for", "process", var id]
            && int.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds)
            && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var process)
            ? (name, milliseconds, process) : null;

    public static double Median(IReadOnlyCollection<int> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2.0;
    }

    /// <summary>The limits of the design: the median at most 200 ms, the longest at most 1 s. Nothing measured is not in time.</summary>
    public static bool IsInTime(IReadOnlyCollection<int> values) => values.Count > 0 && Median(values) <= 200 && values.Max() <= 1000;

    /// <summary>Why a token is not that of a connection in the container with this SID, or null when it is.</summary>
    public static string? Wrong(bool isAppContainer, string? sid, IReadOnlyList<string> capabilities, int integrity, string expected)
    {
        if (!isAppContainer) return "it is not in a container";
        if (sid != expected) return $"its container is {sid ?? "none"} instead of {expected}";
        if (!capabilities.Order(StringComparer.Ordinal).SequenceEqual(Capabilities)) return $"its capabilities are {string.Join(" ", capabilities)}";
        return integrity == 0x1000 ? null : $"its integrity is 0x{integrity:X}";
    }
}
