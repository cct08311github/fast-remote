using FastRemote.Core;
using FastRemote.Rdp;
using Xunit;

namespace FastRemote.Tests;

public sealed class DriveSelectionTests
{
    private sealed class Drives(params string[] names) : IDriveList
    {
        public int Count => names.Length;
        public string Name(int index) => names[index];
        public bool[] Shared { get; } = names.Select(_ => true).ToArray();
        public List<(int, bool)> Changes { get; } = [];
        public bool IgnoreClear { get; init; }
        public bool IgnoreSelect { get; init; }
        public bool Swap { get; init; }
        public bool AddsAnother { get; init; }
        public void Set(int index, bool selected)
        {
            Changes.Add((index, selected));
            if (selected ? !IgnoreSelect : !IgnoreClear) Shared[index] = selected;
            if (selected && Swap) names[index] = "Z:";
            if (selected && AddsAnother) Shared[0] = true;
        }
        public bool Get(int index) => Shared[index];
    }

    [Fact]
    public void StartsWithNothingAndSelectsOnlyTheseLetters()
    {
        var list = new Drives("D:", "c", "X:\\", "Q:");
        DriveSelection.Apply(list, "CX");
        Assert.Equal([false, true, true, false], list.Shared);
        Assert.Equal([(0, false), (1, false), (2, false), (3, false), (1, true), (2, true)], list.Changes);
        DriveSelection.Apply(list, "");
        Assert.All(list.Shared, Assert.False);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("c")]
    [InlineData("CD:")]
    [InlineData("C,C")]
    [InlineData("DC")]
    [InlineData("DD")]
    [InlineData("Ｃ")]
    [InlineData("C\0")]
    public void OnlyAnOrderedSetOfAsciiLetters(string selection)
    {
        var list = new Drives("C:", "D:");
        Assert.Throws<InvalidDataException>(() => DriveSelection.Apply(list, selection));
        Assert.Empty(list.Changes);
    }

    [Theory]
    [InlineData("D")]
    [InlineData("c:")]
    [InlineData("C:folder")]
    [InlineData("D:\\file")]
    [InlineData("")]
    [InlineData("Ｄ:")]
    [InlineData("*")]
    public void MissingAmbiguousOrUnrecognizedDrivesStopBeforeAnyoneIsSelected(string other)
    {
        var list = new Drives("C:", other);
        Assert.Throws<InvalidDataException>(() => DriveSelection.Apply(list, "CX"));
        Assert.DoesNotContain(list.Changes, c => c.Item2);
    }

    [Theory]
    [InlineData("", "NoDrives")]
    [InlineData("X:", "Unavailable")]
    [InlineData("X:/sample", "NameFormat")]
    [InlineData("\0", "NameAllNull")]
    [InlineData("X:\0", "Unavailable")]
    [InlineData("Z:\\\0\0", "Unavailable")]
    [InlineData("３:\0", "NamePaddedRoot")]
    [InlineData("D\0", "NamePadded")]
    [InlineData("D:\0Z:\0", "NamePadded")]
    [InlineData("D:\\sub\0", "NamePadded")]
    [InlineData("sample\0", "NamePadded")]
    [InlineData("Z:\0text", "NameInnerNull")]
    [InlineData("X: ", "NameSpaced")]
    [InlineData("sample (X:)", "NameEndsWithDrive")]
    [InlineData("(X:) sample", "NameStartsWithDrive")]
    [InlineData("X: sample", "NameDriveAndLabel")]
    [InlineData(@"X:\sample", "NameDriveAndPath")]
    [InlineData(@"\\sample", "NameNetwork")]
    [InlineData("sample", "NameNoColon")]
    public void TheWindowsCheckCanExplainAStopWithoutLoggingTheDevice(string name, string expected)
    {
        var list = name.Length == 0 ? new Drives() : new Drives(name);
        var error = Assert.Throws<InvalidDataException>(() => DriveSelection.Apply(list, "C"));
        var cause = Assert.IsType<DriveError>(error.InnerException);
        Assert.Equal(expected, cause.Step.ToString());
        Assert.Equal(0, cause.Result);
        if (name.Length > 0) Assert.DoesNotContain(name, error.ToString());
        Assert.DoesNotContain(list.Changes, c => c.Item2);
    }

    [Fact]
    public void AWindowsRootMayEndInNullPaddingButMustStillBeUnique()
    {
        var list = new Drives("D:\0", "c:\\\0\0", "X:" + new string('\0', 257));
        DriveSelection.Apply(list, "CX");
        Assert.Equal([false, true, true], list.Shared);
        DriveSelection.Apply(list, "");
        Assert.All(list.Shared, Assert.False);
        var duplicate = new Drives("C:", "c:\\\0");
        Assert.Throws<InvalidDataException>(() => DriveSelection.Apply(duplicate, "C"));
        Assert.DoesNotContain(duplicate.Changes, c => c.Item2);
    }

    [Fact]
    public void AChangedListOrDisagreementStopsTheConnection()
    {
        foreach (var list in new[] { new Drives("C", "D") { IgnoreClear = true }, new Drives("C", "D") { IgnoreSelect = true },
            new Drives("C", "D") { Swap = true }, new Drives("C", "D") { AddsAnother = true } })
            Assert.Throws<InvalidDataException>(() => DriveSelection.Apply(list, "D"));
    }

    [Fact]
    public void NoPartialSetIfTheControlCannotNameEveryDrive()
    {
        var many = new Drives(Enumerable.Repeat("D:", 27).ToArray());
        Assert.Throws<InvalidDataException>(() => DriveSelection.Apply(many, "D"));
        Assert.Empty(many.Changes);
        foreach (var name in new[] { "c", "C:\\folder", "CD", "x\0", "" })
        {
            var list = new Drives("C:", name);
            Assert.Throws<InvalidDataException>(() => DriveSelection.Apply(list, "C"));
            Assert.DoesNotContain(list.Changes, c => c.Item2);
        }
    }

    [Fact]
    public void SettingsAreReadAtSendTimeAndOnlyNamedLettersAreShown()
    {
        var group = new Group { Id = Guid.NewGuid(), Name = "A", Options = new() { Drives = "CD" } };
        var host = Sample.Host("one", "one.test", group.Id);
        var all = new Inventory { Groups = [group], Hosts = [host] };
        var wire = new ConnectionSettings { Host = host.Address };
        Assert.Equal("CD", wire.With(all.SettingsToSend(host)).Drives);
        var less = all.WithHostOptions(host.Id, [o => o with { Drives = "D" }]);
        Assert.Equal("D", wire.With(less.SettingsToSend(host)).Drives);
        Assert.Equal("", wire.With((all with { Hosts = [] }).SettingsToSend(host)).Drives);
        Assert.Equal("其他分享：無　　磁碟分享：C:、D:", SettingText.Sharing(false, false, false, false, "CD"));
        Assert.Equal("其他分享：剪貼簿　　磁碟分享：D:", SettingText.Sharing(true, false, false, false, "D"));
    }
}
