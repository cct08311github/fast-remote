using FastRemote.WindowsCheck;
using Xunit;

namespace FastRemote.Tests;

public sealed class ReleasePairTests : IDisposable
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private readonly string _root = Directory.CreateTempSubdirectory("fastremote").FullName;

    public ReleasePairTests()
    {
        foreach (var kind in new[] { "trial", "release" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, kind, "FastRemote")).FullName;
            File.WriteAllText(Path.Combine(folder, "FastRemote.exe"), kind);
            File.WriteAllText(Path.Combine(folder, "library.dll"), "original");
        }
        ReleasePair.Check(_root, Commit, "21", record: true);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_download_has_to_be_the_recorded_build_of_the_same_commit()
    {
        ReleasePair.Check(_root, Commit, "21", record: false);
        Assert.Throws<IOException>(() => ReleasePair.Check(_root, Commit, "21", record: true));
        Assert.Throws<InvalidDataException>(() => ReleasePair.Check(_root, new string('1', 40), "21", record: false));
        Assert.Throws<InvalidDataException>(() => ReleasePair.Check(_root, Commit, "22", record: false));
        Assert.Throws<InvalidDataException>(() => ReleasePair.Check(_root, "", "21", record: false));
        Assert.Throws<InvalidDataException>(() => ReleasePair.Check(_root, Commit, "", record: false));
    }

    [Fact]
    public void A_relative_output_folder_keeps_both_program_hashes_in_the_report()
    {
        var logs = new List<string>();
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, _root);
        ReleasePair.Check(relative, Commit, "21", record: false, logs.Add);
        Assert.Contains(logs, line => line.StartsWith("trial FastRemote.exe sha256 ", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.StartsWith("release FastRemote.exe sha256 ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_directory_link_is_not_part_of_a_build(bool replaceFolder)
    {
        var folder = Path.Combine(_root, "trial", "FastRemote");
        var link = replaceFolder ? folder : Path.Combine(folder, "linked");
        var target = Path.Combine(_root, "separate");
        if (replaceFolder) Directory.Move(folder, target);
        else Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(link, target);
        Assert.Throws<InvalidDataException>(() => ReleasePair.Check(_root, Commit, "21", record: false));
    }

    [Theory]
    [InlineData("trial", "extra.txt", false)]
    [InlineData("release", "extra.txt", false)]
    [InlineData("trial", "pair.sha256", false)]
    [InlineData("trial", "spare", true)]
    [InlineData("release", "spare", true)]
    public void Anything_else_at_the_upload_root_is_rejected_before_recording_and_after_download(string kind, string name, bool folder)
    {
        var extra = Path.Combine(_root, kind, name);
        if (folder) Directory.CreateDirectory(extra);
        else File.WriteAllText(extra, "extra");
        Assert.Throws<InvalidDataException>(() => ReleasePair.Check(_root, Commit, "21", record: false));
        File.Delete(Path.Combine(_root, "release", "pair.sha256"));
        Assert.Throws<InvalidDataException>(() => ReleasePair.Check(_root, Commit, "21", record: true));
        Assert.False(File.Exists(Path.Combine(_root, "release", "pair.sha256")));
    }

    [Theory]
    [InlineData("trial", "FastRemote.exe")]
    [InlineData("release", "FastRemote.exe")]
    [InlineData("trial", "library.dll")]
    [InlineData("release", "library.dll")]
    [InlineData("release", "extra.txt")]
    public void Changes_to_either_package_are_rejected(string kind, string file)
    {
        File.WriteAllText(Path.Combine(_root, kind, "FastRemote", file), "changed");
        Assert.Throws<InvalidDataException>(() => ReleasePair.Check(_root, Commit, "21", record: false));
    }
}
