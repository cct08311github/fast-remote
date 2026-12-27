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
        public bool CreateFails, TextFails, DeleteFails, DeleteThrows, IsThere;
        /// <summary>Names whose SID cannot be had, or whose profile cannot be deleted.</summary>
        public string? NoSid, Stays;
        /// <summary>The one name that has a profile already.</summary>
        public string? There;
        // Which name each SID that was given stands for, so that each has a text of its own.
        private readonly List<string> _derived = [];

        private void Note(string what, string name) => Calls.Add($"{what}, record {(!File.Exists(test.Record(name)) ? "none" : test.Containers.Ownerless().Any(Let) ? "free" : "held")}");

        private static bool Let(ContainerRecord record)
        {
            record.Dispose();
            return true;
        }

        public nint Create(string name)
        {
            Note("create", name);
            if (IsThere || name == There) throw new ContainerException(ContainerFailure.Profile, unchecked((int)0x800700B7), "made up");
            return CreateFails ? throw new ContainerException(ContainerFailure.Profile, 5, "made up") : 7;
        }

        public nint Derive(string name)
        {
            if (name == NoSid) throw new ContainerException(ContainerFailure.Profile, 5, "made up");
            _derived.Add(name);
            return 100 + _derived.Count - 1;
        }

        public string Text(nint sid) => TextFails ? throw new ContainerException(ContainerFailure.Token, 5, "made up") : sid >= 100 ? SidOf(_derived[(int)sid - 100]) : Sid;
        public static string SidOf(string name) => Sid + "-" + name[^8..];
        public bool Delete(string name)
        {
            Note("delete", name);
            if (DeleteThrows) throw new InvalidOperationException("made up");
            return !DeleteFails && name != Stays;
        }

        // For what is given to the container from outside of this class.
        public Func<string, bool> Withdraw(bool done = true, Exception? failure = null) => sid =>
        {
            var name = _derived.Find(n => SidOf(n) == sid);
            Note($"withdraw {(name is null ? sid : "of a record")}", name ?? Made!);
            return failure is null ? done : throw failure;
        };

        public string? Made;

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

    [Fact]
    public void WhatWasGivenIsWithdrawnBeforeTheProfileAndTheRecordGo()
    {
        var windows = new Fake(this);
        var name = windows.Made = Containers.NewName();
        var container = AppContainer.Create(Containers, name, windows, windows.Withdraw());
        container.Dispose();
        container.Dispose();
        Assert.Equal(["create, record held", "free 7", $"withdraw {Sid}, record held", "delete, record held"], windows.Calls);
        Assert.False(File.Exists(Record(name)));
    }

    public static TheoryData<Exception?> WithdrawFailures => new()
    {
        (Exception?)null, new IOException(), new UnauthorizedAccessException(), new System.Security.SecurityException(),
    };

    [Theory]
    [MemberData(nameof(WithdrawFailures))]
    public void WhatCannotBeWithdrawnKeepsTheRecord(Exception? failure)
    {
        var windows = new Fake(this);
        var name = windows.Made = Containers.NewName();
        AppContainer.Create(Containers, name, windows, windows.Withdraw(false, failure)).Dispose();
        Assert.Equal(["create, record held", "free 7", $"withdraw {Sid}, record held", "delete, record held"], windows.Calls);
        var left = Assert.Single(Containers.Ownerless().ToList());
        Assert.Equal(name, left.Name);
        left.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatFailsInAnUnexpectedWayIsNotThrownAndKeepsTheRecord(bool isWithdraw)
    {
        var windows = new Fake(this) { DeleteThrows = !isWithdraw };
        var name = windows.Made = Containers.NewName();
        var withdraw = windows.Withdraw(failure: isWithdraw ? new InvalidOperationException("made up") : null);
        AppContainer.Create(Containers, name, windows, withdraw).Dispose();
        var left = Assert.Single(Containers.Ownerless().ToList());
        Assert.Equal(name, left.Name);
        left.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NothingIsWithdrawnForAContainerThatIsKeptOrWasNeverMade(bool isMade)
    {
        var windows = new Fake(this) { TextFails = !isMade };
        var name = Containers.NewName();
        if (isMade) AppContainer.Create(Containers, name, windows, windows.Withdraw()).Keep();
        else Assert.Throws<ContainerException>(() => AppContainer.Create(Containers, name, windows, windows.Withdraw()));
        Assert.DoesNotContain(windows.Calls, call => call.StartsWith("withdraw", StringComparison.Ordinal));
    }

    private string Leftover()
    {
        var name = Containers.NewName();
        Containers.Take(name).Dispose();
        return name;
    }

    [Fact]
    public void ACleanUpWithdrawsDeletesAndRemoves()
    {
        var windows = new Fake(this);
        var name = Leftover();
        Assert.Equal(1, AppContainer.CleanUp(Containers, windows.Withdraw(), windows));
        Assert.Equal(["free 100", "withdraw of a record, record held", "delete, record held"], windows.Calls);
        Assert.False(File.Exists(Record(name)));
    }

    [Theory]
    [InlineData("sid")]
    [InlineData("withdraw false")]
    [InlineData("withdraw throws")]
    [InlineData("delete")]
    public void ACleanUpGoesOnAfterOneThatFails(string what)
    {
        var windows = new Fake(this);
        string[] names = [Leftover(), Leftover(), Leftover()];
        var bad = names[1];
        if (what == "sid") windows.NoSid = bad;
        if (what == "delete") windows.Stays = bad;
        var withdraw = windows.Withdraw();
        var gone = AppContainer.CleanUp(Containers, sid => sid != Fake.SidOf(bad) || what switch
        {
            "withdraw false" => false,
            "withdraw throws" => throw new InvalidOperationException(),
            _ => withdraw(sid),
        }, windows);
        Assert.Equal(2, gone);
        var left = Assert.Single(Containers.Ownerless().ToList());
        Assert.Equal(bad, left.Name);
        left.Dispose();
    }

    [Fact]
    public void ACleanUpLeavesAHeldRecordAlone()
    {
        var windows = new Fake(this);
        var name = Containers.NewName();
        using var held = Containers.Take(name);
        Assert.Equal(0, AppContainer.CleanUp(Containers, windows.Withdraw(), windows));
        Assert.Empty(windows.Calls);
        Assert.True(File.Exists(Record(name)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(7)]
    public void ALoopbackTestTakesTheFirstFixedNameThatIsFree(int taken)
    {
        var containers = new Containers(_folder, isSelfTest: true);
        var held = Enumerable.Range(1, taken).Select(number => containers.Take(containers.TestName(number))).ToList();
        using (var container = AppContainer.CreateForLoopbackTest(containers, new Fake(this)))
            Assert.Equal(containers.TestName(taken + 1), container.Name);
        held.ForEach(record => record.Dispose());
    }

    [Fact]
    public void WithEveryFixedNameTakenALoopbackTestFails()
    {
        var containers = new Containers(_folder, isSelfTest: true);
        var held = Enumerable.Range(1, Containers.TestNames).Select(number => containers.Take(containers.TestName(number))).ToList();
        var windows = new Fake(this);
        var failed = Assert.Throws<ContainerException>(() => AppContainer.CreateForLoopbackTest(containers, windows));
        Assert.Equal(ContainerFailure.Record, failed.Failure);
        Assert.Empty(windows.Calls);
        held.ForEach(record => record.Dispose());
    }

    [Fact]
    public void ALoopbackTestPassesOverAProfileThatIsThereAndLeavesNoRecordOfIt()
    {
        var containers = new Containers(_folder, isSelfTest: true);
        var windows = new Fake(this) { There = containers.TestName(1) };
        using var container = AppContainer.CreateForLoopbackTest(containers, windows);
        Assert.Equal(containers.TestName(2), container.Name);
        Assert.False(File.Exists(Record(containers.TestName(1))));
        Assert.DoesNotContain(windows.Calls, call => call.StartsWith("delete", StringComparison.Ordinal));
    }

    [Fact]
    public void WithAProfileUnderEveryFixedNameALoopbackTestFailsAndLeavesNoRecord()
    {
        var containers = new Containers(_folder, isSelfTest: true);
        var windows = new Fake(this) { IsThere = true };
        var failed = Assert.Throws<ContainerException>(() => AppContainer.CreateForLoopbackTest(containers, windows));
        Assert.Equal(ContainerFailure.Profile, failed.Failure);
        Assert.Equal(Enumerable.Repeat("create, record held", Containers.TestNames), windows.Calls);
        Assert.Empty(containers.Ownerless().ToList());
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
