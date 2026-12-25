namespace FastRemote.Core;

public static partial class Import
{
    /// <summary>What never comes with hosts that are read from a list, said before they are added.</summary>
    public const string NotTaken = "密碼不會匯入。磁碟機、印表機等分享設定和其他連線設定也不會匯入；加入的主機不分享這台電腦的剪貼簿和裝置，需要時到「連線設定」開啟。";

    /// <summary>How many files can be chosen at once, and how large each of them and all together can be.</summary>
    public const int MostFiles = 20;
    public const long LargestFile = 20 * 1024 * 1024, LargestFiles = 40 * 1024 * 1024;

    /// <summary>Why the chosen files are not read, or null when they are within the limits.</summary>
    public static string? TooMuch(int files, long thisFile, long together) =>
        files > MostFiles ? $"一次最多選 {MostFiles} 個檔案。請分幾次加入。"
        : thisFile > LargestFile ? $"有一個檔案太大（每個最多 {LargestFile / 1024 / 1024} MB）。"
        : together > LargestFiles ? $"選的檔案加起來太大（最多 {LargestFiles / 1024 / 1024} MB）。請分幾次加入。"
        : null;

    /// <summary>Why nothing is taken from the files that gave nothing at all; empty when each of them was read.</summary>
    public static string WhyRefused(IEnumerable<(string File, Result Result)> files) =>
        string.Join('\n', files.Where(f => f.Result.Problem != ImportProblem.None).Select(f => $"「{Clean.Text(f.File, 80)}」沒有讀入：{Why(f.Result.Problem)}"));

    private static string Why(ImportProblem problem) => problem switch
    {
        ImportProblem.NotRecognized => "看不出是哪一種主機清單。",
        ImportProblem.Broken => "檔案內容有錯誤或不完整。",
        ImportProblem.TooLarge => "檔案裡的主機、群組或資料列太多。",
        ImportProblem.TooDeep => "群組一層包一層，層數太多。",
        ImportProblem.Encrypted => "整個檔案已加密。請在原來的程式裡另外匯出一份沒有加密的檔案。",
        _ => "原因不明。",
    };
}
