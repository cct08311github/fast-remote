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

    [Fact]
    public void AnythingElseIsNoSelfTest()
    {
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read([]));
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read(["--signs-in", "made-up"]));
        Assert.Equal((SelfTestKind.None, null), SelfTestArguments.Read(["made-up", "--selftest-silent"]));
    }
}
