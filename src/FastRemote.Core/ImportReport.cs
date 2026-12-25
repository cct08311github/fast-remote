using System.Text;

namespace FastRemote.Core;

public static partial class Import
{
    /// <summary>What the person is told after an import. Success only when the list was saved.</summary>
    public static (string Title, string Text) Report(IReadOnlyList<(string File, Result Result)> files, bool saved)
    {
        var (added, known, unreadable, over) = (0, 0, 0, 0);
        var text = new StringBuilder();
        foreach (var (file, result) in files)
        {
            if (result.Problem != ImportProblem.None)
            {
                text.Append($"「{Clean.Text(file, 80)}」沒有匯入：{Why(result.Problem)}\n");
                continue;
            }
            (added, known, unreadable, over) = (added + result.Added, known + result.Known, unreadable + result.Unreadable, over + result.OverLimit);
        }
        if (!saved && added > 0) return ("沒有匯入任何主機", text.Append("主機清單沒有儲存，這次匯入的主機沒有保留下來。").ToString());
        if (known > 0) text.Append($"{known} 台已經在清單中，沒有變更。\n");
        if (unreadable > 0) text.Append($"{unreadable} 筆讀不出位址或連線方式，已略過。\n");
        if (over > 0) text.Append($"清單最多 {MostHosts} 台，已經滿了，另外 {over} 台沒有匯入。\n");
        if (added > 0) text.Append("密碼不會匯入。第一次連線時會請您確認位址與帳號。");
        return (added > 0 ? $"匯入了 {added} 台主機" : "沒有匯入任何主機", text.ToString().TrimEnd('\n'));
    }

    /// <summary>What never comes with hosts that are read from a list, said before they are added.</summary>
    public const string NotTaken = "密碼不會匯入。磁碟機、印表機等分享設定和其他連線設定也不會匯入；加入的主機不分享這台電腦的剪貼簿和裝置，需要時到「連線設定」開啟。";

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
