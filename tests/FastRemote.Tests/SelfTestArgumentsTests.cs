using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public class SelfTestArgumentsTests
{
    [Theory]
    [InlineData("--selftest", SelfTestKind.Window)]
    [InlineData("--selftest-ime", SelfTestKind.Input)]
    [InlineData("--selftest-silent", SelfTestKind.Silence)]
    [InlineData("--selftest-low", SelfTestKind.LowSignIn)]
    public void EachSelfTestNeedsItsFolder(string name, SelfTestKind kind)
    {
        Assert.Equal((kind, "made-up"), SelfTestArguments.Read([name, "made-up"]));
        Assert.Equal((SelfTestKind.Incomplete, null), SelfTestArguments.Read([name]));
        Assert.Equal((SelfTestKind.Incomplete, null), SelfTestArguments.Read([name, ""]));
    }

    [Theory]
    [InlineData(SelfTestKind.Window, "made-up", true)]
    [InlineData(SelfTestKind.Input, "made-up", true)]
    [InlineData(SelfTestKind.Silence, "made-up", true)]
    [InlineData(SelfTestKind.LowSignIn, "made-up", true)]
    [InlineData(SelfTestKind.Window, null, false)]
    [InlineData(SelfTestKind.Silence, "", false)]
    [InlineData(SelfTestKind.None, "made-up", false)]
    [InlineData(SelfTestKind.Incomplete, "made-up", false)]
    public void OnlyASelfTestMayLeaveACheckOut(SelfTestKind kind, string? folder, bool may) =>
        Assert.Equal(may, SelfTestArguments.IsSelfTest(kind, folder));

    [Theory]
    [InlineData("connections", SelfTestPart.Connections)]
    [InlineData("sign-ins", SelfTestPart.SignIns)]
    [InlineData("frames", SelfTestPart.Frames)]
    public void APartBelongsToAWindowSelfTest(string name, SelfTestPart part)
    {
        Assert.Equal(part, SelfTestArguments.Part(["--selftest", "made-up", "--part", name]));
        Assert.Equal((SelfTestKind.Window, "made-up"), SelfTestArguments.Read(["--selftest", "made-up", "--part", name]));
        Assert.Equal(SelfTestPart.All, SelfTestArguments.Part(["--part", name]));
        Assert.Equal(SelfTestPart.All, SelfTestArguments.Part(["--selftest-silent", "made-up", "--part", name]));
        Assert.Equal(SelfTestPart.All, SelfTestArguments.Part(["--selftest", "", "--part", name]));
    }

    [Theory]
    [InlineData("--parts", "frames")]
    [InlineData("--part=frames")]
    [InlineData("--part")]
    [InlineData("--part", "")]
    [InlineData("--part", "made-up")]
    [InlineData("--part", "Frames")]
    [InlineData("--part", "frames", "more")]
    [InlineData("more")]
    [InlineData("more", "--part", "frames")]
    public void AnythingElseBehindTheFolderRunsNothing(params string[] behind)
    {
        string[] arguments = ["--selftest", "made-up", .. behind];
        Assert.Equal((SelfTestKind.Incomplete, null), SelfTestArguments.Read(arguments));
        Assert.Equal(SelfTestPart.All, SelfTestArguments.Part(arguments));
    }

    [Fact]
    public void LoopbackContainersAreOnlyForASelfTest()
    {
        const string loopback = "--loopback-containers";
        Assert.Equal((SelfTestKind.Window, "made-up"), SelfTestArguments.Read(["--selftest", "made-up", loopback]));
        Assert.Equal((SelfTestKind.Window, "made-up"), SelfTestArguments.Read(["--selftest", "made-up", "--part", "frames", loopback]));
        Assert.Equal(SelfTestPart.Frames, SelfTestArguments.Part(["--selftest", "made-up", "--part", "frames", loopback]));
        Assert.True(SelfTestArguments.AsksForLoopbackContainers(["--selftest", "made-up", loopback]));
        Assert.True(SelfTestArguments.AsksForLoopbackContainers(["--selftest-silent", "made-up", "--signs-in", loopback]));
        Assert.False(SelfTestArguments.AsksForLoopbackContainers(["--selftest", "made-up"]));
        Assert.False(SelfTestArguments.AsksForLoopbackContainers([loopback]));
        Assert.False(SelfTestArguments.AsksForLoopbackContainers(["made-up", loopback]));
        Assert.False(SelfTestArguments.AsksForLoopbackContainers(["--selftest", loopback]));
        Assert.False(SelfTestArguments.AsksForLoopbackContainers(["--selftest", "", loopback]));
        Assert.False(SelfTestArguments.AsksForLoopbackContainers(["--selftest", "made-up", "more", loopback]));
    }

    [Fact]
    public void OnlyAWindowSelfTestHasParts()
    {
        Assert.Equal((SelfTestKind.Window, "made-up"), SelfTestArguments.Read(["--selftest", "made-up"]));
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read(["--part", "frames"]));
        Assert.Equal(SelfTestPart.All, SelfTestArguments.Part(["--part", "frames"]));
        Assert.Equal((SelfTestKind.Silence, "made-up"), SelfTestArguments.Read(["--selftest-silent", "made-up", "--part", "frames"]));
        Assert.Equal(SelfTestPart.All, SelfTestArguments.Part(["--selftest-silent", "made-up", "--part", "frames"]));
    }

    [Fact]
    public void EveryPartHasItsName()
    {
        Assert.Equal(Enum.GetValues<SelfTestPart>().Where(p => p != SelfTestPart.All), SelfTestArguments.Parts.Select(p => p.Part));
        Assert.Equal(SelfTestArguments.Parts.Count, SelfTestArguments.Parts.Select(p => p.Name).Distinct().Count());
        foreach (var (part, name) in SelfTestArguments.Parts)
            Assert.Equal(part, SelfTestArguments.Part(["--selftest", "made-up", "--part", name]));
    }

    [Fact]
    public void AnythingElseIsNoSelfTest()
    {
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read([]));
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read(["--signs-in", "made-up"]));
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read(["made-up", "--selftest-silent"]));
    }
}
