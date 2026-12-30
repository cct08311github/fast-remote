using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class FullScreenRuleTests
{
    [Fact]
    public void SearchFromTheBarNeedsTheCurrentFullScreenAndNoQuestionOrPreviousSearch()
    {
        foreach (var mask in Enumerable.Range(0, 16))
            Assert.Equal(mask == 3, FullScreenRule.CanSearch((mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0, (mask & 8) != 0));
    }

    [Fact]
    public void WithoutItsKeyTheHintNamesTheButton()
    {
        Assert.Equal("usual", FullScreenRule.Hint(false, "usual"));
        var refused = FullScreenRule.Hint(true, "usual");
        Assert.Contains("「離開全螢幕」", refused);
        Assert.DoesNotContain("F11", refused);
    }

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
    [InlineData(FullScreenMode.AllMonitors, false, false, false)]
    [InlineData(FullScreenMode.OneMonitor, false, true, false)]
    [InlineData(FullScreenMode.OneMonitor, true, false, false)]
    [InlineData(FullScreenMode.Off, false, false, false)]
    public void A_window_that_the_system_restores_is_out_of_full_screen(FullScreenMode mode, bool isFull, bool isMinimized, bool isLeft) =>
        Assert.Equal(isLeft, FullScreenRule.IsLeftBySystem(mode, isFull, isMinimized, isNormal: !isFull && !isMinimized));

    [Fact]
    public void A_window_over_all_monitors_that_is_maximized_is_out_of_it() =>
        Assert.True(FullScreenRule.IsLeftBySystem(FullScreenMode.AllMonitors, isFullScreen: false, isMinimized: false, isNormal: false));

    private static readonly ScreenArea Main = new(0, 0, 1920, 1080), Left = new(-1280, 56, 1280, 1024, 1.5), Below = new(0, 1080, 1920, 1080);

    [Fact]
    public void The_area_is_around_all_monitors_and_the_bar_stays_on_one()
    {
        var span = FullScreenRule.Spread([Main, Left], Main);
        Assert.Equal(new Span(SpanRefusal.None, new(-1280, 0, 3200, 1080), new(1280, 0, 1920, 1080), false), span);
        // Another scaling and another height do not stand in the way. The lower monitor reaches the lower edge only.
        var below = FullScreenRule.Spread([Main, new(1920, 0, 1920, 1200), Below], Below);
        Assert.True(below.IsBarAtBottom);
        Assert.Equal(1080, below.Bar.Top);
    }

    [Fact]
    public void It_is_not_offered_where_it_cannot_be_done_well()
    {
        Assert.Equal(SpanRefusal.OneMonitor, FullScreenRule.Spread([Main], Main).Refusal);
        Assert.Equal(SpanRefusal.None, FullScreenRule.Spread([Main], Main, least: 1).Refusal);
        Assert.Equal(SpanRefusal.TooLarge, FullScreenRule.Spread([Main, new(1920, 0, 3840, 2160), new(5760, 0, 3840, 2160)], Main).Refusal);
        Assert.Equal(SpanRefusal.BarInTheMiddle, FullScreenRule.Spread([new(0, -1080, 1920, 1080), Main, Below], Main).Refusal);
    }

    [Fact]
    public void The_bar_goes_to_the_primary_monitor_when_its_own_is_gone()
    {
        Assert.Equal(Left, FullScreenRule.HomeOf([Main, Left], Left));
        Assert.Equal(Main, FullScreenRule.HomeOf([Main], Left));
    }

    [Fact]
    public void Another_resolution_or_scaling_is_the_same_monitor()
    {
        var smaller = Left with { Width = Left.Width - 200, Scaling = 1.5 };
        Assert.Equal(smaller, FullScreenRule.HomeOf([Main, smaller], Left));
        Assert.Equal(Main with { Scaling = 2 }, FullScreenRule.HomeOf([Main with { Scaling = 2 }, Left], Main));
    }

    [Fact]
    public void A_monitor_that_is_gone_leaves_full_screen_of_one()
    {
        Assert.Equal(FullScreenMode.OneMonitor, FullScreenRule.AfterChange(FullScreenMode.AllMonitors, SpanRefusal.OneMonitor));
        Assert.Equal(FullScreenMode.AllMonitors, FullScreenRule.AfterChange(FullScreenMode.AllMonitors, SpanRefusal.None));
        Assert.Equal(FullScreenMode.Off, FullScreenRule.AfterChange(FullScreenMode.Off, SpanRefusal.OneMonitor));
    }

    [Fact]
    public void The_old_place_is_taken_only_when_it_can_be_reached()
    {
        Assert.Equal((-1200, 100), FullScreenRule.Reachable(new(-1200, 100, 800, 600), [Main, Left]));
        // That monitor is gone.
        Assert.Equal((560, 240), FullScreenRule.Reachable(new(-1200, 100, 800, 600), [Main]));
        // Above every monitor, so that the title cannot be taken hold of.
        Assert.Equal((560, 240), FullScreenRule.Reachable(new(100, -500, 800, 600), [Main]));
    }
}
