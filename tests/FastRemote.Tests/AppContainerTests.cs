using FastRemote.Core;
using FastRemote.Rdp;
using Xunit;

namespace FastRemote.Tests;

public sealed class AppContainerTests : IDisposable
{
    private const string Sid = "S-1-15-2-1-2-3-4-5-6-7";
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private Containers Containers => new(_folder);
    private string Record(string name) => Path.Combine(_folder, "containers", name);

    /// <summary>Says what was asked of Windows, and whether the record was there and held at that moment.</summary>
    private sealed class Fake(AppContainerTests test) : IContainerProfiles
    {
        public List<string> Calls { get; } = [];
        public bool CreateFails, TextFails, DeleteFails, IsThere;

        private void Note(string what, string name) => Calls.Add($"{what}, record {(!File.Exists(test.Record(name)) ? "none" : test.Containers.Ownerless().Any(Let) ? "free" : "held")}");

        private static bool Let(ContainerRecord record)
        {
            record.Dispose();
            return true;
        }

        public nint Create(string name)
        {
            Note("create", name);
            if (IsThere) throw new ContainerException(ContainerFailure.Profile, unchecked((int)0x800700B7), "made up");
            return CreateFails ? throw new ContainerException(ContainerFailure.Profile, 5, "made up") : 7;
        }

        public string Text(nint sid) => TextFails ? throw new ContainerException(ContainerFailure.Token, 5, "made up") : Sid;
        public bool Delete(string name)
        {
            Note("delete", name);
            return !DeleteFails;
        }

        public void Free(nint sid) => Calls.Add($"free {sid}");
    }

    [Fact]
    public void TheCapabilitiesAreTheTwoOfTheNetwork() => Assert.Equal(["S-1-15-3-1", "S-1-15-3-3"], AppContainer.Capabilities);

    [Fact]
    public void TheRecordComesFirstAndGoesLast()
    {
        var windows = new Fake(this);
        var name = Containers.NewName();
        var container = AppContainer.Create(Containers, name, windows);
        Assert.Equal((name, (nint)7, Sid), (container.Name, container.Sid, container.SidText));
        Assert.True(File.Exists(Record(name)));
        Assert.Empty(Containers.Ownerless());

        container.Dispose();
        container.Dispose();
        container.Keep();
        Assert.Equal(["create, record held", "free 7", "delete, record held"], windows.Calls);
        Assert.False(File.Exists(Record(name)));
    }

    [Fact]
    public void AProfileThatCannotBeDeletedKeepsItsRecord()
    {
        var windows = new Fake(this) { DeleteFails = true };
        var name = Containers.NewName();
        AppContainer.Create(Containers, name, windows).Dispose();
        var left = Assert.Single(Containers.Ownerless().ToList());
        Assert.Equal(name, left.Name);
        left.Dispose();
    }

    [Fact]
    public void AContainerThatIsKeptStaysWithItsRecord()
    {
        var windows = new Fake(this);
        var name = Containers.NewName();
        var container = AppContainer.Create(Containers, name, windows);
        container.Keep();
        container.Dispose();
        Assert.Equal(["create, record held", "free 7"], windows.Calls);
        var left = Assert.Single(Containers.Ownerless().ToList());
        left.Dispose();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void AFailedStartOfAContainerLeavesNothingWithoutARecord(bool afterTheProfile, bool canDelete)
    {
        var windows = new Fake(this) { CreateFails = !afterTheProfile, TextFails = afterTheProfile, DeleteFails = !canDelete };
        var name = Containers.NewName();
        var failed = Assert.Throws<ContainerException>(() => AppContainer.Create(Containers, name, windows));
        Assert.Equal(afterTheProfile ? ContainerFailure.Token : ContainerFailure.Profile, failed.Failure);
        Assert.Equal(afterTheProfile ? ["create, record held", "free 7", "delete, record held"] : ["create, record held", "delete, record held"], windows.Calls);
        Assert.Equal(!canDelete, File.Exists(Record(name)));
    }

    [Fact]
    public void AProfileThatWasThereAlreadyIsNotDeleted()
    {
        var windows = new Fake(this) { IsThere = true };
        var name = Containers.NewName();
        var failed = Assert.Throws<ContainerException>(() => AppContainer.Create(Containers, name, windows));
        Assert.Equal(ContainerFailure.Profile, failed.Failure);
        Assert.Equal(["create, record held"], windows.Calls);
        var left = Assert.Single(Containers.Ownerless().ToList());
        Assert.Equal(name, left.Name);
        left.Dispose();
    }

    [Fact]
    public void WithoutARecordNoProfileIsMade()
    {
        var windows = new Fake(this);
        var name = Containers.NewName();
        using var held = Containers.Take(name);
        var failed = Assert.Throws<ContainerException>(() => AppContainer.Create(Containers, name, windows));
        Assert.Equal(ContainerFailure.Record, failed.Failure);
        Assert.Throws<ArgumentException>(() => AppContainer.Create(Containers, "something else", windows));
        Assert.Empty(windows.Calls);
    }

    private static ContainerToken Good => new(true, Sid, ["S-1-15-3-3", "S-1-15-3-1"], "S-1-16-4096");

    [Fact]
    public void ATokenAsAskedForIsAccepted() => Assert.Null(AppContainer.Refusal(Good, Sid));

    [Fact]
    public void AnyOtherTokenIsRefused()
    {
        ContainerToken[] others =
        [
            Good with { IsAppContainer = false },
            Good with { Sid = null },
            Good with { Sid = Sid + "8" },
            Good with { Capabilities = [] },
            Good with { Capabilities = ["S-1-15-3-1"] },
            Good with { Capabilities = ["S-1-15-3-1", "S-1-15-3-1"] },
            Good with { Capabilities = ["S-1-15-3-1", "S-1-15-3-8"] },
            Good with { Capabilities = ["S-1-15-3-1", "S-1-15-3-3", "S-1-15-3-8"] },
            Good with { Integrity = "S-1-16-8192" },
            Good with { Integrity = "S-1-16-0" },
        ];
        Assert.All(others, token => Assert.NotNull(AppContainer.Refusal(token, Sid)));
    }
}
