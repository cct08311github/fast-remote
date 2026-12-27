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

    [Fact]
    public void APartThatIsNotKnownRunsNothing()
    {
        Assert.Equal((SelfTestKind.Incomplete, null), SelfTestArguments.Read(["--selftest", "made-up", "--part"]));
        Assert.Equal((SelfTestKind.Incomplete, null), SelfTestArguments.Read(["--selftest", "made-up", "--part", "made-up"]));
        Assert.Equal((SelfTestKind.Incomplete, null), SelfTestArguments.Read(["--selftest", "made-up", "--part", "frames", "more"]));
        Assert.Equal((SelfTestKind.Window, "made-up"), SelfTestArguments.Read(["--selftest", "made-up"]));
    }

    [Fact]
    public void AnythingElseIsNoSelfTest()
    {
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read([]));
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read(["--signs-in", "made-up"]));
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read(["made-up", "--selftest-silent"]));
    }
}
