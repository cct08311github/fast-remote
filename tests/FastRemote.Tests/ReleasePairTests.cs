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
