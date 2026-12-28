using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class ContainerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private string Records => Path.Combine(_folder, "containers");

    private static List<string> Ownerless(Containers containers)
    {
        var names = new List<string>();
        foreach (var record in containers.Ownerless())
        {
            using (record) names.Add(record.Name);
        }
        return names;
    }

    private string Put(string name)
    {
        Directory.CreateDirectory(Records);
        var path = Path.Combine(Records, name);
        File.WriteAllText(path, "");
        return path;
    }

    [Theory]
    [InlineData("S-1-15-2-1-2-3-4-5-6-7", true)]
    [InlineData("S-1-15-2-4294967295-0", true)]
    [InlineData("S-1-15-2-1", false)]
    [InlineData("S-1-15-2-2", false)]
    [InlineData("S-1-15-2-12345", false)]
    [InlineData("S-1-15-2", false)]
    [InlineData("S-1-15-2-", false)]
    [InlineData("S-1-15-2-1-", false)]
    [InlineData("S-1-15-2--1", false)]
    [InlineData("S-1-15-2-1-x", false)]
    [InlineData("S-1-15-2-1-+2", false)]
    [InlineData("S-1-15-2-1- 2", false)]
    [InlineData("S-1-15-2-1-4294967296", false)]
    [InlineData("S-1-15-2-1-2-3-4-5-6-7-8-9-10-11-12-13-14-15", false)]
    [InlineData("S-1-15-3-1-2", false)]
    [InlineData("S-1-5-21-1-2-3-1001", false)]
    [InlineData("S-1-1-0", false)]
    [InlineData("s-1-15-2-1-2", false)]
    [InlineData("", false)]
    public void OnlyTheSidOfOneContainerPasses(string sid, bool passes) => Assert.Equal(passes, Containers.IsConnectionSid(sid));

    [Fact]
    public void ANewNameHasThirtyTwoHexCharactersAndDoesNotRepeat()
    {
        var names = Enumerable.Range(0, 1000).Select(_ => Containers.NewName()).ToList();
        Assert.All(names, name => Assert.Matches(@"^fastremote\.conn\.[0-9a-f]{32}$", name));
        Assert.All(names, name => Assert.True(new Containers(_folder).IsName(name)));
        Assert.All(names, name => Assert.True(name.Length <= 64));
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Fact]
    public void TheTestNamesNeedASelfTest()
    {
        var product = new Containers(_folder);
        Assert.Throws<InvalidOperationException>(() => product.TestName(1));
        Assert.False(product.IsName("fastremote.test.loopback.1"));
        Assert.Throws<ArgumentException>(() => product.Take("fastremote.test.loopback.1"));

        var selfTest = new Containers(_folder, isSelfTest: true);
        Assert.Equal(["fastremote.test.loopback.1", "fastremote.test.loopback.8"], [selfTest.TestName(1), selfTest.TestName(8)]);
        Assert.All(Enumerable.Range(1, 8), number => Assert.True(selfTest.IsName(selfTest.TestName(number))));
        Assert.Throws<ArgumentOutOfRangeException>(() => selfTest.TestName(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => selfTest.TestName(9));
        Assert.All(["fastremote.test.loopback.0", "fastremote.test.loopback.9", "fastremote.test.loopback.10", "fastremote.test.loopback."],
            name => Assert.False(selfTest.IsName(name)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("fastremote.conn.")]
    [InlineData("fastremote.conn.0123456789abcdef0123456789abcde")]
    [InlineData("fastremote.conn.0123456789abcdef0123456789abcdef0")]
    [InlineData("fastremote.conn.0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("fastremote.conn.0123456789abcdef0123456789abcdeg")]
    [InlineData("fastremote.conn.0123456789abcdef0123456789abcdef.txt")]
    [InlineData("Fastremote.conn.0123456789abcdef0123456789abcdef")]
    [InlineData("../fastremote.conn.0123456789abcdef0123456789abcdef")]
    [InlineData("fastremote.conn./../../0123456789abcdef012345678")]
    [InlineData(@"fastremote.conn.\..\..\0123456789abcdef012345678")]
    public void OtherNamesAreRefused(string name)
    {
        var containers = new Containers(_folder, isSelfTest: true);
        Assert.False(containers.IsName(name));
        Assert.Throws<ArgumentException>(() => containers.Take(name));
    }

    [Fact]
    public void ARecordThatIsHeldHasAnOwner()
    {
        var containers = new Containers(_folder);
        var name = Containers.NewName();
        using var record = containers.Take(name);
        Assert.Equal(name, record.Name);
        Assert.True(File.Exists(Path.Combine(Records, name)));
        Assert.Empty(Ownerless(containers));
        Assert.Empty(Ownerless(new Containers(_folder)));
        Assert.Throws<IOException>(() => containers.Take(name));
    }

    [Fact]
    public void ARecordThatWasLetGoCanBeCleanedByOneAtATime()
    {
        var containers = new Containers(_folder);
        var name = Containers.NewName();
        containers.Take(name).Dispose();

        using var found = containers.Ownerless().GetEnumerator();
        Assert.True(found.MoveNext());
        Assert.Equal(name, found.Current.Name);
        Assert.Empty(Ownerless(new Containers(_folder)));
        Assert.True(found.Current.Remove());
        Assert.False(File.Exists(Path.Combine(Records, name)));
        Assert.Empty(Ownerless(containers));
    }

    [Fact]
    public void ARemovedRecordIsGoneAndAKeptOneStays()
    {
        var containers = new Containers(_folder);
        var (gone, kept) = (containers.Take(Containers.NewName()), containers.Take(Containers.NewName()));
        Assert.True(gone.Remove());
        kept.Dispose();
        Assert.Equal([kept.Name], Ownerless(containers));
    }

    [Fact]
    public void NothingElseIsTouched()
    {
        var containers = new Containers(_folder);
        string[] others = [Put("notes.txt"), Put("fastremote.conn.1234"), Put("fastremote.test.loopback.1")];
        // A folder with the name of a record.
        var folder = Directory.CreateDirectory(Path.Combine(Records, Containers.NewName())).FullName;
        foreach (var record in containers.Ownerless()) record.Remove();
        Assert.All(others, path => Assert.True(File.Exists(path)));
        Assert.True(Directory.Exists(folder));
        // The self-tests clean their own as well.
        Assert.Equal(["fastremote.test.loopback.1"], Ownerless(new Containers(_folder, isSelfTest: true)));
    }

    [Fact]
    public void LinksAreNotFollowed()
    {
        var containers = new Containers(_folder);
        var target = Path.Combine(_folder, "someone-elses.txt");
        File.WriteAllText(target, "kept");
        Directory.CreateDirectory(Records);
        var link = Path.Combine(Records, Containers.NewName());
        // Windows lets a normal user make a link only in developer mode.
        try { File.CreateSymbolicLink(link, target); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { Assert.Skip("No links can be made here."); }
        Assert.Empty(Ownerless(containers));
        Assert.True(File.Exists(link));
        Assert.Equal("kept", File.ReadAllText(target));
    }

    [Fact]
    public void AFolderOfRecordsThatIsALinkIsNotUsed()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_folder, "elsewhere")).FullName;
        var name = Containers.NewName();
        File.WriteAllText(Path.Combine(elsewhere, name), "");
        try { Directory.CreateSymbolicLink(Records, elsewhere); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { Assert.Skip("No links can be made here."); }
        var containers = new Containers(_folder);
        Assert.Empty(Ownerless(containers));
        Assert.Throws<IOException>(() => containers.Take(Containers.NewName()));
        Assert.Equal([name], Directory.GetFiles(elsewhere).Select(Path.GetFileName));
    }

    [Fact]
    public void WithoutAFolderThereIsNothingToClean() => Assert.Empty(Ownerless(new Containers(Path.Combine(_folder, "none"))));
}
