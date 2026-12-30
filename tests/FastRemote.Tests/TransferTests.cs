using System.Security.Cryptography;
using System.Text;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>That no transfer writes outside of the chosen folder or takes what was there with it, whatever happens.</summary>
public sealed class TransferTests : IDisposable
{
    private readonly string _outer = Directory.CreateTempSubdirectory("fastremote").FullName;
    private readonly string _local;
    private readonly FakeFiles _server = new();
    private static readonly CancellationToken None = CancellationToken.None;

    public TransferTests()
    {
        _local = Directory.CreateDirectory(Path.Combine(_outer, "chosen")).FullName;
        _server.Folder("/srv");
    }

    public void Dispose() => Directory.Delete(_outer, true);

    private string At(string name) => Path.Combine(_local, name);

    private static byte[] Some(int length, int seed = 1)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>Everything below the folder of the test, so that nothing can have been made elsewhere unseen.</summary>
    private string[] Everything() =>
    [
        .. new DirectoryInfo(_outer).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Select(entry => Path.GetRelativePath(_outer, entry.FullName) + (entry is FileInfo { LinkTarget: null } file ? ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file.FullName))) : ""))
            .Order(StringComparer.Ordinal),
    ];

    private void NoPartAnywhere()
    {
        Assert.DoesNotContain(Everything(), name => name.Contains(".part"));
        Assert.DoesNotContain(_server.Nodes.Keys, name => name.Contains(".part"));
    }

    private async Task<RemoteItem[]> Picked(params string[] paths)
    {
        var items = new List<RemoteItem>();
        foreach (var path in paths) items.Add((await _server.Find(path, None))!);
        return [.. items];
    }

    private async Task<TransferPlan> Download(params string[] paths) => await TransferPlan.Download(_server, await Picked(paths), _local, None);

    private Task<TransferPlan> Upload(params string[] names) => TransferPlan.Upload(_server, [.. names.Select(At)], "/srv", None);

    private async Task<Transfer> Ran(TransferPlan plan)
    {
        var transfer = new Transfer(plan);
        await transfer.Run(_server, None);
        return transfer;
    }

    private static FileState[] States(Transfer transfer) => [.. transfer.Files.Select(file => file.Status.State)];

    private static void All(TransferPlan plan, Choice choice)
    {
        foreach (var file in plan.Files) plan.Decide(file, choice);
    }

    private void Tree()
    {
        _server.File("/srv/tree/a.bin", Some(10_000));
        _server.File("/srv/tree/empty", []);
        _server.File("/srv/tree/深/b.txt", Text("b"));
        _server.Folder("/srv/tree/none");
    }

    [Fact]
    public async Task ATreeComesDownAsItIsAndPlanningChangedNothing()
    {
        Tree();
        var before = Everything();
        var plan = await Download("/srv/tree");
        Assert.Equal(before, Everything());
        Assert.Empty(_server.Changes);
        Assert.Equal(10_001, plan.TotalBytes);

        var transfer = await Ran(plan);
        Assert.All(transfer.Files, file => Assert.Equal(new FileStatus(FileState.Done), file.Status));
        Assert.Equal(0, _server.Open);
        Assert.Equal(Some(10_000), File.ReadAllBytes(At("tree/a.bin")));
        Assert.Empty(File.ReadAllBytes(At("tree/empty")));
        Assert.Equal("b", File.ReadAllText(At("tree/深/b.txt")));
        Assert.True(Directory.Exists(At("tree/none")));
        Assert.Equal(FakeFiles.Then, File.GetLastWriteTimeUtc(At("tree/a.bin")));
        Assert.Equal((10_001, 10_001), (transfer.DoneBytes, transfer.TotalBytes));
        Assert.Empty(_server.Changes);
        NoPartAnywhere();
    }

    private void LocalTree()
    {
        Directory.CreateDirectory(At("tree/深"));
        Directory.CreateDirectory(At("tree/none"));
        File.WriteAllBytes(At("tree/a.bin"), Some(10_000));
        File.WriteAllBytes(At("tree/empty"), []);
        File.WriteAllText(At("tree/深/b.txt"), "b");
    }

    [Fact]
    public async Task ATreeGoesUpAsItIsAndPlanningChangedNothing()
    {
        LocalTree();
        var before = Everything();
        var plan = await Upload("tree");
        Assert.Empty(_server.Changes);
        var transfer = await Ran(plan);
        Assert.All(transfer.Files, file => Assert.Equal(new FileStatus(FileState.Done), file.Status));
        Assert.Equal(Some(10_000), _server.Bytes("/srv/tree/a.bin"));
        Assert.Equal(420, _server.Nodes["/srv/tree/a.bin"].Mode);
        Assert.Equal("b", Encoding.UTF8.GetString(_server.Bytes("/srv/tree/深/b.txt")));
        Assert.Equal(RemoteKind.Folder, _server.Nodes["/srv/tree/none"].Kind);
        Assert.Equal(before, Everything());
        NoPartAnywhere();
    }

    [Fact]
    public async Task WhileTheContentGoesUpOnlyTheOwnerCanReadIt()
    {
        File.WriteAllBytes(At("secret"), Some(10_000));
        var modes = new List<int>();
        _server.Meanwhile = (what, path) =>
        {
            if (what == "write") modes.Add(_server.Nodes[path].Mode);
        };
        await Ran(await Upload("secret"));
        Assert.NotEmpty(modes);
        Assert.All(modes, mode => Assert.Equal(384, mode));
    }

    [Fact]
    public async Task NamesThatAServerMakesUpStayInsideOfTheChosenFolder()
    {
        _server.Folder("/srv/bad");
        string[] names = ["../x", "a/b", "..\\x", "C:\\x", "x:ads", "CON", "a\0b", "..", ".", "", "/etc/passwd", "n\uFFFDn", "tab\there"];
        // What a tree in memory can hold is in it; the rest is only said by the listing.
        bool Real(string name) => !name.Contains('/') && name is not ("" or "." or "..");
        _server.Lies["/srv/bad"] = [.. names.Where(name => !Real(name)).Select(name => new RemoteItem(name, "/srv/bad/" + name, RemoteKind.File, 1, FakeFiles.Then, 420, 0, 0))];
        _server.Lies["/srv/bad"].Add(new("..", "/srv/bad/..", RemoteKind.Folder, 0, FakeFiles.Then, 493, 0, 0));
        foreach (var name in names.Where(Real))
            _server.File("/srv/bad/" + name, Text("x"));
        var sentinel = Path.Combine(_outer, "x");
        File.WriteAllText(sentinel, "mine");

        var plan = await Download("/srv/bad");
        await Ran(plan);

        Assert.Equal("mine", File.ReadAllText(sentinel));
        Assert.Equal(["chosen", "x"], Directory.GetFileSystemEntries(_outer).Select(Path.GetFileName).Order());
        Assert.Equal(["bad"], Directory.GetFileSystemEntries(_local).Select(Path.GetFileName));
        Assert.Empty(Directory.GetDirectories(At("bad")));
        Assert.Equal([".._x", "C__x", "_CON", "tab_here", "x_ads"], Directory.GetFiles(At("bad")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(plan.LeftOut.Count >= 8);
    }

    /// <summary>A link that cannot be made must not look like a check that passed.</summary>
    private static void Symlink(string path, string target, bool folder = false)
    {
        try
        {
            if (folder) Directory.CreateSymbolicLink(path, target);
            else File.CreateSymbolicLink(path, target);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            Assert.Fail($"This check needs symbolic links, which cannot be made here: {problem.Message}");
        }
    }

    /// <summary>Loses the connection at every step in turn, and then goes on with a new one.</summary>
    private async Task AtEveryStep(Func<Task<TransferPlan>> plan, Func<byte[]> target, byte[] old, byte[] wanted, Action reset, params string[] covered)
    {
        var lostAt = new HashSet<string>();
        _server.Meanwhile = (what, _) => { if (_server.Steps + 1 == _server.LoseAt) lostAt.Add(what); };
        for (var at = 1; ; at++)
        {
            Assert.True(at < 500);
            reset();
            var made = await plan();
            All(made, Choice.Replace);
            var transfer = new Transfer(made);
            _server.LoseAt = _server.Steps + at;
            await transfer.Run(_server, None);
            var lost = _server.Gone;
            var now = target();
            Assert.True(now.AsSpan().SequenceEqual(old) || now.AsSpan().SequenceEqual(wanted), $"Neither old nor new after step {at}.");
            if (!lost)
            {
                Assert.Equal([FileState.Done], States(transfer));
                Assert.Equal(wanted, now);
                // It got to the end after losses, and these were among the places of the losses.
                Assert.True(at > 1);
                Assert.Superset(covered.ToHashSet(), lostAt);
                return;
            }
            Assert.Equal([FileState.Interrupted], States(transfer));
            Assert.Equal(old, now);
            _server.Reconnect();
            await transfer.Run(_server, None);
            Assert.Equal([FileState.Done], States(transfer));
            Assert.Equal(wanted, target());
            NoPartAnywhere();
        }
    }

    [Fact]
    public async Task AFileHereSurvivesALossAtEveryStep()
    {
        byte[] old = Text("what was here"), wanted = Some(150_000);
        _server.File("/srv/f", wanted);
        await AtEveryStep(() => Download("/srv/f"), () => File.ReadAllBytes(At("f")), old, wanted, () => File.WriteAllBytes(At("f"), old), "open", "read");
    }

    [Fact]
    public async Task AFileOnTheServerSurvivesALossAtEveryStep()
    {
        byte[] old = Text("what was there"), wanted = Some(150_000);
        File.WriteAllBytes(At("f"), wanted);
        await AtEveryStep(() => Upload("f"), () => _server.Bytes("/srv/f"), old, wanted, () => _server.File("/srv/f", old), "create", "created", "write", "chmod", "replace");
    }

    [Fact]
    public async Task GoingOnDownDoesNotFetchTheFirstPartAgain()
    {
        var content = Some(600_000);
        _server.File("/srv/big", content);
        var transfer = new Transfer(await Download("/srv/big"));
        _server.Meanwhile = (what, _) => { if (what == "read" && _server.Sent >= 400_000) _server.Gone = true; };
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Interrupted], States(transfer));
        Assert.False(File.Exists(At("big")));
        Assert.Equal(400_000, transfer.DoneBytes, 70_000d);

        _server.Meanwhile = null;
        _server.Reconnect();
        await transfer.Run(_server, None);
        Assert.Equal(content, File.ReadAllBytes(At("big")));
        // The whole file once, and the last 64 KiB that were compared.
        Assert.InRange(_server.Sent, 600_000, 600_000 + 65_536);
        Assert.Equal(600_000, transfer.DoneBytes);
    }

    [Fact]
    public async Task GoingOnUpDoesNotSendTheFirstPartAgain()
    {
        var content = Some(600_000);
        File.WriteAllBytes(At("big"), content);
        var transfer = new Transfer(await Upload("big"));
        _server.Meanwhile = (what, _) => { if (what == "write" && _server.Received >= 400_000) _server.Gone = true; };
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Interrupted], States(transfer));
        Assert.False(_server.Nodes.ContainsKey("/srv/big"));

        _server.Meanwhile = null;
        _server.Reconnect();
        await transfer.Run(_server, None);
        Assert.Equal(content, _server.Bytes("/srv/big"));
        Assert.Equal(600_000, _server.Received);
        // Only what was there is read back to be compared.
        Assert.InRange(_server.Sent, 1, 400_000 + 65_536);
        Assert.Equal(600_000, transfer.DoneBytes);
        NoPartAnywhere();
    }

    [Fact]
    public async Task AHoleLeftFarBeforeTheEndIsFoundAndTheUploadStartsOver()
    {
        const int Length = 3 << 20;
        File.WriteAllBytes(At("big"), Some(Length));
        var transfer = new Transfer(await Upload("big"));
        _server.Meanwhile = (what, _) => { if (what == "write" && _server.Received >= 5 << 19) _server.Gone = true; };
        await transfer.Run(_server, None);
        _server.Meanwhile = null;
        _server.Reconnect();
        // As after a server that writes out of order: one block is missing, and what follows it is there.
        var part = _server.Nodes.Single(node => node.Key.EndsWith(".part", StringComparison.Ordinal)).Value;
        part.Data.AsSpan(part.Data.Length - (1 << 20), 32_768).Clear();
        _server.Received = 0;
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Done], States(transfer));
        Assert.Equal(Some(Length), _server.Bytes("/srv/big"));
        Assert.Equal(Length, _server.Received);
        NoPartAnywhere();
    }

    private async Task<Transfer> InterruptedDownload()
    {
        _server.File("/srv/big", Some(300_000));
        var transfer = new Transfer(await Download("/srv/big"));
        _server.Meanwhile = (what, _) => { if (what == "read" && _server.Sent >= 200_000) _server.Gone = true; };
        await transfer.Run(_server, None);
        _server.Meanwhile = null;
        _server.Reconnect();
        _server.Sent = 0;
        return transfer;
    }

    [Theory]
    [InlineData(300_000, true)] // Another content with another time.
    [InlineData(300_000, false)] // The same time, so only the last bytes can tell.
    [InlineData(100_000, false)] // Shorter than what is here.
    public async Task AChangedSourceIsFetchedFromTheStart(int length, bool newTime)
    {
        var transfer = await InterruptedDownload();
        var node = _server.Nodes["/srv/big"];
        node.Data = Some(length, 2);
        if (newTime) node.Modified = node.Modified.AddMinutes(1);
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Done], States(transfer));
        Assert.Equal(node.Data, File.ReadAllBytes(At("big")));
        Assert.Equal(length, transfer.TotalBytes);
        NoPartAnywhere();
    }

    [Fact]
    public async Task ASourceThatHasGrownIsFetchedAgain()
    {
        var transfer = await InterruptedDownload();
        var node = _server.Nodes["/srv/big"];
        // Also written anew before the end, which the last bytes cannot tell.
        node.Data = [.. Some(1000, 4), .. node.Data.AsSpan(1000), .. Some(1000, 3)];
        node.Modified = node.Modified.AddMinutes(1);
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Done], States(transfer));
        Assert.Equal(node.Data, File.ReadAllBytes(At("big")));
        Assert.True(_server.Sent >= 301_000);
        NoPartAnywhere();
    }

    [Fact]
    public async Task AChangedLocalSourceGoesUpFromTheStart()
    {
        File.WriteAllBytes(At("big"), Some(300_000));
        var transfer = new Transfer(await Upload("big"));
        _server.Meanwhile = (what, _) => { if (what == "write" && _server.Received >= 200_000) _server.Gone = true; };
        await transfer.Run(_server, None);
        File.WriteAllBytes(At("big"), Some(300_000, 2));
        File.SetLastWriteTimeUtc(At("big"), FakeFiles.Then.AddDays(1));
        _server.Meanwhile = null;
        _server.Reconnect();
        await transfer.Run(_server, None);
        Assert.Equal(Some(300_000, 2), _server.Bytes("/srv/big"));
        NoPartAnywhere();
    }

    [Fact]
    public async Task AnUnfinishedFileHereThatWasChangedIsNotGoneOnWith()
    {
        var transfer = await InterruptedDownload();
        var part = Directory.GetFiles(_local, "*.part").Single();
        using (var stream = new FileStream(part, FileMode.Open, FileAccess.Write))
        {
            stream.Seek(-10, SeekOrigin.End);
            stream.Write(new byte[10]);
        }
        await transfer.Run(_server, None);
        Assert.Equal(Some(300_000), File.ReadAllBytes(At("big")));
        Assert.True(_server.Sent >= 300_000);
        NoPartAnywhere();
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("removed")]
    [InlineData("bigger")]
    public async Task AnUnfinishedFileThereThatWasChangedIsNotGoneOnWith(string how)
    {
        File.WriteAllBytes(At("big"), Some(300_000));
        var transfer = new Transfer(await Upload("big"));
        _server.Meanwhile = (what, _) => { if (what == "write" && _server.Received >= 200_000) _server.Gone = true; };
        await transfer.Run(_server, None);
        _server.Meanwhile = null;
        _server.Reconnect();
        var part = _server.Nodes.Keys.Single(path => path.EndsWith(".part", StringComparison.Ordinal));
        if (how == "changed") _server.Nodes[part].Data[^1]++;
        if (how == "removed") _server.Nodes.Remove(part);
        if (how == "bigger") _server.Nodes[part].Data = Some(300_001);
        _server.Received = 0;
        await transfer.Run(_server, None);
        Assert.Equal(Some(300_000), _server.Bytes("/srv/big"));
        Assert.Equal(300_000, _server.Received);
        NoPartAnywhere();
    }

    [Fact]
    public async Task ALocalSourceThatBecomesALinkIsNotSent()
    {
        File.WriteAllText(At("f"), "f");
        File.WriteAllText(Path.Combine(_outer, "private"), "private");
        var plan = await Upload("f");
        File.Delete(At("f"));
        Symlink(At("f"), Path.Combine(_outer, "private"));
        var transfer = await Ran(plan);
        Assert.Equal([FileState.Failed], States(transfer));
        Assert.Equal(0, _server.Received);
    }

    [Fact]
    public async Task TheUnfinishedFileOfALongNameHasANameThatFits()
    {
        var name = new string('中', 83) + ".txt";
        File.WriteAllText(At(name), "x");
        var parts = new List<string>();
        _server.Meanwhile = (what, path) => { if (what == "create") parts.Add(RemotePath.Name(path)); };
        var transfer = await Ran(await Upload(name));
        Assert.Equal([FileState.Done], States(transfer));
        var part = Assert.Single(parts);
        Assert.True(Encoding.UTF8.GetByteCount(part) <= 255);
        Assert.Matches("^\\.中+\\.[0-9a-f]{8}\\.part$", part);
    }

    [Theory]
    [InlineData("shrinks")]
    [InlineData("rewritten")]
    public async Task ASourceThatChangesWhileItComesDownIsNotKept(string how)
    {
        _server.File("/srv/f", Some(100_000));
        File.WriteAllText(At("f"), "old");
        var plan = await Download("/srv/f");
        All(plan, Choice.Replace);
        _server.Meanwhile = (what, path) =>
        {
            if (what != "read" || _server.Sent < 50_000) return;
            var node = _server.Nodes["/srv/f"];
            if (how == "shrinks") node.Data = Some(60_000);
            else node.Modified = FakeFiles.Then.AddSeconds(5);
        };
        var transfer = await Ran(plan);
        Assert.Equal(new FileStatus(FileState.Failed, "傳輸期間檔案被改過"), transfer.Files[0].Status);
        Assert.Equal("old", File.ReadAllText(At("f")));
        NoPartAnywhere();
    }

    [Fact]
    public async Task ASourceThatGrowsWhileItComesDownIsCutAtItsSizeAndSaidSo()
    {
        var content = Some(100_000);
        _server.File("/srv/f", content);
        _server.Meanwhile = (what, _) =>
        {
            if (what == "read" && _server.Sent == 0) _server.Nodes["/srv/f"].Data = [.. content, .. Some(5000, 2)];
        };
        var transfer = await Ran(await Download("/srv/f"));
        Assert.Equal(new FileStatus(FileState.Done, "傳輸期間檔案變大，內容只到開始時的大小"), transfer.Files[0].Status);
        Assert.Equal(content, File.ReadAllBytes(At("f")));
    }

    [Fact]
    public async Task AnEmptyFileThatGetsContentBeforeItIsReadComesWholeAndNothingIsSaid()
    {
        var node = _server.File("/srv/f", []);
        _server.Meanwhile = (what, _) => { if (what == "open") node.Data = Some(5000); };
        var transfer = await Ran(await Download("/srv/f"));
        Assert.Equal(new FileStatus(FileState.Done), transfer.Files[0].Status);
        Assert.Equal(Some(5000), File.ReadAllBytes(At("f")));
    }

    [Fact]
    public async Task ASourceThatGrowsDoesNotTakeThePlaceOfAWholeFile()
    {
        var content = Some(100_000);
        _server.File("/srv/f", content);
        File.WriteAllText(At("f"), "old");
        var plan = await Download("/srv/f");
        All(plan, Choice.Replace);
        _server.Meanwhile = (what, _) =>
        {
            if (what == "read" && _server.Sent == 0) _server.Nodes["/srv/f"].Data = [.. content, .. Some(5000, 2)];
        };
        var transfer = await Ran(plan);
        Assert.Equal(new FileStatus(FileState.Failed, "傳輸期間檔案被改過"), transfer.Files[0].Status);
        Assert.Equal("old", File.ReadAllText(At("f")));
        NoPartAnywhere();
    }

    /// <summary>Two local files of one name, going into a folder whose listing is cut and does not show what is taken.</summary>
    private async Task<TransferPlan> TwoOfOneNameIntoACutFolder(int taken)
    {
        foreach (var folder in (string[])["a", "b"])
        {
            Directory.CreateDirectory(At(folder));
            File.WriteAllText(At($"{folder}/f.txt"), folder);
        }
        _server.Folder("/srv");
        _server.Cut.Add("/srv");
        // They appear after the listing, so that only asking for a name finds them.
        _server.Meanwhile = (what, _) =>
        {
            if (what != "find") return;
            for (var number = 2; number < 2 + taken; number++) _server.File($"/srv/f ({number}).txt", Text("theirs"));
            _server.Meanwhile = null;
        };
        return await Upload("a/f.txt", "b/f.txt");
    }

    [Theory]
    [InlineData(0, "/srv/f (2).txt")]
    [InlineData(1, "/srv/f (3).txt")]
    [InlineData(99, "/srv/f (101).txt")]
    [InlineData(100, null)]
    public async Task ASecondNameInACutFolderIsAskedForBeforeItIsPlanned(int taken, string? to)
    {
        var plan = await TwoOfOneNameIntoACutFolder(taken);
        if (to is null)
        {
            Assert.Single(plan.Files);
            Assert.Equal("主機上找不到可用的名稱", Assert.Single(plan.LeftOut).Reason);
            return;
        }
        Assert.Equal(["/srv/f.txt", to], plan.Files.Select(file => file.To));
        Assert.All(plan.Files, file => Assert.Null(file.Conflict));
        var transfer = await Ran(plan);
        Assert.Equal([FileState.Done, FileState.Done], States(transfer));
        Assert.Equal(Text("b"), _server.Bytes(to));
        if (taken > 0) Assert.Equal(Text("theirs"), _server.Bytes("/srv/f (2).txt"));
    }

    [Fact]
    public async Task ASecondNameThatIsTakenAfterThePlanGivesWayToTheNextOne()
    {
        var plan = await TwoOfOneNameIntoACutFolder(0);
        _server.File("/srv/f (2).txt", Text("theirs"));
        var transfer = await Ran(plan);
        Assert.Equal([FileState.Done, FileState.Done], States(transfer));
        Assert.Equal("/srv/f (3).txt", plan.Files[1].To);
        Assert.Equal(Text("b"), _server.Bytes("/srv/f (3).txt"));
        Assert.Equal(Text("theirs"), _server.Bytes("/srv/f (2).txt"));
    }

    [Theory]
    [InlineData(100, "Done")]
    [InlineData(20_000, "Failed")]
    public async Task AServerThatDoesNotKeepToTheSizeItSaid(long claims, string state)
    {
        _server.File("/srv/f", Some(10_000)).Claims = claims;
        var transfer = await Ran(await Download("/srv/f"));
        Assert.Equal(Enum.Parse<FileState>(state), transfer.Files[0].Status.State);
        if (claims == 100) Assert.Equal(Some(10_000)[..100], File.ReadAllBytes(At("f")));
        else Assert.False(File.Exists(At("f")));
        NoPartAnywhere();
    }

    [Fact]
    public async Task AFileWhoseSizeNobodyKnowsIsReadToItsEndButNotWithoutLimit()
    {
        _server.File("/srv/proc", Text("12 345\n")).Claims = 0;
        _server.File("/srv/zero", []).Endless = true;
        var transfer = await Ran(await Download("/srv/proc", "/srv/zero"));
        Assert.Equal([FileState.Done, FileState.Failed], States(transfer));
        Assert.Equal("12 345\n", File.ReadAllText(At("proc")));
        Assert.False(File.Exists(At("zero")));
        Assert.InRange(_server.Sent, 64 << 20, (64 << 20) + 100);
        NoPartAnywhere();
    }

    [Fact]
    public async Task ALocalSourceThatChangesWhileItGoesUpIsNotKeptThere()
    {
        File.WriteAllBytes(At("f"), Some(100_000));
        _server.File("/srv/f", Text("old"));
        var plan = await Upload("f");
        All(plan, Choice.Replace);
        var changed = false;
        _server.Meanwhile = (what, _) =>
        {
            if (what != "write" || changed) return;
            changed = true;
            using var more = new FileStream(At("f"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            more.Write(Some(100));
        };
        var transfer = await Ran(plan);
        Assert.Equal(new FileStatus(FileState.Failed, "傳輸期間檔案被改過"), transfer.Files[0].Status);
        Assert.Equal(Text("old"), _server.Bytes("/srv/f"));
        Assert.Equal(100_000, _server.Received);
        NoPartAnywhere();
    }

    [Fact]
    public async Task NothingIsReplacedUnlessThePersonSaidSo()
    {
        _server.File("/srv/f", Text("new"));
        _server.File("/srv/up", Text("old"));
        File.WriteAllText(At("f"), "old");
        File.WriteAllText(At("up"), "new");
        var down = await Ran(await Download("/srv/f"));
        var up = await Ran(await Upload("up"));
        Assert.Equal([FileState.Skipped], States(down));
        Assert.Equal([FileState.Skipped], States(up));
        Assert.Equal("old", File.ReadAllText(At("f")));
        Assert.Equal(Text("old"), _server.Bytes("/srv/up"));
    }

    [Theory]
    [InlineData("bigger")]
    [InlineData("later")]
    [InlineData("gone")]
    public async Task ATargetHereThatChangedAfterTheQuestionIsNotReplaced(string how)
    {
        _server.File("/srv/f", Text("new"));
        File.WriteAllText(At("f"), "old");
        var plan = await Download("/srv/f");
        All(plan, Choice.Replace);
        if (how == "bigger") File.WriteAllText(At("f"), "older");
        if (how == "later") File.SetLastWriteTimeUtc(At("f"), FakeFiles.Then);
        if (how == "gone") File.Delete(At("f"));
        var before = Everything();
        var transfer = await Ran(plan);
        Assert.Equal(new FileStatus(FileState.Failed, "原本的檔案已經改變，沒有覆寫"), transfer.Files[0].Status);
        Assert.Equal(before, Everything());
    }

    [Theory]
    [InlineData("before")]
    [InlineData("during")]
    public async Task ATargetThereThatChangedAfterTheQuestionIsNotReplaced(string when)
    {
        File.WriteAllBytes(At("f"), Some(10_000));
        _server.File("/srv/f", Text("old"));
        var plan = await Upload("f");
        All(plan, Choice.Replace);
        if (when == "before") _server.Nodes["/srv/f"].Data = Text("older");
        else _server.Meanwhile = (what, _) => { if (what == "write") _server.Nodes["/srv/f"].Data = Text("older"); };
        var transfer = await Ran(plan);
        Assert.Equal(new FileStatus(FileState.Failed, "原本的檔案已經改變，沒有覆寫"), transfer.Files[0].Status);
        Assert.Equal(Text("older"), _server.Bytes("/srv/f"));
        NoPartAnywhere();
    }

    [Fact]
    public async Task AFileThatAppearsMeanwhileIsNotReplaced()
    {
        _server.File("/srv/f", Some(10_000));
        File.WriteAllBytes(At("up"), Some(10_000));
        var down = await Download("/srv/f");
        var up = await Upload("up");
        _server.Meanwhile = (what, _) =>
        {
            if (what == "read") File.WriteAllText(At("f"), "mine");
            if (what == "write") _server.File("/srv/up", Text("theirs"));
        };
        var first = await Ran(down);
        var second = await Ran(up);
        Assert.Equal(new FileStatus(FileState.Failed, "同名檔案剛剛出現"), first.Files[0].Status);
        Assert.Equal(new FileStatus(FileState.Failed, "同名檔案剛剛出現"), second.Files[0].Status);
        Assert.Equal("mine", File.ReadAllText(At("f")));
        Assert.Equal(Text("theirs"), _server.Bytes("/srv/up"));
        NoPartAnywhere();
    }

    [Fact]
    public async Task AReplacedFileKeepsItsModeAndOwner()
    {
        File.WriteAllText(At("f"), "new");
        var node = _server.File("/srv/f", Text("old"));
        (node.Mode, node.Owner, node.Group) = (384, 5, 6);
        var plan = await Upload("f");
        All(plan, Choice.Replace);
        var transfer = await Ran(plan);
        Assert.Equal([FileState.Done], States(transfer));
        var now = _server.Nodes["/srv/f"];
        Assert.Equal((384, 5, 6, "new"), (now.Mode, now.Owner, now.Group, Encoding.UTF8.GetString(now.Data)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenTheOwnerCannotBeKeptNothingIsReplaced(bool refuses)
    {
        File.WriteAllText(At("f"), "new");
        _server.File("/srv/f", Text("old")).Owner = 5;
        (_server.CannotChown, _server.SaysChownAndDoesNot) = (refuses, !refuses);
        var plan = await Upload("f");
        All(plan, Choice.Replace);
        var transfer = await Ran(plan);
        Assert.Equal(new FileStatus(FileState.Failed, "會改變這個檔案的擁有者，所以沒有覆寫"), transfer.Files[0].Status);
        Assert.Equal(Text("old"), _server.Bytes("/srv/f"));
        Assert.Equal(0, _server.Received);
        NoPartAnywhere();
    }

    [Fact]
    public async Task AServerThatCannotReplaceInOneStepKeepsTheOldFile()
    {
        File.WriteAllText(At("f"), "new");
        _server.File("/srv/f", Text("old"));
        _server.CannotReplace = true;
        var plan = await Upload("f");
        All(plan, Choice.Replace);
        var transfer = await Ran(plan);
        Assert.Equal(new FileStatus(FileState.Failed, "這台主機不支援安全的覆寫，原本的檔案沒有改"), transfer.Files[0].Status);
        Assert.Equal(Text("old"), _server.Bytes("/srv/f"));
        NoPartAnywhere();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnErrorClosingTheWrittenFileStopsTheRename(bool replace)
    {
        File.WriteAllBytes(At("f"), Some(90_000));
        if (replace) _server.File("/srv/f", Text("old"));
        var plan = await Upload("f");
        All(plan, Choice.Replace);
        _server.FailClose = true;
        var transfer = await Ran(plan);
        Assert.Equal([FileState.Failed], States(transfer));
        Assert.Equal(90_000, _server.Received);
        Assert.DoesNotContain(_server.Changes, change => change.StartsWith("move ", StringComparison.Ordinal));
        if (replace) Assert.Equal(Text("old"), _server.Bytes("/srv/f"));
        else Assert.False(_server.Nodes.ContainsKey("/srv/f"));
        Assert.Equal(0, _server.Open);
        NoPartAnywhere();
    }

    [Fact]
    public async Task WhenTheSourceDisappearsAnUnconfirmedRenameIsStillReported()
    {
        File.WriteAllBytes(At("f"), Some(400));
        _server.LoseAfterRename = true;
        var transfer = await Ran(await Upload("f"));
        Assert.Equal([FileState.Interrupted], States(transfer));
        _server.Reconnect();
        File.Delete(At("f"));
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Failed], States(transfer));
        Assert.Contains("本機找不到", transfer.Files[0].Status.Note);
        Assert.Contains("確認主機上的檔案", transfer.Files[0].Status.Note);
        Assert.Equal(Some(400), _server.Bytes("/srv/f"));
        Assert.Equal(0, _server.Open);
        NoPartAnywhere();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnIdenticalDestinationDoesNotHideAnUnfinishedFile(bool cancelled)
    {
        File.WriteAllBytes(At("f"), Some(800));
        _server.File("/srv/f", Some(800));
        var plan = await Upload("f");
        All(plan, Choice.Replace);
        _server.Meanwhile = (what, _) => { if (what == "replace") _server.Gone = true; };
        var transfer = await Ran(plan);
        Assert.Equal([FileState.Interrupted], States(transfer));
        _server.Reconnect();
        _server.Meanwhile = (what, _) =>
        {
            if (what != "delete") return;
            if (cancelled) throw new OperationCanceledException();
            throw new RemoteFault(RemoteProblem.Denied, "denied");
        };
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Done], States(transfer));
        Assert.Contains("暫存檔未能移除", transfer.Files[0].Status.Note);
        Assert.True(transfer.HasUnfinished);
        Assert.Equal(800, transfer.DoneBytes);
        _server.Meanwhile = null;
        await transfer.Clean(_server);
        Assert.False(transfer.HasUnfinished);
        Assert.Equal(800, transfer.DoneBytes);
        Assert.Equal(Some(800), _server.Bytes("/srv/f"));
        Assert.Equal(0, _server.Open);
        NoPartAnywhere();
    }

    [Fact]
    public async Task AChangedFolderStopsTheRenameAndTheRemovalOfAnotherFile()
    {
        File.WriteAllBytes(At("f"), Some(800));
        _server.Meanwhile = (what, path) =>
        {
            if (what != "close") return;
            _server.File("/elsewhere/" + RemotePath.Name(path), Some(800, 2));
            _server.Link("/srv", "/elsewhere");
        };
        var transfer = await Ran(await Upload("f"));
        Assert.Equal([FileState.Failed], States(transfer));
        Assert.True(transfer.HasUnfinished);
        Assert.False(_server.Nodes.ContainsKey("/elsewhere/f"));
        var other = Assert.Single(_server.Nodes.Keys, path => path.StartsWith("/elsewhere/", StringComparison.Ordinal));
        Assert.Equal(Some(800, 2), _server.Bytes(other));
        Assert.Equal(0, _server.Open);
        _server.Nodes.Remove("/srv");
        _server.Folder("/srv");
        await transfer.Clean(_server);
        Assert.False(transfer.HasUnfinished);
        Assert.Equal(Some(800, 2), _server.Bytes(other));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALossJustAfterTheRenameIsFoundOutByComparing(bool replace)
    {
        File.WriteAllBytes(At("f"), Some(100_000));
        if (replace) _server.File("/srv/f", Text("old"));
        var plan = await Upload("f");
        All(plan, Choice.Replace);
        var transfer = new Transfer(plan);
        _server.LoseAfterRename = true;
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Interrupted], States(transfer));
        _server.Reconnect();
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Done], States(transfer));
        Assert.Equal(Some(100_000), _server.Bytes("/srv/f"));
        Assert.Equal(100_000, transfer.DoneBytes);
        NoPartAnywhere();
    }

    [Fact]
    public async Task KeepingBothGivesAnotherName()
    {
        _server.File("/srv/f.txt", Text("theirs"));
        _server.File("/srv/f (2).txt", Text("second"));
        File.WriteAllText(At("f.txt"), "mine");
        var down = await Download("/srv/f.txt");
        down.Decide(down.Files[0], Choice.KeepBoth);
        down.Decide(down.Files[0], Choice.Skip);
        Assert.Equal(At("f.txt"), down.Files[0].To);
        down.Decide(down.Files[0], Choice.KeepBoth);
        await Ran(down);
        Assert.Equal("mine", File.ReadAllText(At("f.txt")));
        Assert.Equal("theirs", File.ReadAllText(At("f (2).txt")));

        var up = await Upload("f.txt");
        up.Decide(up.Files[0], Choice.KeepBoth);
        Assert.Equal("/srv/f (3).txt", up.Files[0].To);
        await Ran(up);
        Assert.Equal(Text("theirs"), _server.Bytes("/srv/f.txt"));
        Assert.Equal(Text("mine"), _server.Bytes("/srv/f (3).txt"));
    }

    [Fact]
    public async Task NamesThatFallTogetherHereGetNamesOfTheirOwn()
    {
        _server.File("/srv/t/a.txt", Text("1"));
        _server.File("/srv/t/A.txt", Text("2"));
        _server.File("/srv/t/a?", Text("3"));
        _server.File("/srv/t/a_", Text("4"));
        _server.File("/srv/t/D/x", Text("5"));
        _server.File("/srv/t/d/x", Text("6"));
        var plan = await Download("/srv/t");
        var transfer = await Ran(plan);
        Assert.All(transfer.Files, file => Assert.Equal(FileState.Done, file.Status.State));
        var names = Directory.GetFileSystemEntries(At("t")).Select(Path.GetFileName).ToArray();
        Assert.Equal(6, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("4", File.ReadAllText(At("t/a_")));
        Assert.Equal("3", File.ReadAllText(At("t/a_ (2)")));
        Assert.Equal(2, plan.Files.Count(file => file.WasRenamed));
    }

    [Fact]
    public async Task ANameThatDiffersOnlyInCaseIsAConflictHereAndNotThere()
    {
        _server.File("/srv/Name", Text("theirs"));
        File.WriteAllText(At("name"), "mine");
        var down = await Download("/srv/Name");
        Assert.NotNull(down.Files[0].Conflict);
        Assert.Equal(At("name"), down.Files[0].To);
        var up = await Upload("name");
        Assert.Null(up.Files[0].Conflict);
    }

    [Fact]
    public async Task AFolderWhereAFileIsCannotBeReplaced()
    {
        _server.File("/srv/folder/x", Text("x"));
        _server.File("/srv/file", Text("x"));
        File.WriteAllText(At("folder"), "mine");
        Directory.CreateDirectory(At("file"));
        var down = await Download("/srv/folder", "/srv/file");
        Assert.Empty(down.Files);
        Assert.Equal(2, down.LeftOut.Count);
        var up = await Upload("folder", "file");
        Assert.Empty(up.Files);
        Assert.Empty(up.Folders);
        Assert.Equal(2, up.LeftOut.Count);
    }

    [Fact]
    public async Task LinksInATreeAreNotFollowedAndOnlyAPickedLinkToAFileIs()
    {
        _server.File("/elsewhere/secret", Text("secret"));
        _server.File("/srv/t/f", Text("f"));
        _server.Link("/srv/t/tofile", "/elsewhere/secret");
        _server.Link("/srv/t/tofolder", "/elsewhere");
        _server.Link("/srv/pick", "/elsewhere/secret");
        _server.Link("/srv/folder", "/elsewhere");
        _server.Link("/srv/dangling", "/nothing");
        _server.Folder("/srv/pipes");
        _server.Nodes["/srv/pipes/p"] = new(RemoteKind.Other);
        var plan = await Download("/srv/t", "/srv/pick", "/srv/folder", "/srv/dangling", "/srv/pipes");
        Assert.Equal(["/elsewhere/secret", "/srv/t/f"], plan.Files.Select(file => file.From).Order());
        Assert.Equal(At("pick"), plan.Files.Single(file => file.From == "/elsewhere/secret").To);
        Assert.Equal(5, plan.LeftOut.Count);
    }

    [Fact]
    public async Task AFileThatBecomesALinkAfterPlanningIsNotFollowed()
    {
        _server.File("/srv/f", Text("f"));
        var plan = await Download("/srv/f");
        _server.File("/elsewhere", Text("secret"));
        _server.Link("/srv/f", "/elsewhere");
        var transfer = await Ran(plan);
        Assert.Equal([FileState.Failed], States(transfer));
        Assert.False(File.Exists(At("f")));
    }

    [Fact]
    public async Task ALinkOnTheServerIsNeverWrittenThrough()
    {
        _server.File("/elsewhere/victim", Text("victim"));
        _server.Link("/srv/f", "/elsewhere/victim");
        _server.Link("/srv/d", "/elsewhere");
        File.WriteAllText(At("f"), "mine");
        Directory.CreateDirectory(At("d"));
        File.WriteAllText(At("d/victim"), "mine");
        var plan = await Upload("f", "d");
        Assert.Empty(plan.Files);
        Assert.Contains(plan.LeftOut, left => left.Reason == "主機上的同名項目是連結");
        Assert.Equal(2, plan.LeftOut.Count);
    }

    [Theory]
    [InlineData("target")]
    [InlineData("replaced")]
    [InlineData("folder")]
    [InlineData("above")]
    public async Task ALinkThatAppearsAfterPlanningIsNotWrittenThrough(string where)
    {
        _server.File("/elsewhere/victim", Text("victim"));
        _server.Folder("/elsewhere/sub");
        _server.File("/srv/d/sub/victim", Text("old"));
        Directory.CreateDirectory(At("d/sub"));
        File.WriteAllText(At("d/sub/victim"), "mine");
        File.WriteAllText(At("d/sub/new"), "mine");
        var plan = await Upload("d");
        All(plan, Choice.Replace);
        if (where == "target") _server.Link("/srv/d/sub/new", "/elsewhere/victim");
        if (where == "replaced") _server.Link("/srv/d/sub/victim", "/elsewhere/victim");
        if (where == "folder")
        {
            _server.Nodes.Remove("/srv/d/sub/victim");
            _server.Link("/srv/d/sub", "/elsewhere");
        }
        if (where == "above")
        {
            _server.Nodes.Remove("/srv/d/sub/victim");
            _server.Nodes.Remove("/srv/d/sub");
            _server.Link("/srv/d", "/elsewhere");
        }
        var before = Elsewhere();
        var transfer = await Ran(plan);
        Assert.Equal(before, Elsewhere());
        Assert.DoesNotContain(_server.Nodes, node => node.Key.StartsWith("/elsewhere", StringComparison.Ordinal) && _server.Written.Contains(node.Value));
        const string Gone = "主機上的目的資料夾不存在或是連結";
        var done = new FileStatus(FileState.Done);
        FileStatus[] expected = where switch
        {
            "target" => [new(FileState.Failed, "同名檔案剛剛出現"), done],
            "replaced" => [done, new(FileState.Failed, "原本的檔案已經改變，沒有覆寫")],
            _ => [new(FileState.Failed, Gone), new(FileState.Failed, Gone)],
        };
        Assert.Equal(expected, transfer.Files.Select(file => file.Status));
        // The link that was in the way is still that link.
        var link = where switch { "target" => "/srv/d/sub/new", "replaced" => "/srv/d/sub/victim", "folder" => "/srv/d/sub", _ => "/srv/d" };
        Assert.Equal(RemoteKind.Link, _server.Nodes[link].Kind);
        Assert.Equal(where is "folder" or "above" ? "/elsewhere" : "/elsewhere/victim", _server.Nodes[link].LinkTo);
        NoPartAnywhere();
    }

    /// <summary>All there is below /elsewhere, with what it holds.</summary>
    private string[] Elsewhere() =>
    [
        .. _server.Nodes.Where(node => node.Key.StartsWith("/elsewhere", StringComparison.Ordinal)).OrderBy(node => node.Key, StringComparer.Ordinal)
            .Select(node => $"{node.Key} {node.Value.Kind} {node.Value.LinkTo} {node.Value.Mode} {node.Value.Owner} {node.Value.Group} {Convert.ToHexString(node.Value.Data)}"),
    ];

    [Fact]
    public async Task LocalLinksAreNeitherSentNorWrittenThrough()
    {
        var away = Directory.CreateDirectory(Path.Combine(_outer, "away")).FullName;
        File.WriteAllText(Path.Combine(away, "victim"), "victim");
        Directory.CreateDirectory(At("t"));
        Symlink(At("t/folder"), away, folder: true);
        Symlink(At("t/file"), Path.Combine(away, "victim"));
        Symlink(At("t/dangling"), Path.Combine(away, "no"));
        Symlink(At("picked"), Path.Combine(away, "victim"));
        var up = await Upload("t", "picked");
        Assert.Empty(up.Files);
        Assert.Equal(4, up.LeftOut.Count);

        _server.File("/srv/t/folder/victim", Text("theirs"));
        _server.File("/srv/t/file", Text("theirs"));
        _server.File("/srv/t/dangling", Text("theirs"));
        var down = await Download("/srv/t");
        All(down, Choice.Replace);
        await Ran(down);
        Assert.Empty(down.Files);
        Assert.Equal("victim", File.ReadAllText(Path.Combine(away, "victim")));
        Assert.Single(Directory.GetFileSystemEntries(away));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("during")]
    [InlineData("after")]
    public async Task ALocalFolderThatBecomesALinkIsNotWrittenInto(string when)
    {
        var away = Directory.CreateDirectory(Path.Combine(_outer, "away")).FullName;
        _server.File("/srv/t/sub/f", Some(10_000));
        Directory.CreateDirectory(At("t/sub"));
        var plan = await Download("/srv/t");
        var (tried, swapped) = (false, false);
        void Swap()
        {
            if (tried) return;
            tried = true;
            try { Directory.Move(At("t/sub"), Path.Combine(_outer, "kept")); }
            // Windows does not rename a folder while a file in it is open, which is the case during the download.
            catch (Exception problem) when (when == "during" && OperatingSystem.IsWindows() && problem is IOException or UnauthorizedAccessException) { return; }
            Symlink(At("t/sub"), away, folder: true);
            swapped = true;
        }
        var looks = 0;
        if (when == "before") Swap();
        else _server.Meanwhile = (what, path) =>
        {
            // The second look at the source comes when the file is written and closed.
            if (when == "during" ? what == "read" : what == "find" && path == "/srv/t/sub/f" && ++looks == 2) Swap();
        };
        var transfer = await Ran(plan);
        // It must not pass as if it had been tried when it was not.
        Assert.True(tried);
        if (when == "during" && OperatingSystem.IsWindows() && !swapped)
        {
            Assert.Equal(new FileStatus(FileState.Done), transfer.Files[0].Status);
        }
        else
        {
            Assert.True(swapped);
            Assert.NotNull(new DirectoryInfo(At("t/sub")).LinkTarget);
            Assert.Equal(new FileStatus(FileState.Failed, "本機的資料夾是連結"), transfer.Files[0].Status);
        }
        Assert.Empty(Directory.GetFileSystemEntries(away));
    }

    [Fact]
    public async Task OneFailedFileDoesNotStopTheOthers()
    {
        _server.File("/srv/t/a", Text("a"));
        _server.File("/srv/t/b", Text("b"));
        _server.File("/srv/t/c", Text("c"));
        var plan = await Download("/srv/t");
        _server.Denied.Add("/srv/t/b");
        var transfer = await Ran(plan);
        Assert.Equal([FileState.Done, FileState.Failed, FileState.Done], States(transfer));
        Assert.Equal("主機上沒有權限", transfer.Files[1].Status.Note);
    }

    [Fact]
    public async Task ALostConnectionStopsTheRunAndFinishedFilesAreNotDoneAgain()
    {
        _server.File("/srv/t/a", Text("a"));
        _server.File("/srv/t/b", Some(10_000));
        _server.File("/srv/t/c", Text("c"));
        var transfer = new Transfer(await Download("/srv/t"));
        _server.Meanwhile = (what, path) => { if (what == "read" && path == "/srv/t/b") _server.Gone = true; };
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Done, FileState.Interrupted, FileState.Waiting], States(transfer));
        _server.Meanwhile = null;
        _server.Reconnect();
        File.Delete(At("t/a"));
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Done, FileState.Done, FileState.Done], States(transfer));
        Assert.False(File.Exists(At("t/a")));
    }

    [Fact]
    public async Task ACancelInterruptsAndCleaningUpLeavesNoUnfinishedFile()
    {
        _server.File("/srv/f", Some(200_000));
        File.WriteAllBytes(At("up"), Some(200_000));
        var down = new Transfer(await Download("/srv/f"));
        var up = new Transfer(await Upload("up"));
        foreach (var transfer in new[] { down, up })
        {
            using var stop = new CancellationTokenSource();
            var blocks = 0;
            _server.Meanwhile = (what, _) => { if (what is "read" or "write" && ++blocks == 20) stop.Cancel(); };
            await transfer.Run(_server, stop.Token);
            Assert.Equal([FileState.Interrupted], States(transfer));
        }
        _server.Meanwhile = null;
        Assert.Contains(Everything(), name => name.Contains(".part"));
        Assert.Contains(_server.Nodes.Keys, name => name.StartsWith("/srv/.up.", StringComparison.Ordinal) && name.EndsWith(".part", StringComparison.Ordinal));
        // Without a connection only what is here can go, and what is there is remembered.
        await up.Clean(null);
        await down.Clean(null);
        Assert.DoesNotContain(Everything(), name => name.Contains(".part"));
        await up.Clean(_server);
        NoPartAnywhere();
    }

    [Fact]
    public async Task AFullDiskOnTheServerStopsTheWholeRun()
    {
        File.WriteAllText(At("a"), "a");
        File.WriteAllText(At("b"), "b");
        _server.Full = true;
        var transfer = await Ran(await Upload("a", "b"));
        Assert.Equal([FileState.Failed, FileState.Waiting], States(transfer));
        Assert.Equal("磁碟空間不足", transfer.Files[0].Status.Note);
        Assert.NotNull(transfer.Stopped);
        NoPartAnywhere();
    }

    [Fact]
    public async Task AFullDiskHereStopsTheWholeRun()
    {
        _server.File("/srv/a", Text("a"));
        _server.File("/srv/b", Text("b"));
        var transfer = new Transfer(await Download("/srv/a", "/srv/b"))
        {
            BeforeLocalWrite = () => throw new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28),
        };
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Failed, FileState.Waiting], States(transfer));
        Assert.NotNull(transfer.Stopped);
        NoPartAnywhere();
    }

    [Fact]
    public async Task TheMarkOfWhereItCameFromIsSetBeforeTheFileGetsItsName()
    {
        _server.File("/srv/f", Text("f"));
        var seen = new List<string>();
        var transfer = new Transfer(await Download("/srv/f"))
        {
            MarkDownloaded = path =>
            {
                Assert.False(File.Exists(At("f")));
                seen.Add(path);
            },
        };
        await transfer.Run(_server, None);
        Assert.EndsWith(".part", Assert.Single(seen));
        Assert.Equal("[ZoneTransfer]\r\nZoneId=3\r\n", Transfer.Zone);
    }

    [Fact]
    public async Task TooMuchForTheDiskIsRefused()
    {
        _server.File("/srv/a", Text("a")).Claims = long.MaxValue;
        _server.File("/srv/b", Text("b")).Claims = long.MaxValue;
        var items = await Picked("/srv/a", "/srv/b");
        await Assert.ThrowsAsync<PlanRefused>(() => TransferPlan.Download(_server, items, _local, _ => 1000, None));
        Assert.Equal(long.MaxValue, (await TransferPlan.Download(_server, items, _local, _ => null, None)).TotalBytes);
    }

    [Theory]
    [InlineData(64, false)]
    [InlineData(65, true)]
    public async Task ATreeThatIsTooDeepIsRefused(int depth, bool refused)
    {
        var path = "/srv" + string.Concat(Enumerable.Repeat("/d", depth));
        _server.Folder(path);
        var planning = () => Download("/srv/d");
        if (refused) await Assert.ThrowsAsync<PlanRefused>(planning);
        else Assert.Equal(depth, (await planning()).Folders.Count);
        var work = async () => (await FileWork.PrepareDelete(_server, await Picked("/srv/d"), None)).Count;
        if (refused) await Assert.ThrowsAsync<PlanRefused>(work);
        else Assert.Equal(depth, (await work()).Folders);
    }

    [Fact]
    public async Task TooManyEntriesAndACutListingAreRefused()
    {
        _server.Folder("/srv/many");
        _server.Lies["/srv/many"] = [.. Enumerable.Range(0, 200_001).Select(number =>
            new RemoteItem($"{number}", $"/srv/many/{number}", RemoteKind.File, 1, FakeFiles.Then, 420, 0, 0))];
        await Assert.ThrowsAsync<PlanRefused>(() => Download("/srv/many"));
        _server.Folder("/srv/cut");
        _server.Cut.Add("/srv/cut");
        await Assert.ThrowsAsync<PlanRefused>(() => Download("/srv/cut"));
        var cut = await Picked("/srv/cut");
        await Assert.ThrowsAsync<PlanRefused>(() => FileWork.PrepareDelete(_server, cut, None));
    }

    private void Doomed()
    {
        _server.File("/elsewhere/keep", Text("keep"));
        _server.File("/srv/doomed/a", Text("a"));
        _server.File("/srv/doomed/sub/b", Text("b"));
        _server.Link("/srv/doomed/tofolder", "/elsewhere");
        _server.Link("/srv/link", "/elsewhere");
    }

    [Fact]
    public async Task AFileAddedWhileTheQuestionIsOpenIsLeftAlone()
    {
        _server.Folder("/srv/reports");
        var items = await Picked("/srv/reports");
        var removal = await FileWork.PrepareDelete(_server, items, None);
        Assert.Equal(new WorkCount(1, 0), removal.Count);
        _server.File("/srv/reports/new.csv", Text("today"));
        var report = await removal.Delete(None);
        Assert.Empty(_server.Changes);
        Assert.Equal(Text("today"), _server.Bytes("/srv/reports/new.csv"));
        Assert.Contains(report.Failed, item => item.Reason.Contains("重新確認", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ANewRevisionIsNotTheOneConfirmedForRemoval(bool nested, bool sameSize)
    {
        const string FileName = "/srv/reports/one.csv";
        _server.File(FileName, Text("first"));
        var items = await Picked(nested ? "/srv/reports" : FileName);
        var removal = await FileWork.PrepareDelete(_server, items, None);
        Assert.Equal(1, removal.Count.Files);
        var replacement = _server.File(FileName, Text(sameSize ? "later" : "revision"));
        if (sameSize) replacement.Modified = FakeFiles.Then.AddMinutes(1);
        var report = await removal.Delete(None);
        Assert.Empty(_server.Changes);
        Assert.Same(replacement, _server.Nodes[FileName]);
        Assert.Contains(report.Failed, item => item.Reason.Contains("重新確認", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheQuestionCoversOnlyTheNamesThatWereCounted()
    {
        _server.File("/srv/folder/one", [1]);
        var items = await Picked("/srv/folder");
        var removal = await FileWork.PrepareDelete(_server, items, None);
        _server.Nodes.Remove("/srv/folder/one");
        _server.File("/srv/folder/two", [1]);
        var report = await removal.Delete(None);
        Assert.Empty(_server.Changes);
        Assert.Contains(report.Failed, f => f.Path == "/srv/folder/two");
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await removal.Delete(None));
    }

    [Fact]
    public async Task AnUnreadFolderIsNotIncludedWhenAccessComesBack()
    {
        _server.File("/srv/d/closed/note", [1]);
        _server.Denied.Add("/srv/d/closed");
        var removal = await FileWork.PrepareDelete(_server, await Picked("/srv/d"), None);
        Assert.Equal(1, removal.Count.Unread);
        _server.Denied.Clear();
        var result = await removal.Delete(None);
        Assert.Empty(_server.Changes);
        Assert.Contains("確認前無法讀取", Assert.Single(result.Failed).Reason);
    }

    [Fact]
    public async Task AHiddenChildKeepsItsFolderAndExplainsWhy()
    {
        _server.Folder("/srv/d");
        _server.Hidden.Add("/srv/d");
        var removal = await FileWork.PrepareDelete(_server, await Picked("/srv/d"), None);
        Assert.Equal(1, removal.Count.Unread);
        var result = await removal.Delete(None);
        Assert.Empty(_server.Changes);
        Assert.Contains("名稱無法使用", Assert.Single(result.Failed).Reason);
    }

    [Fact]
    public async Task AChildChangedAfterListingIsLeftAlone()
    {
        _server.File("/srv/d/note", [1]);
        var removal = await FileWork.PrepareDelete(_server, await Picked("/srv/d"), None);
        _server.Meanwhile = (action, path) =>
        {
            if (action == "find" && path == "/srv/d/note") _server.File(path, [2, 3]);
        };
        Assert.Single((await removal.Delete(None)).Failed);
        Assert.Empty(_server.Changes);
    }

    [Fact]
    public async Task DeletingRemovesLinksAndNeverWhatTheyLeadTo()
    {
        Doomed();
        var items = await Picked("/srv/doomed", "/srv/link");
        var removal = await FileWork.PrepareDelete(_server, items, None);
        Assert.Equal(new WorkCount(2, 4), removal.Count);
        Assert.Empty(_server.Changes);
        var report = await removal.Delete(None);
        Assert.Equal((2, 4), (report.Folders, report.Files));
        Assert.Empty(report.Failed);
        Assert.Equal(["/", "/elsewhere", "/elsewhere/keep", "/srv"], _server.Nodes.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("/srv/doomed")]
    [InlineData("/srv/doomed/sub")]
    public async Task AFolderThatBecomesALinkAfterCountingIsNotWalked(string folder)
    {
        Doomed();
        _server.File("/elsewhere/a", Text("a"));
        _server.File("/elsewhere/b", Text("b"));
        var items = await Picked("/srv/doomed");
        var removal = await FileWork.PrepareDelete(_server, items, None);
        foreach (var path in _server.Nodes.Keys.Where(path => path.StartsWith(folder + "/", StringComparison.Ordinal)).ToArray()) _server.Nodes.Remove(path);
        _server.Link(folder, "/elsewhere");
        var report = await removal.Delete(None);
        Assert.NotEmpty(report.Failed);
        Assert.DoesNotContain(_server.Changes, change => change.Contains("/elsewhere/", StringComparison.Ordinal));
        Assert.Equal(Text("a"), _server.Bytes("/elsewhere/a"));
        Assert.Equal(Text("b"), _server.Bytes("/elsewhere/b"));
        Assert.True(_server.Nodes.ContainsKey("/elsewhere/keep"));
    }

    [Fact]
    public async Task AFolderThatBecomesALinkWhileItIsDeletedIsNotWalked()
    {
        Doomed();
        _server.File("/elsewhere/a", Text("a"));
        _server.File("/elsewhere/b", Text("b"));
        var items = await Picked("/srv/doomed");
        var removal = await FileWork.PrepareDelete(_server, items, None);
        _server.Meanwhile = (what, path) =>
        {
            if (what != "list" || path != "/srv/doomed/sub") return;
            _server.Nodes.Remove("/srv/doomed/sub/b");
            _server.Link("/srv/doomed/sub", "/elsewhere");
        };
        var report = await removal.Delete(None);
        Assert.True(_server.Nodes.ContainsKey("/elsewhere/keep"));
        Assert.Contains(report.Failed, failed => failed.Reason == "資料夾變成了連結");
        Assert.DoesNotContain(_server.Changes, change => change.Contains("/elsewhere/", StringComparison.Ordinal));
        Assert.Equal(Text("a"), _server.Bytes("/elsewhere/a"));
        Assert.Equal(Text("b"), _server.Bytes("/elsewhere/b"));
    }

    [Fact]
    public async Task DeletingDoesNotFollowNamesThatAServerMakesUp()
    {
        _server.File("/srv/victim", Text("victim"));
        _server.Folder("/srv/bad");
        _server.Lies["/srv/bad"] =
        [
            new("../victim", "/srv/victim", RemoteKind.File, 1, FakeFiles.Then, 420, 0, 0),
            new("x", "/srv/victim", RemoteKind.File, 1, FakeFiles.Then, 420, 0, 0),
        ];
        var removal = await FileWork.PrepareDelete(_server, await Picked("/srv/bad"), None);
        var report = await removal.Delete(None);
        Assert.True(_server.Nodes.ContainsKey("/srv/victim"));
        Assert.Equal(2, report.Failed.Count);
    }

    [Fact]
    public async Task ADeleteSaysWhatFailedAndGoesOnUntilTheConnectionIsLost()
    {
        Doomed();
        var items = await Picked("/srv/doomed");
        _server.Denied.Add("/srv/doomed/a");
        var removal = await FileWork.PrepareDelete(_server, items, None);
        var report = await removal.Delete(None);
        // The folder around what is left is neither tried nor counted, and adds no line of its own.
        Assert.Equal((1, 2), (report.Folders, report.Files));
        Assert.Equal([new LeftOut("/srv/doomed/a", "沒有權限")], report.Failed);
        var again = await FileWork.PrepareDelete(_server, items, None);
        _server.LoseAt = _server.Steps + 1;
        Assert.Equal("連線中斷", (await again.Delete(None)).Stopped);
    }

    [Fact]
    public async Task WhatHasTakenThePlaceOfAPickedItemIsNotDeleted()
    {
        _server.File("/srv/x", Text("x"));
        var items = await Picked("/srv/x");
        var removal = await FileWork.PrepareDelete(_server, items, None);
        _server.Nodes.Remove("/srv/x");
        _server.File("/srv/x/precious", Text("p"));
        var report = await removal.Delete(None);
        Assert.Single(report.Failed);
        Assert.Empty(_server.Changes);
    }

    [Theory]
    [InlineData(420)]
    [InlineData(384)]
    [InlineData(436)]
    public async Task ANewFileGetsTheModeOfTheServersRulesOnlyWhenItIsWhole(int usual)
    {
        const int Length = 200_000;
        File.WriteAllBytes(At("f"), Some(Length));
        _server.UsualMode = usual;
        var transfer = new Transfer(await Upload("f"));
        var checkedSteps = 0;
        _server.Meanwhile = (what, path) =>
        {
            if (what == "write" && _server.Received >= 100_000 && _server.LoseAt == int.MaxValue && checkedSteps >= 0) (_server.Gone, checkedSteps) = (true, -1);
            foreach (var (name, node) in _server.Nodes.Where(node => node.Key.EndsWith(".part", StringComparison.Ordinal)))
                if (what == "write" || node.Data.Length is > 0 and < Length) Assert.Equal(384, node.Mode);
        };
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Interrupted], States(transfer));
        _server.Reconnect();
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Done], States(transfer));
        Assert.Equal(usual, _server.Nodes["/srv/f"].Mode);
        Assert.Equal(0, _server.Open);
    }

    /// <summary>
    /// The unfinished file gives way to a link at every step in turn, in a first try and in one that goes on. What the link
    /// leads to must stay as it was, whatever the run then says.
    /// </summary>
    [Theory]
    [InlineData("empty", false)]
    [InlineData("one", false)]
    [InlineData("start", false)]
    [InlineData("empty", true)]
    [InlineData("one", true)]
    [InlineData("start", true)]
    [InlineData("long", false)]
    [InlineData("long", true)]
    public async Task AnUnfinishedFileThatBecomesALinkNeverChangesWhatItLeadsTo(string victim, bool goingOn)
    {
        var content = Some(200_000);
        File.WriteAllBytes(At("f"), content);
        for (var at = 1; ; at++)
        {
            Assert.True(at < 500);
            var server = new FakeFiles();
            server.Folder("/srv");
            // Include a matching prefix long enough for resuming.
            var size = victim switch { "empty" => 0, "one" => 1, "start" => 60_000, _ => 65_536 };
            var node = server.File("/elsewhere/victim", content[..size]);
            (node.Mode, node.Owner, node.Group) = (416, 7, 8);
            var data = node.Data.ToArray();
            var transfer = new Transfer(await TransferPlan.Upload(server, [At("f")], "/srv", None));
            if (goingOn)
            {
                server.Meanwhile = (what, _) => { if (what == "write" && server.Received >= 100_000) server.Gone = true; };
                await transfer.Run(server, None);
                server.Reconnect();
            }
            var (step, swapped) = (0, false);
            server.Meanwhile = (_, _) =>
            {
                if (++step < at || swapped) return;
                if (server.Nodes.Keys.SingleOrDefault(path => path.EndsWith(".part", StringComparison.Ordinal)) is not { } part) return;
                server.Link(part, "/elsewhere/victim");
                swapped = true;
            };
            await transfer.Run(server, None);
            Assert.True(data.AsSpan().SequenceEqual(node.Data), $"The content changed, step {at}.");
            Assert.Equal((416, 7, 8), (node.Mode, node.Owner, node.Group));
            Assert.DoesNotContain(node, server.Written);
            Assert.DoesNotContain(server.Nodes.Keys, path => path.EndsWith(".part", StringComparison.Ordinal));
            Assert.Equal(0, server.Open);
            if (swapped) continue;
            Assert.True(at > 5);
            Assert.Equal([FileState.Done], States(transfer));
            return;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATargetThatBecomesALinkAtAnyStepNeverChangesWhatItLeadsTo(bool replace)
    {
        File.WriteAllBytes(At("f"), Some(100_000));
        for (var at = 1; ; at++)
        {
            Assert.True(at < 500);
            var server = new FakeFiles();
            server.Folder("/srv");
            if (replace) server.File("/srv/f", Text("old"));
            var node = server.File("/elsewhere/victim", Text("victim"));
            var plan = await TransferPlan.Upload(server, [At("f")], "/srv", None);
            All(plan, Choice.Replace);
            var (step, swapped) = (0, false);
            server.Meanwhile = (_, _) =>
            {
                if (++step != at) return;
                server.Link("/srv/f", "/elsewhere/victim");
                swapped = true;
            };
            await Ran(server, plan);
            Assert.Equal(Text("victim"), node.Data);
            Assert.Equal(420, node.Mode);
            Assert.DoesNotContain(node, server.Written);
            if (swapped) continue;
            Assert.True(at > 5);
            return;
        }
    }

    private static async Task<Transfer> Ran(FakeFiles server, TransferPlan plan)
    {
        var transfer = new Transfer(plan);
        await transfer.Run(server, None);
        return transfer;
    }

    [Fact]
    public async Task AnUnfinishedFileThatIsNotAFileJustBeforeTheRenameIsNotRenamed()
    {
        File.WriteAllBytes(At("f"), Some(10_000));
        _server.File("/elsewhere/victim", Some(10_000));
        var plan = await Upload("f");
        var chmods = 0;
        _server.Meanwhile = (what, path) =>
        {
            // The last thing done on the open file.
            if (what == "chmod" && ++chmods == 1) _server.Link(path, "/elsewhere/victim");
        };
        var transfer = await Ran(plan);
        Assert.Equal(new FileStatus(FileState.Failed, "傳輸期間檔案被改過"), transfer.Files[0].Status);
        Assert.False(_server.Nodes.ContainsKey("/srv/f"));
        NoPartAnywhere();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AResumedUploadSurvivesALossAtEveryStep(bool replace)
    {
        var content = Some(150_000);
        File.WriteAllBytes(At("f"), content);
        var lostAt = new HashSet<string>();
        for (var at = 1; ; at++)
        {
            Assert.True(at < 500);
            _server.Nodes.Remove("/srv/f");
            if (replace) _server.File("/srv/f", Text("old"));
            var plan = await Upload("f");
            All(plan, Choice.Replace);
            var transfer = new Transfer(plan);
            _server.Received = 0;
            _server.Meanwhile = (what, _) => { if (what == "write" && _server.Received >= 100_000) _server.Gone = true; };
            await transfer.Run(_server, None);
            TargetIsWhole();
            _server.Reconnect();
            _server.Meanwhile = (what, _) => { if (_server.Steps + 1 == _server.LoseAt) lostAt.Add(what); };
            _server.LoseAt = _server.Steps + at;
            await transfer.Run(_server, None);
            var lost = _server.Gone;
            if (lost)
            {
                TargetIsWhole();
                _server.Reconnect();
                await transfer.Run(_server, None);
            }
            Assert.Equal([FileState.Done], States(transfer));
            Assert.Equal(content, _server.Bytes("/srv/f"));
            Assert.Equal(0, _server.Open);
            NoPartAnywhere();
            if (lost) continue;
            Assert.Superset(new HashSet<string> { "reopen", "look", "read", "write", "chmod", replace ? "replace" : "movenew" }, lostAt);
            return;
        }

        // At the moment of a loss the target is as it was or complete, never in between.
        void TargetIsWhole()
        {
            if (!_server.Nodes.TryGetValue("/srv/f", out var there)) Assert.False(replace);
            else Assert.True(replace && there.Data.SequenceEqual(Text("old")) || there.Data.SequenceEqual(content));
        }
    }

    [Theory]
    [InlineData(65_535, false)]
    [InlineData(65_536, true)]
    public async Task OnlyAnUnfinishedFileThatIsNotTooShortIsGoneOnWith(int had, bool goesOn)
    {
        File.WriteAllBytes(At("big"), Some(300_000));
        var transfer = new Transfer(await Upload("big"));
        _server.Meanwhile = (what, _) => { if (what == "write" && _server.Received >= 100_000) _server.Gone = true; };
        await transfer.Run(_server, None);
        var part = _server.Nodes.Single(node => node.Key.EndsWith(".part", StringComparison.Ordinal)).Value;
        part.Data = part.Data[..had];
        _server.Meanwhile = null;
        _server.Reconnect();
        _server.Received = 0;
        await transfer.Run(_server, None);
        Assert.Equal(Some(300_000), _server.Bytes("/srv/big"));
        Assert.Equal(goesOn ? 300_000 - had : 300_000, _server.Received);
    }

    [Fact]
    public async Task AnUnfinishedFileThatHadItsLastModeIsPrivateAgainWhenGoneOnWith()
    {
        File.WriteAllBytes(At("f"), Some(100_000));
        var transfer = new Transfer(await Upload("f"));
        _server.Meanwhile = (what, _) => { if (what == "movenew") _server.Gone = true; };
        await transfer.Run(_server, None);
        var part = _server.Nodes.Single(node => node.Key.EndsWith(".part", StringComparison.Ordinal)).Value;
        Assert.Equal(420, part.Mode);
        _server.Reconnect();
        var modes = new List<int>();
        _server.Meanwhile = (what, _) => { if (what == "chmod") modes.Add(part.Mode); };
        _server.Received = 0;
        await transfer.Run(_server, None);
        // Before the first change it has the last mode, and before the second it is private.
        Assert.Equal([420, 384], modes);
        Assert.Equal(0, _server.Received);
        Assert.Equal([FileState.Done], States(transfer));
    }

    [Fact]
    public async Task AnUnfinishedFileThatCannotBeOpenedAgainIsSentAnew()
    {
        File.WriteAllBytes(At("f"), Some(300_000));
        var transfer = new Transfer(await Upload("f"));
        _server.Meanwhile = (what, _) => { if (what == "write" && _server.Received >= 100_000) _server.Gone = true; };
        await transfer.Run(_server, None);
        _server.Meanwhile = null;
        _server.Reconnect();
        (_server.CannotReopen, _server.Received) = (true, 0);
        await transfer.Run(_server, None);
        Assert.Equal([FileState.Done], States(transfer));
        Assert.Equal(300_000, _server.Received);
        NoPartAnywhere();
    }

    [Fact]
    public async Task AFileThatIsThereAlreadyIsSaidBeforeTheContentIsSent()
    {
        File.WriteAllBytes(At("f"), Some(100_000));
        var plan = await Upload("f");
        _server.File("/srv/f", Text("theirs"));
        var transfer = await Ran(plan);
        Assert.Equal(new FileStatus(FileState.Failed, "同名檔案剛剛出現"), transfer.Files[0].Status);
        Assert.Equal(0, _server.Received);
        Assert.Empty(_server.Changes);
    }

    [Theory]
    [InlineData(1, "Done")]
    [InlineData(101, "Failed")]
    public async Task KeepingBothInACutFolderLooksForANameThatIsFree(int taken, string state)
    {
        File.WriteAllText(At("f.txt"), "mine");
        _server.File("/srv/f.txt", Text("theirs"));
        _server.Cut.Add("/srv");
        var plan = await Upload("f.txt");
        plan.Decide(plan.Files[0], Choice.KeepBoth);
        // Names that the listing did not reach.
        for (var number = 2; number < 2 + taken; number++) _server.File($"/srv/f ({number}).txt", Text("theirs"));
        var transfer = await Ran(plan);
        Assert.Equal(Enum.Parse<FileState>(state), transfer.Files[0].Status.State);
        if (state == "Failed")
        {
            Assert.Equal("同名檔案剛剛出現", transfer.Files[0].Status.Note);
            Assert.Equal(0, _server.Received);
            return;
        }
        Assert.Equal("/srv/f (3).txt", plan.Files[0].To);
        Assert.Equal(Text("mine"), _server.Bytes("/srv/f (3).txt"));
        Assert.Equal(Text("theirs"), _server.Bytes("/srv/f (2).txt"));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("during")]
    public async Task AFolderThereThatBecomesALinkIsNotReadFrom(string when)
    {
        _server.File("/srv/t/sub/f", Some(10_000));
        _server.File("/elsewhere/f", Some(10_000));
        var plan = await Download("/srv/t");
        void Swap()
        {
            _server.Nodes.Remove("/srv/t/sub/f");
            _server.Link("/srv/t/sub", "/elsewhere");
        }
        var swapped = false;
        if (when == "before") Swap();
        else _server.Meanwhile = (what, _) =>
        {
            if (what != "read" || swapped) return;
            swapped = true;
            Swap();
        };
        var transfer = await Ran(plan);
        Assert.Equal(new FileStatus(FileState.Failed, "主機上的資料夾變成了連結"), transfer.Files[0].Status);
        Assert.False(File.Exists(At("t/sub/f")));
        NoPartAnywhere();
    }

    [Fact]
    public async Task OnlyWhatWillBeWrittenNeedsRoom()
    {
        _server.File("/srv/f", Some(100));
        _server.File("/srv/g", Some(100));
        File.WriteAllText(At("f"), "old");
        var items = await Picked("/srv/f", "/srv/g");
        // One of the two has a file in its way, and may be skipped.
        var plan = await TransferPlan.Download(_server, items, _local, _ => 150, None);
        plan.RequireRoom();
        All(plan, Choice.Skip);
        plan.RequireRoom();
        // Replacing needs all of its room too.
        All(plan, Choice.Replace);
        Assert.Equal("本機磁碟空間不足，沒有傳輸任何東西。", Assert.Throws<PlanRefused>(plan.RequireRoom).Message);
        await Assert.ThrowsAsync<PlanRefused>(() => TransferPlan.Download(_server, items, _local, _ => 99, None));
        var up = await Upload("f");
        All(up, Choice.Replace);
        up.RequireRoom();
    }

    [Fact]
    public async Task AFileThatIsBiggerThanPlannedNeedsRoomBeforeItIsWritten()
    {
        _server.File("/srv/f", Some(100));
        var plan = await TransferPlan.Download(_server, await Picked("/srv/f"), _local, _ => 1000, None);
        _server.Nodes["/srv/f"].Data = Some(5000);
        var transfer = await Ran(plan);
        Assert.Equal(new FileStatus(FileState.Failed, "磁碟空間不足"), transfer.Files[0].Status);
        Assert.NotNull(transfer.Stopped);
        Assert.Equal(0, _server.Sent);
        NoPartAnywhere();
    }

    [Fact]
    public async Task PathsThatAreTooLongTogetherAreRefused()
    {
        _server.Folder("/srv/long");
        // One string for all, so that the test takes little memory.
        var path = "/srv/long/" + new string('p', 1_000_000);
        _server.Lies["/srv/long"] = [.. Enumerable.Range(0, 65).Select(number => new RemoteItem($"{number}", path, RemoteKind.File, 1, FakeFiles.Then, 420, 0, 0))];
        await Assert.ThrowsAsync<PlanRefused>(() => Download("/srv/long"));
    }

    [Fact]
    public async Task VeryManyNamesThatFallTogetherArePlannedInAFewSeconds()
    {
        _server.Folder("/srv/same");
        _server.Lies["/srv/same"] = [.. Enumerable.Range(0, 20_000).Select(number =>
        {
            var name = string.Concat(Enumerable.Range(0, 15).Select(bit => (number >> bit & 1) == 0 ? '?' : '*'));
            return new RemoteItem(name, "/srv/same/" + name, RemoteKind.File, 1, FakeFiles.Then, 420, 0, 0);
        })];
        var items = await Picked("/srv/same");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var plan = await TransferPlan.Download(_server, items, _local, None);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
        Assert.Equal(20_000, plan.Files.Select(file => file.To).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [InlineData("a.", true, true)]
    [InlineData("a ", true, true)]
    [InlineData("a.txt", true, false)]
    [InlineData("a.", false, false)]
    public void ALocalNameThatWindowsWouldCutShortIsNotSent(string name, bool windows, bool refused) =>
        Assert.Equal(refused ? "名稱結尾有點或空白，Windows 會當成另一個檔案" : null, TransferPlan.RefusedName(name, windows));
}
