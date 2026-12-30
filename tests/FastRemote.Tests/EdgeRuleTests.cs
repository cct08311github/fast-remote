using FastRemote.Core;
using FastRemote.Terminal;
using Xunit;

namespace FastRemote.Tests;

/// <summary>What happens right at the edges: closing twice, another account, a list that changed, a name that reads otherwise.</summary>
public sealed class EdgeRuleTests
{
    [Theory]
    [InlineData(false, false, false, true, false, CloseStep.Ask)]
    [InlineData(false, false, false, false, false, CloseStep.Close)]
    [InlineData(false, false, false, true, true, CloseStep.Stay)]
    // While the transfers are being stopped no second close cuts that off.
    [InlineData(true, false, false, true, false, CloseStep.Stay)]
    [InlineData(true, false, false, false, false, CloseStep.Stay)]
    [InlineData(true, true, false, true, false, CloseStep.Close)]
    // Windows that shuts down is not held up.
    [InlineData(false, false, true, true, false, CloseStep.Close)]
    [InlineData(true, false, true, true, false, CloseStep.Close)]
    public void ASecondCloseDoesNotCutTheFirstOff(bool isEnding, bool isEnded, bool isShutdown, bool isAnythingOpen, bool isAsking, CloseStep step) =>
        Assert.Equal(step, CloseRule.On(isEnding, isEnded, isShutdown, isAnythingOpen, isAsking));

    [Theory]
    [InlineData(false, null, false, null, true)]
    // The name that the tab of a saved account was asked with says nothing.
    [InlineData(false, null, false, "root", true)]
    [InlineData(false, null, true, null, false)]
    [InlineData(true, "root", false, null, false)]
    [InlineData(true, "root", true, "root", true)]
    [InlineData(true, "root", true, "demo", false)]
    [InlineData(true, "root", true, "Root", false)]
    public void OnlyATabWithTheSameSignInIsGoneTo(bool hasAnother, string? hasUser, bool wantsAnother, string? wantsUser, bool same) =>
        Assert.Equal(same, TabRule.IsSameSignIn(hasAnother, hasUser, wantsAnother, wantsUser));

    [Fact]
    public void AnOpenFileSessionDoesNotMoveWhenDefaultsChange()
    {
        var id = Guid.NewGuid();
        var host = new Host { Id = Guid.NewGuid(), Address = "files.test", Name = "example", Protocol = Protocol.Ssh };
        var session = new SshDestination(host.Address, host.RealPort, "demo", "", id);
        Assert.True(session.Matches(host with { Port = 22 }, id, "demo"));
        Assert.False(session.Matches(host with { Address = "other.test" }, id, "demo"));
        Assert.False(session.Matches(host with { Port = 2222 }, id, "demo"));
        Assert.False(session.Matches(host with { Protocol = Protocol.Rdp, Port = 22 }, id, "demo"));
        Assert.False(session.Matches(host, Guid.NewGuid(), "demo"));
        Assert.False(session.Matches(host, id, "Demo"));
        Assert.False(session.Matches(host, id, null));
        Assert.False(session.Matches(host, null, "demo"));
    }

    private static Snippet Command(string name, string text = "df -h") => new() { Id = Guid.NewGuid(), Name = name, Text = text };

    [Fact]
    public void AChangedListKeepsWhatWasChosenOrChoosesNothing()
    {
        var (a, b) = (Command("a"), Command("b"));
        Snippet?[] before = [a, b, null];
        Assert.Equal(1, Snippet.ChosenAfter(before, 1, [a, b, null]));
        Assert.Equal(0, Snippet.ChosenAfter(before, 1, [b, null]));
        // Gone, or not the same command any more: nothing, and not the first one.
        Assert.Equal(-1, Snippet.ChosenAfter(before, 1, [a, null]));
        Assert.Equal(-1, Snippet.ChosenAfter(before, 1, [a, b with { Text = "reboot" }, null]));
        Assert.Equal(-1, Snippet.ChosenAfter(before, 1, [a, b with { RunNow = true }, null]));
        // The entry that opens the editor stays chosen.
        Assert.Equal(1, Snippet.ChosenAfter(before, 2, [a, null]));
        Assert.Equal(-1, Snippet.ChosenAfter(before, -1, [a, b, null]));
    }

    [Fact]
    public void ACommandThatWasChangedElsewhereIsNotAsItWas()
    {
        var one = Command("a");
        var list = new Inventory { Snippets = [one] };
        Assert.True(list.IsAsItWas(one));
        Assert.False((list with { Snippets = [one with { Text = "reboot" }] }).IsAsItWas(one));
        Assert.False((list with { Snippets = [] }).IsAsItWas(one));
    }

    [Theory]
    [InlineData(@"C:\demo\report.txt", false)]
    [InlineData("/data/demo/./..", false)]
    [InlineData(@"C:\demo\report.", true)]
    [InlineData(@"C:\demo\old \report.txt", true)]
    [InlineData("/data/demo./report", true)]
    public void ANameThatWindowsWouldShortenIsFoundAnywhereInAPath(string path, bool loses) => Assert.Equal(loses, FileNames.AnyLosesItsEnd(path));

    [Fact]
    public void APathThatIsLeftAsItWasShownMeansTheRealOne()
    {
        const string Real = "report\u202etxt.exe";
        Assert.Equal(Real, FileNames.Meant(FileNames.Shown(Real), Real));
        Assert.Equal("other", FileNames.Meant("other", Real));
        Assert.NotEqual(Real, FileNames.Shown(Real));
    }

