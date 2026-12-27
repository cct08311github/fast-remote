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

    [Fact]
    public void AnythingElseIsNoSelfTest()
    {
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read([]));
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read(["--signs-in", "made-up"]));
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read(["made-up", "--selftest-silent"]));
    }
}
