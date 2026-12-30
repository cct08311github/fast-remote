using System.Diagnostics;
using System.Text;
using Avalonia.Controls;
using Avalonia.Media;

namespace FastRemote.App;

/// <summary>Everything that was measured, on one page that can be photographed. It has no names or addresses in it.</summary>
internal sealed class TrialWindow : SmallWindow
{
    public TrialWindow()
    {
        var text = new SelectableTextBlock { Text = Report(), FontFamily = Look.Fixed, FontSize = 12.5, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        Fill("試用結果", 640, Look.Column(12, Look.Text("試用結果", size: 16, weight: FontWeight.SemiBold), Look.Paragraph("請拍下這個畫面回報。內容沒有主機名稱、位址或帳號。", Look.Quiet), new ScrollViewer { MaxHeight = 470, Content = text }), Look.Button("關閉", Close, "primary"));
    }

    private static string Report()
    {
        var text = new StringBuilder();
        void Add(string name, string value) => text.Append(name).Append("：").AppendLine(value);
        using var own = Process.GetCurrentProcess();
        Add("程式版本", typeof(TrialWindow).Assembly.GetName().Version?.ToString(3) ?? "");
        Add("Windows", Environment.OSVersion.Version.ToString());
        if (Trial.RdpVersion.Length > 0) Add("遠端桌面元件", Trial.RdpVersion);
        Add("進入 Main 前", Trial.BeforeMain is { } before ? $"{before:0} 毫秒" : "尚無資料");
        Add("啟動到可以搜尋", Trial.SearchableAfter is { } start ? $"{start:0} 毫秒" : "尚無資料");
        Add("搜尋一次", Trial.Middle(Trial.Searches));
        Add("切換已連線的主機", Trial.Middle(Trial.Switches));
        Add("主視窗最長停頓", $"{Trial.LongestStop:0} 毫秒（自動切離 {Trial.Released} 次）");
        Add("主視窗記憶體", Size(own));
        Add("Windows 沒有接受的保護", Trial.RefusedProtections.Count == 0 ? "無" : string.Join("、", Trial.RefusedProtections));
        text.AppendLine().AppendLine($"連線（最近 {Math.Min(Trial.Connections.Count, 30)} 次，共 {Trial.Connections.Count} 次）");
        foreach (var one in Trial.Connections.TakeLast(30))
        {
            text.AppendLine($"  {one.Kind}　開始 {Time(one.Asked)}　登入完成 {Time(one.SignedIn)}　記憶體 {Memory(one.ProcessId)}　{one.End}");
            if (one.Kind != "RDP") continue;
            var spare = one.PreparedAfter.HasValue ? $"使用備用程序，備妥耗時 {Time(one.PreparedAfter)}"
                : one.ProcessId.HasValue ? "當場啟動程序" : "未分配程序";
            text.AppendLine($"    {spare}　含確認與等候至開始 {Time(one.FromAttempt)}");
        }
        return text.ToString().TrimEnd();
    }

    private static string Time(long? milliseconds) => milliseconds is { } time ? $"{time} 毫秒" : "—";

    /// <summary>A number that Windows refuses is left out.</summary>
    private static string Size(Process process)
    {
        try { return $"{process.PrivateMemorySize64 >> 20} MB"; }
        catch (Exception problem) when (problem is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { return "—"; }
    }

    private static string Memory(int? id)
    {
        if (id is not { } number) return "—";
        try
        {
            using var process = Process.GetProcessById(number);
            return process.ProcessName == "FastRemote" ? Size(process) : "—";
        }
        catch (Exception problem) when (problem is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return "—"; }
    }
}