    [Fact]
    public async Task WhatCannotBeReadIsSaidWithTheNumberToDelete()
    {
        var server = new FakeFiles();
        server.File("/srv/d/a", [1]);
        server.Folder("/srv/d/closed");
        server.Denied.Add("/srv/d/closed");
        var items = (await server.List("/srv", default)).Items;
        var count = (await FileWork.PrepareDelete(server, items, default)).Count;
        Assert.NotNull(count);
        Assert.Equal(1, count.Unread);
        Assert.StartsWith("至少 ", count.Amount);
        Assert.Contains("另有 1 個項目讀不到", count.Warning);
        Assert.Null(new WorkCount(1, 2).Warning);
        Assert.Equal("1 個資料夾、2 個檔案", new WorkCount(1, 2).Amount);
    }

    [Fact]
    public void WhereAnUnfinishedFileCanBeLeftDependsOnTheDirection()
    {
        Assert.Contains("這台電腦上", FileList.LeftUnfinished(Direction.Download));
        Assert.Contains("主機上", FileList.LeftUnfinished(Direction.Upload));
    }

    [Fact]
    public void AWideCharacterThatCannotWrapBelowTheScrollingPartLeavesNoMark()
    {
        static Screen Show(string at)
        {
            var screen = new Screen(10, 3, _ => { });
            new Parser(screen).Take(System.Text.Encoding.UTF8.GetBytes($"\e[1;2r\e[{at};1H123456789中"));
            return screen;
        }

        var below = Show("3");
        Assert.Equal(' ', below.Line(2)[9].Text);
        Assert.False(below.IsWrapped(2));
        // Where it does go on, the place that was left is marked as none of the text.
        var inside = Show("1");
        Assert.Equal(Cell.Filler, inside.Line(0)[9].Text);
        Assert.True(inside.IsWrapped(0));
    }

    [Theory]
    [InlineData("reboot", false)]
    [InlineData("reboot\n", true)]
    [InlineData("reboot\r", true)]
    [InlineData("reboot\r\n", true)]
    [InlineData("reboot\u2028", true)]
    [InlineData("a\nb", true)]
    public void TextWithAnyLineEndRuns(string text, bool ends) => Assert.Equal(ends, Paste.EndsALine(text));

    [Theory]
    [InlineData("uptime\n", "uptime")]
    [InlineData("uptime\r", "uptime")]
    [InlineData("uptime\r\n\r\n", "uptime")]
    [InlineData("uptime\f", "uptime")]
    [InlineData("uptime\u0085", "uptime")]
    [InlineData("uptime\u2028", "uptime")]
    [InlineData("uptime\u2029", "uptime")]
    [InlineData("uptime\n\a", "uptime")]
    [InlineData("cd /srv\r\nls\n", "cd /srv\nls")]
    public void ASavedCommandNeverEndsWithALineEndHoweverItWasMade(string written, string kept)
    {
        var snippet = Command("a", written);
        Assert.Equal(kept, snippet.Text);
        Assert.Equal(kept, (snippet with { Text = written }).Text);
    }

    [Theory]
    [InlineData(0, false, false, null)]
    [InlineData(0, true, false, "資源回收筒")]
    [InlineData(-1, false, false, "資源回收筒")]
    [InlineData(0, false, true, "沒有刪除")]
    [InlineData(-1, true, true, "沒有刪除")]
    public void TheReportDistinguishesAnAbsentItemFromOneThatRemains(int result, bool aborted, bool isThere, string? words)
    {
        var answer = FileWork.RecycleResult(result, aborted, isThere);
        if (words is null) Assert.Null(answer);
        else Assert.Contains(words, answer);
    }

    [Fact]
    public void APathThroughALinkedFolderIsFound()
    {
        var location = new DirectoryInfo(AppContext.BaseDirectory);
        var path = location.Root.FullName;
        foreach (var name in location.FullName[path.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = new DirectoryInfo(Path.Combine(path, name));
            path = next.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? next.FullName;
        }
        var root = Path.Combine(path, "linked-" + Guid.NewGuid().ToString("N"));
        try
        {
            var real = Directory.CreateDirectory(Path.Combine(root, "real", "sub")).FullName;
            File.WriteAllText(Path.Combine(real, "file"), "made up");
            var link = Path.Combine(root, "link");
            try { Directory.CreateSymbolicLink(link, Path.Combine(root, "real")); }
            catch (Exception problem) when (OperatingSystem.IsWindows() &&
                problem is UnauthorizedAccessException or IOException { HResult: unchecked((int)0x80070522) })
            {
                Assert.Fail("Windows did not allow this account to create a link. The link check could not run.");
            }
            Assert.False(FileWork.IsThroughLink(Path.Combine(real, "file")));
            Assert.True(FileWork.IsThroughLink(Path.Combine(link, "sub")));
            Assert.True(FileWork.IsThroughLink(Path.Combine(link, "sub", "file")));
            // The link itself goes the way it always did.
            Assert.False(FileWork.IsThroughLink(link));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ASmallerWindowInTheOtherScreenMovesTheSavedCursorOfTheMainOne()
    {
        static (string, int) After(params int[] rows)
        {
            var screen = new Screen(20, 6, _ => { });
            var parser = new Parser(screen);
            parser.Take("1\r\n2\r\n3\r\n4\r\n5\r\n6\e[?1049h"u8);
            foreach (var count in rows) screen.Resize(20, count);
            screen.Resize(20, 6);
            parser.Take("\e[?1049lX"u8);
            var lines = Enumerable.Range(0, screen.Rows).Select(r => string.Concat(screen.Line(r).ToArray().Select(c => char.ConvertFromUtf32(c.Text))).TrimEnd());
            return (string.Join('|', lines), screen.CursorRow);
        }

        Assert.Equal(After(2), After(4, 2));
        Assert.Equal(("5|6X||||", 1), After(4, 2));
    }
}
