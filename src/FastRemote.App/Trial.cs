using System.Diagnostics;

namespace FastRemote.App;

/// <summary>Times for the page with the results of the trial. Names and addresses of hosts are never kept here.</summary>
internal static class Trial
{
    public sealed class Connection(string kind)
    {
        public string Kind => kind;
        public Stopwatch Clock { get; } = Stopwatch.StartNew();
        public long Attempt { get; set; }
        public long? FromAttempt { get; set; }
        public long? PreparedAfter { get; set; }
        public long? Asked { get; set; }
        public long? SignedIn { get; set; }
        public int? ProcessId { get; set; }
        public string End { get; set; } = "";
    }

    public static double? BeforeMain { get; private set; }
    private static long _mainAt;
    public static IReadOnlyList<string> RefusedProtections { get; set; } = [];
    public static double? SearchableAfter { get; set; }
    public static List<double> Searches { get; } = [];
    public static List<double> Switches { get; } = [];
    public static List<Connection> Connections { get; } = [];
    public static double LongestStop { get; set; }
    public static int Released { get; set; }
    public static string RdpVersion { get; set; } = "";

    public static void MarkStart()
    {
        _mainAt = Stopwatch.GetTimestamp();
        // Windows can refuse the start time. Then only that part of the measurement is left out, and the program starts.
        try
        {
            using var process = Process.GetCurrentProcess();
            BeforeMain = Math.Max(0, (DateTime.Now - process.StartTime).TotalMilliseconds);
        }
        catch (Exception problem) when (problem is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { BeforeMain = null; }
    }

    public static double SinceStart => (BeforeMain ?? 0) + Stopwatch.GetElapsedTime(_mainAt).TotalMilliseconds;

    public static Connection Begin(string kind)
    {
        var connection = new Connection(kind);
        if (Connections.Count == 200) Connections.RemoveAt(0);
        Connections.Add(connection);
        return connection;
    }

    public static void Note(List<double> list, double milliseconds)
    {
        if (list.Count == 1000) list.RemoveAt(0);
        list.Add(milliseconds);
    }

    public static string Middle(List<double> list) => list.Count == 0 ? "尚無資料" : $"{list.Order().ElementAt(list.Count / 2):0.##} 毫秒（{list.Count} 次，最慢 {list.Max():0.##}）";
}
