namespace FastRemote.Core;

/// <summary>One name that is taken at the target, and what the person wants done about it.</summary>
public sealed class Conflict
{
    // A disk and a server keep times with different fineness.
    private static readonly TimeSpan Same = TimeSpan.FromSeconds(2);

    internal Conflict(TransferPlan plan, PlannedFile file)
    {
        File = file;
        var there = file.Conflict!;
        var isDownload = plan.Direction == Direction.Download;
        (HereSize, HereTime) = isDownload ? (there.Size, there.Modified) : (file.Size, file.Modified);
        (ThereSize, ThereTime) = isDownload ? (file.Size, file.Modified) : (there.Size, there.Modified);
        // Below the chosen folder, so that two files of one name can be told apart.
        var below = file.OriginalTo[plan.Root.Length..].TrimStart('/', Path.DirectorySeparatorChar);
        Name = FileNames.Shown(below);
    }

    public PlannedFile File { get; }
    public string Name { get; }
    public long HereSize { get; }
    public DateTime HereTime { get; }
    public long ThereSize { get; }
    public DateTime ThereTime { get; }
    public bool IsHereNewer => HereTime - ThereTime > Same;
    public bool IsThereNewer => ThereTime - HereTime > Same;
    /// <summary>Nothing is replaced unless the person says so.</summary>
    public Choice Choice { get; set; } = Choice.Skip;
}

/// <summary>The answers about all the names of a plan that are taken. The plan is changed only by <see cref="Apply"/>.</summary>
public sealed class Conflicts(TransferPlan plan)
{
    public IReadOnlyList<Conflict> Items { get; } = [.. plan.Files.Where(file => file.Conflict is not null).Select(file => new Conflict(plan, file))];
    public int Replacing => Items.Count(item => item.Choice == Choice.Replace);
    public string StartText => Replacing is > 0 and var count ? $"開始，覆寫 {count} 個" : "開始傳輸";

    public void All(Choice choice)
    {
        foreach (var item in Items) item.Choice = choice;
    }

    public void Apply()
    {
        foreach (var item in Items) plan.Decide(item.File, item.Choice);
    }
}

/// <summary>What a transfer or a delete has done, as one line and as a list that says why for each name.</summary>
public sealed record WorkResult(string Line, IReadOnlyList<string> Details)
{
    private static string Entry(string what, string path, string? why) => why is null ? $"{what}　{FileNames.Shown(path)}" : $"{what}　{FileNames.Shown(path)}：{why}";

    /// <summary>For the list before a start, when there is nothing that can be transferred.</summary>
    public static IReadOnlyList<string> NotTaken(TransferPlan plan) => [.. plan.LeftOut.Select(left => Entry("不傳輸", left.Path, left.Reason))];

    public static WorkResult Of(TransferPlan plan, Transfer transfer, bool cancelled)
    {
        var (done, skipped, failed, rest) = (0, plan.LeftOut.Count, transfer.FailedFolders.Count, 0);
        var details = new List<string>();
        details.AddRange(transfer.FailedFolders.Select(folder => Entry("失敗", folder.Path, folder.Reason)));
        var renamed = new List<string>();
        var notes = new List<string>();
        var skips = new List<string>();
        var unfinished = new List<string>();
        foreach (var file in transfer.Files)
        {
            var status = file.Status;
            switch (status.State)
            {
                case FileState.Done:
                    done++;
                    if (file.Plan.WasRenamed || file.Plan.To != file.Plan.OriginalTo) renamed.Add($"改名　{FileNames.Shown(file.Plan.From)} → {FileNames.Shown(file.Plan.To)}");
                    if (status.Note is not null) notes.Add(Entry("注意", file.Plan.From, status.Note));
                    break;
                case FileState.Skipped:
                    skipped++;
                    skips.Add(Entry("略過", file.Plan.From, "目的地已有同名檔案"));
                    break;
                case FileState.Failed:
                    failed++;
                    details.Add(Entry("失敗", file.Plan.From, status.Note));
                    break;
                default:
                    rest++;
                    unfinished.Add(Entry("沒有傳完", file.Plan.From, null));
                    break;
            }
        }
        details.AddRange(unfinished);
        details.AddRange(NotTaken(plan));
        details.AddRange(skips);
        details.AddRange(notes);
        details.AddRange(renamed);
        var line = $"完成 {done} 個，略過 {skipped} 個，失敗 {failed} 個";
        if (transfer.CompletedFolders > 0) line = transfer.Files.Count == 0
            ? $"完成 {transfer.CompletedFolders} 個資料夾，略過 {skipped} 個，失敗 {failed} 個"
            : $"{line}，另完成 {transfer.CompletedFolders} 個資料夾";
        if (rest > 0) line += $"，沒有傳 {rest} 個";
        if (cancelled) line = "已取消：" + line;
        else if (transfer.Stopped is { } why) line = why + line;
        return new(line, details);
    }

    public static WorkResult Of(DeleteReport report, bool recycled = false)
    {
        var line = $"{(recycled ? "移到資源回收筒" : "刪除")}：{report.Folders} 個資料夾、{report.Files} 個檔案";
        if (report.Failed.Count > 0) line += $"，{report.Failed.Count} 個沒有刪除";
        if (report.Destroyed.Count > 0) line += $"，{report.Destroyed.Count} 個已刪除但沒有進資源回收筒";
        if (report.Stopped is { } why) line = $"{why.TrimEnd('。')}。已{line}";
        return new(line, [.. report.Destroyed.Select(path => Entry("已刪除，但沒有進資源回收筒", path, null)), .. report.Failed.Select(left => Entry("沒有刪除", left.Path, left.Reason))]);
    }
}
