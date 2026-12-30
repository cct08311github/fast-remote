using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>What the person is asked and told about a transfer: the names that are taken, the speed, and the result.</summary>
public sealed class TransferTextTests : IDisposable
{
    private readonly string _local = Directory.CreateTempSubdirectory("fastremote").FullName;
    private readonly FakeFiles _server = new();
    private static readonly CancellationToken None = CancellationToken.None;

    public TransferTextTests() => _server.Folder("/srv");

    public void Dispose() => Directory.Delete(_local, true);

    private string At(string name) => Path.Combine(_local, name);

    private void Local(string name, int length, DateTime modified)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
        File.WriteAllBytes(At(name), new byte[length]);
        File.SetLastWriteTimeUtc(At(name), modified);
    }

    private Task<TransferPlan> Upload(params string[] names) => TransferPlan.Upload(_server, [.. names.Select(At)], "/srv", None);

    [Fact]
    public async Task AnEmptyFolderHasAResultOfItsOwn()
    {
        Directory.CreateDirectory(At("empty"));
        var plan = await Upload("empty");
        var transfer = new Transfer(plan);
        await transfer.Run(_server, None);
        Assert.Equal(RemoteKind.Folder, _server.Nodes["/srv/empty"].Kind);
        Assert.Contains("完成 1 個資料夾", WorkResult.Of(plan, transfer, false).Line);
    }

    [Fact]
    public async Task NothingIsReplacedUnlessThePersonSaysSo()
    {
        Local("tree/newer", 3, FakeFiles.Then.AddDays(1));
        Local("tree/older", 4, FakeFiles.Then.AddDays(-1));
        _server.File("/srv/tree/newer", [1]);
        _server.File("/srv/tree/older", [1, 2]);
        var plan = await Upload("tree");
        var conflicts = new Conflicts(plan);

        Assert.Equal(["tree/newer", "tree/older"], conflicts.Items.Select(item => item.Name).Order(StringComparer.Ordinal));
        Assert.All(conflicts.Items, item => Assert.Equal(Choice.Skip, item.Choice));
        Assert.Equal((0, "開始傳輸"), (conflicts.Replacing, conflicts.StartText));
        var newer = conflicts.Items.Single(item => item.Name == "tree/newer");
        Assert.Equal((3L, 1L, true, false), (newer.HereSize, newer.ThereSize, newer.IsHereNewer, newer.IsThereNewer));
        var older = conflicts.Items.Single(item => item.Name == "tree/older");
        Assert.Equal((false, true), (older.IsHereNewer, older.IsThereNewer));

        conflicts.All(Choice.Replace);
        Assert.Equal((2, "開始，覆寫 2 個"), (conflicts.Replacing, conflicts.StartText));
        // The plan is changed by nothing but Apply.
        Assert.All(plan.Files, file => Assert.Equal(Choice.Skip, file.Choice));
        newer.Choice = Choice.KeepBoth;
        conflicts.Apply();
        Assert.Equal(Choice.KeepBoth, newer.File.Choice);
        Assert.NotEqual("/srv/tree/newer", newer.File.To);
        Assert.Equal(Choice.Replace, older.File.Choice);
    }

    [Fact]
    public async Task OfADownloadTheFileOfThisComputerIsStillTheOneHere()
    {
        Local("f", 9, FakeFiles.Then.AddSeconds(1));
        _server.File("/srv/f", [1]);
        var plan = await TransferPlan.Download(_server, [(await _server.Find("/srv/f", None))!], _local, None);
        var item = Assert.Single(new Conflicts(plan).Items);
        // Within the fineness of a disk neither is newer.
        Assert.Equal((9L, 1L, false, false), (item.HereSize, item.ThereSize, item.IsHereNewer, item.IsThereNewer));
    }

    [Fact]
    public async Task TheResultCountsAndSaysWhyForEachName()
    {
        Local("done", 1, FakeFiles.Then);
        Local("skipped", 1, FakeFiles.Then);
        Local("kept", 1, FakeFiles.Then);
        _server.File("/srv/skipped", [1]);
        _server.File("/srv/kept", [1]);
        var plan = await Upload("done", "skipped", "kept", "missing");
        plan.Decide(plan.Files.Single(file => file.From == At("kept")), Choice.KeepBoth);
        Assert.Single(WorkResult.NotTaken(plan));
        var transfer = new Transfer(plan);
        await transfer.Run(_server, None);
        Assert.Equal((false, false), (transfer.IsInterrupted, transfer.HasUnfinished));

        var result = WorkResult.Of(plan, transfer, cancelled: false);
        Assert.Equal("完成 2 個，略過 2 個，失敗 0 個", result.Line);
        Assert.Contains(result.Details, line => line.StartsWith("不傳輸", StringComparison.Ordinal));
        Assert.Contains(result.Details, line => line.StartsWith("略過", StringComparison.Ordinal));
        Assert.Contains(result.Details, line => line.StartsWith("改名", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALostConnectionIsToldApartAndLeavesWorkToGoOnWith()
    {
        Local("big", 50_000, FakeFiles.Then);
        var plan = await Upload("big");
        var transfer = new Transfer(plan);
        _server.Meanwhile = (what, _) =>
        {
            if (what == "write") _server.Gone = true;
        };
        await transfer.Run(_server, None);
        Assert.Equal((true, true), (transfer.IsInterrupted, transfer.HasUnfinished));
        Assert.EndsWith("完成 0 個，略過 0 個，失敗 0 個，沒有傳 1 個", WorkResult.Of(plan, transfer, false).Line);

        _server.Meanwhile = null;
        _server.Reconnect();
        await transfer.Run(_server, None);
        Assert.Equal((false, false), (transfer.IsInterrupted, transfer.HasUnfinished));
        Assert.Equal("完成 1 個，略過 0 個，失敗 0 個", WorkResult.Of(plan, transfer, false).Line);
    }

    [Fact]
    public async Task ACancelledTransferSaysSo()
    {
        Local("a", 1, FakeFiles.Then);
        var plan = await Upload("a");
        var result = WorkResult.Of(plan, new Transfer(plan), cancelled: true);
        Assert.Equal("已取消：完成 0 個，略過 0 個，失敗 0 個，沒有傳 1 個", result.Line);
        Assert.Single(result.Details);
    }

    [Fact]
    public void WhatADeleteHasDoneIsSaid()
    {
        Assert.Equal("刪除：1 個資料夾、2 個檔案", WorkResult.Of(new DeleteReport(1, 2, [], null)).Line);
        var partly = WorkResult.Of(new DeleteReport(0, 1, [new("/srv/x", "沒有權限")], "連線中斷。"), recycled: true);
        Assert.Equal("連線中斷。已移到資源回收筒：0 個資料夾、1 個檔案，1 個沒有刪除", partly.Line);
        Assert.Equal("沒有刪除　/srv/x：沒有權限", Assert.Single(partly.Details));
    }

    [Fact]
    public void WhatWasDeletedButIsNotInTheRecycleBinIsSaidSo()
    {
        var result = WorkResult.Of(new DeleteReport(0, 1, [], null) { Destroyed = ["C:/made-up/large.bin"] }, recycled: true);
        Assert.Equal("移到資源回收筒：0 個資料夾、1 個檔案，1 個已刪除但沒有進資源回收筒", result.Line);
        Assert.Equal("已刪除，但沒有進資源回收筒　C:/made-up/large.bin", Assert.Single(result.Details));
    }

    [Theory]
    [InlineData(RemoteProblem.Other, RemoteReason.NotAFile, null, "這不是一般檔案")]
    [InlineData(RemoteProblem.Other, RemoteReason.UnusableName, null, "名稱或路徑無法使用")]
    [InlineData(RemoteProblem.Other, RemoteReason.None, "Failure", "主機回報：Failure")]
    [InlineData(RemoteProblem.Other, RemoteReason.None, null, "主機上的操作沒有成功")]
    [InlineData(RemoteProblem.Unsupported, RemoteReason.None, null, "主機不支援這個操作")]
    [InlineData(RemoteProblem.Denied, RemoteReason.None, "Permission denied", "沒有權限")]
    [InlineData(RemoteProblem.Lost, RemoteReason.None, null, "連線中斷")]
    public void AFaultIsSaidInChineseAndOnlyTheServersWordsStayAsTheyAre(RemoteProblem problem, RemoteReason reason, string? reported, string said) =>
        Assert.Equal(said, new RemoteFault(problem, "In English, for developers.") { Reason = reason, Reported = reported }.ForPerson());

    [Fact]
    public void SpeedIsOfTheLastThreeSecondsAndTheTimeLeftComesOnlyAfterThem()
    {
        var pace = new TransferPace();
        Assert.Null(pace.BytesPerSecond);
        pace.Add(0, 0);
        Assert.Null(pace.BytesPerSecond);
        pace.Add(1000, 1000);
        Assert.Equal(1000, pace.BytesPerSecond);
        Assert.Null(pace.Left(10_000));
        for (var second = 2; second <= 6; second++) pace.Add(second * 1000, second <= 3 ? second * 1000 : 3000 + (second - 3) * 100);
        // The fast start is no longer counted.
        Assert.Equal(100, pace.BytesPerSecond);
        Assert.Equal(TimeSpan.FromSeconds(67), pace.Left(10_000));
        Assert.Null(pace.Left(3300));
    }

    [Theory]
    [InlineData(0.2, "剩 1 秒")]
    [InlineData(59, "剩 59 秒")]
    [InlineData(61, "剩 1 分 1 秒")]
    [InlineData(3725, "剩 1 小時 2 分")]
    public void TheTimeLeftIsSaidInTheUnitsThatMatter(double seconds, string said) => Assert.Equal(said, TransferPace.Remaining(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void AmountsAndShares()
    {
        Assert.Equal("1.5 KB / 6 MB", TransferPace.Amount(1536, 6L * 1024 * 1024));
        Assert.Equal("1 KB/秒", TransferPace.Speed(1024.9));
        Assert.Equal((0, 50, 100), (TransferPace.Percent(5, 0), TransferPace.Percent(1, 2), TransferPace.Percent(3, 2)));
    }
}
