using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>What the two panes of the file tab list, how they sort it, and what they take a typed path to mean.</summary>
public sealed class FileListTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    private static readonly CancellationToken None = CancellationToken.None;

    public void Dispose() => Directory.Delete(_folder, true);

    private string At(string name) => Path.Combine(_folder, name);

    private static FileEntry Entry(string name, EntryKind kind = EntryKind.File, long size = 0, int day = 1) =>
        new(name, "/" + name, kind, size, new DateTime(2025, 1, day, 0, 0, 0, DateTimeKind.Utc));

    private static string[] Names(IEnumerable<FileEntry> items) => [.. items.Select(item => item.Name)];

    [Fact]
    public void FoldersStayFirstWhateverTheColumnAndTheDirection()
    {
        FileEntry[] items = [Entry("b", size: 1, day: 3), Entry("z", EntryKind.Folder, day: 1), Entry("A", size: 2, day: 2), Entry("m", EntryKind.Folder, day: 4)];
        Assert.Equal(["m", "z", "A", "b"], Names(FileList.Sort(items, FileColumn.Name, false)));
        Assert.Equal(["z", "m", "b", "A"], Names(FileList.Sort(items, FileColumn.Name, true)));
        Assert.Equal(["m", "z", "b", "A"], Names(FileList.Sort(items, FileColumn.Size, false)));
        Assert.Equal(["z", "m", "A", "b"], Names(FileList.Sort(items, FileColumn.Time, false)));
        Assert.Equal(["m", "z", "b", "A"], Names(FileList.Sort(items, FileColumn.Time, true)));
    }

    [Theory]
    [InlineData(FileColumn.Size)]
    [InlineData(FileColumn.Time)]
    public void EqualSizesAndTimesAreInTheOrderOfTheNamesInBothDirections(FileColumn column)
    {
        FileEntry[] items = [Entry("c"), Entry("a"), Entry("B")];
        Assert.Equal(["a", "B", "c"], Names(FileList.Sort(items, column, false)));
        Assert.Equal(["a", "B", "c"], Names(FileList.Sort(items, column, true)));
        Assert.Equal(["c", "B", "a"], Names(FileList.Sort(items, FileColumn.Name, true)));
    }

    [Fact]
    public void NamesThatDifferOnlyInCaseKeepOneOrder()
    {
        Assert.Equal(["A", "a"], Names(FileList.Sort([Entry("a"), Entry("A")], FileColumn.Name, false)));
        Assert.Equal(["A", "a"], Names(FileList.Sort([Entry("A"), Entry("a")], FileColumn.Name, false)));
    }

    [Fact]
    public void ALocalFolderIsReadWithHiddenFilesAndItsSizes()
    {
        Directory.CreateDirectory(At("sub"));
        File.WriteAllBytes(At(".hidden"), new byte[7]);
        var list = FileList.ReadLocal(_folder, None);
        Assert.Equal((_folder, 0, false), (list.Folder, list.Hidden, list.IsCut));
        var sorted = FileList.Sort(list.Items, FileColumn.Name, false);
        Assert.Equal(["sub", ".hidden"], Names(sorted));
        Assert.Equal((EntryKind.File, 7L, At(".hidden")), (sorted[1].Kind, sorted[1].Size, sorted[1].Path));
        Assert.Throws<DirectoryNotFoundException>(() => FileList.ReadLocal(At("none"), None));
    }

    [Fact]
    public void ALocalLinkIsShownAsALinkAndIsNotFollowed()
    {
        Directory.CreateDirectory(At("real"));
        File.WriteAllText(At("real/inside"), "x");
        try { Directory.CreateSymbolicLink(At("link"), At("real")); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { Assert.Skip("No links can be made here."); }
        Assert.Equal(EntryKind.Link, FileList.ReadLocal(_folder, None).Items.Single(item => item.Name == "link").Kind);
        // One folder, the file in it, and the link as one file.
        Assert.Equal(new WorkCount(1, 2), FileList.CountLocal([At("real"), At("link")], None));
    }

    [Fact]
    public void ADeleteCountsAllThatIsInAFolderAndGivesUpAboveTheLimit()
    {
        Directory.CreateDirectory(At("tree/deep"));
        File.WriteAllText(At("tree/a"), "a");
        File.WriteAllText(At("tree/deep/b"), "b");
        File.WriteAllText(At("lone"), "c");
        Assert.Equal(new WorkCount(2, 3), FileList.CountLocal([At("tree"), At("lone")], None));
        Assert.Equal(new WorkCount(2, 3), FileList.CountLocal([At("tree"), At("lone")], None, most: 5));
        Assert.Null(FileList.CountLocal([At("tree"), At("lone")], None, most: 4));
    }

    [Fact]
    public void TheLimitAndACancelAreSeenWhileAFolderIsBeingRead()
    {
        // A folder that fails the test when it is read further than it has to be.
        IEnumerable<FileSystemInfo> Inside(int most, Action<int>? at = null)
        {
            for (var number = 1; number <= most; number++)
            {
                at?.Invoke(number);
                yield return new FileInfo(At($"{number}"));
            }
            Assert.Fail("The folder is read on.");
        }

        Assert.Null(FileList.CountLocal([_folder], None, 3, _ => Inside(3)));
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => FileList.CountLocal([_folder], stop.Token, 1000,
            _ => Inside(3, number => { if (number == 3) stop.Cancel(); })));
    }

    [Theory]
    [InlineData(4096UL, 1000UL, 0UL, true)]
    [InlineData(4096UL, 1000UL, 255UL, true)]
    [InlineData(4096UL, 1000UL, 256UL, false)]
    [InlineData(0UL, 1000UL, 0UL, false)]
    [InlineData(4096UL, 0UL, 0UL, false)]
    public void ADiskIsFullOnlyWhenTheServerSaysSomethingUsable(ulong blockSize, ulong blocks, ulong available, bool full) =>
        Assert.Equal(full, FileList.IsFullDisk(blockSize, blocks, available));

    [Fact]
    public void ANameOfAServerThatCannotBeSaidBackIsNotUsable()
    {
        RemoteItem Item(string name) => new(name, "/srv/" + name, RemoteKind.File, 5, FakeFiles.Then, 420, 0, 0);
        var list = FileList.From(new RemoteList("/srv", [Item("fine"), Item("bad\uFFFD"), Item("a/b"), Item("..")], 0, false));
        Assert.Equal([true, false, false, false], list.Items.Select(item => item.IsUsable));
        Assert.Equal("/srv/fine", list.Items[0].Remote!.Path);
    }

    [Fact]
    public void WhatIsMissingFromAListIsSaid()
    {
        Assert.Null(FileList.Missing(new("/", [], 0, false)));
        Assert.Equal("2 個項目的名稱無法使用，沒有列出", FileList.Missing(new("/", [], 2, false)));
        Assert.Equal("項目太多，只顯示前 1 個；3 個項目的名稱無法使用，沒有列出", FileList.Missing(new("/", [Entry("a")], 3, true)));
    }

    [Theory]
    [InlineData(-1L, "0 B")]
    [InlineData(999L, "999 B")]
    [InlineData(1024L, "1 KB")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(6L * 1024 * 1024, "6 MB")]
    [InlineData(100L * 1024 * 1024, "100 MB")]
    [InlineData(5000L * 1024 * 1024 * 1024 * 1024, "5000 TB")]
    public void SizesAreShortAndReadable(long bytes, string shown) => Assert.Equal(shown, FileList.Size(bytes));

    [Fact]
    public void ATimeThatNoCalendarHasHereIsLeftOut()
    {
        Assert.Equal("", FileList.Time(DateTime.MinValue));
        Assert.Equal("", FileList.Time(DateTime.MaxValue));
        var utc = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        Assert.Equal(utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), FileList.Time(utc));
    }

    [Fact]
    public void ATypedPathOfThisComputerCanStartFromTheHomeOrTheFolderShown()
    {
        var home = At("home");
        Assert.Equal(home, FileList.LocalTyped("~", _folder, home));
        Assert.Equal(At("home" + Path.DirectorySeparatorChar + "x"), FileList.LocalTyped(" ~/x", _folder, home));
        Assert.Equal(At("sub"), FileList.LocalTyped("sub", _folder, home));
        Assert.Equal(At("sub"), FileList.LocalTyped("sub" + Path.DirectorySeparatorChar, _folder, home));
        var root = Path.GetPathRoot(_folder)!;
        Assert.Equal(root, FileList.LocalTyped(root, _folder, home));
        if (OperatingSystem.IsWindows())
        {
            foreach (var name in new[] { "sub.", "sub ", @"sub.\inner", @"sub \inner" })
            {
                Assert.Null(FileList.LocalTyped(name, _folder, home));
                Assert.Throws<PlanRefused>(() => FileList.ReadLocal(At(name), None));
            }
            Assert.Equal(Path.GetPathRoot(@"\\server\share\"), FileList.LocalTyped(@"\\server\share\", _folder, home));
        }
        else Assert.Equal(At("home/x"), FileList.LocalTyped(" ~/x ", _folder, home));
        Assert.Null(FileList.LocalTyped("  ", _folder, home));
        Assert.Null(FileList.LocalTyped("a\0b", _folder, home));
    }

    [Theory]
    [InlineData("~", "/data/demo")]
    [InlineData("~/x/", "/data/demo/x")]
    [InlineData("logs", "/srv/logs")]
    [InlineData("..", "/srv/..")]
    [InlineData("/", "/")]
    [InlineData(" /var/www// ", "/var/www")]
    [InlineData("", null)]
    [InlineData("a\0b", null)]
    public void ATypedPathOfAServerCanStartFromTheHomeOrTheFolderShown(string typed, string? meant) =>
        Assert.Equal(meant, FileList.RemoteTyped(typed, "/srv", "/data/demo"));
}
