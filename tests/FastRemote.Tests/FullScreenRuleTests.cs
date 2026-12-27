using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class FullScreenRuleTests
{
    [Fact]
    public void In_full_screen_only_the_bar_is_around_the_picture()
    {
        Assert.Equal(new FrameParts(true, false, false, false), FullScreenRule.Parts(FullScreenMode.OneMonitor));
        Assert.Equal(new FrameParts(false, true, true, true), FullScreenRule.Parts(FullScreenMode.Off));
    }

    [Fact]
    public void There_is_no_full_screen_without_a_tab()
    {
        Assert.Equal(FullScreenMode.Off, FullScreenRule.Wanted(FullScreenMode.OneMonitor, hasTab: false));
        Assert.Equal(FullScreenMode.OneMonitor, FullScreenRule.Wanted(FullScreenMode.OneMonitor, hasTab: true));
    }

    [Fact]
    public void The_same_key_goes_in_and_out()
    {
        Assert.Equal(FullScreenMode.OneMonitor, FullScreenRule.Toggle(FullScreenMode.Off));
        Assert.Equal(FullScreenMode.Off, FullScreenRule.Toggle(FullScreenMode.OneMonitor));
    }

    [Theory]
    [InlineData(FullScreenMode.OneMonitor, false, false, true)]
    [InlineData(FullScreenMode.OneMonitor, false, true, false)]
    [InlineData(FullScreenMode.OneMonitor, true, false, false)]
    [InlineData(FullScreenMode.Off, false, false, false)]
    public void A_window_that_the_system_restores_is_out_of_full_screen(FullScreenMode mode, bool isFull, bool isMinimized, bool isLeft) =>
        Assert.Equal(isLeft, FullScreenRule.IsLeftBySystem(mode, isFull, isMinimized));
}
